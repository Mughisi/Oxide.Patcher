using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// Looks up methods in the pristine assemblies of game folders. Each folder gets one <see cref="AssemblyLoader"/> over a read-only
/// <see cref="TrackedAssemblySource"/> and one <see cref="AssemblyIndex"/> per assembly, created on first use and kept until the service is
/// disposed (the cached assemblies are disposed with it), so looking up the next hook's method is a dictionary access. Nothing is ever
/// written to the game folder. A file that could not be read is remembered as such until <see cref="Invalidate"/> is called for its
/// folder (the loader caches failures); a folder that does not exist is not remembered.
/// <para>
/// <see cref="Invalidate"/> does not dispose what it drops at once: a viewer may still be reading a method of it. The dropped set of a folder
/// is <em>retired</em> and disposed at the start of the next lookup or <see cref="Invalidate"/> of that folder, or, when a lookup is in flight
/// at that moment, when the last lookup in flight completes. So at most one retired set per folder is alive, and repeated invalidations
/// do not grow memory. A caller that still holds a method of a disposed set gets an <see cref="ObjectDisposedException"/> when it reads it
/// (the original-IL viewer shows that as a failure with a hint to reload).
/// </para>
/// </summary>
public sealed class GameAssemblyService : IGameAssemblyService, IDisposable
{
    // Lock order: _gate, then _staleGate. A lookup holds _gate for as long as it reads assemblies; Invalidate and the end of a lookup only take _staleGate.
    private readonly Lock _gate = new();
    private readonly Dictionary<string, FolderEntry> _folders = new(StringComparer.OrdinalIgnoreCase);

    // Guarded by _staleGate: the folders Invalidate marked, the sets they dropped (at most one per folder), and the sets whose disposal waits for the lookups in flight.
    private readonly Lock _staleGate = new();
    private readonly HashSet<string> _stale = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FolderEntry> _retired = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FolderEntry> _doomed = [];

    private int _active;
    private int _disposedEntries;
    private bool _disposed;

    /// <summary>
    /// Test seam: awaited by every lookup after it was counted as in flight and before it reads anything.
    /// </summary>
    internal Func<Task>? HoldLookupForTests { get; set; }

    /// <summary>
    /// How many game folders have been opened so far; for tests.
    /// </summary>
    internal int CachedFolderCount
    {
        get
        {
            lock (_gate)
            {
                return _folders.Count;
            }
        }
    }

    /// <summary>
    /// How many dropped sets are still alive (retired, or waiting for a lookup in flight); for tests.
    /// </summary>
    internal int RetiredEntryCount
    {
        get
        {
            lock (_staleGate)
            {
                return _retired.Count + _doomed.Count;
            }
        }
    }

    /// <summary>
    /// How many folder sets have been disposed so far, by retirement or by <see cref="Dispose"/>; for tests.
    /// </summary>
    internal int DisposedEntryCount => Volatile.Read(ref _disposedEntries);

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">The service was disposed.</exception>
    public async ValueTask<MethodDefinition?> FindMethodAsync(string gameFolder, HookDefinition hook, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(gameFolder);
        ArgumentNullException.ThrowIfNull(hook);

        ct.ThrowIfCancellationRequested();

        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrWhiteSpace(gameFolder))
        {
            return null;
        }

