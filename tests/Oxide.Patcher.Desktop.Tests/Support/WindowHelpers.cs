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
}
