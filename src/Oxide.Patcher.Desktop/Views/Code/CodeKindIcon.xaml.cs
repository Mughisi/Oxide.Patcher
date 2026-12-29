using System.Windows;

namespace Oxide.Patcher.Desktop.Views.Code;

/// <summary>
/// The glyph of what a row of the code is.
/// </summary>
internal sealed partial class CodeKindIcon
{
    /// <summary>
    /// Identifies <see cref="Kind"/>.
    /// </summary>
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(nameof(Kind), typeof(object), typeof(CodeKindIcon));

    /// <summary>
    /// Creates the glyph.
    /// </summary>
    public CodeKindIcon() => InitializeComponent();

    /// <summary>
    /// A <c>CodeNodeKind</c> or a <c>MemberKind</c>.
    /// </summary>
    public object? Kind
    {
        get => GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }
}
