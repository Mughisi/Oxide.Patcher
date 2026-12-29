using System.Windows;

namespace Oxide.Patcher.Desktop.Views.Hooks;

/// <summary>
/// "Hook" of a hook editor: what the project keeps about the hook. The data context is the hook editor view-model.
/// </summary>
internal sealed partial class HookCardView
{
    /// <summary>
    /// What an editor adds at the top of the card.
    /// </summary>
    public static readonly DependencyProperty TopProperty = DependencyProperty.Register(nameof(Top), typeof(object), typeof(HookCardView));

    /// <summary>
    /// Creates the card.
    /// </summary>
    public HookCardView() => InitializeComponent();

    /// <summary>
    /// What an editor adds at the top of the card; null for nothing.
    /// </summary>
    public object? Top
    {
        get => GetValue(TopProperty);
        set => SetValue(TopProperty, value);
    }
}
