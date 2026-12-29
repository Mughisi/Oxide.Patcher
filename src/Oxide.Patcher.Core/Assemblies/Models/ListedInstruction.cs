using Oxide.Patcher.Models;

namespace Oxide.Patcher.Assemblies.Models;

/// <summary>
/// One instruction of the original IL of a method as <see cref="MethodListing"/> reads it, for showing beside a Modify hook.
/// </summary>
/// <param name="Index">The position in the original body: the number an <c>InjectionIndex</c> of <c>IndexBase.Original</c> and a branch operand of a Modify hook refer to.</param>
/// <param name="Offset">The IL offset in bytes, as ILSpy and ildasm show it.</param>
/// <param name="OpCode">The IL name of the opcode as Cecil spells it (<c>ldarg.0</c>, <c>brfalse.s</c>); a Modify instruction writes the dots as underscores (<c>ldarg_0</c>).</param>
/// <param name="Operand">
/// The operand as text, empty when the opcode takes none. Locals and parameters are the bare 0-based index (parameters do not count <c>this</c>), members and types are written
/// as in a <c>.opj</c> (<c>Assembly|Type|Member</c>), numbers are invariant decimal, strings are quoted with C# escapes and branch targets are <c>-> 12</c> (<c>-> 4, 9, 15</c> for a switch).
/// The quotes and the <c>-> </c> prefix are for display only and must be stripped from a Modify operand.
/// </param>
/// <param name="IsBranchTarget">True when a branch or switch of the method jumps to this instruction.</param>
/// <param name="ProtectedRegion">
/// The 1-based number of the innermost exception clause (in exception table order) whose try, filter or handler block holds the instruction; null outside every protected region.
/// </param>
public sealed record ListedInstruction(int Index, int Offset, string OpCode, string Operand, bool IsBranchTarget, int? ProtectedRegion)
{
    /// <summary>
    /// The operand kind a Modify instruction needs to hold this operand again, so that the hook builds the same instruction; null when no Modify operand can
    /// (the display-only operands, and members and types the applier would read as others).
    /// </summary>
    public OpType? OperandKind { get; init; }

    /// <summary>
    /// True when a try, filter or handler block starts at the instruction or ends just before it: a Modify hook cannot remove such an instruction.
    /// </summary>
    public bool IsBlockEdge { get; init; }
}
