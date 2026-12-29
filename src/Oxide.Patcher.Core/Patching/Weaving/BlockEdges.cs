using Mono.Cecil.Cil;

namespace Oxide.Patcher.Patching.Weaving;

/// <summary>
/// Puts code that was inserted in front of an instruction into the right exception blocks when that instruction starts or ends some.
/// <para>
/// The legacy placement leaves every block edge at the instruction (only the end of a <c>finally</c> block moves, see <see cref="ILWeaver"/>). The edges are moved
/// in front of the inserted code, one at a time, only when that placement breaks a rule of ECMA-335 or a <c>leave</c> back to the start of a <c>try</c> block would
/// run its <c>finally</c>. When nothing helps the legacy placement stays, and <see cref="Placement"/> says what is wrong with it.
/// </para>
/// </summary>
internal static class BlockEdges
{
    /// <summary>
    /// How inserted code ended up at the edge of a block.
    /// </summary>
    public enum Placement
    {
        /// <summary>
        /// In the right blocks, or not at an edge.
        /// </summary>
        Sound,

        /// <summary>
        /// Nothing reaches the code: it stands in front of a handler or filter, which the runtime enters behind it.
        /// </summary>
        NeverRuns,

        /// <summary>
        /// The method runs, but a jump back to the start of a <c>try</c> block still runs its <c>finally</c> block on the way.
        /// </summary>
        RunsFinallyEarly,

        /// <summary>
        /// Control crosses the edge of a block where .NET does not allow it.
        /// </summary>
        Broken
    }

    private enum BlockKind
    {
        Try,
        Filter,
        Handler
    }

    /// <summary>
    /// One block of a handler as positions; the end is exclusive.
    /// </summary>
    private readonly record struct Block(ExceptionHandler Handler, BlockKind Kind, int Start, int End)
    {
        /// <summary>
        /// Whether control may only leave the block through its own last instruction.
        /// </summary>
        public bool IsClosed => Kind == BlockKind.Filter || (Kind == BlockKind.Handler && Handler.HandlerType is ExceptionHandlerType.Finally or ExceptionHandlerType.Fault);

        /// <summary>
        /// Whether a <c>leave</c> out of the block runs its handler: a <c>finally</c> block, but not a fault block, which only an exception runs.
        /// </summary>
        public bool RunsHandlerOnLeave => Kind == BlockKind.Try && Handler.HandlerType == ExceptionHandlerType.Finally;

        public bool Contains(int position) => position >= Start && position < End;
    }

    /// <summary>
    /// The instructions that jump to <paramref name="target"/> with a branch or a <c>leave</c> (not a switch).
    /// </summary>
    /// <param name="weaver">The method's weaver, before the hook changed it.</param>
    /// <param name="target">The instruction the hook will be injected in front of.</param>
    public static HashSet<Instruction> JumpsTo(ILWeaver weaver, Instruction target) =>
        weaver.ExceptionHandlers.Count == 0 ? [] : [.. weaver.Instructions.Where(i => ReferenceEquals(i.Operand, target))];

    /// <summary>
    /// Moves the block edges at <paramref name="existing"/> as far as the inserted code needs it. Call it when every jump has its final target.
    /// </summary>
    /// <param name="weaver">The method's weaver, its pointer just after the inserted code.</param>
    /// <param name="existing">The instruction the code was inserted in front of.</param>
    /// <param name="firstInjected">The first inserted instruction.</param>
    /// <param name="jumps">What jumped to <paramref name="existing"/> before (<see cref="JumpsTo"/>).</param>
    /// <returns>Where the code ended up.</returns>
    public static Placement Settle(ILWeaver weaver, Instruction existing, Instruction firstInjected, HashSet<Instruction> jumps)
    {
        if (!IsEdge(weaver, existing))
        {
            return Placement.Sound;
        }

        var last = weaver.Pointer;
        var first = weaver.Instructions.IndexOf(firstInjected);
        if (first < 0 || first >= last || last >= weaver.Instructions.Count || weaver.Instructions[last] != existing)
        {
            return Placement.Sound;
        }

        var positions = new Dictionary<Instruction, int>(weaver.Instructions.Count);
        for (var i = 0; i < weaver.Instructions.Count; i++)
        {
            positions.TryAdd(weaver.Instructions[i], i);
        }

        var flow = Flow(weaver, positions, first, last);
        Placement Check() => Judge(weaver, positions, flow, first, last, jumps);
        var placement = Check();
        if (placement != Placement.Sound && !TryMove(weaver, positions, existing, firstInjected, () => Check() == Placement.Sound))
        {
            return placement;
        }

        var isSkipped = weaver.ExceptionHandlers.Any(h => h.HandlerStart == existing || h.FilterStart == existing)
            && !flow.Any(f => f.To >= first && f.To < last && (f.From < first || f.From >= last));

        return isSkipped ? Placement.NeverRuns : Placement.Sound;
    }

    private static bool IsEdge(ILWeaver weaver, Instruction instruction) =>
        weaver.ExceptionHandlers.Any(h => h.TryStart == instruction || h.TryEnd == instruction || h.FilterStart == instruction || h.HandlerStart == instruction || h.HandlerEnd == instruction);

