using System.Collections.Immutable;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services.Exceptions;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// Prepares the new game files after a game update: the pristine <c>X_Original.dll</c> of an assembly is replaced by the game's current <c>X.dll</c>, and the previous copy is kept as a backup.
/// </summary>
public interface IOriginalsRefresher
{
    /// <summary>
    /// Replaces the <c>_Original</c> copy of each assembly with a copy of its current file and keeps the previous one next to it as <c>X_Original.yyyyMMdd-HHmmss.bak</c>; an existing backup is
    /// never overwritten. <c>X.dll</c> is only read. Every new file is copied before the first old copy is replaced, so a file that is missing or cannot be read changes nothing. Waits until no
    /// other run has the game folder. The caller has made sure that each <c>X.dll</c> is the new game build and not patched output.
    /// </summary>
    /// <param name="gameFolder">The folder of the game's managed assemblies.</param>
    /// <param name="assemblies">The assembly files, relative to the game folder; one named twice is refreshed once.</param>
    /// <param name="ct">Cancels the wait and the copying. Once the first old copy is being replaced it is no longer looked at.</param>
    /// <returns>The refreshed assemblies with their backups, in the order given.</returns>
    /// <exception cref="ArgumentException">A name is not an assembly inside the game folder, or names an <c>_Original</c> copy.</exception>
    /// <exception cref="OperationCanceledException">The run was cancelled; nothing changed.</exception>
    /// <exception cref="DirectoryNotFoundException">The game folder does not exist.</exception>
    /// <exception cref="OriginalsRefreshException">A file is missing, or could not be read or replaced; it says which assemblies were refreshed before that.</exception>
    Task<ImmutableArray<RefreshedOriginal>> RefreshAsync(string gameFolder, ImmutableArray<string> assemblies, CancellationToken ct);
}
