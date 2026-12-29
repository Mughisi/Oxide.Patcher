using System.IO.Enumeration;

namespace Oxide.Patcher.Assemblies;

/// <summary>
/// An <see cref="IAssemblySource"/> and <see cref="IAssemblySink"/> that keeps its files in memory. For tests and dry runs.
/// </summary>
public sealed class InMemoryAssemblyStore : IAssemblySource, IAssemblySink
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private int _openReadCount;

    /// <summary>
    /// How many times <see cref="OpenRead"/> succeeded. Tests use it to prove a file was read only once.
    /// </summary>
    public int OpenReadCount => Volatile.Read(ref _openReadCount);

    /// <inheritdoc />
    public bool Exists(string relativePath)
    {
        if (!AssemblyPath.TryNormalize(relativePath, out var normalized))
        {
            return false;
        }

        lock (_gate)
        {
            return _files.ContainsKey(normalized);
        }
    }

    /// <inheritdoc />
    public Stream OpenRead(string relativePath)
    {
        var normalized = AssemblyPath.Normalize(relativePath, nameof(relativePath));
        byte[]? bytes;
        lock (_gate)
        {
            _files.TryGetValue(normalized, out bytes);
        }

        if (bytes is null)
        {
            throw new FileNotFoundException($"The file '{relativePath}' does not exist.", relativePath);
        }

        Interlocked.Increment(ref _openReadCount);

        return new MemoryStream(bytes, writable: false);
    }

    /// <inheritdoc />
    public IEnumerable<string> EnumerateFiles(string searchPattern)
    {
        string[] paths;
        lock (_gate)
        {
            paths = [.. _files.Keys];
        }

        return paths
            .Where(path => FileSystemName.MatchesSimpleExpression(searchPattern, path.AsSpan(path.LastIndexOf('/') + 1), ignoreCase: true))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <inheritdoc />
    public void Delete(string relativePath)
    {
        var normalized = AssemblyPath.Normalize(relativePath, nameof(relativePath));
        lock (_gate)
        {
            _files.Remove(normalized);
        }
    }

    /// <inheritdoc />
    public void Write(string relativePath, ReadOnlyMemory<byte> content)
    {
        var normalized = AssemblyPath.Normalize(relativePath, nameof(relativePath));
        var copy = content.ToArray();
        lock (_gate)
        {
            _files[normalized] = copy;
        }
    }
}
