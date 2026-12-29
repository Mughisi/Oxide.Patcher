using System.Collections.Immutable;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Text;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;
using Xunit;
using static Oxide.Patcher.App.Editor.LayoutCorpus;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// Which lines the C# view shows, and which hook each of them is of.
/// </summary>
public sealed class CodeLayoutTests
{
    private static readonly ImmutableArray<ScopeSymbol> _scope = [new(ScopeKind.This, "this", "this", "Player"), new(ScopeKind.Parameter, "a0", "amount", "int")];

    private static SimpleHook Own { get; } = Hook("Own", 6) with { ArgumentBehavior = ArgumentBehavior.All };

    private static string Describe(CodeLine line) => line.Kind switch
    {
        CodeLineKind.HookHeader => $"--- {line.Text} | {line.Detail}",
        _ => $"{line.Number?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "+"} {line.Kind} {line.Text}",
    };

    private static string[] Shown(ImmutableArray<CodeLine> lines) => [.. lines.Select(Describe)];

    [Fact]
    public void Without_hooks_the_lines_are_those_of_the_code()
    {
        var lines = CodeLayout.Of(PlainCode, null, null, null, [], _scope);

        Assert.Equal(PlainCode.Text.Split('\n'), lines.Select(static line => line.Text));
        Assert.All(lines, static line => Assert.Equal(CodeLineKind.Game, line.Kind));
        Assert.Equal([1, 2, 3, 4, 5], lines.Select(static line => line.SourceLine!.Value));
        Assert.Equal([1, 2, 3, 4, 5], lines.Select(static line => line.Number!.Value));
    }

    [Fact]
    public void Hook_lines_carry_a_plus_and_do_not_change_the_numbers_of_the_game_lines()
    {
        var earlier = Hook("A");

        var lines = CodeLayout.Of(HookedCode, Preview(13, null, (earlier, 0, 6)), Own, 6, [earlier, Own], _scope);

        Assert.Equal(
            [
                "1 Game public void Heal(int amount)",
                "2 Game {",
                "--- A | hook 1 · 4 lines",
                "3 EarlierHook     if (Interface.CallHook(\"A\", this) != null)",
                "4 EarlierHook     {",
                "5 EarlierHook         return;",
                "6 EarlierHook     }",
                "--- Own | this hook · 1 line",
                "+ OwnHook     Interface.CallHook(\"Own\", this, amount);",
                "7 Game     Health += amount;",
                "8 Game }",
            ],
            Shown(lines));
        Assert.Equal([1, 2, null, 3, 4, 5, 6, null, null, 7, 8], lines.Select(static line => line.SourceLine));
        Assert.All(lines.Skip(3).Take(4), line => Assert.Equal(earlier.Id, line.Hook));
        Assert.All(lines.Skip(7).Take(2), static line => Assert.Equal(Own.Id, line.Hook));
        Assert.True(lines[7].IsOwn && lines[8].IsOwn);
        Assert.False(lines[2].IsOwn);
        Assert.Null(lines[9].Hook);
    }

    [Fact]
    public void A_line_belongs_to_a_hook_only_when_all_its_instructions_do()
    {
        var earlier = Hook("A");

        // The first statement starts with three instructions of the hook, but has some of the game.
        var lines = CodeLayout.Of(PlainCode, Preview(9, null, (earlier, 0, 3)), null, null, [earlier], _scope);

        Assert.All(lines, static line => Assert.Equal(CodeLineKind.Game, line.Kind));
    }

    [Fact]
    public void A_return_without_instructions_of_its_own_goes_with_the_block_of_the_hook()
    {
        var earlier = Hook("A");

        // The decompiler gives such a "return;" no statement: its instruction counts to the statement that follows.
        var code = Code(Hooked, (3, 0, 5), (7, 5, 12), (8, 12, 13));

        var lines = CodeLayout.Of(code, Preview(13, null, (earlier, 0, 6)), null, null, [earlier], _scope);

        Assert.Equal([3, 4, 5, 6], lines.Where(static line => line.Kind == CodeLineKind.EarlierHook).Select(static line => line.SourceLine!.Value));
        Assert.Equal("hook 1 · 4 lines", lines.Single(static line => line.Kind == CodeLineKind.HookHeader).Detail);
    }

