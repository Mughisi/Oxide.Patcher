using System.Windows;

namespace Oxide.Patcher.Desktop.Services;

/// <summary>
/// Looks the active window up in <see cref="Application.Current"/>.
/// </summary>
internal sealed class ApplicationActiveWindowProvider : IActiveWindowProvider
{
    /// <inheritdoc />
    public Window? GetActiveWindow()
    {
        var application = Application.Current;
        if (application is null || !application.Dispatcher.CheckAccess())
        {
            return null;
        }

        var windows = application.Windows.OfType<Window>().Where(static window => window.IsVisible).ToList();

        return windows.FirstOrDefault(static window => window.IsActive)
            ?? (application.MainWindow is { IsVisible: true } main ? main : null)
            ?? windows.FirstOrDefault();
    }
}
