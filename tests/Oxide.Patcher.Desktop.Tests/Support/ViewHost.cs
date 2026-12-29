using System.Windows;
using System.Windows.Automation;

namespace Oxide.Patcher.Desktop.Tests.Support;

/// <summary>
/// A view of its own in a themed, shown window, with a data context: for the tests of one view without the editor shell around it.
/// </summary>
internal sealed class ViewHost<T> : IDisposable
    where T : FrameworkElement
{
    private ViewHost(Window window, T view)
    {
        Window = window;
        View = view;
    }

    public Window Window { get; }

    public T View { get; }

    /// <summary>
    /// Puts <paramref name="view"/> in a themed window of the given size, sets the data context and shows it.
    /// </summary>
    public static async Task<ViewHost<T>> ShowAsync(T view, object? dataContext, double width = 900, double height = 600)
    {
        var window = new Window
        {
            Width = width,
            Height = height,
            Content = view,
            DataContext = dataContext,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = 20,
            Top = 20,
        };
        WindowHelpers.ApplyTheme(window);
        WindowHelpers.AllowAnySize(window);
        window.Show();
        await LauncherRig.SettleAsync(window);

        return new ViewHost<T>(window, view);
    }

    /// <summary>
    /// The one element of type <typeparamref name="TElement"/> whose automation name is <paramref name="name"/>.
    /// </summary>
    public TElement Find<TElement>(string name)
        where TElement : DependencyObject =>
        WindowHelpers.Descendants<TElement>(Window).Single(element => AutomationProperties.GetName(element) == name);

    /// <summary>
    /// Lets bindings, templates and layout finish.
    /// </summary>
    public Task SettleAsync() => LauncherRig.SettleAsync(Window);

    public void Dispose() => Window.Close();
}
