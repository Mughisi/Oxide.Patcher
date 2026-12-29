using System.Collections.Frozen;
using Mono.Cecil.Cil;

namespace Oxide.Patcher.Patching.Weaving;

/// <summary>
/// The short branch opcodes and their long forms.
/// </summary>
internal static class BranchForms
{
    private static readonly FrozenDictionary<Code, OpCode> _longForms = new Dictionary<Code, OpCode>
    {
        [Code.Brfalse_S] = OpCodes.Brfalse,
        [Code.Brtrue_S] = OpCodes.Brtrue,
        [Code.Leave_S] = OpCodes.Leave,
        [Code.Br_S] = OpCodes.Br,
        [Code.Bge_S] = OpCodes.Bge,
        [Code.Bgt_S] = OpCodes.Bgt,
        [Code.Ble_S] = OpCodes.Ble,
        [Code.Ble_Un_S] = OpCodes.Ble_Un,
        [Code.Bne_Un_S] = OpCodes.Bne_Un,
        [Code.Beq_S] = OpCodes.Beq,
        [Code.Blt_S] = OpCodes.Blt,
        [Code.Blt_Un_S] = OpCodes.Blt_Un,
        [Code.Bgt_Un_S] = OpCodes.Bgt_Un,
        [Code.Bge_Un_S] = OpCodes.Bge_Un,
    }.ToFrozenDictionary();

    /// <summary>
    /// True for a short branch that has a long form.
    /// </summary>
    public static bool IsShort(OpCode opCode) => _longForms.ContainsKey(opCode.Code);

    /// <summary>
    /// The long form of a short branch; any other opcode unchanged.
    /// </summary>
    public static OpCode ToLong(OpCode opCode) => _longForms.TryGetValue(opCode.Code, out var longForm) ? longForm : opCode;
}