    [Fact]
    public void Headers_name_the_hook()
    {
        var earlier = Hook("A");
        var second = Hook("B", order: 1);
        var preview = Preview(13, null, (earlier, 0, 6), (second, 6, 12));

        // Instruction 12 is where the closing statement starts; instruction 8 is in the middle of the statement on line 7.
        var lines = CodeLayout.Of(HookedCode, preview, Own, 12, [earlier, second, Own], _scope);

        Assert.Equal(
            ["--- A | hook 1 · 4 lines", "--- B | hook 2 · 1 line", "--- Own | this hook · 1 line"],
            lines.Where(static line => line.Kind == CodeLineKind.HookHeader).Select(Describe));

        var inside = CodeLayout.Of(HookedCode, Preview(13, null, (earlier, 0, 6)), Own, 8, [earlier, Own], _scope);

        Assert.Equal("--- Own | this hook · 1 line · inside the statement below", Describe(inside.Single(static line => line.IsOwn && line.Kind == CodeLineKind.HookHeader)));
        Assert.Equal(7, inside[inside.IndexOf(inside.Last(static line => line.IsOwn)) + 1].SourceLine);
    }

    [Fact]
    public void Lines_of_the_own_hook_are_indented_like_the_line_they_stand_before()
    {
        var hook = Own with { ReturnBehavior = ReturnBehavior.ExitWhenNonNull, ArgumentBehavior = ArgumentBehavior.None, Signature = Own.Signature with { ReturnType = "System.Void" } };

        var before = CodeLayout.Of(PlainCode, null, hook, 6, [hook], _scope);

        Assert.Equal(
            ["    if (Interface.CallHook(\"Own\") != null)", "    {", "        return;", "    }"],
            before.Where(static line => line.Kind == CodeLineKind.OwnHook).Select(static line => line.Text));
        Assert.Equal(4, before[before.IndexOf(before.Last(static line => line.IsOwn)) + 1].SourceLine);

        // Before the brace that closes the method the hook is inside the method, not level with the brace.
        var code = Code("public void Heal(int amount)\n{\n    Health += amount;\n}", (3, 0, 6), (4, 6, 7));
        var last = CodeLayout.Of(code, null, Own, 6, [Own], _scope);

        Assert.Equal("    Interface.CallHook(\"Own\", this, amount);", last.Single(static line => line.Kind == CodeLineKind.OwnHook).Text);
    }

    [Fact]
    public void The_header_and_the_lines_of_a_flagged_hook_that_is_shown_say_so()
    {
        var own = Own with { Flagged = true };

        var lines = CodeLayout.Of(PlainCode, null, own, 6, [own], _scope);

        Assert.All(lines.Where(static line => line.Hook is not null), static line => Assert.True(line.IsOwn && line.IsFlagged));
        Assert.Contains(lines, static line => line.Kind == CodeLineKind.OwnHook);
    }

