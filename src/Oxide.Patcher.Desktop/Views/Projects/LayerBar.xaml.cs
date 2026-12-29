using System.Windows;
using System.Windows.Media;

namespace Oxide.Patcher.Desktop.Views.Projects;

/// <summary>
/// Overriding a hook in a later layer file; its data context is the hook editor view-model.
/// </summary>
internal sealed partial class LayerBar
{
    // What the whole bar leaves under it at least: the code and the configuration of a narrow hook tab, one above the other, with the splitter between them.
    private const double _leftBelow = 205;

    private bool _oneLine;

    /// <summary>
    /// Creates the view.
    /// </summary>
    public LayerBar() => InitializeComponent();

    /// <inheritdoc />
    protected override Size MeasureOverride(Size constraint)
    {
        ShowOneLine(false);
        var size = base.MeasureOverride(constraint);

        // What it is offered is the room of the tab under its header and the hooks of the method.
        if (double.IsInfinity(constraint.Height) || constraint.Height - size.Height >= _leftBelow)
        {
            return size;
        }

        ShowOneLine(true);

        return base.MeasureOverride(constraint);
    }

    // In a tab too low for the whole bar: one line with the file, the list and the button.
    private void ShowOneLine(bool oneLine)
    {
        if (_oneLine == oneLine)
        {
            return;
        }

        _oneLine = oneLine;
        var shown = oneLine ? Visibility.Collapsed : Visibility.Visible;
        Sentence.Visibility = shown;
        ListLabel.Visibility = shown;

        Strip.Padding = oneLine ? new Thickness(14, 1, 8, 1) : new Thickness(14, 4, 14, 4);
        Row.AlwaysBeside = oneLine;
        Files.MaxWidth = oneLine ? 110 : 180;
        Files.FontSize = oneLine ? 12 : FontSize;
        Files.Margin = new Thickness(0, 0, oneLine ? 6 : 8, 0);
        Create.Padding = new Thickness(oneLine ? 8 : 10, oneLine ? 0 : 2, oneLine ? 8 : 10, oneLine ? 0 : 2);
        Create.FontSize = oneLine ? 12 : FontSize;
        if (oneLine)
        {
            Create.MinHeight = 0;
        }
        else
        {
            Create.ClearValue(MinHeightProperty);
        }

        // The measure pass that switches must see the new sizes: what is between the changed parts and this view measures again, though it is offered the same.
        foreach (var changed in new DependencyObject[] { Sentence, ListLabel, Files, Create })
        {
            for (var part = changed; part is not null && part != this; part = VisualTreeHelper.GetParent(part))
            {
                (part as UIElement)?.InvalidateMeasure();
            }
        }
    }
}
