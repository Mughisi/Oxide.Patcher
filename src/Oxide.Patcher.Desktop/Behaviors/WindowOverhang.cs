using System.Runtime.InteropServices;
using System.Windows;

namespace Oxide.Patcher.Desktop.Behaviors;

/// <summary>
/// What lies outside the screen on each side of a maximised window that draws its own title bar: Windows makes it larger than the work area by its resize frame and the padding around that frame,
/// and the window has to keep its content clear of both. <see cref="SystemParameters"/> knows the frame but not the padding.
/// </summary>
internal static class WindowOverhang
{
    // SM_CXPADDEDBORDER
    private const int _paddedBorder = 92;

    /// <summary>
    /// The room to leave at each side, in the units of WPF.
    /// </summary>
    public static Thickness Maximized
    {
        get
        {
            var frame = SystemParameters.WindowResizeBorderThickness;
            var padding = GetSystemMetrics(_paddedBorder) * 96.0 / GetDpiForSystem();

            return new Thickness(frame.Left + padding, frame.Top + padding, frame.Right + padding, frame.Bottom + padding);
        }
    }

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetDpiForSystem();
}