    /// <summary>
    /// Moves the edges until the code is in the right blocks; puts them back and returns false when that never happens.
    /// </summary>
    private static bool TryMove(ILWeaver weaver, Dictionary<Instruction, int> positions, Instruction existing, Instruction firstInjected, Func<bool> isSound)
    {
        var at = positions[existing];
        var blocks = Blocks(weaver, positions);

        // Clauses of one try share its range, so its edge moves for all of them together.
        var steps = blocks.Where(b => b.End == at).GroupBy(b => b.Start).OrderByDescending(g => g.Key).Select(g => (Ends: true, Blocks: g.ToList()))
            .Concat(blocks.Where(b => b.Start == at).GroupBy(b => b.End).OrderByDescending(g => g.Key).Select(g => (Ends: false, Blocks: g.ToList())))
            .ToList();
        var saved = weaver.ExceptionHandlers.Select(h => (Handler: h, h.TryStart, h.TryEnd, h.FilterStart, h.HandlerStart, h.HandlerEnd)).ToList();
        foreach (var (ends, moved) in steps)
        {
            foreach (var block in moved)
            {
                MoveEdge(block, ends, firstInjected);
            }

            if (isSound())
            {
                return true;
            }
        }

        foreach (var (handler, tryStart, tryEnd, filterStart, handlerStart, handlerEnd) in saved)
        {
            handler.TryStart = tryStart;
            handler.TryEnd = tryEnd;
            handler.FilterStart = filterStart;
            handler.HandlerStart = handlerStart;
            handler.HandlerEnd = handlerEnd;
        }

        return false;
    }

    private static void MoveEdge(Block block, bool end, Instruction to)
    {
        switch (block.Kind)
        {
            case BlockKind.Try when end:
                block.Handler.TryEnd = to;
                break;
            case BlockKind.Try:
                block.Handler.TryStart = to;
                break;
            case BlockKind.Filter when !end:
                block.Handler.FilterStart = to;
                break;
            case BlockKind.Handler when end:
                block.Handler.HandlerEnd = to;
                break;
            default: // the end of a filter is the start of its handler
                block.Handler.HandlerStart = to;
                break;
        }
    }

    private static List<Block> Blocks(ILWeaver weaver, Dictionary<Instruction, int> positions)
    {
        int At(Instruction? instruction) => instruction is null ? weaver.Instructions.Count : positions.GetValueOrDefault(instruction, -1);
        var blocks = new List<Block>();
        foreach (var handler in weaver.ExceptionHandlers)
        {
            blocks.Add(new Block(handler, BlockKind.Try, At(handler.TryStart), At(handler.TryEnd)));
            blocks.Add(new Block(handler, BlockKind.Handler, At(handler.HandlerStart), At(handler.HandlerEnd)));
            if (handler.FilterStart is not null)
            {
                blocks.Add(new Block(handler, BlockKind.Filter, At(handler.FilterStart), At(handler.HandlerStart)));
            }
        }

        return blocks;
    }

    /// <summary>
    /// Every way control goes from, into or just past the inserted code [<paramref name="first"/>, <paramref name="last"/>). A return is none: it is moved
    /// out of the blocks later (<see cref="ProtectedRegions"/>).
    /// </summary>
    private static List<(int From, int To)> Flow(ILWeaver weaver, Dictionary<Instruction, int> positions, int first, int last)
    {
        var flow = new List<(int From, int To)>();
        void Add(int from, int to)
        {
            if ((from >= first && from < last) || (to >= first && to <= last))
            {
                flow.Add((from, to));
            }
        }

        for (var i = 0; i < weaver.Instructions.Count; i++)
        {
            var instruction = weaver.Instructions[i];
            switch (instruction.Operand)
            {
                case Instruction target when positions.TryGetValue(target, out var to):
                    Add(i, to);
                    break;
                case Instruction[] table:
                    foreach (var target in table)
                    {
                        if (positions.TryGetValue(target, out var entry))
                        {
                            Add(i, entry);
                        }
                    }

                    break;
            }

            if (instruction.OpCode.FlowControl is not (FlowControl.Branch or FlowControl.Return or FlowControl.Throw) && instruction.OpCode.Code is not Code.Jmp)
            {
                Add(i, i + 1);
            }
        }

        return flow;
    }

    /// <summary>
    /// What is wrong with the placement, if anything; never <see cref="Placement.NeverRuns"/>.
    /// </summary>
    private static Placement Judge(ILWeaver weaver, Dictionary<Instruction, int> positions, List<(int From, int To)> flow, int first, int last, HashSet<Instruction> jumps)
    {
        var blocks = Blocks(weaver, positions);
        var goesOn = flow.Exists(f => f.From >= first && f.From < last && f.To == last);
        var placement = Placement.Sound;
        foreach (var (from, to) in flow)
        {
            var source = weaver.Instructions[from];
            var leaves = source.OpCode.Code is Code.Leave or Code.Leave_S;
            foreach (var block in blocks)
            {
                var inside = block.Contains(from);
                if (inside == block.Contains(to))
                {
                    continue;
                }

                // Out of a block: only with a leave, and not out of a finally, fault or filter. Into it: only a try, at its first instruction, or
                // anywhere with a leave from one of its catch blocks.
                var allowed = inside
                    ? leaves && !block.IsClosed
                    : block.Kind == BlockKind.Try && (to == block.Start || (leaves && blocks.Exists(b => IsCatchOf(b, block, blocks) && b.Contains(from))));
                if (!allowed)
                {
                    return Placement.Broken;
                }

                // The jump stayed in the try block until it was pointed at the inserted code. When that never goes on into the block, no code of the
                // block runs, and neither does this jump.
                if (goesOn && inside && block.RunsHandlerOnLeave && block.Start == last && to >= first && to < last && jumps.Contains(source))
                {
                    placement = Placement.RunsFinallyEarly;
                }
            }
        }

        return placement;
    }

    private static bool IsCatchOf(Block block, Block tryBlock, List<Block> blocks) =>
        block.Kind == BlockKind.Handler && !block.IsClosed
        && blocks.Exists(b => b.Kind == BlockKind.Try && b.Handler == block.Handler && b.Start == tryBlock.Start && b.End == tryBlock.End);
}
