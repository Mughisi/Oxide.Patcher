using System.Windows;

namespace Oxide.Patcher.Desktop.Services;

/// <summary>
/// Finds the window a dialog belongs to; a seam so that tests need no <see cref="Application"/>.
/// </summary>
internal interface IActiveWindowProvider
{
    /// <summary>
    /// The window that is active, or else the main window, or else any visible window; null when no window is shown (the dialog is then centred on the screen).
    /// </summary>
    /// <returns>A window that is visible and belongs to the calling thread, or null.</returns>
    Window? GetActiveWindow();
}
