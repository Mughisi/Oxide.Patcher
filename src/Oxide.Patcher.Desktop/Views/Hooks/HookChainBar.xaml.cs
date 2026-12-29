using System.Windows;
using System.Windows.Controls;

namespace Oxide.Patcher.Desktop.Views.Hooks;

/// <summary>
/// "Hooks on this method"; its data context is the <see cref="Oxide.Patcher.App.ViewModels.Hooks.HookChainViewModel"/>.
/// </summary>
internal sealed partial class HookChainBar
{
    // What the bar leaves under it: the code and the configuration of a narrow hook tab, one above the other, with the splitter between them.
    private const double _leftBelow = 205;

    // What the bar is offered at least, as a third of the tab: one row of pills with the title and the button.
    private const double _oneRow = 40;

    private readonly object _openName;
    private bool _oneLine;

    /// <summary>
    /// Creates the view.
    /// </summary>
    public HookChainBar()
    {
        InitializeComponent();
        _openName = Open.Content;

        // The warning takes its room from the pills and the button: whether all of it still fits is seen again.
        Banner.IsVisibleChanged += (_, _) => InvalidateMeasure();
    }

    /// <inheritdoc />
    protected override Size MeasureOverride(Size constraint)
    {
        if (double.IsInfinity(constraint.Height))
        {
            ShowOneLine(false);

            return base.MeasureOverride(constraint);
        }

        // What it is offered is the room of the tab under its header. A third of that at most, and never what is needed below it.
        var most = Math.Min(Math.Max(_oneRow, constraint.Height / 3), constraint.Height - _leftBelow);
        if (most >= _oneRow)
        {
            ShowOneLine(false);
            var size = base.MeasureOverride(new Size(constraint.Width, most));
            // The whole bar only where all of the button shows: where the tab is narrow it stands under the title.
            if (Scroller.DesiredSize.Height >= Strip.Padding.Top + Row.ButtonBottom - 0.5)
            {
                return new Size(size.Width, Math.Min(size.Height, most));
            }
        }

        ShowOneLine(true);

        return base.MeasureOverride(constraint);
    }

    // In a tab too low for the whole bar: one line with the button and the warning. The title and the pills are collapsed, so the Tab key does not stop on them.
    private void ShowOneLine(bool oneLine)
    {
        if (_oneLine == oneLine)
        {
            return;
        }

        _oneLine = oneLine;
        var shown = oneLine ? Visibility.Collapsed : Visibility.Visible;
        Title.Visibility = shown;
        Chain.Visibility = shown;

        Edge.BorderThickness = new Thickness(0, 0, 0, oneLine ? 1 : 0);
        Strip.BorderThickness = new Thickness(0, 0, 0, oneLine ? 0 : 1);
        Strip.Padding = oneLine ? new Thickness(14, 1, 8, 1) : new Thickness(14, 3, 14, 3);
        Add.Content = oneLine ? "+ Add hook" : "+ Add hook to this method";
        Add.Margin = oneLine ? default : new Thickness(4, 3, 0, 3);
        Small(Add, oneLine);

        Grid.SetColumnSpan(Scroller, oneLine ? 1 : 2);
        Grid.SetRow(Banner, oneLine ? 0 : 1);
        Grid.SetColumn(Banner, oneLine ? 1 : 0);
        Grid.SetColumnSpan(Banner, oneLine ? 1 : 2);
        Banner.Margin = oneLine ? new Thickness(0, 1, 14, 1) : new Thickness(14, 6, 14, 0);
        Banner.Padding = oneLine ? new Thickness(6, 0, 0, 0) : new Thickness(10, 4, 10, 4);
        Mark.Margin = new Thickness(0, 0, oneLine ? 6 : 10, 0);
        Sentence.TextWrapping = oneLine ? TextWrapping.NoWrap : TextWrapping.Wrap;
        Sentence.TextTrimming = oneLine ? TextTrimming.CharacterEllipsis : TextTrimming.None;
        Open.Content = oneLine ? "Open" : _openName;
        Open.Margin = new Thickness(oneLine ? 6 : 10, 0, 0, 0);
        Small(Open, oneLine);
    }

    // A button of the one line, or as the theme has it.
    private static void Small(Button button, bool small)
    {
        if (small)
        {
            button.Padding = new Thickness(8, 0, 8, 0);
            button.FontSize = 12;
            button.MinHeight = 0;
        }
        else
        {
            button.ClearValue(PaddingProperty);
            button.ClearValue(FontSizeProperty);
            button.ClearValue(MinHeightProperty);
        }
    }
}
