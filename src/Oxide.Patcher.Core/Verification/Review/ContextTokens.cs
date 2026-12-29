using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Patching.Weaving;
using Oxide.Patcher.Verification.Models;

namespace Oxide.Patcher.Verification.Review;

/// <summary>
/// Turns instructions into the normalised tokens of a <see cref="ContextFingerprint"/>, leaving out what a recompile or a change elsewhere in the method renumbers.
/// </summary>
/// <remarks>
/// A token is the opcode name, then <c>:</c> and the first 8 hex digits of the SHA-256 of the normalised operand when there is one. Short and macro forms
/// become one form; a local is named by its type (so two locals of one type give the same token), a parameter by its position (<c>this</c> is 0), a branch
/// by its direction only, a switch by its number of targets, members and types by their full names with generic parameters by position;
/// numbers use the invariant culture.
/// </remarks>
internal static class ContextTokens
{
    /// <summary>
    /// The token of a window slot before the first instruction.
    /// </summary>
    public const string Start = "^";

    /// <summary>
    /// The token of a window slot after the last instruction.
    /// </summary>
    public const string End = "$";

    /// <summary>
    /// The token of every instruction of <paramref name="body"/>, in order.
    /// </summary>
    public static string[] Of(AnchorBody body)
    {
        var instructions = body.Instructions;
        var positions = new Dictionary<Instruction, int>(instructions.Count, ReferenceEqualityComparer.Instance);
        for (var i = 0; i < instructions.Count; i++)
        {
            positions.TryAdd(instructions[i], i);
        }

        var tokens = new string[instructions.Count];
        for (var i = 0; i < tokens.Length; i++)
        {
            var (name, operand) = Normalize(instructions[i], i, body, positions);
            tokens[i] = operand is null ? name : name + ":" + Short(operand);
        }

        return tokens;
    }

    /// <summary>
    /// The part of a token before its operand: the normalised opcode name, or the boundary marker.
    /// </summary>
    public static ReadOnlySpan<char> OpCodeOf(string token)
    {
        var colon = token.IndexOf(':', StringComparison.Ordinal);

        return colon < 0 ? token : token.AsSpan(0, colon);
    }

    private static (string Name, string? Operand) Normalize(Instruction instruction, int position, AnchorBody body, Dictionary<Instruction, int> positions)
    {
        var operand = instruction.Operand;

        return instruction.OpCode.Code switch
        {
            Code.Ldarg_0 => ("ldarg", "A0"),
            Code.Ldarg_1 => ("ldarg", "A1"),
            Code.Ldarg_2 => ("ldarg", "A2"),
            Code.Ldarg_3 => ("ldarg", "A3"),
            Code.Ldarg_S or Code.Ldarg => ("ldarg", Argument(operand, body)),
            Code.Ldarga_S or Code.Ldarga => ("ldarga", Argument(operand, body)),
            Code.Starg_S or Code.Starg => ("starg", Argument(operand, body)),
            Code.Ldloc_0 => ("ldloc", Local(0, body)),
            Code.Ldloc_1 => ("ldloc", Local(1, body)),
            Code.Ldloc_2 => ("ldloc", Local(2, body)),
            Code.Ldloc_3 => ("ldloc", Local(3, body)),
            Code.Ldloc_S or Code.Ldloc => ("ldloc", Local(operand, body)),
            Code.Ldloca_S or Code.Ldloca => ("ldloca", Local(operand, body)),
            Code.Stloc_0 => ("stloc", Local(0, body)),
            Code.Stloc_1 => ("stloc", Local(1, body)),
            Code.Stloc_2 => ("stloc", Local(2, body)),
            Code.Stloc_3 => ("stloc", Local(3, body)),
            Code.Stloc_S or Code.Stloc => ("stloc", Local(operand, body)),
            Code.Ldc_I4_M1 => Constant(-1),
            Code.Ldc_I4_0 => Constant(0),
            Code.Ldc_I4_1 => Constant(1),
            Code.Ldc_I4_2 => Constant(2),
            Code.Ldc_I4_3 => Constant(3),
            Code.Ldc_I4_4 => Constant(4),
            Code.Ldc_I4_5 => Constant(5),
            Code.Ldc_I4_6 => Constant(6),
            Code.Ldc_I4_7 => Constant(7),
            Code.Ldc_I4_8 => Constant(8),
            Code.Ldc_I4_S => Constant(Convert.ToInt32(operand, CultureInfo.InvariantCulture)),
            Code.Ldc_I4 => Constant(Convert.ToInt32(operand, CultureInfo.InvariantCulture)),
            _ => (BranchForms.ToLong(instruction.OpCode).Name, operand is null ? null : Operand(operand, position, positions)),
        };
    }

