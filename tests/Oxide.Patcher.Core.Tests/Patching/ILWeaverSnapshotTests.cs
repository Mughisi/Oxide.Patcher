using System.Globalization;
using System.Text;
using Mono.Cecil.Cil;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Patching.Weaving;
using Xunit;

namespace Oxide.Patcher.Patching;

/// <summary>
/// <see cref="ILWeaver.Snapshot"/> and <see cref="ILWeaver.Restore"/>: the engine's rollback of a hook that failed half way. A restored weaver
/// must be indistinguishable from one that never saw the failed edits, also for what later hooks do with it.
/// </summary>
public sealed class ILWeaverSnapshotTests
{
    private const string _shapes = """
        public class S
        {
            public static int M(int x, object o)
            {
                switch (x)
                {
                    case 0: return 10;
                    case 1: return 11;
                    case 2: return 12;
                    case 3: return 13;
                }
                if (x > 100) return -1;
                try { x += o.GetHashCode(); }
                catch (System.InvalidOperationException) when (x > 5) { x = 1; }
                catch { x = 2; }
                finally { x++; }
                for (int i = 0; i < x; i++) { x--; }
                return x;
            }
        }
        """;

    /// <summary>
    /// Everything observable about a weaver: the full dump, each instruction's offset and links, the pointers.
    /// </summary>
    private static string State(ILWeaver weaver)
    {
        var text = new StringBuilder(IlAssert.DumpFull(weaver.Instructions, weaver.Variables, weaver.ExceptionHandlers));
        for (var i = 0; i < weaver.Instructions.Count; i++)
        {
            var instruction = weaver.Instructions[i];
            text.Append(CultureInfo.InvariantCulture, $"{i}: {instruction.Offset} {instruction.Previous?.Offset} {instruction.Next?.Offset}\n");
        }

        return text.Append(CultureInfo.InvariantCulture, $"pointer {weaver.Pointer} original {weaver.OriginalPointer}\n").ToString();
    }

    /// <summary>
    /// The edits a hook made before the snapshot: nops at the start.
    /// </summary>
    private static void Before(ILWeaver weaver)
    {
        weaver.Pointer = 0;
        weaver.OriginalPointer = 0;
        weaver.Add(Instruction.Create(OpCodes.Nop));
        weaver.Add(Instruction.Create(OpCodes.Nop));
    }

    /// <summary>
    /// The edits of a hook that then fails: a variable, enough code to promote short branches, a redirect, a switch entry changed in
    /// place, a removal that takes a whole try block and its handlers with it, and pointers moved.
    /// </summary>
    private static void Failing(ILWeaver weaver)
    {
        var variable = weaver.AddVariable(weaver.Module.TypeSystem.Int32);
        weaver.Pointer = 4;
        for (var i = 0; i < 70; i++)
        {
            weaver.Add(Instruction.Create(OpCodes.Ldc_I4, i));
            weaver.Stloc(variable);
        }

        var switchInstruction = weaver.Instructions.First(i => i.OpCode.Code == Code.Switch);
        var table = (Instruction[])switchInstruction.Operand;
        table[0] = weaver.Instructions[^1];

        var firstBranch = weaver.Instructions.First(i => i.Operand is Instruction);
        firstBranch.Operand = weaver.Instructions[0];

        var tryStart = weaver.ExceptionHandlers[0].TryStart;
        weaver.Pointer = weaver.Instructions.IndexOf(tryStart);
        Assert.True(weaver.RemoveAfter(1));
        weaver.Remove(weaver.Instructions[1]);
        weaver.OriginalPointer = 99;
        weaver.ExceptionHandlers.Clear();
        weaver.Variables.Clear();
    }

    /// <summary>
    /// The edits of the next hook, run after the rollback: inserts that push branches out of short range again.
    /// </summary>
    private static void After(ILWeaver weaver)
    {
        weaver.Pointer = weaver.Instructions.Count - 1;
        for (var i = 0; i < 40; i++)
        {
            weaver.Add(Instruction.Create(OpCodes.Ldc_I4, 1000 + i));
            weaver.Add(Instruction.Create(OpCodes.Pop));
        }

        weaver.Pointer = 3;
        for (var i = 0; i < 40; i++)
        {
            weaver.Add(Instruction.Create(OpCodes.Nop));
        }
    }

    [Fact]
    public void Restore_brings_back_every_instruction_operand_variable_handler_and_pointer()
    {
        using var method = WeaverTestMethod.Compile(_shapes, "S", "M");
        var weaver = method.Weaver();
        Before(weaver);
        var expected = State(weaver);
        var switchTable = (Instruction[])weaver.Instructions.First(i => i.OpCode.Code == Code.Switch).Operand;
        var tableBefore = switchTable.ToArray();

        var snapshot = weaver.Snapshot();
        Failing(weaver);
        Assert.NotEqual(expected, State(weaver));
        weaver.Restore(snapshot);

        Assert.Equal(expected, State(weaver));
        Assert.Equal(tableBefore, switchTable);
    }

    [Fact]
    public void A_restored_weaver_behaves_like_one_that_never_saw_the_failed_edits()
    {
        using var restoredMethod = WeaverTestMethod.Compile(_shapes, "S", "M");
        using var cleanMethod = WeaverTestMethod.Compile(_shapes, "S", "M");
        var restored = restoredMethod.Weaver();
        var clean = cleanMethod.Weaver();

        Before(restored);
        var snapshot = restored.Snapshot();
        Failing(restored);
        restored.Restore(snapshot);
        After(restored);

        Before(clean);
        After(clean);

        Assert.Equal(State(clean), State(restored));
        restored.Apply(restoredMethod.Body);
        clean.Apply(cleanMethod.Body);
        var (_, restoredBack) = restoredMethod.RoundTrip();
        var (_, cleanBack) = cleanMethod.RoundTrip();
        Assert.Equal(IlAssert.DumpFull(cleanBack), IlAssert.DumpFull(restoredBack));
    }

    [Fact]
    public void A_snapshot_can_be_restored_more_than_once()
    {
        using var method = WeaverTestMethod.Compile(_shapes, "S", "M");
        var weaver = method.Weaver();
        var expected = State(weaver);
        var snapshot = weaver.Snapshot();

        Failing(weaver);
        weaver.Restore(snapshot);
        Failing(weaver);
        weaver.Restore(snapshot);

        Assert.Equal(expected, State(weaver));
    }

    [Fact]
    public void Restore_rejects_a_snapshot_of_another_weaver()
    {
        using var first = WeaverTestMethod.Compile(_shapes, "S", "M");
        using var second = WeaverTestMethod.Compile(_shapes, "S", "M");
        var snapshot = first.Weaver().Snapshot();

        Assert.Throws<ArgumentException>(() => second.Weaver().Restore(snapshot));
    }
}
