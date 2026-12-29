using System.Buffers.Binary;
using System.Collections.Immutable;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Verification.Models;
using Oxide.Patcher.Verification.Review;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// Runs <see cref="GameUpdateReview"/>, <see cref="ProjectVerifier"/> and <see cref="FingerprintStamper"/> over a game folder (the same read-only input as
/// <see cref="PatchRunner"/>, <see cref="GameInputSource"/>), on a thread-pool thread.
/// <para>
/// A check has the game folder to itself (<see cref="GameFolderLock"/>), so it never reads a folder a patch run is writing.
/// </para>
/// <para>
/// Which game build a file is of is told by the <c>TimeDateStamp</c> of its PE header: patching keeps it, compiling the game changes it. A file with the stamp of its
/// <c>_Original</c> copy is read as that copy (<see cref="SameBuildSource"/>). One with another stamp is listed as stale, also when the project has no hook in it.
/// A file that references Oxide.Core is never listed: a patched file must not become the original. Without a stamp on both, the review decides the rest.
/// </para>
/// <para>
/// Nothing of an assembly is checked when its current build cannot be seen beside the copy: the file is missing, in use or unreadable, or it is patched and of
/// another build. Its hooks are <see cref="ReviewStatus.NotReviewed"/> and an error diagnostic says why.
/// </para>
/// <para>
/// A patched file of another build means the game files are not those of a clean update: any of them may have been patched, with or without a reference to show it.
/// No assembly is listed as stale then, and those that would be are not checked either.
/// </para>
/// </summary>
public sealed class UpdateCheckService : IUpdateCheckService
{
    private const string _originalSuffix = "_Original";

    private readonly Func<string, bool> _directoryExists;

    /// <summary>
    /// Creates the service.
    /// </summary>
    public UpdateCheckService()
        : this(Directory.Exists)
    {
    }

    /// <summary>
    /// Creates the service with another way to tell whether the game folder exists (tests).
    /// </summary>
    internal UpdateCheckService(Func<string, bool> directoryExists)
    {
        ArgumentNullException.ThrowIfNull(directoryExists);

        _directoryExists = directoryExists;
    }

    /// <inheritdoc />
    public async Task<UpdateCheckResult> CheckAsync(UpdateCheckRequest request, IProgress<PatchProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        // Off the caller's thread, which may be the UI's: a network folder that does not answer takes long to say so. The rest of the check stays off it.
        if (!await Task.Run(() => _directoryExists(request.GameFolder), ct).WaitAsync(ct).ConfigureAwait(false))
        {
            throw new DirectoryNotFoundException($"The game folder '{request.GameFolder}' does not exist.");
        }

        var folder = Path.GetFullPath(request.GameFolder);
        using var turn = await GameFolderLock.EnterAsync(folder, progress, ct).ConfigureAwait(false);
        var project = request.Project;
        var game = GameInputSource.Create(folder, request.OxideCorePath, project.Project.OxideCorePath);
        var copies = await Task.Run(() => CompareWithOriginals(game, project, ct), ct).ConfigureAwait(false);
        var sameBuild = copies.Where(static copy => copy.State == OriginalCopyState.SameBuild).Select(static copy => (copy.Assembly, copy.Original));
        var input = new SameBuildSource(game, sameBuild);
        var options = new ReviewOptions(StaleOriginalPolicy.Refuse);
        var review = await new GameUpdateReview().ReviewAsync(project, input, options, progress, ct).ConfigureAwait(false);
        var verification = await new ProjectVerifier().VerifyAsync(project, input, progress, ct).ConfigureAwait(false);

        // What the stamper reports is why a hook got no fingerprint; the review already says what is wrong with such a hook.
        var stamps = await Task.Run(() => FingerprintStamper.Stamp(project, input, new DiagnosticList(), ct), ct).ConfigureAwait(false);

        return Result(review, verification, stamps, copies);
    }

