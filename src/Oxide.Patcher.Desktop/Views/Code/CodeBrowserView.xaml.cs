using System.Windows.Input;
using Oxide.Patcher.App.ViewModels.Code;

namespace Oxide.Patcher.Desktop.Views.Code;

/// <summary>
/// The browser of the game's code; its data context is the <see cref="CodeBrowserViewModel"/>. The code behind is view plumbing only: it has the assemblies read when the view is first shown,
/// focuses the search box (<see cref="FocusSearch"/>), and handles the keys of that box and Escape in the results.
/// </summary>
internal sealed partial class CodeBrowserView
{
    /// <summary>
    /// Creates the view.
    /// </summary>
    public CodeBrowserView()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) => Load();
        DataContextChanged += (_, _) => Load();
    }

    /// <summary>
    /// Puts the keyboard in the search box, with its text selected.
    /// </summary>
    public void FocusSearch()
    {
        // A view that was never on the screen has no box to focus until it is laid out.
        UpdateLayout();
        _ = SearchBox.Focus();
        SearchBox.SelectAll();
    }

    // The view-model reads once, however often it is asked.
    private void Load()
    {
        if (IsVisible && DataContext is CodeBrowserViewModel browser)
        {
            browser.LoadCommand.Execute(null);
        }
    }

    private void OnResultsKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && DataContext is CodeBrowserViewModel browser)
        {
            browser.SearchText = string.Empty;
            FocusSearch();
            e.Handled = true;
        }
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape when SearchBox.Text.Length > 0 && DataContext is CodeBrowserViewModel browser:
                browser.SearchText = string.Empty;
                e.Handled = true;
                break;
            case Key.Enter:
                Results.OpenSelected();
                e.Handled = true;
                break;
            case Key.Down:
                e.Handled = Results.FocusSelected();
                break;
        }
    }
}
