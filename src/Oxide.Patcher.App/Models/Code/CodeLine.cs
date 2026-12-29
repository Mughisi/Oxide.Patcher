using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Models.Code;

/// <summary>
/// One line of the C# view.
/// </summary>
/// <param name="Kind">What the line is.</param>
/// <param name="Text">The code; for a header the name of the hook.</param>
/// <param name="SourceLine">The line of the decompiled text, counted from 1; null for a line that is not part of it.</param>
/// <param name="Number">The number shown beside the line; null for a line that has none, which a hook's line shows as a plus.</param>
/// <param name="Hook">The hook the line is of; null for the game's code.</param>
/// <param name="Detail">What a header says beside the name; null for every other line.</param>
/// <param name="IsFlagged">True for the lines of a flagged hook, which are at a proposed place.</param>
public sealed record CodeLine(CodeLineKind Kind, string Text, int? SourceLine, int? Number, HookId? Hook, string? Detail, bool IsFlagged)
{
    /// <summary>
    /// True for the header and the lines of the hook that is shown.
    /// </summary>
    public bool IsOwn { get; init; }

    /// <summary>
    /// True for a line of the code that the hook that is shown changes; the lines in its block say what it reads as then.
    /// </summary>
    public bool IsStruck { get; init; }
}
