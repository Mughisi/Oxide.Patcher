using Oxide.Patcher.App.ViewModels.Launcher;
using Oxide.Patcher.Decompile;
using Oxide.Patcher.Decompile.Browsing;
using Oxide.Patcher.Decompile.Models;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// One <see cref="DecompilerSession"/> and one <see cref="AssemblyBrowser"/> per game folder, over a read-only <see cref="TrackedAssemblySource"/>,
/// created on first use and kept until the service is disposed. <see cref="Invalidate"/> keeps both objects and makes them forget what they
/// read, so whoever holds the browser sees the new files; what they drop is in memory only and is collected when the last request using it ends.
/// Thread-safe.
/// </summary>
public sealed class GameCodeService : IGameCodeService, IDisposable
{
    // Guards the dictionary only: nothing under it reads the disk, so Invalidate never waits on a slow folder.
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Folder> _folders = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _disposed;

    /// <inheritdoc />
    public event EventHandler<string>? Invalidated;

    /// <summary>
    /// How many game folders have a session and a browser; for tests.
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
    /// The session of a folder that was asked for before, or null; for tests.
    /// </summary>
    internal DecompilerSession? SessionOf(string gameFolder) => Cached(gameFolder)?.Session;

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">The service was disposed.</exception>
    public async ValueTask<DecompileResult> DecompileAsync(string gameFolder, MethodKey key, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(gameFolder);

        ct.ThrowIfCancellationRequested();

        ObjectDisposedException.ThrowIf(_disposed, this);

        if (string.IsNullOrWhiteSpace(gameFolder))
        {
            return new DecompileResult(DecompileOutcome.AssemblyNotFound, "The game folder is not set. Check it in Project settings.", null);
        }

        // Asking about a folder on a share that is gone takes a long time: off the caller's thread, and the caller can stop waiting.
        var folder = await Task.Run(() => FullPathOf(gameFolder) is { } path && Directory.Exists(path) ? FolderAt(path) : null, ct).WaitAsync(ct).ConfigureAwait(false);
        if (folder is null)
        {
            return new DecompileResult(DecompileOutcome.AssemblyNotFound, $"The game folder '{gameFolder}' does not exist. Check it in Project settings.", null);
        }

        return await folder.Session.DecompileAsync(key, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">The service was disposed.</exception>
    public IAssemblyBrowser? BrowserFor(string gameFolder)
    {
        ArgumentNullException.ThrowIfNull(gameFolder);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (FullPathOf(gameFolder) is not { } path || (!ProjectCardViewModel.IsNetworkOrDevicePath(path) && !Directory.Exists(path)))
        {
            return null;
        }

        return FolderAt(path).Browser;
    }

    /// <inheritdoc />
    public async ValueTask<bool> HasChangedAsync(string gameFolder, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(gameFolder);

        return Cached(gameFolder) is { } folder && await Task.Run(folder.Files.HasChanged, ct).WaitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Invalidate(string gameFolder)
    {
        ArgumentNullException.ThrowIfNull(gameFolder);

        if (FullPathOf(gameFolder) is not { } path)
        {
            return;
        }

        if (Cached(path) is { } folder)
        {
            // First, so that what a new request reads is remembered again.
            folder.Files.Clear();
            folder.Session.Invalidate();
            folder.Browser.Invalidate();
        }

        Invalidated?.Invoke(this, path);
    }

    /// <summary>
    /// Ends every session and browser: they refuse new requests, running ones finish. Calling it again does nothing.
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            foreach (var folder in _folders.Values)
            {
                folder.Session.Dispose();
                folder.Browser.Dispose();
            }

            _folders.Clear();
        }
    }

    /// <summary>
    /// The one spelling of a folder, without reading the disk; null when the text is blank or no path.
    /// </summary>
    private static string? FullPathOf(string gameFolder)
    {
        if (string.IsNullOrWhiteSpace(gameFolder))
        {
            return null;
        }

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(gameFolder));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private Folder? Cached(string gameFolder)
    {
        if (FullPathOf(gameFolder) is not { } path)
        {
            return null;
        }

        lock (_gate)
        {
            return _folders.GetValueOrDefault(path);
        }
    }

    private Folder FolderAt(string path)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!_folders.TryGetValue(path, out var folder))
            {
                var files = new TrackedAssemblySource(path);
                folder = new Folder(files, new DecompilerSession(files), new AssemblyBrowser(files));
                _folders.Add(path, folder);
            }

            return folder;
        }
    }

    private sealed record Folder(TrackedAssemblySource Files, DecompilerSession Session, AssemblyBrowser Browser);
}
