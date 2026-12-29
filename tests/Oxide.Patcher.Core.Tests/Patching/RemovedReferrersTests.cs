using Mono.Cecil.Cil;
using Oxide.Patcher.Patching.Weaving;
using Xunit;

namespace Oxide.Patcher.Patching;

public sealed class RemovedReferrersTests
{
    private const string _tryFinally = """
        public class C
        {
            public static int A;
            public static void M() { try { A = 1; } finally { A = 2; } A = 3; }
        }
        """;

    private const string _straight = """
        public class C
        {
            public static int A;
            public static void M() { A = 1; A = 2; A = 3; A = 4; }
        }
        """;

    [Fact]
    public void A_removal_that_grows_to_a_whole_try_block_records_nothing_and_says_it_grew()
    {
        using var method = WeaverTestMethod.Compile(_tryFinally, "C", "M");
        var weaver = method.Weaver();
        var handler = Assert.Single(weaver.ExceptionHandlers);
        var tryStart = weaver.Instructions.IndexOf(handler.TryStart!);
        var tryLength = weaver.Instructions.IndexOf(handler.TryEnd!) - tryStart;
        Assert.True(tryLength >= 4);

        // A branch into the try block from outside (not legal IL, but what a removal has to cope with).
        var third = weaver.Instructions[tryStart + 2];
        weaver.Pointer = 0;
        var toThird = weaver.Add(Instruction.Create(OpCodes.Br, third));
        weaver.Pointer = weaver.Instructions.IndexOf(handler.TryStart!);

        // RemoveCount is 1, but the whole try block goes: positional numbering would no longer match the hook's range, so nothing is recorded
        // and the caller (ModifyHookRun) fails the hook.
        Assert.True(RemovedReferrers.TryRemove(weaver, 1, out var referrers));
        Assert.Empty(weaver.ExceptionHandlers);
        Assert.True(referrers.Grown);
        Assert.True(referrers.RemovedCount >= tryLength);
        Assert.Equal(0, referrers.Count);
        Assert.Equal(0, referrers.RetargetTo([Instruction.Create(OpCodes.Nop), Instruction.Create(OpCodes.Nop), Instruction.Create(OpCodes.Nop)]));
        Assert.NotSame(third, toThird.Operand);
    }

    [Fact]
    public void Referrers_are_numbered_by_their_target_in_the_removed_range_and_one_past_the_inserted_instructions_is_counted_and_left()
    {
        using var method = WeaverTestMethod.Compile(_straight, "C", "M");
        var weaver = method.Weaver();
        var second = weaver.Instructions[1];
        var third = weaver.Instructions[2];
        weaver.Pointer = 0;
        var toSecond = weaver.Add(Instruction.Create(OpCodes.Br, second));
        var toThird = weaver.Add(Instruction.Create(OpCodes.Br, third));
        weaver.Pointer = 2;

        Assert.True(RemovedReferrers.TryRemove(weaver, 3, out var referrers));
        Assert.False(referrers.Grown);
        Assert.Equal(3, referrers.RemovedCount);
        Assert.Equal(2, referrers.Count);
        var replacement = Assert.IsType<Instruction>(toThird.Operand);
        var inserted = new[] { Instruction.Create(OpCodes.Nop), Instruction.Create(OpCodes.Nop) };
        foreach (var instruction in inserted)
        {
            weaver.Add(instruction);
        }

        Assert.Equal(1, referrers.RetargetTo(inserted));
        Assert.Same(inserted[1], toSecond.Operand);
        Assert.Same(replacement, toThird.Operand);
    }

    [Fact]
    public void Nothing_is_recorded_when_the_removal_is_refused()
    {
        using var method = WeaverTestMethod.Compile(_tryFinally, "C", "M");
        var weaver = method.Weaver();
        weaver.Pointer = 0;

        Assert.False(RemovedReferrers.TryRemove(weaver, weaver.Instructions.Count, out var referrers));
        Assert.Equal(0, referrers.Count);
    }
}
