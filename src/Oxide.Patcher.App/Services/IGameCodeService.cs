using Oxide.Patcher.Decompile.Browsing;
using Oxide.Patcher.Decompile.Models;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// The code of the game folders: decompiled methods and the code browser. Each folder has one decompiler session and one browser, shared by
/// everything that looks at that folder; both read the <c>_Original</c> copy of an assembly when there is one, and nothing is ever written.
/// </summary>
public interface IGameCodeService
{
    /// <summary>
    /// Raised by <see cref="Invalidate"/> after it has forgotten a game folder, with the folder's full path, so that whatever shows code of
    /// that folder reads it again. Raised on the thread that called <see cref="Invalidate"/> (the application calls it on the UI thread).
    /// </summary>
    event EventHandler<string>? Invalidated;

    /// <summary>
    /// Decompiles one method of a game folder.
    /// </summary>
    /// <param name="gameFolder">The folder of the game's managed assemblies; a full path.</param>
    /// <param name="key">The method.</param>
    /// <param name="ct">Cancels the request.</param>
    /// <returns>
    /// The outcome; a blank folder or one that does not exist is <see cref="DecompileOutcome.AssemblyNotFound"/>, and a missing method, a method
    /// without a body and a decompiler failure are results too, not exceptions.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="gameFolder"/> is null.</exception>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    ValueTask<DecompileResult> DecompileAsync(string gameFolder, MethodKey key, CancellationToken ct);

    /// <summary>
    /// Gets the code browser of a game folder. Returns at once, without reading an assembly. Its <see cref="IAssemblyBrowser.Assemblies"/> lists
    /// the folder on the caller's thread and its first search reads every assembly (seconds for a big game): call them so that the user
    /// interface stays responsive.
    /// </summary>
    /// <param name="gameFolder">The folder of the game's managed assemblies; a full path.</param>
    /// <returns>
    /// The browser, the same one for every call with this folder; null when the folder is blank or does not exist. A network or device path is
    /// not probed (that can hang for a long time) and gets a browser, which finds nothing when the folder is not there.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="gameFolder"/> is null.</exception>
    IAssemblyBrowser? BrowserFor(string gameFolder);

    /// <summary>
    /// Forgets what was read and decompiled of a game folder, so that the next request reads the files again (the game was updated while the
    /// application runs). Returns at once. A browser handed out earlier stays usable and reads the new files too; a request that is running
    /// finishes with what it had. A blank path is ignored. A folder that was never asked for has nothing to forget, but <see cref="Invalidated"/>
    /// is raised for it too.
    /// </summary>
    /// <param name="gameFolder">The folder of the game's managed assemblies; a full path.</param>
    /// <exception cref="ArgumentNullException"><paramref name="gameFolder"/> is null.</exception>
    void Invalidate(string gameFolder);

    /// <summary>
    /// Tells whether a file that was read from a game folder (to decompile or to browse) since it was last forgotten is not the file on disk any more: its
    /// size or write time differs, it is gone, or it was not there then and is now. Nothing is read again and no file is opened; the disk is asked off the
    /// caller's thread.
    /// </summary>
    /// <param name="gameFolder">The folder of the game's managed assemblies; a full path.</param>
    /// <param name="ct">Cancels waiting for the answer.</param>
    /// <returns>False for a folder nothing was read from.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="gameFolder"/> is null.</exception>
    ValueTask<bool> HasChangedAsync(string gameFolder, CancellationToken ct);
}
