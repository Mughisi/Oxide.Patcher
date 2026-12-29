using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;
using Oxide.Patcher.Verification.Il;
using Oxide.Patcher.Verification.Models;

namespace Oxide.Patcher.Verification.Review;

/// <summary>
/// Checks a resolved project against the assemblies in a folder and says what no longer matches. For every manifest it loads the pristine assembly and
/// looks up each hook, modifier and new field in it.
/// </summary>
/// <remarks>
/// <para>
/// A hook is flagged when its assembly, type or method is gone, when the method's exposure or parameters changed, or when the hash of its body differs from
/// the stored one. A changed return type alone is not a flag, only information (<see cref="DiagnosticCodes.HookReturnTypeChanged"/>).
/// A hook without a stored hash is never flagged for its body (<see cref="DiagnosticCodes.HookWithoutHash"/>).
/// </para>
/// <para>
/// Modifiers are checked by their target, new fields by their target type, name and field type. Fields of an Oxide.Core type are not judged when
/// Oxide.Core is missing (<see cref="DiagnosticCodes.FieldsNotChecked"/>). A hook whose base hook is flagged is only warned about
/// (<see cref="DiagnosticCodes.HookBaseFlagged"/>), not flagged.
/// </para>
/// <para>
/// Nothing is changed; a caller stores the flags. An assembly that cannot be read, or is already patched with no pristine copy, is reported and
/// none of its items is flagged.
/// </para>
/// </remarks>
public sealed class ProjectVerifier
{
    /// <summary>
    /// The <see cref="PatchProgress.Stage"/> of the progress this verifier reports; one step per manifest.
    /// </summary>
    public const string VerifyStage = "Verify";

    private readonly Func<AssemblyDefinition, AssemblyIndex> _indexFactory;

    /// <summary>
    /// Creates a verifier.
    /// </summary>
    public ProjectVerifier()
        : this(static assembly => new AssemblyIndex(assembly))
    {
    }

    /// <summary>
    /// Creates a verifier that builds its indexes with <paramref name="indexFactory"/> (tests count the constructions).
    /// </summary>
    /// <param name="indexFactory">Builds the index of an assembly; called once per assembly that is verified.</param>
    internal ProjectVerifier(Func<AssemblyDefinition, AssemblyIndex> indexFactory)
    {
        ArgumentNullException.ThrowIfNull(indexFactory);

        _indexFactory = indexFactory;
    }

    /// <summary>
    /// Verifies every hook, modifier and new field of the project against <paramref name="input"/>.
    /// </summary>
    /// <param name="project">The merged project to verify.</param>
    /// <param name="input">Where the assemblies are read from; nothing is written to it.</param>
    /// <param name="progress">Receives one <see cref="PatchProgress"/> per manifest, or null.</param>
    /// <param name="ct">Cancels the verification between manifests and items.</param>
    /// <returns>The flagged items and the diagnostics; expected problems (missing or unreadable files, removed methods) are results, never exceptions.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    public Task<VerificationReport> VerifyAsync(ResolvedProject project, IAssemblySource input, IProgress<PatchProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(input);

