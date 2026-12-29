using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Oxide.Patcher.Desktop.Tests.Support;

/// <summary>
/// Finds windows and clicks buttons the way a user does, for the tests of the views.
/// </summary>
internal static class WindowHelpers
{
    private const int _getMinMaxInfo = 0x0024;
    private const uint _resizeOnly = 0x0002 | 0x0004 | 0x0010;

    // Wider and higher than any size a test asks for, in pixels.
    private const int _largestWidth = 8000;
    private const int _largestHeight = 8000;

    // Held here because Windows keeps only the pointer to it.
    private static readonly SubclassProc _anySize = LiftSizeLimit;

    private delegate IntPtr SubclassProc(IntPtr window, int message, IntPtr wParam, IntPtr lParam, IntPtr id, IntPtr data);

    /// <summary>
    /// Lets <paramref name="window"/> have the size a test asks for when the screen is smaller than that, as the screen of a build server is. Call it before the window
    /// is shown.
    /// </summary>
    public static void AllowAnySize(Window window)
    {
        var width = window.Width;
        var height = window.Height;

        window.SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(window).Handle;
            if (!SetWindowSubclass(handle, _anySize, IntPtr.Zero, IntPtr.Zero))
            {
                throw new InvalidOperationException("The size limit of the window could not be lifted.");
            }

            // The window was created under the limit of the screen, so its size is given to it once more.
            if (double.IsFinite(width) && double.IsFinite(height))
            {
                var dpi = VisualTreeHelper.GetDpi(window);
                SetWindowPos(handle, IntPtr.Zero, 0, 0, (int)Math.Round(width * dpi.DpiScaleX), (int)Math.Round(height * dpi.DpiScaleY), _resizeOnly);
            }
        };
    }

    /// <summary>
    /// The one visible window of type <typeparamref name="T"/> of the current process; null when there is none.
    /// </summary>
    public static T? FindWindow<T>()
        where T : Window =>
        PresentationSource.CurrentSources.OfType<HwndSource>().Select(static source => source.RootVisual).OfType<T>().SingleOrDefault(static window => window.IsVisible);

    /// <summary>
    /// Runs <paramref name="action"/> on the dispatcher once a window of type <typeparamref name="T"/> is visible: a dialog that is about to open (the caller is blocked in its modal loop).
    /// The action is posted at background priority, so the window has been laid out by then.
    /// </summary>
    public static void WhenShown<T>(Action<T> action, int attempts = 200)
        where T : Window
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (FindWindow<T>() is { } window)
            {
                window.UpdateLayout();
                action(window);
            }
            else if (attempts > 0)
            {
                WhenShown(action, attempts - 1);
            }
            else
            {
                throw new InvalidOperationException($"No {typeof(T).Name} was shown.");
            }
        });
    }

    /// <summary>
    /// Every <typeparamref name="T"/> in the visual tree below <paramref name="root"/>.
    /// </summary>
    public static IEnumerable<T> Descendants<T>(DependencyObject root)
        where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var inner in Descendants<T>(child))
            {
                yield return inner;
            }
        }
    }

    /// <summary>
    /// The Fluent theme and the application's own dictionary, as the application has them (no Application exists in the tests).
    /// </summary>
    public static void ApplyTheme(Window window)
    {
#pragma warning disable WPF0001 // ThemeMode is experimental in .NET 10; the application uses it too (App.xaml).
        window.ThemeMode = ThemeMode.Dark;
#pragma warning restore WPF0001

        // ThemeMode adds the Fluent dictionary to the resources of a window that has none; a window that declares its own resources (the editor) is left without it, which the application
        // never sees (it sets the theme on the Application). Add it by hand so that the test looks like the application.
        var fluent = new Uri("pack://application:,,,/PresentationFramework.Fluent;component/Themes/Fluent.Dark.xaml");
        if (!window.Resources.MergedDictionaries.Any(dictionary => dictionary.Source == fluent))
        {
            window.Resources.MergedDictionaries.Insert(0, new ResourceDictionary { Source = fluent });
        }

        window.Resources.MergedDictionaries.Add((ResourceDictionary)Application.LoadComponent(new Uri("/Oxide.Patcher.Desktop;component/Themes/Dark.xaml", UriKind.Relative)));
    }

    /// <summary>
    /// The button whose automation name is <paramref name="name"/>.
    /// </summary>
    public static Button ButtonNamed(DependencyObject root, string name) =>
        Descendants<Button>(root).Single(button => AutomationProperties.GetName(button) == name);

    /// <summary>
    /// The visible text of every <see cref="TextBlock"/> below <paramref name="root"/> that is shown (visible, not collapsed).
    /// </summary>
    public static IEnumerable<string> VisibleTexts(DependencyObject root) =>
        Descendants<TextBlock>(root).Where(static block => block.IsVisible && block.Text.Length > 0).Select(static block => block.Text);

    public static Button ButtonLabelled(Window window, string label) =>
        Descendants<Button>(window).Single(button => Equals(button.Content, label));

    /// <summary>
    /// Presses a button through UI Automation: raises its click, and runs its command like a mouse click does. Throws when the button is disabled.
    /// </summary>
    public static void Click(Button button) =>
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();

    // Windows limits a resizable window to about the size of the screen; the limit is raised before WPF reads it, so that its layout uses the raised one too.
    private static IntPtr LiftSizeLimit(IntPtr window, int message, IntPtr wParam, IntPtr lParam, IntPtr id, IntPtr data)
    {
        if (message == _getMinMaxInfo)
        {
            var limits = Marshal.PtrToStructure<MinMaxInfo>(lParam);
            limits.MaxTrackWidth = _largestWidth;
            limits.MaxTrackHeight = _largestHeight;
            Marshal.StructureToPtr(limits, lParam, false);
        }

        return DefSubclassProc(window, message, wParam, lParam);
    }

    [DllImport("comctl32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool SetWindowSubclass(IntPtr window, SubclassProc procedure, IntPtr id, IntPtr data);

    [DllImport("comctl32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr DefSubclassProc(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public int ReservedX;
        public int ReservedY;
        public int MaxWidth;
        public int MaxHeight;
        public int MaxLeft;
        public int MaxTop;
        public int MinTrackWidth;
        public int MinTrackHeight;
        public int MaxTrackWidth;
        public int MaxTrackHeight;
    }
}
