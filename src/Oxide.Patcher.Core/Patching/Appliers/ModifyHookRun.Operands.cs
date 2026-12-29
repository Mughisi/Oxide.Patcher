using System.Globalization;
using System.Text.RegularExpressions;
using Mono.Cecil.Cil;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Patching.Appliers;

internal sealed partial class ModifyHookRun
{
    /// <summary>
    /// Builds the instruction for one entry of the hook from its opcode, operand kind and operand.
    /// </summary>
    private bool TryCreateInstruction(InstructionData data, out Instruction instruction)
    {
        var opCode = _opCode;
        instruction = null!;

        return data.OpType switch
        {
            OpType.None => TryCreate(data, () => Instruction.Create(opCode), out instruction),
            OpType.Byte => TryConvert(data, Convert.ToByte, out var byteValue) && TryCreate(data, () => Instruction.Create(opCode, byteValue), out instruction),
            OpType.SByte => TryConvert(data, Convert.ToSByte, out var sbyteValue) && TryCreate(data, () => Instruction.Create(opCode, sbyteValue), out instruction),
            OpType.Int32 => TryConvert(data, Convert.ToInt32, out var intValue) && TryCreate(data, () => Instruction.Create(opCode, intValue), out instruction),
            OpType.Int64 => TryConvert(data, Convert.ToInt64, out var longValue) && TryCreate(data, () => Instruction.Create(opCode, longValue), out instruction),
            OpType.Single => TryConvert(data, Convert.ToSingle, out var singleValue) && TryCreate(data, () => Instruction.Create(opCode, singleValue), out instruction),
            OpType.Double => TryConvert(data, Convert.ToDouble, out var doubleValue) && TryCreate(data, () => Instruction.Create(opCode, doubleValue), out instruction),
            OpType.String => TryConvert(data, Convert.ToString, out var text) && TryCreate(data, () => Instruction.Create(opCode, text), out instruction),
            OpType.VerbatimString => TryUnescape(data, out var verbatim) && TryCreate(data, () => Instruction.Create(opCode, verbatim), out instruction),
            OpType.Instruction => TryCreateBranch(data, out instruction),
            OpType.VariableIndex or OpType.Variable => TryCreateVariable(data, out instruction),
            OpType.Parameter => TryCreateParameter(data, out instruction),
            OpType.Field => TryCreateField(data, out instruction),
            OpType.Method => TryCreateMethod(data, out instruction),
            OpType.Type => TryCreateType(data, out instruction),
            OpType.Generic => Fail(DiagnosticCodes.InvalidInstructionOperand, Describe("the operand kind Generic is not supported; name a generic method or type in a Method or Type operand with its arguments in brackets.")),// Legacy accepted the kind and built nothing for it, so a hook that used it never applied.
            _ => Fail(DiagnosticCodes.InvalidInstructionOperand, Describe($"the operand kind {(int)data.OpType} is not known.")),
        };
    }

    private bool TryCreateBranch(InstructionData data, out Instruction instruction)
    {
        var opCode = _opCode;
        instruction = null!;
        if (!TryConvert(data, Convert.ToInt32, out var index))
        {
            return false;
        }

        if (data.ReferencesNewInstruction)
        {
            // We cannot reference newly-injected instructions right here: a dummy now, bound when all are built.
            if (!TryCreate(data, () => Instruction.Create(opCode, Instruction.Create(OpCodes.Nop)), out instruction))
            {
                return false;
            }

            _lateBound.Add((instruction, index));

            return true;
        }

        if (index < 0 || index >= _bodyLength)
        {
            return Fail(DiagnosticCodes.OperandTargetUnreachable, Describe($"the operand unreachable: the method has {_bodyLength} instructions, there is no instruction {index}."));
        }

        if (index >= _injectionIndex && index < _injectionIndex + _hook.RemoveCount)
        {
            return Fail(DiagnosticCodes.OperandTargetUnreachable, Describe($"it points at instruction {index}, which this hook removes."));
        }

        var target = _weaver.Instructions[index];

        return TryCreate(data, () => Instruction.Create(opCode, target), out instruction);
    }

