using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.Docs;

/// <summary>
/// The assemblies of a project patched in memory, for the documentation. An assembly the patch run did not produce
/// (missing, unreadable or already patched) is read as it is, through the loader that reports why it cannot be used.
/// </summary>
internal sealed class PatchedAssemblies
{
    private readonly AssemblyLoader _loader;
    private readonly InMemoryAssemblyStore _patched;
    private readonly Dictionary<string, AssemblyDefinition?> _cache = new(StringComparer.OrdinalIgnoreCase);

    private PatchedAssemblies(AssemblyLoader loader, InMemoryAssemblyStore patched)
    {
        _loader = loader;
        _patched = patched;
    }

    /// <summary>
    /// Patches the project in memory; nothing is written to <paramref name="input"/>.
    /// </summary>
    /// <param name="engine">The patch engine.</param>
    /// <param name="project">The merged project.</param>
    /// <param name="input">Where the assemblies are read from.</param>
    /// <param name="loader">Loads (and reports) the assemblies the patch run could not produce.</param>
    /// <param name="progress">Receives the progress of the patch run; may be null.</param>
    /// <param name="ct">Cancels the patch run.</param>
    /// <returns>The patched assemblies and the report of the patch run.</returns>
    public static async Task<(PatchedAssemblies Assemblies, PatchReport Report)> CreateAsync(
        PatchEngine engine, ResolvedProject project, IAssemblySource input, AssemblyLoader loader, IProgress<PatchProgress>? progress, CancellationToken ct)
    {
        var patched = new InMemoryAssemblyStore();
        // Docs generation only reads the patched assemblies; it does not need them verified.
        var report = await engine.PatchAsync(project, new PatchOptions(ApplyModifiers: false, Verify: false), input, patched, progress, ct).ConfigureAwait(false);

        return (new PatchedAssemblies(loader, patched), report);
    }

    /// <summary>
    /// Gets an assembly as patched.
    /// </summary>
    /// <param name="fileName">The assembly file name, for example <c>Assembly-CSharp.dll</c>.</param>
    /// <returns>The assembly, or null (the loader has reported why) when there is none.</returns>
    public AssemblyDefinition? Get(string fileName)
    {
        if (_cache.TryGetValue(fileName, out var cached))
        {
            return cached;
        }

        AssemblyDefinition? assembly = null;
        if (_patched.Exists(fileName))
        {
            using var stream = _patched.OpenRead(fileName);
            assembly = AssemblyReading.TryRead(AssemblyReading.ReadAll(stream), _loader.Resolver, out _);
        }

        assembly ??= _loader.LoadOriginal(fileName, null);
        _cache[fileName] = assembly;

        return assembly;
    }
}
