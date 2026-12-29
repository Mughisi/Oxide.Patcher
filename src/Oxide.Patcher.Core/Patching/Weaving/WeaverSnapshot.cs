using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Oxide.Patcher.Patching.Weaving;

/// <summary>
/// The state of one <see cref="ILWeaver"/> at one moment, taken by <see cref="ILWeaver.Snapshot"/> and put back by
/// <see cref="ILWeaver.Restore"/>: the instruction list with every instruction's opcode and operand (switch tables by content, since they are
/// changed in place), the variables, every exception handler with its type, catch type and five boundaries, and both pointers. Offsets, links
/// and the weaver's set of short branches are derived from these and recomputed on restore.
/// </summary>
internal sealed class WeaverSnapshot
{
    internal WeaverSnapshot(ILWeaver owner, Instruction[] instructions, OpCode[] opCodes, object?[] operands, Instruction[]?[] tables,
        VariableDefinition[] variables, ExceptionHandler[] handlers, HandlerState[] handlerStates, int pointer, int originalPointer)
    {
        Owner = owner;
        Instructions = instructions;
        OpCodes = opCodes;
        Operands = operands;
        Tables = tables;
        Variables = variables;
        Handlers = handlers;
        HandlerStates = handlerStates;
        Pointer = pointer;
        OriginalPointer = originalPointer;
    }

    /// <summary>
    /// The weaver the snapshot belongs to; it cannot be restored into another.
    /// </summary>
    internal ILWeaver Owner { get; }

    internal Instruction[] Instructions { get; }

    internal OpCode[] OpCodes { get; }

    internal object?[] Operands { get; }

    /// <summary>
    /// For an instruction whose operand is a switch table, a copy of the table's entries; null otherwise.
    /// </summary>
    internal Instruction[]?[] Tables { get; }

    internal VariableDefinition[] Variables { get; }

    internal ExceptionHandler[] Handlers { get; }

    internal HandlerState[] HandlerStates { get; }

    internal int Pointer { get; }

    internal int OriginalPointer { get; }

    /// <summary>
    /// The fields of one exception handler.
    /// </summary>
    internal readonly record struct HandlerState(
        ExceptionHandlerType HandlerType,
        TypeReference? CatchType,
        Instruction? TryStart,
        Instruction? TryEnd,
        Instruction? FilterStart,
        Instruction? HandlerStart,
        Instruction? HandlerEnd);
}
