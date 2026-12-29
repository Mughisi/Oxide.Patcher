using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;

namespace Oxide.Patcher.App.Fakes;

/// <summary>
/// An <see cref="IRecentProjectsStore"/> kept in memory, newest first, with the same rules as the real one but no limit.
/// </summary>
internal sealed class FakeRecentProjectsStore : IRecentProjectsStore
{
    public List<RecentProject> Projects { get; } = [];

    /// <summary>
    /// How many times <see cref="LoadAsync"/> was called.
    /// </summary>
    public int LoadCount { get; private set; }

    /// <summary>
    /// When set, <see cref="LoadAsync"/> throws it.
    /// </summary>
    public Exception? LoadException { get; set; }

    /// <summary>
    /// When set, <see cref="AddAsync"/> throws it (like a locked recent.json) and leaves the list unchanged.
    /// </summary>
    public Exception? AddException { get; set; }

    /// <summary>
    /// When set, <see cref="RemoveAsync"/> throws it and leaves the list unchanged.
    /// </summary>
    public Exception? RemoveException { get; set; }

    public ValueTask<IReadOnlyList<RecentProject>> LoadAsync(CancellationToken ct)
    {
        LoadCount++;

        return LoadException is { } failure ? throw failure : ValueTask.FromResult<IReadOnlyList<RecentProject>>([.. Projects]);
    }

    public ValueTask AddAsync(RecentProject project, CancellationToken ct)
    {
        if (AddException is { } failure)
        {
            throw failure;
        }

        Projects.RemoveAll(existing => string.Equals(existing.Path, project.Path, StringComparison.OrdinalIgnoreCase));
        Projects.Insert(0, project);

        return ValueTask.CompletedTask;
    }

    public ValueTask RemoveAsync(string path, CancellationToken ct)
    {
        if (RemoveException is { } failure)
        {
            throw failure;
        }

        Projects.RemoveAll(existing => string.Equals(existing.Path, path, StringComparison.OrdinalIgnoreCase));

        return ValueTask.CompletedTask;
    }
}
