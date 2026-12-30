using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Patching.Weaving;

namespace Oxide.Patcher.Authoring.Importing;

/// <summary>
/// Tells whether a snippet can stand at a place of a game method. What .NET cannot run is refused here, whether or not a verifier would notice it.
/// </summary>
internal static class SnippetPlace
{
    /// <summary>
    /// Why the code cannot go in front of an instruction, or null when it can.
    /// </summary>
    /// <param name="weaver">The method's weaver, without the code.</param>
    /// <param name="method">The game method.</param>
    /// <param name="position">The position of the instruction.</param>
    /// <param name="copy">The code.</param>
    public static string? Refuse(ILWeaver weaver, MethodDefinition method, int position, SnippetCopy copy)
    {
        var returns = copy.Returns;
        foreach (var handler in weaver.ExceptionHandlers)
        {
            if ((returns || copy.Handlers.Count > 0) && handler.FilterStart is not null && IsIn(weaver, position, handler.FilterStart, handler.HandlerStart))
            {
                return "The code cannot return or use a try block (or foreach, using or lock) here: it stands in an exception filter (the condition of catch ... when).";
            }

            if (returns && handler.HandlerType is ExceptionHandlerType.Finally or ExceptionHandlerType.Fault && IsIn(weaver, position, handler.HandlerStart, handler.HandlerEnd))
            {
                return "The code cannot return here: it stands in a finally block, which a return cannot leave.";
            }
        }

        if (returns && position <= ConstructorCall(weaver, method))
        {
            return "The code cannot return here: the constructor has not called the constructor of its base type (or another one of its own type) yet.";
        }

        // Code that only a jump back reaches is taken to start with an empty stack (ECMA-335 III.1.7.5), and a loop body can be such code.
        if ((returns || copy.Handlers.Count > 0 || copy.JumpsBack) && StackDepths.Of(method, weaver.Instructions, weaver.ExceptionHandlers)[position] > 0)
        {
            return "The code cannot return, loop or use a try block (or foreach, using or lock) here: the game's code is in the middle of a statement and still holds a value.";
        }

        return RefuseCopiedParameter(weaver, method, position, copy) ?? RefuseUncreated(weaver, method, position, copy);
    }

    /// <summary>
    /// Refuses a parameter where the game no longer uses it: the compiler copies a parameter that a lambda or local function uses into a field, and the
    /// method reads and writes that field from then on.
    /// </summary>
    private static string? RefuseCopiedParameter(ILWeaver weaver, MethodDefinition method, int position, SnippetCopy copy)
    {
        if (copy.UsedParameters.Count == 0)
        {
            return null;
        }

        var flow = new MethodFlow(weaver.Instructions, weaver.ExceptionHandlers);
        for (var i = 1; i < weaver.Instructions.Count; i++)
        {
            // A field with the parameter's name in a type the compiler made, a class or a struct.
            if (weaver.Instructions[i] is not { OpCode.Code: Code.Stfld, Operand: FieldReference field }
                || !field.DeclaringType.GetElementType().Name.StartsWith('<')
                || LoadedParameter(method, weaver.Instructions[i - 1]) is not { } parameter
                || !copy.UsedParameters.Contains(parameter.Index)
                || field.Name != parameter.Name)
            {
                continue;
            }

            // In front of the store itself the old value is on the stack already.
            if (position != i && !flow.Reach(i + 1, _ => false).Contains(position))
            {
                continue;
            }

            var holder = weaver.Variables.FindIndex(variable => MemberImporter.Same(variable.VariableType, field.DeclaringType));
            var instead = holder < 0
                ? "No local holds that copy, so the code can only use the parameter in front of the place where the game copies it."
                : $"To use the copy, add local number {holder} as a local with the field '{field.Name}', under another name.";

            return $"The code cannot use the parameter '{parameter.Name}' here: a lambda or local function uses it, so the game has copied it and uses the copy "
                + $"from there on. The parameter would neither show nor change what the game uses. {instead}";
        }

        return null;
    }

    /// <summary>
    /// The parameter an instruction of the game method loads, or null.
    /// </summary>
    private static ParameterDefinition? LoadedParameter(MethodDefinition method, Instruction instruction)
    {
        int? sequence = instruction.OpCode.Code switch
        {
            Code.Ldarg_0 => 0,
            Code.Ldarg_1 => 1,
            Code.Ldarg_2 => 2,
            Code.Ldarg_3 => 3,
            Code.Ldarg_S or Code.Ldarg => (instruction.Operand as ParameterDefinition)?.Sequence,
            _ => null
        };
        var index = method.HasThis ? sequence - 1 : sequence;

        return index >= 0 && index < method.Parameters.Count ? method.Parameters[index.Value] : null;
    }

    /// <summary>
    /// Refuses a captured local whose object the game's code cannot have created on any way to the instruction. On some ways it may still be missing.
    /// </summary>
    private static string? RefuseUncreated(ILWeaver weaver, MethodDefinition method, int position, SnippetCopy copy)
    {
        if (copy.HeldByReference.Count == 0)
        {
            return null;
        }

        var game = new LocalUses(method, weaver.Instructions, weaver.ExceptionHandlers, weaver.Variables);
        var flow = new MethodFlow(weaver.Instructions, weaver.ExceptionHandlers);
        foreach (var local in copy.HeldByReference)
        {
            var holder = new LocalUse(local.Index);
            var isCreated = weaver.Instructions.Select((instruction, i) => (instruction, i))
                .Any(pair => game.PossiblySetBy(pair.instruction).Contains(holder) && flow.Reach(pair.i + 1, _ => false).Contains(position));
            if (!isCreated)
            {
                return $"The code cannot use the local '{local.Name}' here: the object that holds it (local number {local.Index}) is not created yet at this place. "
                    + "Put the code behind the start of the block that declares the local.";
            }
        }

        return null;
    }

    private static bool IsIn(ILWeaver weaver, int position, Instruction start, Instruction? end) =>
        weaver.Instructions.IndexOf(start) <= position && (end is null || position < weaver.Instructions.IndexOf(end));

    /// <summary>
    /// The position of the call with which an instance constructor starts another one, or -1.
    /// </summary>
    public static int ConstructorCall(ILWeaver weaver, MethodDefinition method)
    {
        if (!method.IsConstructor || method.IsStatic)
        {
            return -1;
        }

        var type = method.DeclaringType;

        return weaver.Instructions.FindIndex(instruction => instruction.OpCode.Code is Code.Call
            && instruction.Operand is MethodReference { Name: ".ctor", DeclaringType: var called }
            && (MemberImporter.Same(called, type) || (type.BaseType is { } baseType && MemberImporter.Same(called, baseType))));
    }
}
