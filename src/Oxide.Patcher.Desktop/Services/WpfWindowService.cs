using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.ViewModels.Shell;

namespace Oxide.Patcher.Desktop.Services;

/// <summary>
/// Opens and closes the top-level windows: one launcher, and one editor window per open project. Opening an editor closes the launcher. An editor ends in one of two ways: the user closes
/// the window itself (X, Alt+F4), and when that was the last editor and no launcher is open the application ends; or the user chooses "Close project" (<see cref="CloseEditor"/>), and when that was the
/// last editor the launcher is shown again. Closing the launcher while no editor is open ends the application. Every method can be called from any thread (it runs on the UI thread).
/// </summary>
/// <remarks>The windows and their view-models are made through the container when they are needed (the view-models need this service, so it cannot take them in its constructor).</remarks>
/// <param name="services">Makes the launcher window.</param>
/// <param name="editors">Makes the view-model of an editor.</param>
/// <param name="lifetime">Ends the application.</param>
/// <param name="mainThread">Reaches the UI thread.</param>
internal sealed class WpfWindowService(IServiceProvider services, IEditorViewModelFactory editors, IAppLifetime lifetime, MainThread mainThread) : IWindowService
{
    // One entry per open editor window. Looked up by session, or by the project file the session is on (see FindEditor); a list because a session's file changes with Save As.
    private readonly List<(ProjectSession Session, EditorWindow Window)> _editors = [];
    private LauncherWindow? _launcher;
    private bool _launcherClosedByUs;
    private bool _exiting;

    /// <inheritdoc />
    public void ShowLauncher() => mainThread.Run(ShowLauncherCore);

    /// <inheritdoc />
    public void OpenEditor(ProjectSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        mainThread.Run(() => OpenEditorCore(session));
    }

    /// <inheritdoc />
    /// <remarks>This is "Close project": when it was the last editor the launcher is shown again. A close of the window itself (X, Alt+F4) ends the application instead (see <see cref="EditorWindow.CloseRequestedByUser"/>).</remarks>
    public void CloseEditor(ProjectSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        mainThread.Run(() =>
        {
            if (_editors.FirstOrDefault(entry => ReferenceEquals(entry.Session, session)).Window is { } window)
            {
                window.CloseWithoutAsking();
            }
        });
    }

    private void ShowLauncherCore()
    {
        if (_launcher is { } existing)
        {
            Bring(existing);

            return;
        }

        var launcher = services.GetRequiredService<LauncherWindow>();
        launcher.Closed += OnLauncherClosed;
        _launcher = launcher;
        launcher.Show();
    }

    private void OpenEditorCore(ProjectSession session)
    {
        // One editor per project file: a second session would have its own undo stack and the last save would win silently.
        // The session passed in is dropped; it holds nothing to release.
        if (FindEditor(session) is { } open)
        {
            Bring(open);

            return;
        }

        var window = new EditorWindow(editors.Create(session));
        _editors.Add((session, window));
        window.Closed += (_, _) => OnEditorClosed(session, window.CloseRequestedByUser);
        window.Show();
        window.Activate();

        // The editor is up; the launcher has done its job. Its closing is ours, not the user's: it must not end the application.
        if (_launcher is { } launcher)
        {
            _launcherClosedByUs = true;
            try
            {
                launcher.Close();
            }
            finally
            {
                _launcherClosedByUs = false;
            }
        }
    }

    private void OnLauncherClosed(object? sender, EventArgs e)
    {
        if (sender is LauncherWindow closed && ReferenceEquals(closed, _launcher))
        {
            _launcher = null;
        }

        if (!_launcherClosedByUs && _editors.Count == 0)
        {
            // Only reached with no editor open, so nothing can be lost: Application.Shutdown closes windows whatever their Closing says, and no editor has a prompt to skip.
            _exiting = true;
            lifetime.Exit();
        }
    }

    // closedByUser: the window itself was closed (X, Alt+F4), not the "Close project" command. Both reach CloseEditor in the end (the editor's close flow asks about unsaved changes first),
    // so the window says which way the close was started.
    private void OnEditorClosed(ProjectSession session, bool closedByUser)
    {
        _ = _editors.RemoveAll(entry => ReferenceEquals(entry.Session, session));
        if (_editors.Count != 0 || _exiting)
        {
            return;
        }

        if (closedByUser)
        {
            // The user closed the last editor window: the application ends, unless a launcher is open.
            // The exit is marked first: Application.Shutdown closes the remaining windows, and none of them may ask for the exit again.
            if (_launcher is null)
            {
                _exiting = true;
                lifetime.Exit();
            }

            return;
        }

        // "Close project" on the last editor: back to the launcher. Posted, not shown here, because Application.Shutdown marks the exit only after it has closed the windows.
        mainThread.PostBackground(ShowLauncherAfterLastEditor);
    }

    // After "Close project" on the last editor. The state is read again: the exit may have begun, or the user may have opened an editor (or the launcher) in the meantime.
    private void ShowLauncherAfterLastEditor()
    {
        if (!_exiting && _editors.Count == 0 && _launcher is null)
        {
            ShowLauncherCore();
        }
    }

    /// <summary>
    /// Called when Windows asks to end the session. Applies typed text first, and refuses while an editor is patching the game folder, is preparing new game files, has
    /// unsaved changes or has text that cannot be applied, bringing that editor to the front. The exit is not marked, as another application can still refuse the end.
    /// </summary>
    /// <returns>True when the end of the session must be cancelled.</returns>
    internal bool PrepareSessionEnd()
    {
        if (_editors.FirstOrDefault(static entry => entry.Window.ViewModel.PatchRun.HasInPlaceRun || entry.Window.ViewModel.Review.IsPreparing).Window is { } writing)
        {
            Bring(writing);

            return true;
        }

        var dirty = _editors.FirstOrDefault(static entry => HasUnsavedWork(entry.Window.ViewModel)).Window;
        if (dirty is null)
        {
            return false;
        }

        Bring(dirty);

        return true;
    }

    // The commit comes first: it can turn typed text into an edit, which makes the project dirty.
    private static bool HasUnsavedWork(EditorViewModel editor) => editor.CommitPendingEdits() != PendingEditsOutcome.Committed || editor.IsDirty;

    /// <summary>
    /// Marks that the application is exiting: a launcher that is waiting to be shown after "Close project" is dropped, and closing an editor from now on neither posts one nor asks for the exit.
    /// </summary>
    internal void BeginExit() => _exiting = true;

    private EditorWindow? FindEditor(ProjectSession session)
    {
        foreach (var (other, window) in _editors)
        {
            if (ReferenceEquals(other, session)
                || (other.FilePath is { } path && session.FilePath is { } mine && string.Equals(path, mine, StringComparison.OrdinalIgnoreCase)))
            {
                return window;
            }
        }

        return null;
    }

    private static void Bring(Window window)
    {
        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        _ = window.Activate();
    }
}
