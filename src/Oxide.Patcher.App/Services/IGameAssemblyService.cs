using Mono.Cecil;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// Looks up methods of the game's (unpatched) assemblies, for example to show the original IL of a hook's method.
/// </summary>
public interface IGameAssemblyService
{
    /// <summary>
    /// Finds the method a hook is placed in.
    /// </summary>
    /// <param name="gameFolder">The folder of the game's managed assemblies.</param>
    /// <param name="hook">The hook.</param>
    /// <param name="ct">Cancels the lookup (the assembly is read on a background thread).</param>
    /// <returns>
    /// The method of the pristine assembly (the <c>_Original</c> copy when there is one), or null when the folder, the assembly or the method
    /// does not exist or the assembly cannot be read. The method belongs to a cached assembly: do not change it.
    /// </returns>
    ValueTask<MethodDefinition?> FindMethodAsync(string gameFolder, HookDefinition hook, CancellationToken ct);

    /// <summary>
    /// Forgets what was read from a game folder, so that the next lookup reads the files again. Returns at once and never waits for a running lookup, which finishes with
    /// what it has. A method handed out earlier is not disposed at once. A blank path, or a folder that was never looked up, is ignored.
    /// </summary>
    /// <param name="gameFolder">The folder of the game's managed assemblies, spelled as in <see cref="FindMethodAsync"/>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="gameFolder"/> is null.</exception>
    void Invalidate(string gameFolder);

    /// <summary>
    /// Tells whether a file that was read from a game folder since it was last forgotten is not the file on disk any more: its size or write time differs, it
    /// is gone, or it was not there then and is now (an <c>_Original</c> copy that was made or deleted). Nothing is read again and no file is opened; the disk
    /// is asked off the caller's thread.
    /// </summary>
    /// <param name="gameFolder">The folder of the game's managed assemblies, spelled as in <see cref="FindMethodAsync"/>.</param>
    /// <param name="ct">Cancels waiting for the answer.</param>
    /// <returns>False for a folder nothing was read from.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="gameFolder"/> is null.</exception>
    ValueTask<bool> HasChangedAsync(string gameFolder, CancellationToken ct);
}
