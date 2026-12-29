using System.Collections.Immutable;

namespace Oxide.Patcher.Decompile.Models;

/// <summary>
/// A decompiled method: the C# text and the map between its statements and the instructions of the method's original body. What cannot be placed stays unmapped and never
/// takes a neighbour's position. An iterator or <c>async</c> method has no statement map (<see cref="NoMapReason"/>). Immutable.
/// </summary>
public sealed class DecompiledMethod
{
    private readonly bool[] _hasCode;
    private readonly ImmutableArray<int> _offsets;
    private readonly int _codeSize;

    /// <summary>
    /// Creates a decompiled method.
    /// </summary>
    /// <param name="text">The C# text, lines separated by <c>\n</c>.</param>
    /// <param name="statements">The mapped statements, ordered by <see cref="StatementSpan.IlStart"/> and not overlapping in the IL; none when omitted.</param>
    /// <param name="unmappedStatements">The statements without a place in the IL; none when omitted.</param>
    /// <param name="instructionOffsets">The byte offset of every instruction of the original body, in body order; none when omitted.</param>
    /// <param name="codeSize">The size of the original body in bytes.</param>
    /// <param name="noMapReason">Why the method as a whole has no map; null when it has one.</param>
    public DecompiledMethod(
        string text,
        ImmutableArray<StatementSpan> statements = default,
        ImmutableArray<UnmappedStatement> unmappedStatements = default,
        ImmutableArray<int> instructionOffsets = default,
        int codeSize = 0,
        string? noMapReason = null)
    {
        ArgumentNullException.ThrowIfNull(text);

        Text = text;
        Statements = statements.IsDefault ? [] : statements;
        UnmappedStatements = unmappedStatements.IsDefault ? [] : unmappedStatements;
        NoMapReason = noMapReason;
        _offsets = instructionOffsets.IsDefault ? [] : instructionOffsets;
        _codeSize = codeSize;
        _hasCode = [.. text.Split('\n').Select(line => line.AsSpan().Trim(" \t\r{}").Length > 0)];
    }

    /// <summary>
    /// The decompiled C# text; lines are separated by <c>\n</c> on every platform.
    /// </summary>
    public string Text { get; }

    /// <summary>
    /// The number of lines of <see cref="Text"/> as an editor counts them: a line break at the end starts one more, empty line.
    /// </summary>
    public int LineCount => _hasCode.Length;

    /// <summary>
    /// The statements that own instructions of the method, ordered by <see cref="StatementSpan.IlStart"/>. A loop header has one entry per part (<c>for</c>:
    /// initializer, condition, iterator), and a brace line has one when it owns instructions (the final <c>ret</c>, for example).
    /// </summary>
    public ImmutableArray<StatementSpan> Statements { get; }

    /// <summary>
    /// The statements no instruction of this method belongs to, in text order, each with the reason.
    /// </summary>
    public ImmutableArray<UnmappedStatement> UnmappedStatements { get; }

    /// <summary>
    /// Why nothing of the text maps to this method's instructions (an iterator or <c>async</c> method); null when the method has a map.
    /// </summary>
    public string? NoMapReason { get; }

    /// <summary>
    /// The IL locals the text shows, by index and then by where they are in scope. A local the text does not show has no entry, and one shown under several names, or in
    /// several blocks, has one for each. Empty when the method has no map.
    /// </summary>
    public ImmutableArray<DecompiledLocal> Locals { get; init; } = [];

    /// <summary>
    /// The number of instructions of the original body.
    /// </summary>
    public int InstructionCount => _offsets.Length;

    /// <summary>
    /// Gets the innermost mapped statement on a line; where parts of one loop header share the line, the one that comes first in the IL.
    /// The line of a <c>while (condition)</c> loop stands for the condition, which runs on every pass.
    /// </summary>
    /// <param name="line">The line, counted from 1.</param>
    /// <returns>The statement; null for a blank or brace-only line, a line outside the text, and a line whose statement is unmapped (see <see cref="UnmappedAtLine"/>).</returns>
    public StatementSpan? StatementAtLine(int line)
    {
        var mapped = InnermostSpan(line);

        return mapped is not null && InnermostUnmapped(line) is { } unmapped && Height(unmapped) < Height(mapped) ? null : mapped;
    }

