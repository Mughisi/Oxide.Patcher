using Mono.Cecil.Cil;
using Oxide.Patcher.Patching.Weaving;

namespace Oxide.Patcher.Authoring.Importing;

/// <summary>
/// Finds the locals of a snippet that have to be cleared where the snippet starts.
/// </summary>
/// <remarks>
/// A method clears its locals once, when it is called. In a method of its own the snippet starts with cleared locals each time; inside a loop of the
/// game method a local would keep the value of the previous pass.
/// </remarks>
internal static class SnippetLocals
{
    private enum Use
    {
        None,
        Read,
        Set
    }

    /// <summary>
    /// Whether one call of the method can reach an instruction more than once. It says yes too often rather than too seldom.
    /// </summary>
    /// <param name="weaver">The method's weaver.</param>
    /// <param name="position">The position of the instruction.</param>
    public static bool CanRunAgain(ILWeaver weaver, int position)
    {
        // Whatever comes back to a place passes a jump from there or behind it to there or in front of it.
        var positions = new Dictionary<Instruction, int>(weaver.Instructions.Count);
        for (var i = 0; i < weaver.Instructions.Count; i++)
        {
            positions.TryAdd(weaver.Instructions[i], i);
        }

        bool IsUpTo(Instruction? instruction) => instruction is not null && positions.TryGetValue(instruction, out var at) && at <= position;

        return weaver.Instructions.Skip(position).Any(instruction => instruction.Operand switch
            {
                Instruction target => IsUpTo(target),
                Instruction[] table => table.Any(IsUpTo),
                _ => false
            })
            || weaver.ExceptionHandlers.Any(handler => (IsUpTo(handler.HandlerStart) || IsUpTo(handler.FilterStart)) && !IsUpTo(handler.TryEnd));
    }

    /// <summary>
    /// The locals whose value may be used before the code has set it, by their number.
    /// </summary>
    /// <param name="body">The compiled snippet.</param>
    public static List<VariableDefinition> UsedBeforeSet(MethodBody body) =>
        [.. body.Variables.Where(variable => !variable.VariableType.IsByReference && IsUsedBeforeSet(body, variable))];

    /// <summary>
    /// The number of the local an instruction uses, or null.
    /// </summary>
    public static int? IndexOf(Instruction instruction) => instruction.OpCode.Code switch
    {
        Code.Ldloc_0 or Code.Stloc_0 => 0,
        Code.Ldloc_1 or Code.Stloc_1 => 1,
        Code.Ldloc_2 or Code.Stloc_2 => 2,
        Code.Ldloc_3 or Code.Stloc_3 => 3,
        _ => (instruction.Operand as VariableDefinition)?.Index
    };

    public static bool IsStore(Instruction instruction) =>
        instruction.OpCode.Code is Code.Stloc or Code.Stloc_S or Code.Stloc_0 or Code.Stloc_1 or Code.Stloc_2 or Code.Stloc_3;

    public static bool IsAddress(Instruction instruction) => instruction.OpCode.Code is Code.Ldloca or Code.Ldloca_S;

    /// <summary>
    /// Follows every way through the code until it sets the local.
    /// </summary>
    private static bool IsUsedBeforeSet(MethodBody body, VariableDefinition variable)
    {
        var visited = new HashSet<Instruction>();
        var pending = new Stack<Instruction>([body.Instructions[0]]);
        while (pending.TryPop(out var instruction))
        {
            if (!visited.Add(instruction))
            {
                continue;
            }

            // Any instruction of a try block can end in its handlers, before it has set anything.
            foreach (var handler in body.ExceptionHandlers.Where(h => instruction.Offset >= h.TryStart.Offset && instruction.Offset < h.TryEnd.Offset))
            {
                pending.Push(handler.HandlerStart);
                if (handler.FilterStart is not null)
                {
                    pending.Push(handler.FilterStart);
                }
            }

            switch (UseOf(instruction, variable))
            {
                case Use.Read:
                    return true;
                case Use.Set:
                    continue;
            }

            switch (instruction.Operand)
            {
                case Instruction target:
                    pending.Push(target);
                    break;
                case Instruction[] table:
                    Array.ForEach(table, pending.Push);
                    break;
            }

            if (instruction.OpCode.FlowControl is not (FlowControl.Branch or FlowControl.Return or FlowControl.Throw) && instruction.Next is not null)
            {
                pending.Push(instruction.Next);
            }
        }

        return false;
    }

    private static Use UseOf(Instruction instruction, VariableDefinition variable)
    {
        if (IndexOf(instruction) != variable.Index)
        {
            return Use.None;
        }

        // An address is only known to set the local when the next instruction clears it.
        return IsStore(instruction) || (IsAddress(instruction) && instruction.Next?.OpCode.Code is Code.Initobj) ? Use.Set : Use.Read;
    }
}
