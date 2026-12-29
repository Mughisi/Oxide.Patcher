using System.Reflection.PortableExecutable;
using ICSharpCode.Decompiler.Metadata;
using Oxide.Patcher.Assemblies;

namespace Oxide.Patcher.Decompile;

/// <summary>
/// Lets ILSpy find the assemblies a module references, reading them through an <see cref="IAssemblySource"/> in the lookup order of Core's <see cref="SourceAssemblyResolver"/>.
/// Each is read once, fully into memory, so no file handle is held; one that cannot be found or read resolves to null. Thread-safe.
/// </summary>
internal sealed class SourceAssemblyResolverAdapter : IAssemblyResolver
{
    private const string _sharedFolder = "shared";
    private const string _runtimeFolder = "Microsoft.NETCore.App";

    private readonly IAssemblySource _source;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, MetadataFile?> _cache = new(StringComparer.OrdinalIgnoreCase);
    private List<string>? _runtimeDirectories;

    /// <summary>
    /// Creates an adapter over a source.
    /// </summary>
    /// <param name="source">Where the referenced assemblies are read from.</param>
    public SourceAssemblyResolverAdapter(IAssemblySource source)
    {
        ArgumentNullException.ThrowIfNull(source);

        _source = source;
    }

    /// <inheritdoc />
    public MetadataFile? Resolve(IAssemblyReference reference)
    {
        ArgumentNullException.ThrowIfNull(reference);

        lock (_gate)
        {
            if (_cache.TryGetValue(reference.Name, out var cached))
            {
                return cached;
            }

            var found = Find(reference.Name);
            _cache[reference.Name] = found;

            return found;
        }
    }

    /// <inheritdoc />
    public Task<MetadataFile?> ResolveAsync(IAssemblyReference reference) => Task.FromResult(Resolve(reference));

    /// <inheritdoc />
    /// <remarks>Multi-file assemblies do not occur in the games the patcher targets: the answer is always null.</remarks>
    public MetadataFile? ResolveModule(MetadataFile mainModule, string moduleName) => null;

    /// <inheritdoc />
    public Task<MetadataFile?> ResolveModuleAsync(MetadataFile mainModule, string moduleName) => Task.FromResult<MetadataFile?>(null);

    /// <inheritdoc />
    /// <remarks>Nothing is held between lookups other than the in-memory cache, so there is nothing to snapshot.</remarks>
    public IDisposable? BeginSnapshot() => null;

    private PEFile? Find(string name)
    {
        foreach (var candidate in Candidates(name))
        {
            if (!_source.Exists(candidate))
            {
                continue;
            }

            try
            {
                using var stream = _source.OpenRead(candidate);
                var image = ReadAll(stream);

                return new PEFile(candidate, new MemoryStream(image, writable: false), PEStreamOptions.PrefetchEntireImage);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or BadImageFormatException or InvalidOperationException)
            {
                continue;
            }
        }

        return null;
    }

    /// <summary>
    /// Reads a whole stream into memory so that no file stays open.
    /// </summary>
    internal static byte[] ReadAll(Stream stream)
    {
        using var copy = stream.CanSeek ? new MemoryStream(checked((int)Math.Max(0, stream.Length - stream.Position))) : new MemoryStream();
        stream.CopyTo(copy);

        return copy.ToArray();
    }

    // The order is the one of SourceAssemblyResolver.Candidates (Core): keep the two in step.
    private IEnumerable<string> Candidates(string name)
    {
        yield return name + ".dll";
        yield return name + ".exe";
        foreach (var directory in RuntimeDirectories())
        {
            yield return directory + "/" + name + ".dll";
        }
    }

    // The same discovery as SourceAssemblyResolver.RuntimeDirectories (Core), which is private there.
    private List<string> RuntimeDirectories()
    {
        if (_runtimeDirectories is not null)
        {
            return _runtimeDirectories;
        }

        var found = new Dictionary<string, Version?>(StringComparer.Ordinal);
        foreach (var file in _source.EnumerateFiles("*.dll"))
        {
            var segments = file.Split('/');
            for (var i = 0; i <= 1 && i + 3 < segments.Length; i++)
            {
                if (segments.Length == i + 4 && segments[i] == _sharedFolder && segments[i + 1] == _runtimeFolder)
                {
                    found.TryAdd(string.Join('/', segments[..(i + 3)]), Version.TryParse(segments[i + 2], out var version) ? version : null);
                }
            }
        }

        _runtimeDirectories = [.. found
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Key)];

        return _runtimeDirectories;
    }
}
