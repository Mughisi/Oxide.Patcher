using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Oxide.Patcher.App.ViewModels.Hooks;

namespace Oxide.Patcher.Desktop.Views.Hooks;

/// <summary>
/// The editor of a Simple hook. The code behind serves the removal date picker: it gives it the user's regional settings, hands typed text (also text that is no date) to the
/// view-model as it is typed, and writes the view-model's value back into the picker's box, which the picker does not redraw for a day it already has.
/// </summary>
internal sealed partial class SimpleHookEditorView
{
    private SimpleHookEditorViewModel? _editor;

    /// <summary>
    /// Creates the view.
    /// </summary>
    public SimpleHookEditorView()
    {
        InitializeComponent();
        if (CultureInfo.CurrentCulture.IetfLanguageTag is { Length: > 0 } tag)
        {
            RemovalDate.Language = XmlLanguage.GetLanguage(tag);
        }

        DataContextChanged += (_, e) =>
        {
            (e.OldValue as SimpleHookEditorViewModel)?.TakeTypedInput();
            Detach();
            if (IsLoaded)
            {
                Attach();
            }
        };
        Loaded += (_, _) => Attach();
        Unloaded += (_, _) =>
        {
            _editor?.TakeTypedInput();
            Detach();
        };
    }

    private void Attach()
    {
        if (_editor is null && DataContext is SimpleHookEditorViewModel editor)
        {
            _editor = editor;
            editor.PropertyChanged += OnEditorPropertyChanged;

            // Another editor: the picker's box may still hold the text of the one before it (and the picker shows no text that is no date by itself). Before the next input, so that the old text
            // cannot be taken for this hook's.
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, ShowDateInBox);
        }
    }

    private void Detach()
    {
        if (_editor is not null)
        {
            _editor.PropertyChanged -= OnEditorPropertyChanged;
            _editor = null;
        }
    }

    private void OnRemovalDateInvalid(object? sender, DatePickerDateValidationErrorEventArgs e)
    {
        e.ThrowException = false;
        if (DataContext is SimpleHookEditorViewModel editor)
        {
            editor.RemovalDateText = e.Text;

            // The picker puts the last good date back into its box once this returns; the text the user typed stays there, next to the error, like in the other boxes.
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, ShowDateInBox);
        }
    }

    // Only what comes in while the box has the keyboard is typed; the picker also writes its day into the box by itself.
    private void OnRemovalDateTyped(object sender, TextChangedEventArgs e)
    {
        if (DataContext is not SimpleHookEditorViewModel editor || e.OriginalSource is not TextBox { IsKeyboardFocused: true } box)
        {
            return;
        }

        // Read in the culture the picker reads with, so that both ways give the same day.
        editor.TypeRemovalDate(DateTime.TryParse(box.Text, RemovalDate.Language.GetSpecificCulture(), DateTimeStyles.None, out var day)
            ? day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : box.Text);
    }

    private void OnEditorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SimpleHookEditorViewModel.RemovalDateText))
        {
            // After the binding has handed the day to the picker.
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, ShowDateInBox);
        }
    }

    /// <summary>
    /// Makes the picker's box show what the editor has: its date, or the text that is no date.
    /// </summary>
    private void ShowDateInBox()
    {
        if (_editor is not { } editor || FindTextBox(RemovalDate) is not { } box)
        {
            return;
        }

        string text;
        if (editor.HasRemovalDateError)
        {
            text = editor.RemovalDateText;
        }
        else if (RemovalDate.SelectedDate is { } day)
        {
            var culture = RemovalDate.Language.GetSpecificCulture();
            var pattern = RemovalDate.SelectedDateFormat == DatePickerFormat.Long ? culture.DateTimeFormat.LongDatePattern : culture.DateTimeFormat.ShortDatePattern;
            text = day.ToString(pattern, culture);
        }
        else
        {
            return;
        }

        if (!string.Equals(box.Text, text, StringComparison.Ordinal))
        {
            box.Text = text;
        }
    }

    private static TextBox? FindTextBox(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBox box)
            {
                return box;
            }

            if (FindTextBox(child) is { } inner)
            {
                return inner;
            }
        }

        return null;
    }
}
