using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Editing;

/// <summary>
/// The copy of a listed instruction that a Modify hook inserts in its place, for the user to edit. A hook that removes the instruction and inserts the
/// copy as it is patches the method into what it was: <see cref="TryCreate"/> says whether the instruction can be written as one of a hook, and
/// <see cref="WhyNotReplaceable"/> whether taking it out of its place changes where the method's own code goes.
/// </summary>
public static class InstructionCopy
{
    private const string _noForm = "This instruction cannot be copied: its operand has no form an IL hook can hold.";
    private const string _ownTarget = "This instruction cannot be copied: it branches to itself, and the hook removes it.";
    private const string _jumpSign = "-> ";

    /// <summary>
    /// The copy of <paramref name="row"/>. Its branch operand, if it has one, counts the listing the row is of.
    /// </summary>
    /// <param name="row">The listed instruction.</param>
    /// <param name="copy">The instruction for the hook; null when there is none.</param>
    /// <param name="reason">Why there is none; null when there is one.</param>
    /// <returns>Whether there is a copy.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="row"/> is null.</exception>
    public static bool TryCreate(ListedInstruction row, [NotNullWhen(true)] out InstructionData? copy, [NotNullWhen(false)] out string? reason)
    {
        ArgumentNullException.ThrowIfNull(row);

        copy = null;
        if (row.OperandKind is not { } kind)
        {
            reason = _noForm;

            return false;
        }

        var operand = row.Operand;
        if (kind == OpType.Instruction)
        {
            operand = operand[_jumpSign.Length..];
            if (operand == row.Index.ToString(CultureInfo.InvariantCulture))
            {
                reason = _ownTarget;

                return false;
            }
        }
        else if (kind == OpType.String)
        {
            // The listing shows a string in quotes with escapes; the plain kind takes a text as it is, which it is when nothing was escaped.
            operand = operand[1..^1];
            if (operand.Contains('\\', StringComparison.Ordinal))
            {
                kind = OpType.VerbatimString;
                operand = ForApplier(operand);
            }
        }

        copy = HookEdits.NewInstruction(ListedInstructionRow.OpCodeName(row.OpCode), kind, kind == OpType.None ? null : operand);
        reason = null;

        return true;
    }

    /// <summary>
    /// Why a hook cannot take the instruction at <paramref name="index"/> out and put a copy in its place without changing what the method's own code does
    /// there; null when it can. The engine removes and then inserts: it does not keep a try block whose edge is removed, does not renumber a switch, and
    /// sends the jumps to the instruction after the removed one through the inserted code.
    /// </summary>
    /// <param name="body">Every instruction of the method, in order, as the hook finds it.</param>
    /// <param name="index">The instruction to replace.</param>
    /// <returns>The reason, or null.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="index"/> is not an instruction of <paramref name="body"/>.</exception>
    public static string? WhyNotReplaceable(ImmutableArray<ListedInstruction> body, int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, body.Length);

        if (index == body.Length - 1)
        {
            return "The last instruction of a method cannot be removed.";
        }

        if (body[index].IsBlockEdge)
        {
            return "A hook cannot remove this instruction: a try, catch or finally block starts here or has just ended.";
        }

        // The listing numbers targets: "-> 4" for a branch, "-> 4, 9" for a switch.
        var own = index.ToString(CultureInfo.InvariantCulture);
        var next = (index + 1).ToString(CultureInfo.InvariantCulture);
        foreach (var row in body)
        {
            if (!row.Operand.StartsWith(_jumpSign, StringComparison.Ordinal))
            {
                continue;
            }

            var targets = row.Operand[_jumpSign.Length..];
            if (row.OpCode == "switch")
            {
                if (targets.Split(", ").Contains(own, StringComparer.Ordinal))
                {
                    return "This instruction cannot be replaced alone: a switch jumps to it, and would jump past the copy.";
                }
            }
            else if (row.Index != index && targets == next)
            {
                return "This instruction cannot be replaced alone: a jump to the next instruction would run the copy.";
            }
            else if (row.Index == index + 1 && targets == own)
            {
                return "This instruction cannot be replaced alone: the next instruction jumps back to it, and would jump to itself.";
            }
        }

        return null;
    }

    /// <summary>
    /// Whether two instructions of a hook are the same, however their operands are held (a number read from a file may be text).
    /// </summary>
    internal static bool AreSame(InstructionData one, InstructionData other) =>
        one.OpCode == other.OpCode
        && one.OpType == other.OpType
        && one.ReferencesNewInstruction == other.ReferencesNewInstruction
        && Convert.ToString(one.Operand, CultureInfo.InvariantCulture) == Convert.ToString(other.Operand, CultureInfo.InvariantCulture);

    // The applier reads the escapes as a regular expression does, where \0 is the start of an octal number: the character 0 before a digit is written in full.
    private static string ForApplier(string escaped)
    {
        var text = new System.Text.StringBuilder(escaped.Length);
        for (var i = 0; i < escaped.Length; i++)
        {
            if (escaped[i] != '\\')
            {
                text.Append(escaped[i]);
                continue;
            }

            var next = escaped[++i];
            text.Append(next == '0' ? "\\u0000" : "\\" + next);
        }

        return text.ToString();
    }
}
