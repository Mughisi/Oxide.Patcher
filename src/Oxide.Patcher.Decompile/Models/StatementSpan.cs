namespace Oxide.Patcher.Decompile.Models;

/// <summary>
/// One statement (or one part of a loop header, or a brace that owns instructions) of the decompiled text and the instructions it stands for.
/// Positions in the IL are given both as byte offsets, as ILSpy counts, and as instruction indexes of the original method body.
/// </summary>
/// <param name="StartLine">The first line in the decompiled text, counted from 1 (the leading <c>using</c> lines count too).</param>
/// <param name="EndLine">The last line, inclusive.</param>
/// <param name="IlStart">The byte offset of the first instruction the decompiler attributes to the statement.</param>
/// <param name="IlEnd">The byte offset just after the last one (exclusive).</param>
/// <param name="InstructionStart">The index of the instruction at <paramref name="IlStart"/>.</param>
/// <param name="InstructionEnd">The index just after the last instruction (exclusive); the instruction count of the body when the statement ends it.</param>
/// <param name="EntryInstruction">
/// The index of the first instruction of the statement's own code, where a hook "before this statement" goes; place hooks here, not at
/// <paramref name="InstructionStart"/>, which can belong to the statement before. Null when no hook can be placed to run before the statement
/// (<see cref="NoEntryReason"/>). A hook at the condition of a <c>while</c> or <c>for</c> loop runs once per pass and once more to leave the loop.
/// </param>
public sealed record StatementSpan(int StartLine, int EndLine, int IlStart, int IlEnd, int InstructionStart, int InstructionEnd, int? EntryInstruction)
{
    /// <summary>
    /// A plain sentence that says why the statement has no <see cref="EntryInstruction"/>; null when it has one.
    /// </summary>
    public string? NoEntryReason
    {
        get => EntryInstruction is null ? field ?? "No single instruction is certain to be the start of this statement." : null;
        init;
    }

    /// <summary>
    /// The index of the instruction that follows the statement's own code: where a hook that runs "after this statement" goes. It is set only where such a hook runs each
    /// time the statement completes and at no other time: the statement runs straight on into that instruction, no other code reaches it, and the patch engine can
    /// place a hook there. Null otherwise (<see cref="NoAfterReason"/>): also for every line that heads a condition, a loop or a block.
    /// </summary>
    public int? AfterInstruction { get; init; }

    /// <summary>
    /// A plain sentence that says why the statement has no <see cref="AfterInstruction"/>; null when it has one.
    /// </summary>
    public string? NoAfterReason
    {
        get => AfterInstruction is null ? field ?? "A hook cannot go after this line: where its code ends cannot be told." : null;
        init;
    }
}
