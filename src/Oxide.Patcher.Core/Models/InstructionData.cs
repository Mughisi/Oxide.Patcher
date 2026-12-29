namespace Oxide.Patcher.Models;

/// <summary>
/// One instruction of a <see cref="ModifyHook"/>.
/// </summary>
/// <param name="OpCode">The IL opcode name.</param>
/// <param name="OpType">How <paramref name="Operand"/> is to be interpreted.</param>
/// <param name="Operand">The operand value as read from the file, or null.</param>
/// <param name="ReferencesNewInstruction">True when the operand refers to another inserted instruction.</param>
public sealed record InstructionData(string OpCode, OpType OpType, object? Operand, bool ReferencesNewInstruction);
