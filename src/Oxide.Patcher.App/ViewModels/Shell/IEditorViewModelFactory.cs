using Oxide.Patcher.App.Editing;

namespace Oxide.Patcher.App.ViewModels.Shell;

/// <summary>
/// Builds the view-model of an editor window for an open project; the window service uses it so that it does not need to know which services an editor uses.
/// </summary>
public interface IEditorViewModelFactory
{
    /// <summary>
    /// Creates a new <see cref="EditorViewModel"/> for <paramref name="session"/>, with the services of the container. The caller owns it and disposes it when the window closes.
    /// </summary>
    /// <param name="session">The open project.</param>
    /// <returns>A new view-model.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="session"/> is null.</exception>
    EditorViewModel Create(ProjectSession session);
}
