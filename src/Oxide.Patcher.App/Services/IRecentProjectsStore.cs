using Oxide.Patcher.App.Models.Services;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// The list of recently opened projects, kept between runs.
/// </summary>
public interface IRecentProjectsStore
{
    /// <summary>
    /// Reads the list, newest first. A missing or unreadable store gives an empty list; this never throws for bad data.
    /// </summary>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>The projects, newest first.</returns>
    ValueTask<IReadOnlyList<RecentProject>> LoadAsync(CancellationToken ct);

    /// <summary>
    /// Puts a project at the top of the list; an entry for the same path (any letter case) is replaced.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns>A task that completes when the list is saved.</returns>
    ValueTask AddAsync(RecentProject project, CancellationToken ct);

    /// <summary>
    /// Takes a project off the list; a path that is not on it is ignored.
    /// </summary>
    /// <param name="path">The project's path (any letter case).</param>
    /// <param name="ct">Cancels the write.</param>
    /// <returns>A task that completes when the list is saved.</returns>
    ValueTask RemoveAsync(string path, CancellationToken ct);
}
