using Oxide.Patcher.App.Editing;

namespace Oxide.Patcher.App.Models.Services;

/// <summary>
/// One entry of the recent projects list.
/// </summary>
/// <param name="Path">The full path of the project file.</param>
/// <param name="Name">The project's name.</param>
/// <param name="LastOpened">When the project was last opened.</param>
/// <param name="HookCount">How many hooks the project had when it was last opened; null when not known.</param>
public sealed record RecentProject(string Path, string Name, DateTimeOffset LastOpened, int? HookCount)
{
    /// <summary>
    /// The entry of a project that is open.
    /// </summary>
    /// <param name="session">The open project.</param>
    /// <param name="path">The full path of its file.</param>
    /// <param name="opened">When it was opened, or saved to that file.</param>
    /// <returns>The entry.</returns>
    internal static RecentProject Of(ProjectSession session, string path, DateTimeOffset opened) =>
        new(path, session.DisplayName, opened, session.Resolved.Manifests.Sum(static manifest => manifest.Hooks.Length));
}
