using System.Globalization;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;

namespace Oxide.Patcher.Corpus;

/// <summary>
/// Readable IL dumps of Cecil methods and assertions against them.
/// </summary>
public static class IlAssert
{
    /// <summary>
    /// Asserts that the method body's <see cref="Dump"/> lines equal <paramref name="expected"/>.
    /// </summary>
    /// <param name="m">The method to inspect.</param>
    /// <param name="expected">One <c>opcode operand</c> line per instruction, in the format of <see cref="Dump"/>.</param>
    public static void MethodIs(MethodDefinition m, params string[] expected)
    {
        var actual = Dump(m).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(string.Join('\n', expected), string.Join('\n', actual));
    }

    /// <summary>
    /// Dumps a method body as one <c>opcode operand</c> line per instruction, lines separated by LF.
    /// Branch targets are written as instruction indexes; locals as <c>V_n</c>, parameters as <c>A_n</c>.
    /// </summary>
    /// <param name="m">The method to dump.</param>
    /// <returns>The dump, or an empty string for a method without a body.</returns>
    public static string Dump(MethodDefinition m)
    {
        if (!m.HasBody)
        {
            return string.Empty;
        }

        return Dump(m.Body.Instructions);
    }

    /// <summary>
    /// Dumps a list of instructions (for example a weaver's) in the format of <see cref="Dump(MethodDefinition)"/>.
    /// </summary>
    /// <param name="instructions">The instructions; branch targets must be among them to print as indexes.</param>
    /// <returns>The dump.</returns>
    public static string Dump(IList<Instruction> instructions)
    {
        var index = new Dictionary<Instruction, int>();
        for (var i = 0; i < instructions.Count; i++)
        {
            index[instructions[i]] = i;
        }

        var text = new StringBuilder();
        foreach (var instruction in instructions)
        {
            var operand = FormatOperand(instruction.Operand, index);
            text.Append(instruction.OpCode.Name);
            if (operand.Length > 0)
            {
                text.Append(' ').Append(operand);
            }

            text.Append('\n');
        }

        return text.ToString();
    }

    private static string FormatOperand(object? operand, Dictionary<Instruction, int> index) => operand switch
    {
        null => string.Empty,
        Instruction target => index.TryGetValue(target, out var i) ? i.ToString(CultureInfo.InvariantCulture) : "?",
        Instruction[] targets => "[" + string.Join(",", targets.Select(t => FormatOperand(t, index))) + "]",
        string s => "\"" + s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"",
        VariableDefinition v => "V_" + v.Index.ToString(CultureInfo.InvariantCulture),
        ParameterDefinition p => "A_" + p.Index.ToString(CultureInfo.InvariantCulture),
        MemberReference member => member.ToString() ?? string.Empty,
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => operand.ToString() ?? string.Empty,
    };

    /// <summary>
    /// Dumps a method body in full: every instruction as in <see cref="Dump(IList{Instruction})"/> followed by the scope names of the
    /// types and members it refers to (<c>@scope</c>), then the local variables (index, type, scope) and the exception handlers (type,
    /// catch type, and the five boundaries as instruction indexes). Used where "identical" has to mean more than the instruction text.
    /// </summary>
    /// <param name="instructions">The instructions.</param>
    /// <param name="variables">The local variables; variable operands are printed by their position here.</param>
    /// <param name="handlers">The exception handlers.</param>
    /// <returns>The dump.</returns>
    public static string DumpFull(IList<Instruction> instructions, IList<VariableDefinition> variables, IList<ExceptionHandler> handlers)
    {
        var index = new Dictionary<Instruction, int>();
        for (var i = 0; i < instructions.Count; i++)
        {
            index[instructions[i]] = i;
        }

        var text = new StringBuilder();
        foreach (var instruction in instructions)
        {
            text.Append(instruction.OpCode.Name);
            var operand = instruction.Operand is VariableDefinition v
                ? "V_" + variables.IndexOf(v).ToString(CultureInfo.InvariantCulture)
                : FormatOperand(instruction.Operand, index);
            if (operand.Length > 0)
            {
                text.Append(' ').Append(operand);
            }

            var scopes = Scopes(instruction.Operand);
            if (scopes.Length > 0)
            {
                text.Append(" @").Append(scopes);
            }

            text.Append('\n');
        }

        for (var i = 0; i < variables.Count; i++)
        {
            text.Append("local ").Append(i.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(variables[i].VariableType.FullName).Append(" @").Append(ScopeName(variables[i].VariableType)).Append('\n');
        }

        int At(Instruction? i) => i is not null && index.TryGetValue(i, out var position) ? position : -1;
        foreach (var handler in handlers)
        {
            text.Append("handler ").Append(handler.HandlerType).Append(' ').Append(handler.CatchType?.FullName ?? "-").Append(" @").Append(handler.CatchType is null ? "-" : ScopeName(handler.CatchType))
                .Append(" try ").Append(At(handler.TryStart)).Append('-').Append(At(handler.TryEnd))
                .Append(" filter ").Append(At(handler.FilterStart))
                .Append(" handler ").Append(At(handler.HandlerStart)).Append('-').Append(At(handler.HandlerEnd)).Append('\n');
        }

        return text.ToString();
    }

    /// <summary>
    /// Dumps the current body of a method in full, see <see cref="DumpFull(IList{Instruction}, IList{VariableDefinition}, IList{ExceptionHandler})"/>.
    /// </summary>
    /// <param name="m">The method; its body is read.</param>
    /// <returns>The dump.</returns>
    public static string DumpFull(MethodDefinition m) =>
        m.HasBody ? DumpFull(m.Body.Instructions, m.Body.Variables, m.Body.ExceptionHandlers) : string.Empty;

    private static string Scopes(object? operand) => operand switch
    {
        TypeReference type => ScopeName(type),
        MethodReference method => ScopeName(method.DeclaringType) + "|" + ScopeName(method.ReturnType) + "|" + string.Join(",", method.Parameters.Select(p => ScopeName(p.ParameterType))),
        FieldReference field => ScopeName(field.DeclaringType) + "|" + ScopeName(field.FieldType),
        _ => string.Empty,
    };

    private static string ScopeName(TypeReference type)
    {
        var element = type.GetElementType();

        return element is GenericParameter ? "!" : element.Scope?.Name ?? "?";
    }
}