        // In flight from here until the lookup has finished reading: a set that was retired meanwhile is not disposed before that.
        Interlocked.Increment(ref _active);
        try
        {
            if (HoldLookupForTests is { } hold)
            {
                await hold().ConfigureAwait(false);
            }

            // Reading an assembly the first time takes a moment (Rust's Assembly-CSharp is 30 MB): keep it off the caller's thread.
            return await Task.Run(() => Find(gameFolder, hook), ct).ConfigureAwait(false);
        }
        finally
        {
            LookupFinished();
        }
    }

    /// <inheritdoc />
    public async ValueTask<bool> HasChangedAsync(string gameFolder, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(gameFolder);

        if (string.IsNullOrWhiteSpace(gameFolder) || FullPathOf(gameFolder) is not { } fullPath)
        {
            return false;
        }

        // The lock is held while an assembly is read, and a share can take long to answer: off the caller's thread.
        return await Task.Run(() => FilesOf(fullPath)?.HasChanged() ?? false, ct).WaitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Invalidate(string gameFolder)
    {
        ArgumentNullException.ThrowIfNull(gameFolder);

        if (string.IsNullOrWhiteSpace(gameFolder) || FullPathOf(gameFolder) is not { } fullPath)
        {
            return;
        }

        FolderEntry? disposeNow = null;
        lock (_staleGate)
        {
            _stale.Add(fullPath);

            // The set an earlier invalidation retired is now one generation old: nobody can still be about to read it, unless a lookup is running.
            if (_retired.Remove(fullPath, out var older))
            {
                if (Volatile.Read(ref _active) == 0)
                {
                    disposeNow = older;
                }
                else
                {
                    _doomed.Add(older);
                }
            }
        }

        DisposeEntry(disposeNow);
    }

    /// <summary>
    /// Disposes every assembly the service loaded, those that <see cref="Invalidate"/> dropped included. Calling it again does nothing.
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var folder in _folders.Values)
            {
                DisposeEntry(folder);
            }

            _folders.Clear();
            lock (_staleGate)
            {
                foreach (var folder in _retired.Values.Concat(_doomed))
                {
                    DisposeEntry(folder);
                }

                _retired.Clear();
                _doomed.Clear();
            }
        }
    }

    private static string? FullPathOf(string gameFolder)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameFolder));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private MethodDefinition? Find(string gameFolder, HookDefinition hook)
    {
        if (FullPathOf(gameFolder) is not { } fullPath)
        {
            return null;
        }

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!Directory.Exists(fullPath))
            {
                return null;
            }

            RetireOlderSet(fullPath);
            if (TakeStale(fullPath) && _folders.Remove(fullPath, out var dropped))
            {
                lock (_staleGate)
                {
                    _retired[fullPath] = dropped;
                }
            }

            if (!_folders.TryGetValue(fullPath, out var folder))
            {
                folder = new FolderEntry(fullPath);
                _folders.Add(fullPath, folder);
            }

            try
            {
                return folder.Find(hook);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// The start of a lookup: the set an earlier invalidation of this folder retired is disposed now, or when the lookups in flight are done if others are running.
    /// </summary>
    private void RetireOlderSet(string fullPath)
    {
        FolderEntry? disposeNow = null;
        lock (_staleGate)
        {
            if (_retired.Remove(fullPath, out var older))
            {
                // This lookup counts itself: more than one means another is running.
                if (Volatile.Read(ref _active) <= 1)
                {
                    disposeNow = older;
                }
                else
                {
                    _doomed.Add(older);
                }
            }
        }

        DisposeEntry(disposeNow);
    }

    // The files behind what is cached of a folder; null when nothing is, or when an invalidation has marked it to be read again.
    private TrackedAssemblySource? FilesOf(string fullPath)
    {
        lock (_gate)
        {
            lock (_staleGate)
            {
                if (_stale.Contains(fullPath))
                {
                    return null;
                }
            }

            return _folders.GetValueOrDefault(fullPath)?.Files;
        }
    }

    private bool TakeStale(string fullPath)
    {
        lock (_staleGate)
        {
            return _stale.Remove(fullPath);
        }
    }

    /// <summary>
    /// A lookup is over: when it was the last one in flight, the sets that waited for it are disposed.
    /// </summary>
    private void LookupFinished()
    {
        if (Interlocked.Decrement(ref _active) != 0)
        {
            return;
        }

        FolderEntry[] waiting;
        lock (_staleGate)
        {
            if (_doomed.Count == 0 || Volatile.Read(ref _active) != 0)
            {
                return;
            }

            waiting = [.. _doomed];
            _doomed.Clear();
        }

        foreach (var entry in waiting)
        {
            DisposeEntry(entry);
        }
    }

    private void DisposeEntry(FolderEntry? entry)
    {
        if (entry is null)
        {
            return;
        }

        entry.Dispose();
        Interlocked.Increment(ref _disposedEntries);
    }

    /// <summary>
    /// The loader and the indexes of one game folder. Used under the service's lock.
    /// </summary>
    private sealed class FolderEntry(string path)
    {
        private readonly DiagnosticList _diagnostics = new();
        private readonly Dictionary<string, (AssemblyDefinition Assembly, AssemblyIndex Index)?> _assemblies = new(StringComparer.OrdinalIgnoreCase);
        private AssemblyLoader? _loader;

        public TrackedAssemblySource Files { get; } = new(path);

        public MethodDefinition? Find(HookDefinition hook)
        {
            if (!_assemblies.TryGetValue(hook.AssemblyName, out var entry))
            {
                _loader ??= new AssemblyLoader(Files, _diagnostics);

                // No sink for the _Original copy: the game folder is read, never written.
                var assembly = _loader.LoadOriginal(hook.AssemblyName, originalsSink: null);
                entry = assembly is null ? null : (assembly, new AssemblyIndex(assembly));
                _assemblies.Add(hook.AssemblyName, entry);
            }

            return entry?.Index.FindMethod(hook.TypeName, hook.Signature);
        }

        public void Dispose()
        {
            foreach (var entry in _assemblies.Values)
            {
                entry?.Assembly.Dispose();
            }

            _assemblies.Clear();
        }
    }
}
