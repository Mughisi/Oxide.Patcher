using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Patching.Preview;
using Oxide.Patcher.Patching.Weaving;

namespace Oxide.Patcher.Verification.Review;

/// <summary>
/// Two ways to recognise a method body: <see cref="Hash"/>, the exact legacy value stored in project files, and
/// <see cref="Fingerprint"/>, a looser structural value that survives a recompile.
/// </summary>
/// <remarks>
/// Both read <c>method.Body</c>, so for a method whose body cannot be read they throw what Cecil throws.
/// </remarks>
public static class MethodHasher
{
    /// <summary>
    /// The legacy <c>ILWeaver.Hash</c> of an unpatched method: Base64 of the SHA-256 of the UTF-8 text of its instructions, one per line in
    /// Cecil's format (offsets, opcode names, operands as full names), CRLF at the end of every line whatever the platform, numbers formatted with
    /// the invariant culture. It changes when anything about the body changes, including offsets and operands that are only renumbered by
    /// a recompile; use <see cref="Fingerprint"/> to tell those apart. Like the legacy hash it covers the instructions only: a change that touches
    /// just the local variable types or the exception handler table leaves it unchanged, while <see cref="Fingerprint"/> includes both.
    /// </summary>
    /// <param name="method">The method; read as it is, offsets as Cecil read them.</param>
    /// <returns>The hash; an empty string for a method without a body (abstract, <c>extern</c>, interface).</returns>
    public static string Hash(MethodDefinition method)
    {
        ArgumentNullException.ThrowIfNull(method);

        if (!method.HasBody)
        {
            return string.Empty;
        }

        var listing = InstructionListing.Format(method.Body.Instructions);

        return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(listing)));
    }

    /// <summary>
    /// A hash of the structure of a method body that ignores what a recompile renumbers: instruction offsets, metadata tokens, local and
    /// parameter names, and the short or long form of a branch. Branch and switch targets are written as instruction indexes; members, types
    /// and calls as full names; locals and parameters as indexes; exception handlers as index ranges and their catch type. Two builds of a
    /// method with the same code give the same fingerprint even when the code around it moved; a changed instruction, operand, local type or
    /// handler gives another one. The text is hashed with SHA-256 and written as Base64, like <see cref="Hash"/>.
    /// </summary>
    /// <param name="method">The method.</param>
    /// <returns>The fingerprint; an empty string for a method without a body.</returns>
    public static string Fingerprint(MethodDefinition method)
    {
        ArgumentNullException.ThrowIfNull(method);

        if (!method.HasBody)
        {
            return string.Empty;
        }

        var body = method.Body;
        var indexes = new Dictionary<Instruction, int>(body.Instructions.Count);
        for (var i = 0; i < body.Instructions.Count; i++)
        {
            indexes[body.Instructions[i]] = i;
        }

        var text = new StringBuilder();
        foreach (var instruction in body.Instructions)
        {
            text.Append(BranchForms.ToLong(instruction.OpCode).Name);
            if (instruction.Operand is { } operand)
            {
                text.Append(' ').Append(Operand(operand, indexes));
            }

            text.Append('\n');
        }

        foreach (var variable in body.Variables)
        {
            text.Append("local ").Append(variable.Index.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(variable.VariableType.FullName).Append('\n');
        }

        foreach (var handler in body.ExceptionHandlers)
        {
            text.Append("handler ").Append(handler.HandlerType)
                .Append(" try ").Append(At(handler.TryStart, indexes)).Append('-').Append(At(handler.TryEnd, indexes))
                .Append(" filter ").Append(At(handler.FilterStart, indexes))
                .Append(" handler ").Append(At(handler.HandlerStart, indexes)).Append('-').Append(At(handler.HandlerEnd, indexes))
                .Append(" catch ").Append(handler.CatchType?.FullName ?? "-")
                .Append('\n');
        }

        return Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static string At(Instruction? instruction, Dictionary<Instruction, int> indexes) =>
        instruction is not null && indexes.TryGetValue(instruction, out var index) ? index.ToString(CultureInfo.InvariantCulture) : "-";

    private static string Operand(object operand, Dictionary<Instruction, int> indexes) => operand switch
    {
        Instruction target => "@" + At(target, indexes),
        Instruction[] table => string.Join(',', table.Select(target => "@" + At(target, indexes))),
        string text => "\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal) + "\"",
        VariableDefinition variable => "V" + variable.Index.ToString(CultureInfo.InvariantCulture),
        ParameterDefinition parameter => "A" + parameter.Index.ToString(CultureInfo.InvariantCulture),
        MemberReference member => member.FullName,
        IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
        _ => Convert.ToString(operand, CultureInfo.InvariantCulture) ?? string.Empty,
    };
}
