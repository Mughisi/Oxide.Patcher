using System.Collections.Concurrent;
using Oxide.Patcher.Assemblies;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// A game folder on disk that remembers the size and write time of every file it was asked about, so that whoever keeps what was read can tell cheaply whether
/// it is still what the disk has: no file is opened or read for that. A file that was not there is remembered too, so that an <c>_Original</c> copy that is made
/// or deleted counts as a change. A file is looked at before it is read, so that a change during the read is noticed later. Thread-safe.
/// </summary>
/// <param name="directory">The folder; a full path.</param>
internal sealed class TrackedAssemblySource(string directory) : IAssemblySource
{
    private readonly DiskAssemblyStore _store = new(directory);

    // The first look at a file counts: what was read after a later one may have been read after an earlier one too, and is then the older of the two.
    private readonly ConcurrentDictionary<string, Stamp> _seen = new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc />
    public bool Exists(string relativePath)
    {
        Remember(relativePath);

        return _store.Exists(relativePath);
    }

    /// <inheritdoc />
    public Stream OpenRead(string relativePath)
    {
        Remember(relativePath);

        return _store.OpenRead(relativePath);
    }

    /// <inheritdoc />
    public IEnumerable<string> EnumerateFiles(string searchPattern) => _store.EnumerateFiles(searchPattern);

    /// <summary>
    /// Asks the disk about every remembered file: true when one of them is not as it was. This blocks on a slow folder: call it off the UI thread.
    /// </summary>
    public bool HasChanged() => _seen.Any(seen => StampOf(seen.Key) != seen.Value);

    /// <summary>
    /// Forgets what was seen, for when what was read is forgotten.
    /// </summary>
    public void Clear() => _seen.Clear();

    // Only looks, never opens: a name the store refuses (one that leaves the folder) does no harm here.
    private void Remember(string relativePath)
    {
        var path = Path.Combine(directory, relativePath);
        if (!_seen.ContainsKey(path))
        {
            _seen.TryAdd(path, StampOf(path));
        }
    }

    // A file that cannot be asked about counts as not there.
    private static Stamp StampOf(string path)
    {
        try
        {
            var file = new FileInfo(path);

            return file.Exists ? new Stamp(file.Length, file.LastWriteTimeUtc) : default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return default;
        }
    }

    private readonly record struct Stamp(long Length, DateTime Written);
}
