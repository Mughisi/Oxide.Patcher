using System.Windows;
using System.Windows.Input;

namespace Oxide.Patcher.Desktop.Views.Hooks;

/// <summary>
/// "In scope here" of a hook editor; the data context is the hook editor view-model.
/// </summary>
internal sealed partial class ScopeCardView
{
    /// <summary>
    /// What a row does when it is clicked.
    /// </summary>
    public static readonly DependencyProperty AddCommandProperty = DependencyProperty.Register(nameof(AddCommand), typeof(ICommand), typeof(ScopeCardView));

    /// <summary>
    /// Creates the card.
    /// </summary>
    public ScopeCardView() => InitializeComponent();

    /// <summary>
    /// What a row does when it is clicked, with the row as the parameter; null for a card whose rows are only read.
    /// </summary>
    public ICommand? AddCommand
    {
        get => (ICommand?)GetValue(AddCommandProperty);
        set => SetValue(AddCommandProperty, value);
    }
}
