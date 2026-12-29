using Mono.Cecil.Cil;
using Xunit;

namespace Oxide.Patcher.Patching;

public sealed class ILWeaverOriginalInstructionsTests
{
    private const string _source = "public class W { public static int M(int x) { if (x > 0) { return 1; } return 2; } }";

    [Fact]
    public void OriginalInstructions_are_the_constructor_copies_in_body_order()
    {
        using var test = WeaverTestMethod.Compile(_source, "W", "M");
        var weaver = test.Weaver();

        Assert.Equal(test.Body.Instructions.Count, weaver.OriginalInstructions.Count);
        Assert.Equal(weaver.Instructions, weaver.OriginalInstructions);
        for (var i = 0; i < weaver.OriginalInstructions.Count; i++)
        {
            Assert.Equal(test.Body.Instructions[i].OpCode, weaver.OriginalInstructions[i].OpCode);
            Assert.NotSame(test.Body.Instructions[i], weaver.OriginalInstructions[i]);
        }
    }

    [Fact]
    public void OriginalInstructions_keep_their_identity_through_inserts_branch_promotion_and_removal()
    {
        using var test = WeaverTestMethod.Compile(_source, "W", "M");
        var weaver = test.Weaver();
        var original = weaver.OriginalInstructions.ToArray();

        weaver.Pointer = 2;
        for (var i = 0; i < 80; i++)
        {
            weaver.Add(Instruction.Create(OpCodes.Nop)); // pushes short branches out of range, so they are promoted
        }

        weaver.Pointer = 0;
        weaver.RemoveAfter(1);

        Assert.Equal(original, weaver.OriginalInstructions);
        Assert.DoesNotContain(original[0], weaver.Instructions);
        Assert.All(original.Skip(1), instruction => Assert.Contains(instruction, weaver.Instructions));
    }
}
