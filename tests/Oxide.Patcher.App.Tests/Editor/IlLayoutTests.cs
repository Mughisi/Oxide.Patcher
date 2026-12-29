using System.Collections.Immutable;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Text;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Xunit;
using static Oxide.Patcher.App.Editor.LayoutCorpus;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// Which rows the IL view shows, and which hook each of them is of.
/// </summary>
public sealed class IlLayoutTests
{
    private static string Describe(ListedInstructionRow row) => row.Kind switch
    {
        IlRowKind.HookHeader => $"--- {row.HookName} | {row.Detail}",
        _ => $"{row.NumberText} {row.Kind} {row.OpCode} {row.Operand}".TrimEnd(),
    };

    private static string[] Shown(ImmutableArray<ListedInstructionRow> rows) => [.. rows.Select(Describe)];

    [Fact]
    public void Headers_name_the_hook()
    {
        var earlier = Hook("A");
        var own = Hook("Own", 2);
        var inserted = Enumerable.Range(4, 6).Select(static i => Instruction(i, "ldstr", "\"Own\"")).ToArray();

        var rows = IlLayout.Of(Preview(6, Own(inserted), (earlier, 0, 2)), own, 4, [earlier, own]);

        Assert.Equal(
            ["--- A | hook 1 · 2 instructions", "0 EarlierHook ldarg_0 0", "1 EarlierHook ldarg_0 1", "2 Game ldarg_0 2", "3 Game ldarg_0 3", "--- Own | this hook · 6 instructions"],
            Shown(rows).Take(6));
        Assert.All(rows.Skip(6).Take(6), static row => Assert.Equal((IlRowKind.OwnHook, "+", string.Empty, -1), (row.Kind, row.NumberText, row.OffsetText, row.Index)));
        Assert.Equal(["4 Game ldarg_0 4", "5 Game ldarg_0 5"], Shown(rows).Skip(12));
        Assert.Equal(earlier.Id, rows[1].Hook);
        Assert.Equal(own.Id, rows[6].Hook);
        Assert.Null(rows[3].Hook);
    }

    [Fact]
    public void Removed_rows_stay_visible_with_their_number()
    {
        var own = Modify("Own", 1, 2, new InstructionData("nop", OpType.None, null, false));

        var rows = IlLayout.Of(Preview(5, Own(Instruction(1))), own, 1, [own]);

        Assert.Equal(
            ["0 Game ldarg_0 0", "--- Own | this hook · 1 instruction", "+ OwnHook nop", "1 Removed ldarg_0 1", "2 Removed ldarg_0 2", "3 Game ldarg_0 3", "4 Game ldarg_0 4"],
            Shown(rows));
        Assert.Equal("IL_0001", rows[3].OffsetText);
    }

    [Fact]
    public void A_branch_of_an_inserted_instruction_names_the_number_shown_beside_its_target()
    {
        // The hook removes instruction 1 and inserts two: in the body it makes, instruction 2 of before is at 3.
        var own = Modify("Own", 1, 1, new InstructionData("br_s", OpType.Instruction, "2", false), new InstructionData("nop", OpType.None, null, false));

        var rows = IlLayout.Of(Preview(4, Own(Instruction(1, "br.s", "-> 3"), Instruction(2, "br.s", "-> 0"))), own, 1, [own]);

        Assert.Equal(["+ OwnHook br_s 2", "+ OwnHook br_s 0"], Shown(rows).Skip(2).Take(2));
    }

    [Fact]
    public void Without_an_own_hook_the_rows_are_those_of_the_preview()
    {
        var earlier = Hook("A");

        var rows = IlLayout.Of(Preview(3, null, (earlier, 1, 2)), null, null, [earlier]);

        Assert.Equal(["0 Game ldarg_0 0", "--- A | hook 1 · 1 instruction", "1 EarlierHook ldarg_0 1", "2 Game ldarg_0 2"], Shown(rows));
        Assert.Equal([0, -1, 1, 2], rows.Select(static row => row.Index));
    }

    [Fact]
    public void Inserted_rows_show_their_operand_as_short_as_the_others_do()
    {
        var own = Modify("Own", 0, 0, new InstructionData("call", OpType.Method, null, false), new InstructionData("nop", OpType.None, null, false));
        var result = Own(Instruction(0, "call", "Oxide.Core|Oxide.Core.Interface|CallHook(System.String)"), Instruction(1, "ldstr", "\"x\"")) with { ShortOperands = ["CallHook(string)", null] };

        var rows = IlLayout.Of(Preview(1, result), own, 0, [own]);

        Assert.Equal(["CallHook(string)", "\"x\""], rows.Where(static row => row.Kind == IlRowKind.OwnHook).Select(static row => row.ShortOperand));
        Assert.StartsWith("Oxide.Core|", rows[1].Operand, StringComparison.Ordinal);
    }

    [Fact]
    public void Rows_of_a_hook_that_is_gone_are_left_out()
    {
        var gone = Hook("A");
        var kept = Hook("B", order: 1);

        var rows = IlLayout.Of(Preview(6, null, (gone, 1, 3), (kept, 3, 4)), null, null, [kept]);

        Assert.Equal(["0 Game ldarg_0 0", "--- B | hook 1 · 1 instruction", "3 EarlierHook ldarg_0 3", "4 Game ldarg_0 4", "5 Game ldarg_0 5"], Shown(rows));
        Assert.DoesNotContain(rows, row => row.Hook == gone.Id);
    }

    [Fact]
    public void A_hook_that_could_not_be_applied_has_no_rows()
    {
        var own = Modify("Own", 1, 2);
        var failed = new PreviewedOwnHook(HookOutcome.Failed, "no", []);

        var rows = IlLayout.Of(Preview(3, failed), own, 1, [own]);

        Assert.All(rows, static row => Assert.Equal(IlRowKind.Game, row.Kind));
        Assert.Equal(3, rows.Length);
    }
}
