using System.Windows;

namespace Oxide.Patcher.Desktop.Models;

/// <summary>
/// The sizes the user chose with the splitters of the tabs. They are kept on the window: a tab of another kind gets a new view, which reads them from there, so they hold for as long as the window
/// is open.
/// </summary>
internal static class LayoutChoices
{
    /// <summary>
    /// The width of the configuration beside the code, when the user has not chosen one.
    /// </summary>
    public const double DefaultConfigWidth = 440;

    /// <summary>
    /// The part of the room for code and IL that the code has, when the user has not chosen one.
    /// </summary>
    public const double DefaultCodeShare = 0.55;

    /// <summary>
    /// The part of the height the code has over the configuration, where one is above the other, when the user has not chosen one.
    /// </summary>
    public const double DefaultCodeHeightShare = 0.5;

    private static readonly DependencyProperty _configWidthProperty =
        DependencyProperty.RegisterAttached("ConfigWidth", typeof(double), typeof(LayoutChoices), new PropertyMetadata(DefaultConfigWidth));

    private static readonly DependencyProperty _codeShareProperty =
        DependencyProperty.RegisterAttached("CodeShare", typeof(double), typeof(LayoutChoices), new PropertyMetadata(DefaultCodeShare));

    private static readonly DependencyProperty _codeHeightShareProperty =
        DependencyProperty.RegisterAttached("CodeHeightShare", typeof(double), typeof(LayoutChoices), new PropertyMetadata(DefaultCodeHeightShare));

    /// <summary>
    /// The chosen width of the configuration in <paramref name="window"/>; the default without a window.
    /// </summary>
    public static double ConfigWidth(Window? window) => window is null ? DefaultConfigWidth : (double)window.GetValue(_configWidthProperty);

    /// <summary>
    /// Keeps the width of the configuration the user chose.
    /// </summary>
    public static void SetConfigWidth(Window? window, double width) => window?.SetValue(_configWidthProperty, width);

    /// <summary>
    /// The chosen share of the code in <paramref name="window"/>; the default without a window.
    /// </summary>
    public static double CodeShare(Window? window) => window is null ? DefaultCodeShare : (double)window.GetValue(_codeShareProperty);

    /// <summary>
    /// Keeps the share of the code the user chose.
    /// </summary>
    public static void SetCodeShare(Window? window, double share) => window?.SetValue(_codeShareProperty, share);

    /// <summary>
    /// The chosen share of the height of the code above the configuration in <paramref name="window"/>; the default without a window.
    /// </summary>
    public static double CodeHeightShare(Window? window) => window is null ? DefaultCodeHeightShare : (double)window.GetValue(_codeHeightShareProperty);

    /// <summary>
    /// Keeps the share of the height of the code above the configuration the user chose.
    /// </summary>
    public static void SetCodeHeightShare(Window? window, double share) => window?.SetValue(_codeHeightShareProperty, share);
}
