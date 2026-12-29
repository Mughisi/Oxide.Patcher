using System.Collections.Immutable;
using Mono.Cecil.Cil;

namespace Oxide.Patcher.Decompile.Models;

/// <summary>
/// Finds the instruction after a statement's own code, where a hook "after the statement" goes. There is an answer only where such a hook runs once each time the
/// statement completes and never otherwise.
/// </summary>
internal sealed class StatementExit
{
    private const string _not = "A hook cannot go after this line: ";
    private const string _unknown = _not + "where its code ends cannot be told.";
    private const string _branches = _not + "its code does not always run on into the next instruction.";
    private const string _reached = _not + "other code jumps to the next instruction, so the hook would also run when this line did not.";

    private readonly MethodBody _body;
    private readonly ImmutableArray<int> _depths;

    // Every way the body can jump or unwind from one instruction to another, as indexes.
    private readonly List<(int From, int To)> _jumps = [];

    public StatementExit(MethodBody body, ImmutableArray<int> depths)
    {
        _body = body;
        _depths = depths;
        var indexes = new Dictionary<Instruction, int>(body.Instructions.Count);
        for (var i = 0; i < body.Instructions.Count; i++)
        {
            indexes[body.Instructions[i]] = i;
        }

        for (var i = 0; i < body.Instructions.Count; i++)
        {
            foreach (var target in TargetsOf(body.Instructions[i]))
            {
                if (indexes.TryGetValue(target, out var to))
                {
                    _jumps.Add((i, to));
                }
            }
        }
    }

    /// <summary>
    /// Finds the instruction after a statement.
    /// </summary>
    /// <param name="entry">The first instruction of the statement's own code.</param>
    /// <param name="own">The byte offsets the syntax tree records on the statement's code.</param>
    /// <param name="next">
    /// The first instruction of the own code of the statement that comes after this one in the IL (the start of its range where that is not known); the number of
    /// instructions for the last one.
    /// </param>
    /// <param name="reason">Why there is no index; null when there is one.</param>
    /// <returns>The index, or null.</returns>
    public int? Find(int entry, HashSet<int> own, int next, out string? reason)
    {
        var instructions = _body.Instructions;
        reason = _unknown;

        // The last instruction the statement is known to own. Jumps and returns behind it may be the code around it.
        var last = -1;
        for (var i = entry; i < instructions.Count; i++)
        {
            if (own.Contains(instructions[i].Offset) && !StatementEntry.IsExit(instructions[i]))
            {
                last = i;
            }
        }

        if (last < 0)
        {
            return null;
        }

        // The statement is over once the stack is empty again: the record can end before the last store or the "pop" of a discarded value.
        var after = last + 1;
        while (after < instructions.Count && _depths[after] != 0)
        {
            after++;
        }

        // Up to the next statement there may be nothing but jumps and returns: other code there may still belong to this one.
        if (after >= instructions.Count || after > next)
        {
            return null;
        }

        for (var i = after; i < next; i++)
        {
            if (!StatementEntry.IsExit(instructions[i]))
            {
                return null;
            }
        }

        var reached = false;
        for (var i = entry; i < after; i++)
        {
            if (instructions[i].OpCode.Code is Code.Ret or Code.Jmp)
            {
                reason = _branches;

                return null;
            }
        }

        foreach (var (from, to) in _jumps)
        {
            var inside = from >= entry && from < after;
            if (inside && (to < entry || to > after))
            {
                reason = _branches;

                return null;
            }

            if (!inside && to > entry && to <= after)
            {
                reason = _reached;

                return null;
            }

            reached |= inside && to == after;
        }

        // The statement gets there: its last instruction runs on, or it jumps there.
        if (!reached && instructions[after - 1].OpCode.FlowControl is FlowControl.Branch or FlowControl.Return or FlowControl.Throw)
        {
            reason = _branches;

            return null;
        }

        foreach (var handler in _body.ExceptionHandlers)
        {
            // A handler or filter is entered by an exception; a block that begins or ends within the statement's code is not the shape of one statement.
            if (IsAt(handler.HandlerStart) || IsAt(handler.FilterStart))
            {
                reason = _reached;

                return null;
            }

            if (IsWithin(handler.TryStart) || IsWithin(handler.TryEnd) || IsWithin(handler.HandlerStart) || IsWithin(handler.HandlerEnd) || IsWithin(handler.FilterStart))
            {
                return null;
            }
        }

        if (StatementEntry.UnsafeToHook(_body, after) is not null)
        {
            reason = _reached;

            return null;
        }

        reason = null;

        return after;

        bool IsAt(Instruction? edge) => edge is not null && edge == instructions[after];

        bool IsWithin(Instruction? edge) => edge is not null && edge.Offset > instructions[entry].Offset && edge.Offset < instructions[after].Offset;
    }

    private static Instruction[] TargetsOf(Instruction instruction) => instruction.Operand switch
    {
        Instruction target => [target],
        Instruction[] table => table,
        _ => []
    };
}