    private static (string, string?) Constant(int value) => ("ldc.i4", value.ToString(CultureInfo.InvariantCulture));

    private static string Argument(object? operand, AnchorBody body) => operand switch
    {
        ParameterDefinition { Index: < 0 } => "A0", // this
        ParameterDefinition parameter => "A" + (parameter.Index + (body.Method.HasThis ? 1 : 0)).ToString(CultureInfo.InvariantCulture),
        int sequence => "A" + sequence.ToString(CultureInfo.InvariantCulture),
        _ => "A?",
    };

    private static string Local(object? operand, AnchorBody body) => operand switch
    {
        VariableDefinition variable => "L:" + variable.VariableType.FullName,
        int index => Local(index, body),
        _ => "L?",
    };

    private static string Local(int index, AnchorBody body) =>
        index >= 0 && index < body.Variables.Count ? "L:" + body.Variables[index].VariableType.FullName : "L#" + index.ToString(CultureInfo.InvariantCulture);

    private static string Operand(object operand, int position, Dictionary<Instruction, int> positions) => operand switch
    {
        Instruction target => positions.TryGetValue(target, out var at) ? (at > position ? "fwd" : "back") : "outside",
        Instruction[] table => "targets " + table.Length.ToString(CultureInfo.InvariantCulture),
        string text => "\"" + text + "\"",
        MethodReference method => Method(method),
        FieldReference field => $"{Type(field.FieldType)} {Type(field.DeclaringType)}::{field.Name}",
        TypeReference type => Type(type),
        MemberReference member => member.FullName,
        CallSite callSite => callSite.FullName,
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => Convert.ToString(operand, CultureInfo.InvariantCulture) ?? string.Empty,
    };

    /// <summary>
    /// A method by its declaring type, name, generic arguments and the signature of its generic definition, generic parameters by position: Cecil names a
    /// generic parameter <c>T</c> in a reference the weaver imported and <c>!!0</c> in one it read, for the same method.
    /// </summary>
    private static string Method(MethodReference method)
    {
        var element = method is GenericInstanceMethod instance ? instance.ElementMethod : method;
        var generic = method is GenericInstanceMethod arguments
            ? "<" + string.Join(",", arguments.GenericArguments.Select(Type)) + ">"
            : method.HasGenericParameters ? "`" + method.GenericParameters.Count.ToString(CultureInfo.InvariantCulture) : string.Empty;

        return $"{Type(element.ReturnType)} {Type(method.DeclaringType)}::{method.Name}{generic}({string.Join(",", element.Parameters.Select(p => Type(p.ParameterType)))})";
    }

    private static string Type(TypeReference type) => type switch
    {
        GenericParameter parameter => (parameter.Type == GenericParameterType.Method ? "!!" : "!") + parameter.Position.ToString(CultureInfo.InvariantCulture),
        GenericInstanceType instance => Type(instance.ElementType) + "<" + string.Join(",", instance.GenericArguments.Select(Type)) + ">",
        ArrayType array => Type(array.ElementType) + "[" + new string(',', Math.Max(0, array.Rank - 1)) + "]",
        ByReferenceType reference => Type(reference.ElementType) + "&",
        PointerType pointer => Type(pointer.ElementType) + "*",
        _ => type.FullName,
    };

    private static string Short(string operand) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(operand)).AsSpan(0, 4));
}
