using System.Windows;

namespace Oxide.Patcher.Desktop.Views.Hooks;

/// <summary>
/// "Where" of a hook editor; the data context is the hook editor view-model.
/// </summary>
internal sealed partial class WhereCardView
{
    /// <summary>
    /// What an editor adds under the sentence about the position.
    /// </summary>
    public static readonly DependencyProperty FooterProperty = DependencyProperty.Register(nameof(Footer), typeof(object), typeof(WhereCardView));

    /// <summary>
    /// Creates the card.
    /// </summary>
    public WhereCardView() => InitializeComponent();

    /// <summary>
    /// What an editor adds under the sentence about the position; null for nothing.
    /// </summary>
    public object? Footer
    {
        get => GetValue(FooterProperty);
        set => SetValue(FooterProperty, value);
    }
}