    /// <summary>
    /// The review and the verification with what the copies say about them.
    /// </summary>
    private static UpdateCheckResult Result(ReviewReport review, VerificationReport verification, ImmutableArray<(HookId Id, string Fingerprint)> stamps,
        ImmutableArray<OriginalCopy> copies)
    {
        var uncheckable = new Dictionary<string, Diagnostic>(StringComparer.OrdinalIgnoreCase);
        foreach (var copy in copies)
        {
            if (ProblemOf(copy) is { } problem)
            {
                uncheckable[copy.Assembly] = problem;
            }
        }

        // The review looks only at assemblies with hooks, so the others are listed from their stamps.
        var neverStale = copies
            .Where(static copy => copy.State is not (OriginalCopyState.SameBuild or OriginalCopyState.NewBuild))
            .Select(static copy => copy.Assembly);
        var stale = review.StaleOriginals
            .Union(copies.Where(static copy => copy.State == OriginalCopyState.NewBuild).Select(static copy => copy.Assembly), StringComparer.OrdinalIgnoreCase)
            .Except(neverStale, StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal)
            .ToImmutableArray();

        // Preparing would make one of them the pristine copy, and it may be a patched file that only nothing references Oxide.Core in.
        if (copies.FirstOrDefault(static copy => copy.State == OriginalCopyState.PatchedOtherBuild) is { } patched)
        {
            foreach (var assembly in stale)
            {
                uncheckable[assembly] = BesideAPatchedFile(assembly, patched.Assembly);
            }

            stale = [];
        }

        var unprepared = review.Diagnostics
            .Where(static diagnostic => diagnostic.Code == DiagnosticCodes.ReviewRefusedStaleOriginal)
            .Select(static diagnostic => diagnostic.Assembly)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // The copy said nothing about the current build, so neither does what was found in it.
        var hooks = review.Hooks.Select(hook => uncheckable.TryGetValue(hook.AssemblyName, out var problem)
            ? hook with { Status = ReviewStatus.NotReviewed, Reason = problem.Message, Proposals = [], Candidates = [], CurrentHash = null, Fingerprint = null }
            : unprepared.Contains(hook.AssemblyName) ? hook with { Reason = $"Not reviewed: {Unprepared(hook.AssemblyName)}." } : hook);

        // Only the verifier reads an assembly without hooks, so what it could not read is in its diagnostics alone. The review's advice to replace a stale copy
        // with the current file is wrong for a file that cannot be checked.
        var reported = review.Diagnostics.Where(diagnostic =>
            diagnostic is not { Code: DiagnosticCodes.OriginalMayBeStale or DiagnosticCodes.ReviewRefusedStaleOriginal, Assembly: { } assembly } || !uncheckable.ContainsKey(assembly));
        var errors = verification.Diagnostics.Where(static diagnostic => diagnostic.Severity == Severity.Error).Except(review.Diagnostics);

        // The verifier's hooks are left out, the review says more about each; so is what it judged against a copy that may not be of the current build.
        var others = verification.Flagged.Where(item =>
            item.ItemKind != FlaggedItemKinds.Hook && !uncheckable.ContainsKey(item.AssemblyName) && !stale.Contains(item.AssemblyName, StringComparer.OrdinalIgnoreCase));

        var reviewed = review with { Hooks = [.. hooks], StaleOriginals = stale, Diagnostics = [.. reported.Select(InWordsOfTheApplication), .. errors, .. uncheckable.Values] };

        return new UpdateCheckResult(reviewed, [.. others], stamps);
    }

    // The refusal of the review is worded for a caller of the engine, who sets a policy or replaces the copy by hand; here the files are prepared with a button.
    private static Diagnostic InWordsOfTheApplication(Diagnostic diagnostic) =>
        diagnostic is { Code: DiagnosticCodes.ReviewRefusedStaleOriginal, Assembly: { } assembly }
            ? diagnostic with { Message = $"{Unprepared(assembly)}, so its hooks were not reviewed. Use \"Prepare the new build\"." }
            : diagnostic;

    private static string Unprepared(string assembly) => $"'{assembly}' has not been prepared for the new game build";

    private static Diagnostic BesideAPatchedFile(string assembly, string patched) =>
        new(DiagnosticCodes.AssemblyAlreadyPatched, Severity.Error,
            $"'{assembly}' was not checked: '{patched}' is patched already and of another game build, so the game files are not those of a clean update. Restore or verify the game files, then check again.",
            Assembly: assembly);

