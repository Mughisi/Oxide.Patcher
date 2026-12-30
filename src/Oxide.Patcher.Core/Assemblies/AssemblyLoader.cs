using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using Mono.Cecil;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Diagnostics;

namespace Oxide.Patcher.Assemblies;

/// <summary>
/// Loads the pristine version of the game's assemblies: on first use <c>X.dll</c> is kept as <c>X_Original.dll</c>, which is read from then on.
/// Assemblies are read fully into memory and cached by file name; a missing, unreadable or already patched file is reported as a diagnostic, not thrown.
/// </summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "The resolver's Dispose does nothing; its cached assemblies are shared with the caller.")]
public sealed class AssemblyLoader
{
    private const string _oxideCoreName = "Oxide.Core";
    private const string _oxideInterfaceName = "Oxide.Core.Interface";
    private const string _originalSuffix = "_Original";

    private readonly IAssemblySource _source;
    private readonly IDiagnosticSink _diagnostics;
    private readonly SourceAssemblyResolver _resolver;
    private readonly Dictionary<string, AssemblyDefinition?> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<AssemblyDefinition, byte[]> _images = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<string> _suspect = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    // The pristine copies that were loaded, by the name of the file they belong to; kept only when the caller decides later whether they are stale.
    private readonly List<(string Name, string OriginalName, byte[] Image)>? _uncheckedOriginals;

    /// <summary>
    /// Creates a loader.
    /// </summary>
    /// <param name="source">Where the assemblies are read from.</param>
    /// <param name="diagnostics">Receives the problems found while loading.</param>
    public AssemblyLoader(IAssemblySource source, IDiagnosticSink diagnostics)
        : this(source, diagnostics, deferStaleCheck: false)
    {
    }

    /// <summary>
    /// Creates a loader.
    /// </summary>
    /// <param name="source">Where the assemblies are read from.</param>
    /// <param name="diagnostics">Receives the problems found while loading.</param>
    /// <param name="deferStaleCheck">
    /// True reports no <see cref="DiagnosticCodes.OriginalMayBeStale"/> while loading; the caller uses <see cref="FindStaleOriginals"/> once it knows its output.
    /// </param>
    internal AssemblyLoader(IAssemblySource source, IDiagnosticSink diagnostics, bool deferStaleCheck)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(diagnostics);

