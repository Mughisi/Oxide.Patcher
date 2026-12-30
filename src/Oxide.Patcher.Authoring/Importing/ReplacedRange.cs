using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Patching.Weaving;

namespace Oxide.Patcher.Authoring.Importing;

/// <summary>
/// The instructions of a game method that a snippet replaces, and whether they can be taken out as a whole.
/// </summary>
/// <remarks>
/// A range can go when nothing else needs a part of it: control enters it only at its first instruction, no value is on the evaluation stack where it
/// starts, ends or is left by a jump, and each protected block is wholly inside it, around it or apart from it.
/// </remarks>
internal sealed class ReplacedRange
{
    private readonly ILWeaver _weaver;
    private readonly int _start;
    private readonly int _end;
    private readonly Dictionary<Instruction, int> _positions = [];

    /// <summary>
    /// Examines a range. The weaver is not changed.
    /// </summary>
    /// <param name="weaver">The method's weaver.</param>
    /// <param name="method">The game method.</param>
    /// <param name="start">The position of the first instruction.</param>
    /// <param name="count">The number of instructions.</param>
    public ReplacedRange(ILWeaver weaver, MethodDefinition method, int start, int count)
    {
        _weaver = weaver;
        _start = start;
        if (start < 0 || start >= weaver.Instructions.Count || count <= 0 || count > weaver.Instructions.Count - start)
        {
            Problem = count <= 0
                ? $"The code has to replace at least one instruction, not {count}."
                : $"The method does not have {count} instruction(s) from instruction {start} on to replace; it has {weaver.Instructions.Count}.";

            return;
        }

        _end = start + count;
        for (var i = 0; i < weaver.Instructions.Count; i++)
        {
            _positions.TryAdd(weaver.Instructions[i], i);
        }

        Instructions = weaver.Instructions.GetRange(start, count);
        Next = _end < weaver.Instructions.Count ? weaver.Instructions[_end] : null;
        Problem = CheckPrefixes() ?? CheckEarlierHooks() ?? CheckConstructor(method) ?? CheckBlocks() ?? CheckStack(method) ?? CheckJumps();
    }

    private enum BlockKind
    {
        Try,
        Filter,
        Handler
    }

    /// <summary>
    /// Why the range cannot be replaced, whatever the code is, or null; with a problem the rest has no meaning.
    /// </summary>
    public string? Problem { get; }

    /// <summary>
    /// The position of the first instruction.
    /// </summary>
    public int Start => _start;

    /// <summary>
    /// The instructions, in order.
    /// </summary>
    public List<Instruction> Instructions { get; } = [];

    /// <summary>
    /// The protected blocks that lie wholly inside the range.
    /// </summary>
    public List<ExceptionHandler> Handlers { get; } = [];

    /// <summary>
    /// The instruction behind the range, or null when the range reaches the end of the method.
    /// </summary>
    public Instruction? Next { get; }

    /// <summary>
    /// Why code in place of the range cannot carry on with the instruction behind it, or null when it can. The end of the method is not looked at.
    /// </summary>
    /// <remarks>
    /// Control may not run over the edge of a protected block, except into a <c>try</c>. The range itself must be able to go on there too: behind a jump,
    /// a return or a throw stands other code, such as the next case of a switch or an <c>else</c>. A range that ends with a jump to another place counts as
    /// one that does not go on.
    /// </remarks>
    public string? RefuseGoingOn()
    {
        if (Next is null)
        {
            return null;
        }

        var crosses = _weaver.ExceptionHandlers.Except(Handlers).SelectMany(Blocks).Any(block =>
            IsIn(block, _start) != IsIn(block, _end) && !(block.Kind is BlockKind.Try && block.Start == _end));

        if (crosses)
        {
            return $"The replaced instructions ({this}) take in the end of a try, catch, filter or finally block, and the code can go on past it. "
                + "Leave the last instruction of the block out, or let the code return or throw on every path.";
        }

        var jumpsAway = Instructions[^1] is { OpCode.Code: Code.Br or Code.Br_S or Code.Leave or Code.Leave_S, Operand: Instruction target }
            && target != Next && !(_positions.TryGetValue(target, out var at) && Contains(at));
        var goesOn = new MethodFlow(_weaver.Instructions, _weaver.ExceptionHandlers).Reach(_start, position => !Contains(position)).Contains(_end);

        return jumpsAway || !goesOn
            ? $"The replaced instructions ({this}) end with a jump, a return or a throw, and the code can go on into what stands behind them, which is other code. "
                + "Replace the whole statement, leave the jump out, or let the code return or throw on every path."
            : null;
    }

    private static bool IsIn((BlockKind Kind, int Start, int End) block, int position) => position >= block.Start && position < block.End;

    private bool Contains(int position) => position >= _start && position < _end;

    /// <summary>
    /// The positions, for a message.
    /// </summary>
    public override string ToString() => _end - _start == 1 ? $"{_start}" : $"{_start} to {_end - 1}";