    // Why nothing of the assembly can be checked; null when it can.
    private static Diagnostic? ProblemOf(OriginalCopy copy)
    {
        (string Code, string Why)? problem = copy.State switch
        {
            OriginalCopyState.PatchedOtherBuild => (DiagnosticCodes.AssemblyAlreadyPatched,
                $"it references Oxide.Core, so it is patched already, and it is of another game build than '{copy.Original}'"),
            OriginalCopyState.Missing => (DiagnosticCodes.AssemblyMissing, "it is missing"),
            OriginalCopyState.Unreadable => (DiagnosticCodes.AssemblyUnreadable, "it is in use or not a readable assembly"),
            _ => null,
        };

        return problem is var (code, why)
            ? new Diagnostic(code, Severity.Error, $"'{copy.Assembly}' was not checked: {why}. Restore or verify the game files, then check again.", Assembly: copy.Assembly)
            : null;
    }

    /// <summary>
    /// The project's assemblies whose <c>_Original</c> copy says something else than their own file.
    /// </summary>
    private static ImmutableArray<OriginalCopy> CompareWithOriginals(IAssemblySource game, ResolvedProject project, CancellationToken ct)
    {
        var copies = ImmutableArray.CreateBuilder<OriginalCopy>();
        foreach (var assembly in project.Manifests.Select(static manifest => manifest.AssemblyName))
        {
            ct.ThrowIfCancellationRequested();

            var extension = Path.GetExtension(assembly);
            var stem = assembly[..^extension.Length];
            var original = stem + _originalSuffix + extension;
            if (!stem.EndsWith(_originalSuffix, StringComparison.OrdinalIgnoreCase) && game.Exists(original) && StateOf(game, assembly, original) is { } state)
            {
                copies.Add(new OriginalCopy(assembly, original, state));
            }
        }

        return copies.ToImmutable();
    }

    // Null when the copy and the file are the same, or nothing but the review can tell them apart.
    private static OriginalCopyState? StateOf(IAssemblySource game, string assembly, string original)
    {
        if (!game.Exists(assembly))
        {
            return OriginalCopyState.Missing;
        }

        if (ReadImage(game, assembly) is not { } image)
        {
            return OriginalCopyState.Unreadable;
        }

        // A copy that cannot be read is reported by the review and the verifier, which read it.
        if (ReadImage(game, original) is not { } pristine || image.AsSpan().SequenceEqual(pristine))
        {
            return null;
        }

        // Looked at before the stamps: a file cut off after its header still has the copy's stamp.
        if (OxideCoreReference.Of(image) is not { } references)
        {
            return OriginalCopyState.Unreadable;
        }

        var stamp = BuildStampOf(image);
        var originalStamp = BuildStampOf(pristine);
        if (stamp != 0 && stamp == originalStamp)
        {
            return OriginalCopyState.SameBuild;
        }

        var otherBuild = stamp != 0 && originalStamp != 0;
        if (references)
        {
            return otherBuild ? OriginalCopyState.PatchedOtherBuild : OriginalCopyState.PatchedUnknownBuild;
        }

        return otherBuild ? OriginalCopyState.NewBuild : null;
    }

    private static byte[]? ReadImage(IAssemblySource game, string path)
    {
        try
        {
            using var stream = game.OpenRead(path);
            using var image = new MemoryStream();
            stream.CopyTo(image);

            return image.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// The <c>TimeDateStamp</c> of the PE header; 0 when there is none to read.
    /// </summary>
    private static uint BuildStampOf(ReadOnlySpan<byte> image)
    {
        if (image.Length < 0x40 || !image.StartsWith("MZ"u8))
        {
            return 0;
        }

        // The PE signature, the machine and the number of sections come before the stamp.
        var header = BinaryPrimitives.ReadInt32LittleEndian(image[0x3C..]);

        return header >= 0 && header <= image.Length - 12 && image[header..].StartsWith("PE\0\0"u8)
            ? BinaryPrimitives.ReadUInt32LittleEndian(image[(header + 8)..])
            : 0;
    }
}
