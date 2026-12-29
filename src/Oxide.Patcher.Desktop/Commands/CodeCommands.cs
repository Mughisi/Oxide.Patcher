using System.Windows.Input;

namespace Oxide.Patcher.Desktop.Commands;

/// <summary>
/// The command that takes the keyboard to the search of the game's code; a window binds it (Ctrl+K).
/// </summary>
internal static class CodeCommands
{
    /// <summary>
    /// Shows the Code page and focuses its search box.
    /// </summary>
    public static RoutedCommand Search { get; } = new(nameof(Search), typeof(CodeCommands));
}