        // Reading and hashing is synchronous work on the caller's source: run it off the caller's thread.
        return Task.Run(() => Verify(project, input, progress, ct), ct);
    }

    private VerificationReport Verify(ResolvedProject project, IAssemblySource input, IProgress<PatchProgress>? progress, CancellationToken ct)
    {
        var diagnostics = new DiagnosticList();
        var loader = new AssemblyLoader(input, diagnostics);
        var flagged = new List<FlaggedItem>();
        var otherIndexes = new AssemblyIndexCache();
        var oxideCore = new Lazy<ModuleDefinition?>(() => LoadOxideCore(project, input, loader));

        var done = 0;
        var unjudged = 0;
        foreach (var manifest in project.Manifests)
        {
            ct.ThrowIfCancellationRequested();

            unjudged += VerifyManifest(manifest, loader, diagnostics, flagged, otherIndexes, oxideCore, ct);
            progress?.Report(new PatchProgress(VerifyStage, ++done, project.Manifests.Length));
        }

        if (unjudged > 0)
        {
            var path = project.Project.OxideCorePath ?? "Oxide.Core.dll";
            diagnostics.Report(new Diagnostic(
                DiagnosticCodes.FieldsNotChecked,
                Severity.Info,
                $"{unjudged.ToString(System.Globalization.CultureInfo.InvariantCulture)} new field(s) not checked: {path} not found, so a field of an Oxide.Core type cannot be judged (it is not flagged, but not verified either)."));
        }

        return new VerificationReport([.. flagged], [.. diagnostics.Items]);
    }

    /// <summary>
    /// Reads Oxide.Core like the engine does (<see cref="Oxide.Patcher.Models.Project.OxideCorePath"/> or <c>Oxide.Core.dll</c> in the input); null when it is not there.
    /// </summary>
    private static ModuleDefinition? LoadOxideCore(ResolvedProject project, IAssemblySource input, AssemblyLoader loader)
    {
        var path = project.Project.OxideCorePath ?? "Oxide.Core.dll";

        return input.Exists(path) ? loader.LoadOriginal(path, null)?.MainModule : null;
    }

    /// <returns>How many new fields could not be judged because Oxide.Core is missing.</returns>
    private int VerifyManifest(
        ResolvedManifest manifest,
        AssemblyLoader loader,
        DiagnosticList diagnostics,
        List<FlaggedItem> flagged,
        AssemblyIndexCache otherIndexes,
        Lazy<ModuleDefinition?> oxideCore,
        CancellationToken ct)
    {
        if (manifest.Hooks.IsDefaultOrEmpty && manifest.Modifiers.IsDefaultOrEmpty && manifest.Fields.IsDefaultOrEmpty)
        {
            return 0;
        }

        var reported = diagnostics.Items.Count;
        var assembly = loader.LoadOriginal(manifest.AssemblyName, null);
        if (assembly is not null)
        {
            return VerifyAssembly(manifest, assembly, diagnostics, flagged, otherIndexes, oxideCore, ct);
        }

        var checks = new AssemblyChecks(manifest, diagnostics, flagged, new FieldTypeParser(otherIndexes.For), () => null, ct);

        if (diagnostics.Items.Skip(reported).Any(static d => d.Code == DiagnosticCodes.AssemblyMissing))
        {
            checks.FlagAll(FlagKind.AssemblyMissing, "Assembly no longer exists.");

            return 0;
        }

        diagnostics.Report(new Diagnostic(
            DiagnosticCodes.AssemblyNotVerified,
            Severity.Warning,
            $"'{manifest.AssemblyName}' was not verified: it is unreadable or already patched with no pristine copy. Nothing in it is flagged.",
            Assembly: manifest.AssemblyName));

        return 0;
    }

    /// <summary>
    /// Verifies one loaded assembly; an assembly whose type table or metadata throws is reported and its partial result dropped, the other manifests go on.
    /// </summary>
    /// <returns>How many new fields could not be judged because Oxide.Core is missing.</returns>
    private int VerifyAssembly(
        ResolvedManifest manifest,
        AssemblyDefinition assembly,
        DiagnosticList diagnostics,
        List<FlaggedItem> flagged,
        AssemblyIndexCache otherIndexes,
        Lazy<ModuleDefinition?> oxideCore,
        CancellationToken ct)
    {
        var flaggedBefore = flagged.Count;
        try
        {
            var index = _indexFactory(assembly);

            // The assembly's own types come from the one index of this run; other assemblies (mscorlib, Oxide.Core) get an index of their own.
            var parser = new FieldTypeParser(other => ReferenceEquals(other, assembly) ? index : otherIndexes.For(other));
            var checks = new AssemblyChecks(manifest, diagnostics, flagged, parser, () => oxideCore.Value, ct);
            checks.Run(assembly, index);

            return checks.UnjudgedFields;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
#pragma warning disable CA1031 // Cecil reads lazily and corrupt metadata can throw any type: this assembly is reported unverified, the run goes on.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            flagged.RemoveRange(flaggedBefore, flagged.Count - flaggedBefore);
            diagnostics.Report(new Diagnostic(
                DiagnosticCodes.AssemblyNotVerified,
                Severity.Warning,
                $"'{manifest.AssemblyName}' was not verified, its types could not be read: {ex.GetType().Name}: {ex.Message}. Nothing in it is flagged.",
                Assembly: manifest.AssemblyName));

            return 0;
        }
    }
}