    [Fact]
    public void The_rest_of_an_earlier_hooks_lines_has_its_header_again_after_a_drawn_block()
    {
        var earlier = Hook("A");

        // The shown hook goes before "return;", inside the block of the earlier one.
        var lines = CodeLayout.Of(HookedCode, Preview(13, null, (earlier, 0, 6)), Own, 5, [earlier, Own], _scope);

        Assert.Equal(
            [
                "1 Game public void Heal(int amount)",
                "2 Game {",
                "--- A | hook 1 · 4 lines",
                "3 EarlierHook     if (Interface.CallHook(\"A\", this) != null)",
                "4 EarlierHook     {",
                "--- Own | this hook · 1 line",
                "+ OwnHook         Interface.CallHook(\"Own\", this, amount);",
                "--- A | hook 1 · 2 lines",
                "5 EarlierHook         return;",
                "6 EarlierHook     }",
                "7 Game     Health += amount;",
                "8 Game }",
            ],
            Shown(lines));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Without_a_preview_a_flagged_hook_that_counts_the_hooks_before_it_is_not_drawn_beside_one_of_them(bool before)
    {
        var applied = Hook("A", order: before ? 0 : 2);
        var flagged = Hook("F", 3, IndexBase.Modified, order: 1) with { Flagged = true };
        HookDefinition[] hooks = before ? [applied, flagged, Own] : [flagged, applied, Own];

        // The code is the game's, which has no hook in it: the number of the flagged one counts a body this is not.
        var lines = CodeLayout.Of(PlainCode, null, Own, 6, hooks, _scope);

        Assert.DoesNotContain(lines, line => line.Hook == flagged.Id);

        // With nothing before the shown hook the game's body is the one it counts.
        var alone = CodeLayout.Of(PlainCode, null, Own, 6, [flagged, Own], _scope);

        Assert.Contains(alone, line => line.Hook == flagged.Id);
    }

    [Fact]
    public void The_lines_of_a_hook_that_is_gone_are_left_out()
    {
        var gone = Hook("A");

        var lines = CodeLayout.Of(HookedCode, Preview(13, null, (gone, 0, 6)), Own, 6, [Own], _scope);

        Assert.Equal(
            ["1 Game public void Heal(int amount)", "2 Game {", "--- Own | this hook · 1 line", "+ OwnHook     Interface.CallHook(\"Own\", this, amount);", "7 Game     Health += amount;", "8 Game }"],
            Shown(lines));
    }

    [Fact]
    public void A_flagged_earlier_hook_is_drawn_only_when_its_place_is_certain()
    {
        var applied = Hook("A");
        var flagged = Hook("F", 3, order: 1) with { Flagged = true };

        // A number of the game method is certain whatever the hooks before it do: instruction 3 of the game is row 9, in the statement on line 7.
        var original = CodeLayout.Of(HookedCode, Preview(13, null, (applied, 0, 6)), Own, 6, [applied, flagged, Own], _scope);

        Assert.Equal("--- F | hook 2, flagged: proposed position · 1 line · inside the statement below", Describe(original.Single(line => line.Hook == flagged.Id && line.Kind == CodeLineKind.HookHeader)));
        var drawn = original.Single(line => line.Hook == flagged.Id && line.Kind == CodeLineKind.EarlierHook);
        Assert.True(drawn.IsFlagged);
        Assert.Null(drawn.SourceLine);
        Assert.Null(drawn.Number);
        Assert.Equal("    Interface.CallHook(\"F\");", drawn.Text);

        // It stands before the shown hook, which goes before the same statement.
        Assert.True(original[original.IndexOf(drawn) + 1].IsOwn);
        Assert.Equal(7, original[original.IndexOf(drawn) + 3].SourceLine);

        // A number that counts the hooks before it is certain when none that changes the method lies between it and the shown hook.
        var modified = flagged with { InjectionIndex = 6, IndexBase = IndexBase.Modified };
        var certain = CodeLayout.Of(HookedCode, Preview(13, null, (applied, 0, 6)), Own, 6, [applied, modified, Own], _scope);

        Assert.Contains(certain, line => line.Hook == flagged.Id);

        var between = Hook("B", order: 2);
        var uncertain = CodeLayout.Of(HookedCode, Preview(13, null, (applied, 0, 3), (between, 3, 6)), Own, 6, [applied, modified, between, Own], _scope);

        Assert.DoesNotContain(uncertain, line => line.Hook == flagged.Id);
    }

    [Theory]
    [InlineData("A();", "A();|B();", "3|+")]
    [InlineData("A();", "B();|A();", "+|3")]
    [InlineData("A(1);", "A(2);|B();", "3|+")]
    [InlineData("if (a)", "c = 1;|if (a && c)", "+|3")]
    [InlineData("A();|B();|C();", "C();", "5")]
    [InlineData("A();|B();", "A();|X();|B();", "3|+|4")]
    [InlineData("A(1);", "x = 1;|y = 2;", "+|3")]
    public void An_added_line_has_the_number_of_the_struck_line_it_stands_for(string struck, string added, string numbers)
    {
        var old = struck.Split('|');

        var lines = Changed(old, new ChangedStatements(3, old.Length, [.. added.Split('|').Select(static line => "    " + line)]));

        Assert.Equal(numbers, string.Join('|', lines.Where(static line => line.Kind == CodeLineKind.OwnHook).Select(static line => line.Number?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "+")));
    }

    [Fact]
    public void A_remark_of_the_decompiler_among_the_changed_lines_is_not_struck_and_takes_no_number()
    {
        var lines = Changed(["A(1);", "//IL_0001: Unknown result type", "B(1);"], new ChangedStatements(3, 3, ["//IL_0002: Expected O, but got I4", "    A(2);", "    B(2);"]));

        Assert.Equal([3, 5], lines.Where(static line => line.IsStruck).Select(static line => line.Number!.Value));
        Assert.Equal([null, 3, 5], lines.Where(static line => line.Kind == CodeLineKind.OwnHook).Select(static line => line.Number));
    }

    // A method with these lines, from line 3 on, and a hook that changes them.
    private static ImmutableArray<CodeLine> Changed(string[] body, ChangedStatements change)
    {
        var code = new DecompiledMethod("void M()\n{\n" + string.Concat(body.Select(static line => "    " + line + "\n")) + "}", [], default, [0], 1);

        return CodeLayout.Of(code, null, Own, null, [Own], _scope, change);
    }
}
