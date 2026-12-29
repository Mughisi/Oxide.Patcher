using System.Collections.Immutable;
using Mono.Cecil.Cil;
using Mono.Collections.Generic;

namespace Oxide.Patcher.Decompile.Models;

/// <summary>
/// Finds the first instruction of a statement's own code in the range ILSpy gives it, which can begin with instructions of the statement before: a hook there would run
/// in, or on the path of, the wrong statement. Also rules out a position that another path would skip (<see cref="UnsafeToHook"/>).
/// </summary>
internal static class StatementEntry
{
    private const string _woven = "The compiler wove this statement into the code around it, so no single instruction is certain to be its start.";
    private const string _aroundEmptyStack = "Part of this statement's value is computed by a branch shared with the statement before it, so another path reaches the statement without passing any one instruction that starts it.";
    private const string _goneAround = "Another path reaches this part of the statement without passing the instruction it seems to start with.";
    private const string _switchTarget = "A switch jumps to this statement, and the patcher does not point a switch at the hook: the hook would be skipped by the switch.";

    /// <summary>
    /// Finds the entry of the range [<paramref name="start"/>, <paramref name="end"/>).
    /// </summary>
    /// <param name="instructions">The body.</param>
    /// <param name="depths">The evaluation stack depth before each instruction.</param>
    /// <param name="start">The index of the first instruction of the range.</param>
    /// <param name="end">The index just after the last one.</param>
    /// <param name="code">What the syntax tree says about the statement.</param>
    /// <param name="reason">Why there is no index; null when there is one.</param>
    /// <returns>The index, or null when the instructions do not settle it.</returns>
    public static int? Find(Collection<Instruction> instructions, ImmutableArray<int> depths, int start, int end, PrintedCode code, out string? reason)
    {
        reason = _woven;

        // Values on the stack at the start belong to an expression begun earlier: what consumes them is the previous statement's tail.
        var first = start;
        while (first < end && depths[first] != 0)
        {
            // Unless this statement put them there itself: then its start lies before the range.
            if (code.Offsets.Contains(instructions[first].Offset)
                || (code.HasInnerBranches && instructions[first].OpCode.FlowControl is FlowControl.Cond_Branch))
            {
                return null;
            }

            first++;
        }

        if (code.Offsets.Count > 0)
        {
            var own = first;
            while (own < end && !code.Offsets.Contains(instructions[own].Offset))
            {
                own++;
            }

            if (own == end)
            {
                return null;
            }

            // The record can miss the first loads of a statement ("x.y -= z" loads x twice): go back to where the stack was empty.
            var recorded = own;
            while (depths[own] != 0)
            {
                own--;
            }

            // Going back can end in one arm of a conditional of the statement before, whose value stays on the stack: the other arm joins
            // behind that instruction.
            if (IsJumpedIntoFromOutside(instructions, own, recorded))
            {
                reason = _aroundEmptyStack;

                return null;
            }

            if (!CanSkip(instructions, first, own, code.HasInnerBranches))
            {
                return null;
            }

            first = own;
        }

        // The decompiler also merges the jump before a statement into the statement's own range.
        var entry = first;
        var exits = 0;
        for (; entry < end && IsExit(instructions[entry]); entry++)
        {
            exits += instructions[entry].OpCode.Code is Code.Nop ? 0 : 1;
        }

        // Nothing but jumps: the statement is a jump itself. With more than one, which is its own is unknown.
        int? found = entry < end
            ? depths[entry] == 0 && !code.IsJump ? entry : null
            : first < end && exits <= 1 ? first : null;
        reason = found is null ? _woven : null;

        // With nothing recorded there is no telling where the statement's own code is in the range. The "in" of a "foreach" also takes the counter
        // and condition of an array loop nested in it, and the outer "continue" lands behind those.
        if (code.Offsets.Count == 0 && found is { } guessed && IsJumpedIntoFromOutside(instructions, guessed, end - 1))
        {
            reason = _goneAround;

            return null;
        }

        return found;
    }

    /// <summary>
    /// Why a hook injected in front of an instruction would not run right before it on every path. The patch engine points branches at the hook and puts
    /// it in the right exception block when the instruction starts or ends one, but leaves switch tables as they are.
    /// </summary>
    /// <param name="body">The original body.</param>
    /// <param name="entry">The index of the instruction.</param>
    /// <returns>A plain sentence, or null when the hook runs right before the instruction on every path to it.</returns>
    public static string? UnsafeToHook(MethodBody body, int entry)
    {
        var instructions = body.Instructions;
        var existing = instructions[entry];
        if (instructions.Any(i => i.Operand is Instruction[] table && Array.IndexOf(table, existing) >= 0))
        {
            return _switchTarget;
        }

        return null;
    }

    /// <summary>
    /// Whether a jump from outside [<paramref name="from"/>, <paramref name="to"/>] lands after <paramref name="from"/> in it.
    /// </summary>
    private static bool IsJumpedIntoFromOutside(Collection<Instruction> instructions, int from, int to)
    {
        var first = instructions[from].Offset;
        var last = instructions[to].Offset;
        bool Lands(Instruction target) => target.Offset > first && target.Offset <= last;

        return instructions.Any(i => (i.Offset < first || i.Offset > last) && i.Operand switch
        {
            Instruction target => Lands(target),
            Instruction[] table => table.Any(Lands),
            _ => false
        });
    }

    /// <summary>
    /// Whether [<paramref name="from"/>, <paramref name="to"/>) is certainly other code: jumps only, or code that ends in one, so that a new path
    /// starts after it. A conditional jump proves nothing when the statement has conditional evaluation of its own.
    /// </summary>
    private static bool CanSkip(Collection<Instruction> instructions, int from, int to, bool hasInnerBranches)
    {
        var jumpsOnly = true;
        var conditional = false;
        for (var i = from; i < to; i++)
        {
            jumpsOnly &= IsExit(instructions[i]);
            conditional |= instructions[i].OpCode.FlowControl is FlowControl.Cond_Branch;
        }

        return jumpsOnly
            || (instructions[to - 1].OpCode.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Return or FlowControl.Throw
                && !(conditional && hasInnerBranches));
    }

    /// <summary>
    /// Whether an instruction only leaves: a jump, a return, a throw, the end of a block, or nothing at all.
    /// </summary>
    public static bool IsExit(Instruction instruction) =>
        instruction.OpCode.Code is Code.Nop or Code.Ret or Code.Leave or Code.Leave_S or Code.Br or Code.Br_S or Code.Throw or Code.Endfinally;
}
