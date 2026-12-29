using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Oxide.Patcher.Desktop.Behaviors;

/// <summary>
/// Keeps one item of a list that is a choice selected (<c>behaviors:KeepSelection.IsOn="True"</c>), also when Ctrl+click or UI Automation takes the selection off it.
/// The list has to be bound by <c>SelectedValue</c>.
/// </summary>
internal static class KeepSelection
{
    /// <summary>
    /// Whether the list keeps one item selected.
    /// </summary>
    public static readonly DependencyProperty IsOnProperty =
        DependencyProperty.RegisterAttached("IsOn", typeof(bool), typeof(KeepSelection), new PropertyMetadata(false, OnIsOnChanged));

    private static readonly SelectionChangedEventHandler _selectionChanged = OnSelectionChanged;

    /// <summary>
    /// The value of <see cref="IsOnProperty"/>.
    /// </summary>
    /// <param name="list">The list.</param>
    public static bool GetIsOn(ListBox list) => (bool)list.GetValue(IsOnProperty);

    /// <summary>
    /// Sets <see cref="IsOnProperty"/>.
    /// </summary>
    /// <param name="list">The list.</param>
    /// <param name="value">Whether it keeps one item selected.</param>
    public static void SetIsOn(ListBox list, bool value) => list.SetValue(IsOnProperty, value);

    private static void OnIsOnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ListBox list)
        {
            return;
        }

        list.RemoveHandler(Selector.SelectionChangedEvent, _selectionChanged);
        if (e.NewValue is true)
        {
            list.AddHandler(Selector.SelectionChangedEvent, _selectionChanged);
        }
    }

    private static void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender) && sender is ListBox { SelectedIndex: < 0 } list)
        {
            // Read, never written: another editor's view-model gets nothing from a list that is empty for a moment while the view changes hands.
            list.GetBindingExpression(Selector.SelectedValueProperty)?.UpdateTarget();
        }
    }
}
