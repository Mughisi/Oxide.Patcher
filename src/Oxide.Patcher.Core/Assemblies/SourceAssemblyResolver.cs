using Mono.Cecil;

namespace Oxide.Patcher.Assemblies;

/// <summary>
/// Lets Cecil find the assemblies a module references, reading them through an <see cref="IAssemblySource"/>. Assemblies are looked
/// up in the root of the source first, then in the folders of a .NET runtime shipped inside it
/// (<c>shared/Microsoft.NETCore.App/&lt;version&gt;</c>, optionally below one platform folder), newest version first.
/// Assemblies are matched by simple name, cached, and read fully into memory.
/// </summary>
public sealed class SourceAssemblyResolver : IAssemblyResolver
{
    private const string _sharedFolder = "shared";
    private const string _runtimeFolder = "Microsoft.NETCore.App";

    private readonly IAssemblySource _source;
    private readonly Dictionary<string, AssemblyDefinition> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();
    private List<string>? _runtimeDirectories;

    /// <summary>
    /// Creates a resolver over a source.
    /// </summary>
    /// <param name="source">Where the referenced assemblies are read from.</param>
    public SourceAssemblyResolver(IAssemblySource source)
    {
        ArgumentNullException.ThrowIfNull(source);

        _source = source;
    }

    /// <summary>
    /// Makes an already loaded assembly the answer for its own name, so that references to it share one instance.
    /// </summary>
    /// <param name="assembly">The assembly to return from now on for its simple name.</param>
    internal void Register(AssemblyDefinition assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        lock (_gate)
        {
            _cache[assembly.Name.Name] = assembly;
        }
    }

    /// <summary>
    /// Finds the assembly a reference points at.
    /// </summary>
    /// <param name="name">The reference; only its simple name is used.</param>
    /// <returns>The assembly.</returns>
    /// <exception cref="AssemblyResolutionException">No readable assembly of that name exists in the source (Cecil's contract for a failed resolve).</exception>
    public AssemblyDefinition Resolve(AssemblyNameReference name)
    {
        ArgumentNullException.ThrowIfNull(name);

        lock (_gate)
        {
            if (_cache.TryGetValue(name.Name, out var cached))
            {
                return cached;
            }

            foreach (var candidate in Candidates(name.Name))
            {
                if (!_source.Exists(candidate))
                {
                    continue;
                }

                byte[] image;
                try
                {
                    using var stream = _source.OpenRead(candidate);
                    image = AssemblyReading.ReadAll(stream);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    continue;
                }

                var assembly = AssemblyReading.TryRead(image, this, out _);
                if (assembly is null)
                {
                    continue;
                }

                _cache[name.Name] = assembly;

                return assembly;
            }
        }

        throw new AssemblyResolutionException(name);
    }

    /// <inheritdoc />
    public AssemblyDefinition Resolve(AssemblyNameReference name, ReaderParameters parameters) => Resolve(name);

    /// <summary>
    /// Does nothing: the cached assemblies are shared with every module that uses this resolver and live as long as the loader.
    /// </summary>
    public void Dispose()
    {
    }

    /// <summary>
    /// The dll files references are looked up among, in the order of the folders they are looked up in. Within a folder shorter names come first, so that of two files
    /// with one assembly name a renamed copy (<c>X - Copy.dll</c>) stands behind the file itself.
    /// </summary>
    internal IReadOnlyList<string> EnumerateLibraries()
    {
        List<string> directories;
        lock (_gate)
        {
            directories = [string.Empty, .. RuntimeDirectories().Select(static directory => directory + "/")];
        }

        var files = _source.EnumerateFiles("*.dll").OrderBy(static file => file.Length).ThenBy(static file => file, StringComparer.Ordinal).ToList();

        return [.. directories.SelectMany(directory => files.Where(file => file.LastIndexOf('/') + 1 == directory.Length && file.StartsWith(directory, StringComparison.Ordinal)))];
    }

    private IEnumerable<string> Candidates(string name)
    {
        yield return name + ".dll";
        yield return name + ".exe";
        foreach (var directory in RuntimeDirectories())
        {
            yield return directory + "/" + name + ".dll";
        }
    }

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
