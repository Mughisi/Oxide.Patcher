namespace Oxide.Patcher.Desktop.Controls;

/// <summary>
/// Says which line of a <see cref="CodeView"/> the user acted on.
/// </summary>
/// <param name="line">The line, counted from 1.</param>
public sealed class CodeLineEventArgs(int line) : EventArgs
{
    /// <summary>
    /// The line, counted from 1; always a line of the text.
    /// </summary>
    public int Line { get; } = line;
}
