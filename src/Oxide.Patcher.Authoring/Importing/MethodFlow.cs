using Mono.Cecil.Cil;

namespace Oxide.Patcher.Authoring.Importing;

/// <summary>
/// The ways control can take through the instructions of a method, exceptions included.
/// </summary>
internal sealed class MethodFlow
{
    private readonly List<Instruction> _instructions;
    private readonly Func<Instruction, Instruction> _resolve;
    private readonly Dictionary<Instruction, int> _positions = [];
    private readonly List<Block> _blocks;
    private readonly List<(int From, int To)> _leaves = [];

    /// <summary>
    /// Reads the protected blocks of a body.
    /// </summary>
    /// <param name="instructions">The instructions.</param>
    /// <param name="handlers">The exception handlers.</param>
    /// <param name="resolve">Gives the instruction that stands for the target of a jump or the edge of a block; null when each stands for itself.</param>
    public MethodFlow(List<Instruction> instructions, IEnumerable<ExceptionHandler> handlers, Func<Instruction, Instruction>? resolve = null)
    {
        _instructions = instructions;
        _resolve = resolve ?? (instruction => instruction);
        for (var i = 0; i < instructions.Count; i++)
        {
            _positions.TryAdd(instructions[i], i);
        }

        int End(Instruction? edge) => edge is null ? instructions.Count : At(edge);
        _blocks =
        [
            .. handlers.Select(handler => new Block(
                handler.HandlerType,
                At(handler.TryStart),
                End(handler.TryEnd),
                At(handler.FilterStart ?? handler.HandlerStart),
                At(handler.HandlerStart),
                End(handler.HandlerEnd)))
        ];
        for (var i = 0; i < instructions.Count; i++)
        {
            if (instructions[i] is { OpCode.Code: Code.Leave or Code.Leave_S, Operand: Instruction target })
            {
                _leaves.Add((i, At(target)));
            }
        }
    }

    /// <summary>
    /// Every place that can be reached from a place, itself included.
    /// </summary>
    /// <param name="from">The position to start at.</param>
    /// <param name="stops">Whether a way ends at a position. An exception thrown there still leads to the handlers around it.</param>
    /// <param name="goesOnFromStart">Whether the ways go on from the start even when they would end there.</param>
    public HashSet<int> Reach(int from, Func<int, bool> stops, bool goesOnFromStart = false)
    {
        var visited = new HashSet<int>();
        var leaves = new List<(int From, int To)>();
        var pending = new Stack<int>([from]);
        while (pending.Count > 0)
        {
            while (pending.TryPop(out var at))
            {
                if (at < 0 || at >= _instructions.Count || !visited.Add(at))
                {
                    continue;
                }

                foreach (var around in _blocks.Where(around => around.IsInTry(at)))
                {
                    pending.Push(around.Entry);
                }

                if (stops(at) && !(goesOnFromStart && at == from))
                {
                    continue;
                }

                Follow(at, pending, leaves);

                // A way that starts inside a finally block goes on wherever a leave brought it from.
                if (_instructions[at].OpCode.Code is Code.Endfinally && InnermostHandler(at) is { Type: ExceptionHandlerType.Finally } block && from >= block.Start && from < block.End)
                {
                    leaves.AddRange(_leaves.Where(leave => block.IsRunBy(leave.From, leave.To)).Select(leave => (block.Start, leave.To)));
                }
            }

            // A leave arrives only when every finally block on its way can end.
            foreach (var leave in leaves.Where(leave => _blocks.TrueForAll(block => !block.IsRunBy(leave.From, leave.To) || CanEnd(block, visited))).ToList())
            {
                leaves.Remove(leave);
                pending.Push(leave.To);
            }
        }

        return visited;
    }

    private void Follow(int at, Stack<int> pending, List<(int From, int To)> leaves)
    {
        var instruction = _instructions[at];
        switch (instruction.Operand)
        {
            case Instruction target when instruction.OpCode.Code is Code.Leave or Code.Leave_S:
                leaves.Add((at, At(target)));
                break;
            case Instruction target:
                pending.Push(At(target));
                break;
            case Instruction[] table:
                Array.ForEach(table, target => pending.Push(At(target)));
                break;
        }

        // The handler of a filter follows its endfilter.
        if (instruction.OpCode.Code is Code.Endfilter || (instruction.OpCode.FlowControl is not (FlowControl.Branch or FlowControl.Return or FlowControl.Throw) && instruction.OpCode.Code is not Code.Jmp))
        {
            pending.Push(at + 1);
        }
    }

    /// <summary>
    /// Whether an <c>endfinally</c> of a block itself, not of one nested in it, was reached.
    /// </summary>
    private bool CanEnd(Block block, HashSet<int> visited)
    {
        for (var i = block.Start; i < block.End; i++)
        {
            if (visited.Contains(i) && _instructions[i].OpCode.Code is Code.Endfinally && InnermostHandler(i) == block)
            {
                return true;
            }
        }

        return false;
    }

    private Block? InnermostHandler(int position)
    {
        var around = _blocks.Where(block => position >= block.Start && position < block.End).ToList();

        return around.Count == 0 ? null : around.MinBy(block => block.End - block.Start);
    }

    private int At(Instruction instruction) => _positions.GetValueOrDefault(_resolve(instruction), -1);

    /// <summary>
    /// A <c>try</c> block with its handler; the ends are exclusive, and the entry is the start of the filter or else of the handler.
    /// </summary>
    private readonly record struct Block(ExceptionHandlerType Type, int TryStart, int TryEnd, int Entry, int Start, int End)
    {
        public bool IsInTry(int position) => position >= TryStart && position < TryEnd;

        public bool IsRunBy(int from, int to) => Type is ExceptionHandlerType.Finally && IsInTry(from) && !IsInTry(to);
    }
}
