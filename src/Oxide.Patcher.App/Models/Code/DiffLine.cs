namespace Oxide.Patcher.App.Models.Code;

/// <summary>
/// One line of a comparison of two texts.
/// </summary>
/// <param name="Kind">Which of the two texts have the line.</param>
/// <param name="Text">The line.</param>
/// <param name="Line">The number of the line in the new text, counted from 1; null for a removed line.</param>
public sealed record DiffLine(DiffKind Kind, string Text, int? Line);
