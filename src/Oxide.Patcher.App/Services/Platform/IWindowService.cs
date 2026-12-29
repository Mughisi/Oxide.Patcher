using Oxide.Patcher.App.Editing;

namespace Oxide.Patcher.App.Services.Platform;

/// <summary>
/// Opens and closes the top-level windows of the application; implemented by the views (and by fakes in tests).
/// </summary>
public interface IWindowService
{
    /// <summary>
    /// Shows the launcher (the project list), bringing it to the front when it is already open.
    /// </summary>
    void ShowLauncher();

    /// <summary>
    /// Opens an editor window for the project of <paramref name="session"/>, or brings its window to the front when it is open already.
    /// </summary>
    /// <param name="session">The open project.</param>
    void OpenEditor(ProjectSession session);

    /// <summary>
    /// Closes the editor window of <paramref name="session"/>, without asking about unsaved changes.
    /// </summary>
    /// <param name="session">The open project.</param>
    void CloseEditor(ProjectSession session);
}