    private bool TryCreateVariable(InstructionData data, out Instruction instruction)
    {
        var opCode = _opCode;
        instruction = null!;
        if (!TryConvert(data, Convert.ToInt32, out var index))
        {
            return false;
        }

        if (index < 0 || index >= _variableCount)
        {
            return Fail(DiagnosticCodes.OperandTargetUnreachable, Describe($"the operand unreachable: the method has {_variableCount} local variables, there is no local {index}."));
        }

        if (index < _weaver.Variables.Count)
        {
            var variable = _weaver.Variables[index];

            return TryCreate(data, () => Instruction.Create(opCode, variable), out instruction);
        }

        // A local this hook adds: it does not exist before the edit, so the operand is bound then.
        var placeholder = new VariableDefinition(_module.TypeSystem.Object);
        if (!TryCreate(data, () => Instruction.Create(opCode, placeholder), out instruction))
        {
            return false;
        }

        _variableOperands.Add((instruction, index));

        return true;
    }

    private bool TryCreateParameter(InstructionData data, out Instruction instruction)
    {
        var opCode = _opCode;
        instruction = null!;
        if (!TryConvert(data, Convert.ToInt32, out var index))
        {
            return false;
        }

        if (index < 0 || index >= _method.Parameters.Count)
        {
            return Fail(DiagnosticCodes.OperandTargetUnreachable, Describe($"the operand unreachable: {_method.Name} has {_method.Parameters.Count} parameters, there is no parameter {index}."));
        }

        var parameter = _method.Parameters[index];

        return TryCreate(data, () => Instruction.Create(opCode, parameter), out instruction);
    }

    /// <summary>
    /// Builds the instruction with Cecil, which refuses (with an <see cref="ArgumentException"/>) an operand that does not fit the opcode.
    /// </summary>
    private bool TryCreate(InstructionData data, Func<Instruction> factory, out Instruction instruction)
    {
        try
        {
            instruction = factory();

            return true;
        }
        catch (ArgumentException)
        {
            instruction = null!;

            return Fail(DiagnosticCodes.InvalidInstructionOperand, Describe($"the opcode does not take a {data.OpType} operand."));
        }
    }

    /// <summary>
    /// Reads the operand as <typeparamref name="T"/> with <c>Convert</c> and the invariant culture.
    /// </summary>
    private bool TryConvert<T>(InstructionData data, Func<object, IFormatProvider, T> convert, out T value)
    {
        value = default!;
        if (data.Operand is null)
        {
            return Fail(DiagnosticCodes.InvalidInstructionOperand, Describe($"the {data.OpType} operand is missing."));
        }

        try
        {
            value = convert(data.Operand, CultureInfo.InvariantCulture)!;

            return true;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or InvalidCastException)
        {
            return Fail(DiagnosticCodes.InvalidInstructionOperand, Describe($"the operand '{data.Operand}' is not a valid {data.OpType} value."));
        }
    }

    private bool TryUnescape(InstructionData data, out string value)
    {
        value = string.Empty;
        if (!TryConvert(data, Convert.ToString, out var text) || text is null)
        {
            return false;
        }

        try
        {
            value = Regex.Unescape(text);

            return true;
        }
        catch (ArgumentException ex)
        {
            return Fail(DiagnosticCodes.InvalidInstructionOperand, Describe($"the operand '{text}' has an escape sequence that cannot be read: {ex.Message}"));
        }
    }

    private static bool TryToInt32(object operand, out int value)
    {
        try
        {
            value = Convert.ToInt32(operand, CultureInfo.InvariantCulture);

            return true;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or InvalidCastException)
        {
            value = 0;

            return false;
        }
    }
}
