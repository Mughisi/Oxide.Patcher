using Oxide.Patcher.Verification.Il;
using Oxide.Patcher.Verification.Models;
using Xunit;

namespace Oxide.Patcher.Verification;

/// <summary>
/// The plain sentence put in front of the raw ILVerify message of the error categories a hook typically causes.
/// </summary>
public sealed class VerifierMessagesTests
{
    private static string Explain(string code) => VerifierMessages.Explain(new VerifierError("System.Void C::M()", code, $"{code}: raw text [offset 0x0004]"));

    [Theory]
    [InlineData("ReturnFromTry", "returns from inside a try block: the .NET runtime (CoreCLR) rejects this; Mono runs it but skips the enclosing finally blocks; the legacy tool shipped it")]
    [InlineData("StackUnexpected", "a value on the evaluation stack has a type the next instruction does not accept")]
    [InlineData("PathStackUnexpected", "a value on the evaluation stack has a type the next instruction does not accept")]
    [InlineData("StackUnderflow", "an instruction takes more values from the evaluation stack than there are")]
    [InlineData("PathStackDepth", "the evaluation stack has a different depth on two paths")]
    [InlineData("FieldAccess", "the code uses a field or method that this type is not allowed to access")]
    [InlineData("MethodAccess", "the code uses a field or method that this type is not allowed to access")]
    [InlineData("BranchOutOfTry", "a jump enters or leaves a try, catch or finally block")]
    [InlineData("InitLocals", "the method reads locals that are not zeroed first")]
    public void A_known_category_gets_a_plain_sentence_before_the_raw_text(string code, string sentence)
    {
        var text = Explain(code);

        Assert.StartsWith(sentence, text, StringComparison.Ordinal);
        Assert.EndsWith($"({code}: raw text [offset 0x0004])", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("ref '[Assembly-CSharp]IOEntity+IOSlot'", "IOEntity/IOSlot")]
    [InlineData("ref '[Assembly-CSharp]IOEntity+IOSlot[]'", "IOEntity/IOSlot[]")]
    [InlineData("value '[mscorlib]System.Int32'", "an unboxed System.Int32")]
    [InlineData("value 'TOwner'", "an unboxed TOwner")]
    [InlineData("ref 'object'", "object")]
    [InlineData("address of '[Game]Entity'", "the address of Entity")]
    [InlineData("ref '[mscorlib]System.Collections.Generic.List`1<[Game]Entity+Slot>'", "System.Collections.Generic.List`1<Entity/Slot>")]
    [InlineData("Nullobjref 'null'", "null")]
    [InlineData("Int32", "Int32")]
    public void A_type_of_the_verifier_is_written_as_hook_operands_write_it(string raw, string plain)
    {
        Assert.Equal(plain, VerifierMessages.PlainType(raw));
    }

    [Theory]
    [InlineData("ThisMismatch")]
    [InlineData("NotVerified")]
    [InlineData("")]
    public void Any_other_category_keeps_the_raw_text_alone(string code)
    {
        Assert.Equal($"{code}: raw text [offset 0x0004]", Explain(code));
    }
}
