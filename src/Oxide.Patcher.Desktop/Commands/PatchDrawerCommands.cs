using System.Windows.Input;

namespace Oxide.Patcher.Desktop.Commands;

/// <summary>
/// The commands the editor window routes to its patch drawer: the status chip and the Escape key are not inside the drawer, so they ask for it through the command system and the window
/// (which owns the drawer's strip of the layout) answers. The commands carry no state.
/// </summary>
internal static class PatchDrawerCommands
{
    /// <summary>
    /// Opens the drawer; the parameter is the <see cref="PatchDrawerTab"/> to show (the problems when there is none).
    /// </summary>
    public static readonly RoutedUICommand Show = new("Show the patch results", nameof(Show), typeof(PatchDrawerCommands));

    /// <summary>
    /// Closes the drawer; can only run while it is open, so that Escape is left alone otherwise.
    /// </summary>
    public static readonly RoutedUICommand Close = new("Close the patch results", nameof(Close), typeof(PatchDrawerCommands));
}
