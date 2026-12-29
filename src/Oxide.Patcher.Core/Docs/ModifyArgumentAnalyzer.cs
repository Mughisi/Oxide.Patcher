using System.Globalization;
using Mono.Cecil;
using Oxide.Patcher.Docs.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Docs;

/// <summary>
/// Reads the arguments of the plugin call from the instructions of a Modify hook, between the <c>ldstr</c> of the hook name and the <c>call</c> of <c>CallHook</c>.
/// </summary>
/// <param name="resolver">Resolves <c>a0</c>, <c>l1</c> and <c>this</c> to names and types.</param>
/// <param name="fields">Finds the type of a loaded field.</param>
internal sealed class ModifyArgumentAnalyzer(ArgumentResolver resolver, FieldTypeLookup fields)
{
    private enum State
    {
        Start,
        Arguments,
        ReturnType,
        Done
    }

    /// <summary>
    /// Analyses a hook.
    /// </summary>
    /// <param name="hook">The Modify hook.</param>
    /// <param name="method">The hooked method.</param>
    /// <returns>The result.</returns>
    public ModifyAnalysis Analyze(ModifyHook hook, MethodDefinition method)
    {
        var arguments = new ArgumentMap();
        var found = false;
        var returnsValue = false;
        var state = State.Start;

        foreach (var instruction in hook.Instructions)
        {
            if (state == State.Done)
            {
                break;
            }

            var code = instruction.OpCode.ToLowerInvariant();
            var split = code.Split('_');
            var head = split[0];
            var operandForm = split.Length == 1 || split[1] == "s";
            if (state == State.Start)
            {
                if (head.StartsWith("ldstr", StringComparison.Ordinal) && instruction.Operand is string text && text == hook.HookName)
                {
                    arguments.Clear();
                    state = State.Arguments;
                }

                continue;
            }

            if (state == State.Arguments)
            {
                var step = ReadArgument(instruction, head, split, operandForm, arguments, method, out var callsHook);
                if (step is not null)
                {
                    return new ModifyAnalysis(null, false, step);
                }

                if (callsHook)
                {
                    found = true;
                    state = State.ReturnType;
                }

                continue;
            }

            // The instruction after the call: a test of the result means a plugin may return a value, a pop means it is ignored.
            if (head.StartsWith("brtrue", StringComparison.Ordinal) || head.StartsWith("brfalse", StringComparison.Ordinal) || head.StartsWith("ldnull", StringComparison.Ordinal))
            {
                returnsValue = true;
                state = State.Done;
            }
            else if (head.StartsWith("pop", StringComparison.Ordinal))
            {
                state = State.Done;
            }
        }

        return new ModifyAnalysis(found ? arguments : null, returnsValue, null);
    }

    /// <returns>
    /// A problem text, or null.
    /// </returns>
    private string? ReadArgument(InstructionData instruction, string head, string[] split, bool operandForm, ArgumentMap arguments, MethodDefinition method, out bool callsHook)
    {
        callsHook = false;
        if (head.StartsWith("ldstr", StringComparison.Ordinal))
        {
            arguments.AddUnique("str", "string");
        }
        else if (head.StartsWith("ldc", StringComparison.Ordinal))
        {
            // A constant: its value does not matter to a plugin, which sees a variable of that type.
            arguments.AddUnique("condition", "int");
        }
        else if (head.StartsWith("ldarg", StringComparison.Ordinal))
        {
            if (operandForm)
            {
                if (!TryInt(instruction.Operand, out var parameter))
                {
                    return BadOperand(instruction);
                }

                return Add("a" + parameter.ToString(CultureInfo.InvariantCulture), method, arguments);
            }

            if (!int.TryParse(split[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var slot))
            {
                return BadOperand(instruction);
            }

            // The short forms count IL slots, where slot 0 is 'this' on an instance method.
            var token = !method.HasThis ? "a" + slot : slot == 0 ? "this" : "a" + (slot - 1);

            return Add(token, method, arguments);
        }
        else if (head.StartsWith("ldloc", StringComparison.Ordinal))
        {
            // ldloc and ldloc.s carry the index as operand; ldloc.0 to ldloc.3 carry it in the name.
            var indexText = operandForm ? Convert.ToString(instruction.Operand, CultureInfo.InvariantCulture) : split[1];

            return int.TryParse(indexText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var local)
                ? Add("l" + local.ToString(CultureInfo.InvariantCulture), method, arguments)
                : BadOperand(instruction);
        }
        else if (head.StartsWith("ldfld", StringComparison.Ordinal))
        {
            LoadField(instruction, arguments);
        }
        else if (instruction.OpCode.StartsWith("box", StringComparison.OrdinalIgnoreCase))
        {
            if (instruction.Operand is string boxed && arguments.Count > 0)
            {
                arguments.RetypeLast(TypeNames.Transform(boxed.Split('|')[^1])!);
            }
        }
        else if (head.StartsWith("callvirt", StringComparison.Ordinal))
        {
            // No Modify hook of the real projects calls through callvirt; the argument override string documents one that does.
        }
        else if (head.StartsWith("call", StringComparison.Ordinal) && instruction.Operand is string call)
        {
            if (call.Contains("CallHook", StringComparison.Ordinal))
            {
                callsHook = true;
            }
            else if (arguments.Count > 0)
            {
                // A conversion call on the argument just loaded; it is followed by a box that names the type.
                var converted = string.Join('.', call.Split('|').Skip(1));
                var key = arguments.LastKey!;
                arguments.RemoveLast();
                arguments.Set(key, TypeNames.Transform(converted)!);
            }
        }

        return null;
    }

    private string? Add(string token, MethodDefinition method, ArgumentMap arguments)
    {
        if (!resolver.TryResolve(token, method, out var name, out var type, out var problem))
        {
            return problem;
        }

        arguments.AddUnique(name, type);

        return null;
    }

    private void LoadField(InstructionData instruction, ArgumentMap arguments)
    {
        if (instruction.Operand is not string text || arguments.Count == 0)
        {
            return;
        }

        var parts = text.Split('|');
        if (parts.Length != 3)
        {
            return;
        }

        var (fieldName, fieldType) = fields.Find(parts[0], parts[1], parts[2]);
        var type = TypeNames.Transform(fieldType);
        arguments.RemoveLast();
        arguments.AddUnique(fieldName, string.IsNullOrEmpty(type) ? "object" : type);
    }

    private static string BadOperand(InstructionData instruction) =>
        $"The instruction '{instruction.OpCode}' has no usable index operand ('{instruction.Operand}').";

    private static bool TryInt(object? operand, out int value)
    {
        switch (operand)
        {
            case int i:
                value = i;

                return true;
            case long l when l is >= int.MinValue and <= int.MaxValue:
                value = (int)l;

                return true;
            case string s:
                return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
            default:
                value = 0;

                return false;
        }
    }
}
