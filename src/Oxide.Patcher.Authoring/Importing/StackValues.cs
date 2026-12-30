using System.Collections.Immutable;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Patching.Weaving;

namespace Oxide.Patcher.Authoring.Importing;

/// <summary>
/// Which instruction takes a value from the evaluation stack of a piece of code that starts with an empty one.
/// </summary>
internal sealed class StackValues
{
    private readonly MethodDefinition _method;
    private readonly IList<Instruction> _instructions;
    private readonly ImmutableArray<int> _depths;
    private readonly List<(int From, int To)> _jumps = [];

    /// <summary>
    /// Examines code.
    /// </summary>
    /// <param name="method">The method the code is or will be in.</param>
    /// <param name="instructions">The instructions.</param>
    /// <param name="handlers">The exception handlers.</param>
    public StackValues(MethodDefinition method, IList<Instruction> instructions, IEnumerable<ExceptionHandler> handlers)
    {
        _method = method;
        _instructions = instructions;
        _depths = StackDepths.Of(method, instructions, handlers);
        var positions = new Dictionary<Instruction, int>();
        for (var i = 0; i < instructions.Count; i++)
        {
            positions.TryAdd(instructions[i], i);
        }

        for (var i = 0; i < instructions.Count; i++)
        {
            Instruction[] targets = instructions[i].Operand switch
            {
                Instruction target => [target],
                Instruction[] table => table,
                _ => []
            };
            _jumps.AddRange(targets.Where(positions.ContainsKey).Select(target => (i, positions[target])));
        }
    }

    /// <summary>
    /// How many values are on the stack before an instruction.
    /// </summary>
    public int Depth(int position) => _depths[position];

    /// <summary>
    /// Finds the instruction that takes the value at a height of the stack, along the way control takes.
    /// </summary>
    /// <param name="from">The position of the instruction that put the value there.</param>
    /// <param name="height">The number of values under it.</param>
    /// <returns>
    /// The position of the instruction, the number of values it takes from above this one, and whether it always gets this value, which it does not where
    /// a jump from elsewhere comes in between. Null when the search does not find one.
    /// </returns>
    public (int User, int Above, bool IsCertain)? Find(int from, int height)
    {
        var user = Next(from);
        while (user < _instructions.Count && !(_depths[user] > height && _depths[user] - StackDepths.Popped(_instructions[user], _method) <= height))
        {
            user = Next(user);
        }

        if (user >= _instructions.Count)
        {
            return null;
        }

        var isCertain = !_jumps.Exists(jump => jump.To > from && jump.To <= user && (jump.From < from || jump.From > user));

        return (user, _depths[user] - 1 - height, isCertain);
    }

    /// <summary>
    /// The position that follows. Behind a jump that is always taken stands another way, such as the other half of a choice; a jump back ends the search.
    /// </summary>
    private int Next(int position)
    {
        if (_instructions[position].OpCode.Code is not (Code.Br or Code.Br_S))
        {
            return position + 1;
        }

        var target = _jumps.Find(jump => jump.From == position).To;

        return target > position ? target : _instructions.Count;
    }
}