    private string? CheckPrefixes()
    {
        if (_start > 0 && _weaver.Instructions[_start - 1] is { OpCode.OpCodeType: OpCodeType.Prefix } before)
        {
            return $"The code cannot replace the instructions from {_start} on: the first belongs to the {before.OpCode.Name} before it.";
        }

        return Instructions[^1] is { OpCode.OpCodeType: OpCodeType.Prefix } last
            ? $"The replaced instructions ({this}) end with a {last.OpCode.Name}, which belongs to the instruction behind it."
            : null;
    }

    /// <summary>
    /// Checks that the range is a piece of the game's own code as it was: an earlier hook put nothing into it and took nothing out of it.
    /// </summary>
    private string? CheckEarlierHooks()
    {
        var original = _weaver.OriginalInstructions;
        var first = original.TakeWhile(instruction => instruction != Instructions[0]).Count();

        return Instructions.Where((instruction, i) => first + i >= original.Count || original[first + i] != instruction).Any()
            ? $"The replaced instructions ({this}) hold the code of an earlier hook, or that hook took some of them out. Replace other code, or put this hook in front of the earlier one."
            : null;
    }

    private string? CheckConstructor(MethodDefinition method) =>
        SnippetPlace.ConstructorCall(_weaver, method) is >= 0 and var call && Contains(call)
            ? $"The code cannot replace instruction {call}: it is the call to the constructor of the base type (or another one of the same type), which every constructor needs."
            : null;

    /// <summary>
    /// Finds the protected blocks inside the range.
    /// </summary>
    private string? CheckBlocks()
    {
        foreach (var handler in _weaver.ExceptionHandlers)
        {
            var blocks = Blocks(handler);
            if (blocks.TrueForAll(block => block.Start >= _start && block.End <= _end))
            {
                Handlers.Add(handler);
            }
            else if (blocks.Exists(block => block.Start < _end && block.End > _start && !(block.Start <= _start && block.End >= _end)))
            {
                return $"The replaced instructions ({this}) take in only a part of a try, catch, filter or finally block. Replace the whole statement, with all its handlers, or only code inside one block.";
            }
        }

        return null;
    }

    private string? CheckStack(MethodDefinition method)
    {
        var depths = StackDepths.Of(method, _weaver.Instructions, _weaver.ExceptionHandlers);
        if (depths[_start] > 0)
        {
            return $"The code cannot replace the instructions from {_start} on: the game's code is in the middle of a statement there and still holds a value.";
        }

        var choices = new ChoiceParts(_weaver.Instructions, _positions, depths);
        if (choices.Contains(_start))
        {
            return $"The code cannot replace the instructions from {_start} on: they begin in the middle of a statement, in one part of a choice between values.";
        }

        // A handler starts with the exception on the stack; what stands in front of it leaves no value there.
        var needsValue = Next is not null && depths[_end] > 0 && !_weaver.ExceptionHandlers.Exists(handler => handler.HandlerStart == Next || handler.FilterStart == Next);

        // A jump out with a value on the stack is a part of an expression, such as the first half of "a ? b : c".
        return needsValue || (Next is not null && depths[_end] == 0 && choices.Contains(_end)) || Instructions.SelectMany(Targets).Any(target => _positions.TryGetValue(target, out var at) && !Contains(at) && depths[at] > 0)
            ? $"The replaced instructions ({this}) end in the middle of a statement: the code behind them belongs to the same expression."
            : null;
    }

    private string? CheckJumps()
    {
        for (var i = 0; i < _weaver.Instructions.Count; i++)
        {
            if (!Contains(i) && Targets(_weaver.Instructions[i]).FirstOrDefault(target => _positions.TryGetValue(target, out var at) && at > _start && at < _end) is { } middle)
            {
                return $"The replaced instructions ({this}) cannot be taken out: instruction {i} jumps into the middle of them, to instruction {_positions[middle]}.";
            }
        }

        return null;
    }

    private static IEnumerable<Instruction> Targets(Instruction instruction) => instruction.Operand switch
    {
        Instruction target => [target],
        Instruction[] table => table,
        _ => []
    };

    /// <summary>
    /// The blocks of a handler as positions; each end is exclusive.
    /// </summary>
    private List<(BlockKind Kind, int Start, int End)> Blocks(ExceptionHandler handler)
    {
        int At(Instruction? edge) => edge is null ? _weaver.Instructions.Count : _positions.GetValueOrDefault(edge, -1);
        var blocks = new List<(BlockKind Kind, int Start, int End)>
        {
            (BlockKind.Try, At(handler.TryStart), At(handler.TryEnd)),
            (BlockKind.Handler, At(handler.HandlerStart), At(handler.HandlerEnd))
        };
        if (handler.FilterStart is not null)
        {
            blocks.Add((BlockKind.Filter, At(handler.FilterStart), At(handler.HandlerStart)));
        }

        return blocks;
    }
}
