namespace Oxide.Patcher.Assemblies;

/// <summary>
/// An <see cref="IAssemblySource"/> and <see cref="IAssemblySink"/> over a folder on disk.
/// </summary>
public sealed class DiskAssemblyStore : IAssemblySource, IAssemblySink
{
    private readonly string _directory;
    private readonly Func<string, Stream>? _createTemp;

    /// <summary>
    /// Creates a store over a folder. The folder does not need to exist yet; it is created by the first write.
    /// </summary>
    /// <param name="directory">The folder all relative paths refer to.</param>
    public DiskAssemblyStore(string directory)
        : this(directory, null)
    {
    }

    /// <summary>
    /// Test seam: <paramref name="createTemp"/> opens the temporary file of a write.
    /// </summary>
    internal DiskAssemblyStore(string directory, Func<string, Stream>? createTemp)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);

        _directory = Path.GetFullPath(directory);
        _createTemp = createTemp;
    }

    /// <inheritdoc />
    public bool Exists(string relativePath) => AssemblyPath.TryNormalize(relativePath, out var normalized) && File.Exists(Resolve(normalized));

    /// <inheritdoc />
    public Stream OpenRead(string relativePath)
    {
        var path = Resolve(AssemblyPath.Normalize(relativePath, nameof(relativePath)));
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
        }
        catch (DirectoryNotFoundException ex)
        {
            throw new FileNotFoundException($"The file '{relativePath}' does not exist.", relativePath, ex);
        }
    }

    /// <inheritdoc />
    public IEnumerable<string> EnumerateFiles(string searchPattern)
    {
        if (!Directory.Exists(_directory))
        {
            return [];
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            MatchType = MatchType.Simple,
            MatchCasing = MatchCasing.CaseInsensitive
        };

        return Directory.EnumerateFiles(_directory, searchPattern, options)
            .Select(file => Path.GetRelativePath(_directory, file).Replace(Path.DirectorySeparatorChar, '/'))
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    /// <inheritdoc />
    public void Delete(string relativePath)
    {
        var path = Resolve(AssemblyPath.Normalize(relativePath, nameof(relativePath)));
        try
        {
            File.Delete(path); // no exception when the file is gone; a missing folder throws DirectoryNotFoundException
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException($"Access to '{relativePath}' was denied: {ex.Message}", ex);
        }
    }

    /// <inheritdoc />
    public void Write(string relativePath, ReadOnlyMemory<byte> content)
    {
        var path = Resolve(AssemblyPath.Normalize(relativePath, nameof(relativePath)));
        // A temp name of its own per write, so that two runs on one folder never write or delete each other's temp file.
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var stream = _createTemp is null
                ? new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None)
                : _createTemp(temp);
            using (stream)
            {
                stream.Write(content.Span);
                stream.Flush();
                if (stream is FileStream file)
                {
                    file.Flush(flushToDisk: true);
                }
            }

            File.Move(temp, path, overwrite: true);

            // The fixed temp name of earlier versions is only ever left behind by a crashed write.
            DeleteQuietly(path + ".tmp");
        }
        catch (UnauthorizedAccessException ex)
        {
            DeleteQuietly(temp);
            throw new IOException($"Access to '{relativePath}' was denied: {ex.Message}", ex);
        }
        catch
        {
            DeleteQuietly(temp);
            throw;
        }
    }

    private string Resolve(string normalized) => Path.Combine(_directory, normalized.Replace('/', Path.DirectorySeparatorChar));

    private static void DeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The original failure is the one worth reporting.
        }
    }
}