        _source = source;
        _diagnostics = diagnostics;
        _resolver = new SourceAssemblyResolver(source);
        _uncheckedOriginals = deferStaleCheck ? [] : null;
    }

    /// <summary>
    /// The resolver the loaded assemblies use for their references; loaded originals are registered with it.
    /// </summary>
    internal SourceAssemblyResolver Resolver => _resolver;

    /// <summary>
    /// Loads the pristine assembly <paramref name="assemblyFileName"/>. The result (also a failure) is cached by file name: a second
    /// call returns the same instance, reads nothing and reports nothing again.
    /// </summary>
    /// <param name="assemblyFileName">The file name relative to the source, for example <c>Assembly-CSharp.dll</c>.</param>
    /// <param name="originalsSink">Where the <c>_Original</c> copy is created when none exists yet; null creates none and uses <c>X.dll</c> as it is (dry runs and read-only use).</param>
    /// <returns>
    /// The assembly, or null (with a diagnostic) when the file is missing (<see cref="DiagnosticCodes.AssemblyMissing"/>), is not
    /// a readable assembly (<see cref="DiagnosticCodes.AssemblyUnreadable"/>), cannot be copied (<see cref="DiagnosticCodes.OriginalCopyFailed"/>),
    /// or is already patched and has no pristine copy (<see cref="DiagnosticCodes.AssemblyAlreadyPatched"/>, see <see cref="IsSuspect"/>).
    /// </returns>
    public AssemblyDefinition? LoadOriginal(string assemblyFileName, IAssemblySink? originalsSink)
    {
        ArgumentNullException.ThrowIfNull(assemblyFileName);

        lock (_gate)
        {
            var key = KeyOf(assemblyFileName);
            if (_cache.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var assembly = Load(key, originalsSink);
            _cache[key] = assembly;

            return assembly;
        }
    }

    /// <summary>
    /// The bytes a loaded assembly was read from.
    /// </summary>
    /// <param name="assembly">An assembly <see cref="LoadOriginal"/> returned.</param>
    /// <returns>The bytes, which must not be changed; null for an assembly this loader did not load.</returns>
    internal byte[]? ImageOf(AssemblyDefinition assembly)
    {
        lock (_gate)
        {
            return _images.GetValueOrDefault(assembly);
        }
    }

    /// <summary>
    /// Reads the files the game's assemblies can refer to: the dll files of the folder, then those of a .NET runtime inside it. A file with a pristine copy
    /// is read from that copy, so that an earlier patch run changes nothing here, unless the two are of different builds of the game (<see cref="GameBuildDetector.StampOf"/>):
    /// the copy is then left from before an update. The copies themselves are not listed.
    /// </summary>
    /// <returns>The bytes of each file, .NET assembly or not; a file that cannot be read is left out.</returns>
    internal IEnumerable<byte[]> ReadReferences()
    {
        foreach (var name in _resolver.EnumerateLibraries().Where(static name => !IsOriginalName(name)))
        {
            var file = TryReadFile(name);
            var original = OriginalName(name);
            var pristine = _source.Exists(original) ? TryReadFile(original) : null;
            if ((pristine is null || AreOfDifferentBuilds(file, pristine) ? file : pristine) is { } image)
            {
                yield return image;
            }
        }
    }

    // Two stamps that differ. A file without one can be of any build.
    private static bool AreOfDifferentBuilds(byte[]? file, byte[] pristine) =>
        file is not null && GameBuildDetector.StampOf(file) is var stamp and not 0 && GameBuildDetector.StampOf(pristine) is var original and not 0 && stamp != original;

    private byte[]? TryReadFile(string name)
    {
        try
        {
            using var stream = _source.OpenRead(name);

            return AssemblyReading.ReadAll(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Tells whether <paramref name="assemblyFileName"/> was found to be patched already with no pristine copy to start from
    /// (or with an <c>_Original</c> copy that is itself patched).
    /// </summary>
    /// <param name="assemblyFileName">The file name passed to <see cref="LoadOriginal"/>; any spelling of it.</param>
    /// <returns>True after <see cref="DiagnosticCodes.AssemblyAlreadyPatched"/> was reported for it.</returns>
    public bool IsSuspect(string assemblyFileName)
    {
        ArgumentNullException.ThrowIfNull(assemblyFileName);

        lock (_gate)
        {
            return _suspect.Contains(KeyOf(assemblyFileName));
        }
    }

    /// <summary>
    /// The files that may be a newer game build than the pristine copy loaded for them, in load order. Reads each current file at the time of this call.
    /// Only for a loader that defers the check.
    /// </summary>
    /// <param name="isOutput">Tells whether the bytes are what the caller would write for the (normalised) file name; such a file is its own earlier output.</param>
    /// <returns>The suspects; nothing is reported.</returns>
    internal IReadOnlyList<StaleOriginal> FindStaleOriginals(Func<string, byte[], bool> isOutput)
    {
        lock (_gate)
        {
            var found = new List<StaleOriginal>();
            foreach (var (name, originalName, originalImage) in _uncheckedOriginals ?? [])
            {
                if (FindStaleOriginal(name, originalName, originalImage, isOutput) is { } stale)
                {
                    found.Add(stale);
                }
            }

            return found;
        }
    }

    /// <summary>
    /// The warning about a stale suspect while its current file is still there.
    /// </summary>
    internal static string StaleOriginalMessage(string name, string originalName) =>
        $"'{name}' has no Oxide calls but differs from '{originalName}'; '{originalName}' is still used. If this is a newer game build, restore the game files first (let the game verify its files), then delete '{originalName}' so the next run starts from it; if it is your patched output (a project without Oxide calls, for example only modifiers or new fields), ignore this warning.";

    /// <summary>
    /// The cache key of a file name: its normalised form, or the name as given when it is not a valid name.
    /// </summary>
    private static string KeyOf(string assemblyFileName) =>
        AssemblyPath.TryNormalize(assemblyFileName, out var normalized) ? normalized : assemblyFileName;

    private AssemblyDefinition? Load(string name, IAssemblySink? originalsSink)
    {
        if (!AssemblyPath.TryNormalize(name, out _))
        {
            Report(DiagnosticCodes.AssemblyMissing, Severity.Error, $"'{name}' is not a valid assembly file name.", name);

            return null;
        }

        // A name that already ends in _Original names the pristine copy itself; it never gets a copy of its own.
        var originalName = IsOriginalName(name) ? name : OriginalName(name);
        if (_source.Exists(originalName))
        {
            return LoadExistingOriginal(name, originalName);
        }

        if (!_source.Exists(name))
        {
            Report(DiagnosticCodes.AssemblyMissing, Severity.Error, $"The assembly '{name}' does not exist in the assembly folder.", name);

            return null;
        }

        var assembly = ReadAssembly(name, out var image);
        if (assembly is null)
        {
            return null;
        }

        if (ReferencesOxideInterface(assembly))
        {
            ReportAlreadyPatched(name, name, originalName);
            assembly.Dispose();

            return null;
        }

        if (originalsSink is not null)
        {
            try
            {
                originalsSink.Write(originalName, image!);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Report(DiagnosticCodes.OriginalCopyFailed, Severity.Error, $"The pristine copy '{originalName}' could not be written: {ex.Message}", originalName);
                assembly.Dispose();

                return null;
            }
        }

        Keep(assembly, image!);

        return assembly;
    }

    /// <summary>
    /// Loads the pristine copy that exists; refuses a copy that is already patched and warns when X.dll looks newer than it.
    /// </summary>
    private AssemblyDefinition? LoadExistingOriginal(string name, string originalName)
    {
        var original = ReadAssembly(originalName, out var originalImage);
        if (original is null)
        {
            return null;
        }

        if (ReferencesOxideInterface(original))
        {
            ReportAlreadyPatched(name, originalName, originalName);
            original.Dispose();

            return null;
        }

        if (originalName != name)
        {
            if (_uncheckedOriginals is not null)
            {
                _uncheckedOriginals.Add((name, originalName, originalImage!));
            }
            else if (FindStaleOriginal(name, originalName, originalImage!, static (_, _) => false) is not null)
            {
                Report(DiagnosticCodes.OriginalMayBeStale, Severity.Warning, StaleOriginalMessage(name, originalName), name);
            }
        }

        Keep(original, originalImage!);

        return original;
    }

    private void Keep(AssemblyDefinition assembly, byte[] image)
    {
        _images[assembly] = image;
        _resolver.Register(assembly);
    }

    /// <summary>
    /// Returns a suspect when <c>X.dll</c> has no Oxide calls, is not the same file as <c>X_Original.dll</c> and is not the caller's output:
    /// it may be a newer game build that replaced the patched file, which writing would lose.
    /// </summary>
    private StaleOriginal? FindStaleOriginal(string name, string originalName, byte[] originalImage, Func<string, byte[], bool> isOutput)
    {
        if (!_source.Exists(name))
        {
            return null;
        }

        byte[] image;
        try
        {
            using var stream = _source.OpenRead(name);
            image = AssemblyReading.ReadAll(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }

        if (image.AsSpan().SequenceEqual(originalImage) || isOutput(name, image))
        {
            return null;
        }

        using var current = AssemblyReading.TryRead(image, _resolver, out _);

        return current is null || ReferencesOxideInterface(current)
            ? null
            : new StaleOriginal(name, originalName, Convert.ToHexString(SHA256.HashData(image)));
    }

    private void ReportAlreadyPatched(string name, string patchedFile, string originalName)
    {
        var message = patchedFile == originalName
            ? $"'{originalName}' already contains Oxide calls, so it is not a pristine copy and '{name}' is not patched a second time; restore the original assembly first."
            : $"'{name}' already contains Oxide calls and '{originalName}' is missing, so there is no pristine copy to patch. It is not patched a second time; restore the original assembly first.";
        Report(DiagnosticCodes.AssemblyAlreadyPatched, Severity.Warning, message, patchedFile);
        _suspect.Add(name);
    }

    /// <summary>
    /// Reads <paramref name="path"/> into memory and parses it; reports and returns null when that fails.
    /// </summary>
    private AssemblyDefinition? ReadAssembly(string path, out byte[]? image)
    {
        image = null;
        try
        {
            using var stream = _source.OpenRead(path);
            image = AssemblyReading.ReadAll(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Report(DiagnosticCodes.AssemblyUnreadable, Severity.Error, $"The file '{path}' could not be read: {ex.Message}", path);

            return null;
        }

        var assembly = AssemblyReading.TryRead(image, _resolver, out var error);
        if (assembly is null)
        {
            Report(DiagnosticCodes.AssemblyUnreadable, Severity.Error, $"The file '{path}' is not a readable .NET assembly: {error}", path);

            return null;
        }

        return assembly;
    }

    private static bool IsOriginalName(string normalizedName)
    {
        var extension = Path.GetExtension(normalizedName);

        return normalizedName[..^extension.Length].EndsWith(_originalSuffix, StringComparison.OrdinalIgnoreCase);
    }

    private static string OriginalName(string normalizedName)
    {
        var extension = Path.GetExtension(normalizedName);

        return normalizedName[..^extension.Length] + _originalSuffix + extension;
    }

    /// <summary>
    /// True when the assembly calls into <c>Oxide.Core.Interface</c>, which only a patched assembly does.
    /// </summary>
    private static bool ReferencesOxideInterface(AssemblyDefinition assembly)
    {
        foreach (var module in assembly.Modules)
        {
            // A call into Oxide.Core needs a reference to it: the cheap check first, the member scan only when it holds.
            if (!module.AssemblyReferences.Any(reference => reference.Name == _oxideCoreName))
            {
                continue;
            }

            if (module.GetMemberReferences().Any(member => member.DeclaringType?.FullName == _oxideInterfaceName))
            {
                return true;
            }
        }

        return false;
    }

    private void Report(string code, Severity severity, string message, string assemblyFile) =>
        _diagnostics.Report(new Diagnostic(code, severity, message, Assembly: assemblyFile));
}
