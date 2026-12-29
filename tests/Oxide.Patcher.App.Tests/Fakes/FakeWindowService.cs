using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Services.Platform;

namespace Oxide.Patcher.App.Fakes;

/// <summary>
/// An <see cref="IWindowService"/> that records which windows were asked for.
/// </summary>
internal sealed class FakeWindowService : IWindowService
{
    public int LauncherShown { get; private set; }

    public List<ProjectSession> Opened { get; } = [];

    public List<ProjectSession> Closed { get; } = [];

    /// <summary>
    /// Called by <see cref="OpenEditor"/> before it records the session, to see what the caller had done by then.
    /// </summary>
    public Action<ProjectSession>? OnOpenEditor { get; set; }

    public void ShowLauncher() => LauncherShown++;

    public void OpenEditor(ProjectSession session)
    {
        OnOpenEditor?.Invoke(session);
        Opened.Add(session);
    }

    public void CloseEditor(ProjectSession session) => Closed.Add(session);
}
