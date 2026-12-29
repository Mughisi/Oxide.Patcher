using System.Text.RegularExpressions;
using Oxide.Patcher.Verification.Models;

namespace Oxide.Patcher.Verification.Il;

/// <summary>
/// The words for ILVerify's errors. <see cref="Explain"/> puts one plain sentence in front of the raw message of the error categories a patched hook
/// typically causes; an error of any other category keeps its raw text alone.
/// </summary>
internal static partial class VerifierMessages
{
    /// <summary>
    /// The message of <paramref name="error"/> with a plain explanation in front when its category is a known one.
    /// </summary>
    /// <param name="error">The verifier error.</param>
    /// <returns>The text shown to a person.</returns>
    public static string Explain(VerifierError error)
    {
        ArgumentNullException.ThrowIfNull(error);

        return Sentence(error.Code) is { } sentence ? $"{sentence} ({error.Message})" : error.Message;
    }

    /// <summary>
    /// What is wrong at the instruction of <paramref name="error"/>, without ILVerify's codes: the two types when it gives them.
    /// </summary>
    /// <param name="error">The verifier error.</param>
    /// <returns>A clause that follows "At ...: ".</returns>
    public static string Plain(VerifierError error)
    {
        ArgumentNullException.ThrowIfNull(error);

        return error switch
        {
            { Found: { } found, Expected: { } expected } => $"found {PlainType(found)} where {PlainType(expected)} is expected",
            { Found: { } found } => $"found {PlainType(found)}, which this instruction does not accept",
            _ => Sentence(error.Code) ?? "ILVerify rejects this instruction",
        };
    }

    /// <summary>
    /// A type as ILVerify writes it (<c>ref '[Assembly-CSharp]IOEntity+IOSlot'</c>, <c>value 'TOwner'</c>) written the way a hook's operands write it
    /// (<c>IOEntity/IOSlot</c>), an unboxed value type and an address said in words. Anything else is returned as it is.
    /// </summary>
    /// <param name="raw">The verifier's text for the type.</param>
    /// <returns>The text shown to a person.</returns>
    public static string PlainType(string raw)
    {
        ArgumentNullException.ThrowIfNull(raw);

        if (raw.StartsWith("Nullobjref", StringComparison.Ordinal))
        {
            return "null";
        }

        if (QuotedType().Match(raw) is not { Success: true } match)
        {
            return raw;
        }

        var type = AssemblyQualifier().Replace(match.Groups["type"].Value, string.Empty).Replace('+', '/');

        return match.Groups["kind"].Value switch
        {
            "value" => "an unboxed " + type,
            "ref" => type,
            _ => "the address of " + type,
        };
    }

    [GeneratedRegex(@"^(?<kind>value|ref|address of|readonly address of) '(?<type>.*)'$")]
    private static partial Regex QuotedType();

    // "[Assembly-CSharp]" in front of a type name; the brackets of an array type are empty or hold only commas and stay.
    [GeneratedRegex(@"\[[^\[\],]+\]")]
    private static partial Regex AssemblyQualifier();

    /// <summary>
    /// The plain sentence of an error category a hook typically causes, or null.
    /// </summary>
    public static string? Sentence(string code) => code switch
    {
        "ReturnFromTry" or "ReturnFromHandler" or "ReturnFromFilter"
            => "returns from inside a try block: the .NET runtime (CoreCLR) rejects this; Mono runs it but skips the enclosing finally blocks; the legacy tool shipped it",
        "StackUnexpected" or "PathStackUnexpected" or "StackUnexpectedArrayType" or "StackByRef" or "StackObjRef"
            => "a value on the evaluation stack has a type the next instruction does not accept (for example an unboxed value or an argument of the wrong type)",
        "StackUnderflow"
            => "an instruction takes more values from the evaluation stack than there are (for example an instance call without its instance)",
        "PathStackDepth"
            => "the evaluation stack has a different depth on two paths into the same instruction",
        "FieldAccess" or "MethodAccess"
            => "the code uses a field or method that this type is not allowed to access (a private or protected member of another type)",
        "BranchIntoTry" or "BranchOutOfTry" or "BranchIntoHandler" or "BranchOutOfHandler" or "BranchIntoFilter" or "BranchOutOfFilter" or "BranchOutOfFinally"
            => "a jump enters or leaves a try, catch or finally block, which only leave and endfinally may do",
        "InitLocals"
            => "the method reads locals that are not zeroed first (InitLocals is off); the runtimes zero them anyway",
        _ => null,
    };
}