    /// <summary>
    /// Gets the unmapped statement a line belongs to, to explain why <see cref="StatementAtLine"/> has nothing to offer.
    /// </summary>
    /// <param name="line">The line, counted from 1.</param>
    /// <returns>The innermost unmapped statement; null when the line has a mapped statement or none at all.</returns>
    public UnmappedStatement? UnmappedAtLine(int line) => StatementAtLine(line) is null ? InnermostUnmapped(line) : null;

    /// <summary>
    /// Gets the line of the statement whose IL range contains a byte offset.
    /// </summary>
    /// <param name="ilOffset">The byte offset.</param>
    /// <returns>The first line of that statement, or null when no statement covers the offset.</returns>
    public int? LineOfIlOffset(int ilOffset) => MapAnchor(ilOffset).Statement?.StartLine;

    /// <summary>
    /// Gets the index of the instruction that starts at a byte offset.
    /// </summary>
    /// <param name="ilOffset">The byte offset.</param>
    /// <returns>The index in the original body, or null when no instruction starts there.</returns>
    public int? InstructionIndexOf(int ilOffset)
    {
        var index = _offsets.BinarySearch(ilOffset);

        return index >= 0 ? index : null;
    }

    /// <summary>
    /// Gets the byte offset of an instruction.
    /// </summary>
    /// <param name="instructionIndex">The index in the original body.</param>
    /// <returns>The offset, or null when the body has no such instruction.</returns>
    public int? IlOffsetOf(int instructionIndex) =>
        instructionIndex >= 0 && instructionIndex < _offsets.Length ? _offsets[instructionIndex] : null;

    /// <summary>
    /// Finds the place of an instruction, given by its index in the original body, in the decompiled code.
    /// </summary>
    /// <param name="instructionIndex">The index an injection index of <c>IndexBase.Original</c> carries.</param>
    /// <returns>The mapping; <see cref="AnchorKind.Unmapped"/> when the body has no such instruction.</returns>
    public AnchorMapping MapInstruction(int instructionIndex) =>
        IlOffsetOf(instructionIndex) is { } offset
            ? MapAnchor(offset)
            : Unmapped(instructionIndex < 0 ? -1 : int.MaxValue, NoMapReason ?? $"The method has no instruction {instructionIndex}: it has {InstructionCount}.");

    /// <summary>
    /// Finds the place of a byte offset in the decompiled code.
    /// </summary>
    /// <param name="ilOffset">The byte offset; it need not be the start of an instruction.</param>
    /// <returns>The mapping with the neighbouring statements.</returns>
    public AnchorMapping MapAnchor(int ilOffset)
    {
        if (NoMapReason is not null)
        {
            return Unmapped(ilOffset, NoMapReason);
        }

        for (var i = 0; i < Statements.Length; i++)
        {
            var statement = Statements[i];
            if (statement.IlStart <= ilOffset && ilOffset < statement.IlEnd)
            {
                return new AnchorMapping(
                    statement.IlStart == ilOffset ? AnchorKind.Boundary : AnchorKind.InsideStatement,
                    statement,
                    i > 0 ? Statements[i - 1] : null,
                    i + 1 < Statements.Length ? Statements[i + 1] : null,
                    IsEntry: statement.EntryInstruction is { } entry && IlOffsetOf(entry) == ilOffset);
            }
        }

        return Unmapped(ilOffset, ilOffset < 0 || ilOffset >= _codeSize
            ? "The position is outside the method's instructions."
            : "The decompiled code has no statement for this instruction: the compiler generated it (a jump, a clean-up block, a temporary variable) or the decompiler folded it into other code.");
    }

    private static int Height(StatementSpan statement) => statement.EndLine - statement.StartLine;

    private static int Height(UnmappedStatement statement) => statement.EndLine - statement.StartLine;

    private AnchorMapping Unmapped(int ilOffset, string reason) => new(
        AnchorKind.Unmapped,
        null,
        Statements.LastOrDefault(s => s.IlEnd <= ilOffset),
        Statements.FirstOrDefault(s => s.IlStart > ilOffset),
        reason);

    // Statements are in IL order and MinBy keeps the first of equals, so of the parts of a loop header the first in the IL wins.
    private StatementSpan? InnermostSpan(int line) =>
        HasCode(line) ? Statements.Where(s => s.StartLine <= line && line <= s.EndLine).MinBy(Height) : null;

    private UnmappedStatement? InnermostUnmapped(int line) =>
        HasCode(line) ? UnmappedStatements.Where(s => s.StartLine <= line && line <= s.EndLine).MinBy(Height) : null;

    private bool HasCode(int line) => line >= 1 && line <= _hasCode.Length && _hasCode[line - 1];
}
