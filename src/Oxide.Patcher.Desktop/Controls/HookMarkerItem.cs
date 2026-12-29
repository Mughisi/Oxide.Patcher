namespace Oxide.Patcher.Desktop.Controls;

/// <summary>
/// A hook to be marked beside a line of a <see cref="CodeView"/>.
/// </summary>
/// <param name="Line">The line, counted from 1; a line the text does not have is not drawn.</param>
/// <param name="Text">What the tooltip says of the hook: its name, and a remark if there is one.</param>
/// <param name="IsError">Whether something is wrong with the hook; the marker then has the colour of errors.</param>
public sealed record HookMarkerItem(int Line, string Text, bool IsError);
