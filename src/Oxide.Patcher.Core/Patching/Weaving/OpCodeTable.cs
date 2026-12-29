using System.Collections.Frozen;
using System.Globalization;
using System.Reflection;
using Mono.Cecil.Cil;

namespace Oxide.Patcher.Patching.Weaving;

/// <summary>
/// The IL opcodes by the names Modify hooks use: the field names of Cecil's <see cref="OpCodes"/> in lower case (<c>ldarg_0</c>,
/// <c>brfalse_s</c>, <c>callvirt</c>), exactly as the legacy tool built its table. A name is looked up as written: <c>Ldarg_0</c> and
/// <c>ldarg.0</c> are not opcodes here, as they were not there.
/// </summary>
internal static class OpCodeTable
{
    private static readonly FrozenDictionary<string, OpCode> _byName = typeof(OpCodes)
        .GetFields(BindingFlags.Static | BindingFlags.Public)
        .Where(field => field.FieldType == typeof(OpCode))
        .ToFrozenDictionary(field => field.Name.ToLower(CultureInfo.InvariantCulture), field => (OpCode)field.GetValue(null)!, StringComparer.Ordinal);

    /// <summary>
    /// Finds an opcode by name.
    /// </summary>
    /// <param name="name">The name as written in the hook.</param>
    /// <param name="opCode">The opcode when found.</param>
    /// <returns>True when <paramref name="name"/> names an opcode.</returns>
    public static bool TryGet(string? name, out OpCode opCode)
    {
        if (name is not null && _byName.TryGetValue(name, out opCode))
        {
            return true;
        }

        opCode = default;

        return false;
    }
}
