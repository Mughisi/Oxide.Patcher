using System.Collections.Immutable;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Oxide.Patcher.Patching.Weaving;

/// <summary>
/// How many values are on the evaluation stack before each instruction of a body: a statement can only begin where there are none.
/// </summary>
internal static class StackDepths
{
    /// <summary>
    /// Computes the depths in one pass, the way ECMA-335 III.1.7.5 lets a verifier do it.
    /// </summary>
    /// <param name="body">The method body.</param>
    /// <returns>One depth per instruction, in body order.</returns>
    public static ImmutableArray<int> Of(MethodBody body) => Of(body.Method, body.Instructions, body.ExceptionHandlers);

    /// <summary>
    /// Computes the depths for a body that is not written back to its method yet, such as that of an <see cref="ILWeaver"/>.
    /// </summary>
    /// <param name="method">The method.</param>
    /// <param name="instructions">The instructions of the body.</param>
    /// <param name="handlers">The exception handlers of the body.</param>
    /// <returns>One depth per instruction, in body order.</returns>
    public static ImmutableArray<int> Of(MethodDefinition method, ICollection<Instruction> instructions, IEnumerable<ExceptionHandler> handlers)
    {
        var atTarget = new Dictionary<Instruction, int>();
        foreach (var handler in handlers)
        {
            if (handler.TryStart is not null)
            {
                atTarget[handler.TryStart] = 0;
            }

            if (handler.FilterStart is not null)
            {
                atTarget[handler.FilterStart] = 1;
            }

            if (handler.HandlerStart is not null)
            {
                atTarget[handler.HandlerStart] = handler.HandlerType is ExceptionHandlerType.Catch or ExceptionHandlerType.Filter ? 1 : 0;
            }
        }

        var result = ImmutableArray.CreateBuilder<int>(instructions.Count);
        var depth = 0;
        foreach (var instruction in instructions)
        {
            if (atTarget.TryGetValue(instruction, out var known))
            {
                depth = known;
            }

            result.Add(depth);
            depth = instruction.OpCode.StackBehaviourPop is StackBehaviour.PopAll ? 0 : depth - Popped(instruction, method) + Pushed(instruction);
            switch (instruction.Operand)
            {
                case Instruction target:
                    atTarget.TryAdd(target, depth);
                    break;
                case Instruction[] targets:
                    foreach (var target in targets)
                    {
                        atTarget.TryAdd(target, depth);
                    }

                    break;
            }

            if (instruction.OpCode.FlowControl is FlowControl.Branch or FlowControl.Return or FlowControl.Throw)
            {
                depth = 0;
            }
        }

        return result.MoveToImmutable();
    }

    /// <summary>
    /// How many values an instruction takes from the stack; for one that empties it, such as <c>leave</c>, 0.
    /// </summary>
    /// <param name="instruction">The instruction.</param>
    /// <param name="method">The method it is in.</param>
    internal static int Popped(Instruction instruction, MethodDefinition method)
    {
        switch (instruction.OpCode.StackBehaviourPop)
        {
            case StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref:
                return 1;
            case StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi or StackBehaviour.Popi_popi8 or StackBehaviour.Popi_popr4
                or StackBehaviour.Popi_popr8 or StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi:
                return 2;
            case StackBehaviour.Popi_popi_popi or StackBehaviour.Popref_popi_popi or StackBehaviour.Popref_popi_popi8 or StackBehaviour.Popref_popi_popr4
                or StackBehaviour.Popref_popi_popr8 or StackBehaviour.Popref_popi_popref:
                return 3;
            case StackBehaviour.Varpop when instruction.OpCode.Code is Code.Ret:
                return method.ReturnType.MetadataType is MetadataType.Void ? 0 : 1;
            case StackBehaviour.Varpop when instruction.Operand is IMethodSignature signature:
                var takesThis = signature.HasThis && !signature.ExplicitThis && instruction.OpCode.Code is not Code.Newobj;

                return signature.Parameters.Count + (takesThis ? 1 : 0) + (instruction.OpCode.Code is Code.Calli ? 1 : 0);
            default:
                return 0;
        }
    }

    private static int Pushed(Instruction instruction) => instruction.OpCode.StackBehaviourPush switch
    {
        StackBehaviour.Push0 => 0,
        StackBehaviour.Push1_push1 => 2,
        StackBehaviour.Varpush => instruction.Operand is IMethodSignature { ReturnType: var type } && !IsVoid(type) ? 1 : 0,
        _ => 1
    };

    private static bool IsVoid(TypeReference type) => type switch
    {
        IModifierType modified => IsVoid(modified.ElementType),
        _ => type.MetadataType is MetadataType.Void
    };
}
