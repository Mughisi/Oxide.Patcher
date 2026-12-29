using Oxide.Patcher.App.Text;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// Which lines are told to change, on made-up code: what the decompiler writes differently for reasons of its own, and what cannot be told.
/// </summary>
public sealed class StatementChangeTests
{
    [Fact]
    public void Using_lines_and_the_decompilers_remarks_are_no_change()
    {
        var before = Code("using System;\n\n//IL_0004: Unknown result type\nvoid M()\n{\n    A(1);\n}", S(6, 0, 3));
        var after = Code("using System;\nusing Oxide.Core;\n\n//IL_000a: Unknown result type\nvoid M()\n{\n    A(2);\n}", S(7, 0, 3));

        var (change, reason) = StatementChange.Of(before, after, 1, 1, 1);

        Assert.Null(reason);
        Assert.Equal((6, 1), (change!.FirstLine, change.Struck));
        Assert.Equal(["    A(2);"], change.Added);
    }

    [Fact]
    public void A_label_named_for_where_it_is_reads_as_the_same_label()
    {
        // One instruction of one byte more in front moves the label from 0003 to 0004.
        var before = Code("void M()\n{\n    A(1);\n    goto IL_0003;\n}", S(3, 0, 3), S(4, 3, 4));
        var after = Code("void M()\n{\n    A(1 + 1);\n    goto IL_0004;\n}", S(3, 0, 4), S(4, 4, 5));

        var (change, reason) = StatementChange.Of(before, after, 2, 0, 1);

        Assert.Null(reason);
        Assert.Equal((3, 1), (change!.FirstLine, change.Struck));
        Assert.Equal(["    A(1 + 1);"], change.Added);
    }

    [Fact]
    public void A_label_on_an_added_instruction_is_shown_by_its_own_name()
    {
        // The jump that is added goes to itself: an instruction the method without the hook does not have.
        var before = Code("void M()\n{\n    A();\n    B();\n}", S(3, 0, 1), S(4, 1, 3));
        var after = Code("void M()\n{\n    A();\n    goto IL_0001;\n    B();\n}", S(3, 0, 1), S(4, 1, 2), S(5, 2, 4));

        var (change, reason) = StatementChange.Of(before, after, 1, 0, 1);

        Assert.Null(reason);
        Assert.Equal(["    goto IL_0001;"], change!.Added);
    }

    [Fact]
    public void Statements_that_are_only_added_leave_the_condition_around_them_as_it_is()
    {
        var before = Code("void M()\n{\n    if (a)\n    {\n        B();\n    }\n}", S(3, 0, 2), S(5, 2, 3));

        // The jump of the condition is taken out and put in again, with a statement in the block.
        var after = Code("void M()\n{\n    if (a)\n    {\n        C();\n        B();\n    }\n}", S(3, 0, 2), S(5, 2, 3), S(6, 3, 4));

        var (change, reason) = StatementChange.Of(before, after, 1, 1, 2);

        Assert.Null(reason);
        Assert.Equal((5, 0), (change!.FirstLine, change.Struck));
        Assert.Equal(["        C();"], change.Added);
    }

    [Fact]
    public void Conditions_that_become_one_are_struck_with_the_jumps_between_them()
    {
        // The jump of the "return" stands apart from the conditions, so nothing but its place says it goes with them.
        var before = Code("void M()\n{\n    if (a)\n    {\n        return;\n    }\n    if (b)\n    {\n        B();\n    }\n}", S(3, 1, 3), S(5, 0, 1), S(7, 3, 5), S(9, 5, 6));
        var after = Code("void M()\n{\n    if (!a && b)\n    {\n        B();\n    }\n}", S(3, 1, 5), S(5, 5, 6));

        var (change, reason) = StatementChange.Of(before, after, 2, 1, 1);

        Assert.Null(reason);
        Assert.Equal((3, 5), (change!.FirstLine, change.Struck));
        Assert.Equal(["    if (!a && b)"], change.Added);
        Assert.False(change.IsBlock);
    }

    [Fact]
    public void A_difference_that_is_not_of_the_changed_instructions_is_told_as_the_whole_block_that_reads_differently()
    {
        var before = Code("void M()\n{\n    A(1);\n    B();\n    C(x);\n}", S(3, 0, 2), S(4, 2, 3), S(5, 3, 5));
        var after = Code("void M()\n{\n    A(2);\n    B();\n    C(y);\n}", S(3, 0, 2), S(4, 2, 3), S(5, 3, 5));

        var (change, reason) = StatementChange.Of(before, after, 1, 1, 1);

        Assert.Null(reason);
        Assert.Equal((3, 3), (change!.FirstLine, change.Struck));
        Assert.Equal(["    A(2);", "    B();", "    C(y);"], change.Added);
        Assert.True(change.IsBlock);
    }

    [Fact]
    public void A_block_that_is_written_differently_is_struck_whole_and_added_as_it_reads()
    {
        var before = Code("void M()\n{\n    if (a)\n    {\n        B();\n        return;\n    }\n    C();\n}", S(3, 0, 1), S(5, 1, 3), S(6, 3, 4), S(8, 4, 6));
        var after = Code("void M()\n{\n    if (!a)\n    {\n        C();\n    }\n    else\n    {\n        B();\n    }\n}", S(3, 0, 1), S(5, 1, 3), S(9, 3, 5));

        var (change, reason) = StatementChange.Of(before, after, 0, 1, 1);

        Assert.Null(reason);
        Assert.Equal((3, 6), (change!.FirstLine, change.Struck));
        Assert.Equal(["    if (!a)", "    {", "        C();", "    }", "    else", "    {", "        B();", "    }"], change.Added);
    }

    [Fact]
    public void A_block_takes_its_braces_and_what_opens_them_along()
    {
        // Only a brace and a statement change places.
        var before = Code("void M()\n{\n    if (a)\n    {\n        A();\n    }\n    X();\n}", S(3, 0, 2), S(5, 2, 3), S(7, 3, 5));
        var after = Code("void M()\n{\n    if (a)\n    {\n        A();\n        X();\n    }\n}", S(3, 0, 2), S(5, 2, 3), S(6, 3, 5));

        var (change, reason) = StatementChange.Of(before, after, 1, 1, 1);

        Assert.Null(reason);
        Assert.Equal((3, 5), (change!.FirstLine, change.Struck));
        Assert.Equal(["    if (a)", "    {", "        A();", "        X();", "    }"], change.Added);
    }

    [Fact]
    public void A_block_takes_a_statement_of_several_lines_whole()
    {
        var before = Code("void M()\n{\n    Foo(new Bar\n    {\n        x = 1\n    });\n    B(x);\n}", new StatementSpan(3, 6, 0, 3, 0, 3, 0), S(7, 3, 5));
        var after = Code("void M()\n{\n    Foo(new Bar\n    {\n        x = 2\n    });\n    B(y);\n}", new StatementSpan(3, 6, 0, 3, 0, 3, 0), S(7, 3, 5));

        var (change, reason) = StatementChange.Of(before, after, 1, 1, 1);

        Assert.Null(reason);
        Assert.Equal((3, 5), (change!.FirstLine, change.Struck));
        Assert.Equal(["    Foo(new Bar", "    {", "        x = 2", "    });", "    B(y);"], change.Added);
    }

    [Theory]
    [InlineData(15, true)]
    [InlineData(16, false)]
    public void A_block_of_more_than_fifteen_lines_is_not_shown(int lines, bool shown)
    {
        // The first and the last statement change; those between are struck with them.
        static DecompiledMethod Of(int lines, string value) => Code(
            "void M()\n{\n" + string.Concat(Enumerable.Range(0, lines).Select(i => $"    A{i}({(i == 0 || i == lines - 1 ? value : "0")});\n")) + "}",
            [.. Enumerable.Range(0, lines).Select(static i => S(3 + i, i, i + 1))]);

        var (change, reason) = StatementChange.Of(Of(lines, "1"), Of(lines, "2"), 0, 1, 1);

        Assert.Equal(shown ? lines : null, change?.Struck);
        Assert.Equal(shown ? null : StatementChange.TooLarge, reason);
    }

    [Fact]
    public void A_remark_the_method_only_has_with_the_hook_is_shown_with_it_and_one_it_had_is_not()
    {
        var before = Code("void M()\n{\n    //IL_0001: Unknown result type\n    A(1);\n}", S(4, 0, 3));
        var after = Code("//IL_0002: Expected O, but got I4\nvoid M()\n{\n    //IL_0007: Unknown result type\n    A(2);\n}", S(5, 0, 3));

        var (change, reason) = StatementChange.Of(before, after, 1, 1, 1);

        Assert.Null(reason);
        Assert.Equal((4, 1), (change!.FirstLine, change.Struck));
        Assert.Equal(["//IL_0002: Expected O, but got I4", "    A(2);"], change.Added);
    }

    [Fact]
    public void A_method_that_reads_the_same_but_for_a_new_remark_says_the_remark()
    {
        var before = Code("void M()\n{\n    A(1);\n}", S(3, 0, 3));
        var after = Code("void M()\n{\n    //IL_0001: Expected O, but got I4\n    A(1);\n}", S(4, 0, 3));

        var (change, reason) = StatementChange.Of(before, after, 1, 1, 1);

        Assert.Null(change);
        Assert.Equal(StatementChange.ReadsTheSame + " With the hook the decompiler remarks: IL_0001: Expected O, but got I4.", reason);
    }

    [Fact]
    public void Lines_only_the_method_with_the_hook_has_are_told_with_the_line_they_stand_in_front_of()
    {
        var before = Code("void M()\n{\n    A();\n}", S(3, 0, 1));
        var after = Code("using Oxide.Core;\n\nvoid M()\n{\n    A();\n    H();\n}", S(5, 0, 1), S(6, 1, 2));

        var added = Assert.Single(StatementChange.Added(before, after, 1, 0, 1));

        // In front of the closing brace; the "using" line is not one of them.
        Assert.Equal(4, added.Before);
        Assert.Equal(["    H();"], added.Lines);
    }

    [Fact]
    public void Added_lines_in_several_places_are_told_each_at_its_own()
    {
        var before = Code("void M()\n{\n    A();\n    B();\n}", S(3, 0, 1), S(4, 1, 2));
        var after = Code("void M()\n{\n    H();\n    A();\n    B();\n    H();\n}", S(3, 0, 1), S(4, 1, 2), S(5, 2, 3), S(6, 3, 4));

        var added = StatementChange.Added(before, after, 0, 0, 1);

        Assert.Equal([3, 5], added.Select(static block => block.Before));
        Assert.All(added, static block => Assert.Equal(["    H();"], block.Lines));
    }

    [Fact]
    public void An_added_block_keeps_its_braces_together()
    {
        var before = Code("void M()\n{\n    if (a)\n    {\n        B();\n    }\n}", S(3, 0, 2), S(5, 2, 3));
        var after = Code("void M()\n{\n    if (a)\n    {\n        B();\n    }\n    if (c)\n    {\n        D();\n    }\n}", S(3, 0, 2), S(5, 2, 3), S(7, 3, 5), S(9, 5, 6));

        var added = Assert.Single(StatementChange.Added(before, after, 3, 0, 3));

        Assert.Equal(7, added.Before);
        Assert.Equal(["    if (c)", "    {", "        D();", "    }"], added.Lines);
    }

    [Fact]
    public void A_line_that_reads_like_one_of_an_earlier_hook_is_the_one_the_hooks_say()
    {
        var before = Code("void M()\n{\n    H();\n}", S(3, 0, 1));
        var after = Code("void M()\n{\n    H();\n    H();\n}", S(3, 0, 1), S(4, 1, 2));
        var earlier = new HookId("earlier");
        var own = new HookId("own");
        HookId?[] shown = [null, null, earlier, null];

        // The first of the two is the new one here, the second there.
        Assert.Equal(3, Assert.Single(StatementChange.Added(before, after, 0, 0, 1, shown, [null, null, own, earlier, null])).Before);
        Assert.Equal(4, Assert.Single(StatementChange.Added(before, after, 1, 0, 1, shown, [null, null, earlier, own, null])).Before);
    }

    [Theory]
    [InlineData("void M()\n{\n    A(2);\n    H();\n}")]
    [InlineData("void M()\n{\n    H();\n}")]
    [InlineData("void M()\n{\n    A(1);\n}")]
    [InlineData("using Oxide.Core;\n\nvoid M()\n{\n    A(1);\n}")]
    [InlineData("void M()\n{\n    A(1);\n\n}")]
    public void Nothing_is_told_where_a_line_is_reworded_or_gone_or_none_is_added(string text)
    {
        var before = Code("void M()\n{\n    A(1);\n}", S(3, 0, 1));
        var after = Code(text, S(3, 0, 1));

        Assert.Empty(StatementChange.Added(before, after, 1, 0, 1));
    }

    [Fact]
    public void Remarks_only_the_method_with_the_hook_has_come_in_front_of_the_added_lines()
    {
        var before = Code("//IL_0000: Unknown result type\nvoid M()\n{\n    A();\n}", S(4, 0, 1));
        var after = Code("//IL_0000: Unknown result type\n//IL_0001: Expected O, but got I4\nvoid M()\n{\n    A();\n    H();\n}", S(5, 0, 1), S(6, 1, 2));

        var added = Assert.Single(StatementChange.Added(before, after, 1, 0, 1));

        Assert.Equal(5, added.Before);
        Assert.Equal(["//IL_0001: Expected O, but got I4", "    H();"], added.Lines);
    }

    [Fact]
    public void Whether_the_method_reads_differently_disregards_using_lines_and_remarks()
    {
        var before = Code("void M()\n{\n    A(1);\n}", S(3, 0, 1));

        Assert.False(StatementChange.Differs(before, Code("using Oxide.Core;\n\n//IL_0000: x\nvoid M()\n{\n    A(1);\n}", S(6, 0, 1)), 1, 0, 1));
        Assert.True(StatementChange.Differs(before, Code("void M()\n{\n    A(2);\n}", S(3, 0, 1)), 1, 0, 1));
    }

    [Fact]
    public void A_name_written_with_more_of_its_namespace_is_the_same_name()
    {
        // With a "using" of the hook's the decompiler writes names that would be taken for another with their namespace.
        var before = Code(
            "using Facepunch;\nusing Facepunch.Rust;\nusing UnityEngine;\n\nvoid M()\n{\n    Analytics.Azure.Log(this, Random.value, CommandLine.Full);\n}",
            S(7, 0, 1));
        var after = Code(
            "using Facepunch;\nusing Facepunch.Rust;\nusing Oxide.Core;\nusing UnityEngine;\n\nvoid M()\n{\n    Facepunch.Rust.Analytics.Azure.Log(this, UnityEngine.Random.value, Facepunch.CommandLine.Full);\n    UnityEngine.Debug.Log(1);\n}",
            S(8, 0, 1), S(9, 1, 2));

        var added = Assert.Single(StatementChange.Added(before, after, 1, 0, 1));

        // In front of the brace; the new line reads as the method with the hook has it.
        Assert.Equal(8, added.Before);
        Assert.Equal(["    UnityEngine.Debug.Log(1);"], added.Lines);
        Assert.True(StatementChange.Differs(before, after, 1, 0, 1));
    }

    [Theory]
    [InlineData("Random.value", "UnityEngine.Random.value")]
    [InlineData("UnityEngine.Random.value", "Random.value")]
    [InlineData("Pick<Random>(a?.b, new Random[1])", "Pick<UnityEngine.Random>(a?.b, new UnityEngine.Random[1])")]
    [InlineData("Say(\"a \\\" b\", 'c', Random.value) /* d */", "Say(\"a \\\" b\", 'c', UnityEngine.Random.value) /* d */")]
    public void Either_side_may_be_the_longer_one(string without, string with)
    {
        var before = Code($"using UnityEngine;\n\nvoid M()\n{{\n    {without};\n}}", S(5, 0, 1));
        var after = Code($"using UnityEngine;\n\nvoid M()\n{{\n    {with};\n}}", S(5, 0, 1));

        Assert.False(StatementChange.Differs(before, after, 1, 0, 1));
    }

    [Theory]
    [InlineData("A(Random.value)", "A(UnityEngine.Random.range)")]
    [InlineData("A(Random.value)", "A(UnityEngine.Randomizer.value)")]
    [InlineData("A(Random.value)", "A(Other.Random.value)")]
    [InlineData("A(Value)", "A(player.Value)")]
    [InlineData("A(x.Random)", "A(x.UnityEngine.Random)")]
    [InlineData("A(x?.Random)", "A(x?.UnityEngine.Random)")]
    [InlineData("A(x->Random)", "A(x->UnityEngine.Random)")]
    [InlineData("A(x::Random)", "A(x::UnityEngine.Random)")]
    [InlineData("A(\"Random\")", "A(\"UnityEngine.Random\")")]
    [InlineData("A(@\"x \"\" Random\")", "A(@\"x \"\" UnityEngine.Random\")")]
    [InlineData("A($\"{Random.value}\")", "A($\"{UnityEngine.Random.value}\")")]
    [InlineData("A(); // Random", "A(); // UnityEngine.Random")]
    [InlineData("A(); /* Random */", "A(); /* UnityEngine.Random */")]
    [InlineData("A(Random.value)", "  A(UnityEngine.Random.value)")]
    [InlineData("A(Random)", "A(UnityEngine.Random, 1)")]
    [InlineData("A(a++ + b)", "A(a + ++b)")]
    [InlineData("A(a-- - b)", "A(a - --b)")]
    [InlineData("A(a < = b)", "A(a <= b)")]
    public void Any_other_difference_is_one(string without, string with)
    {
        var before = Code($"using UnityEngine;\n\nvoid M()\n{{\n    {without};\n}}", S(5, 0, 1));
        var after = Code($"using UnityEngine;\n\nvoid M()\n{{\n    {with};\n    H();\n}}", S(5, 0, 1), S(6, 1, 2));

        Assert.Empty(StatementChange.Added(before, after, 1, 0, 1));
        Assert.True(StatementChange.Differs(before, after, 1, 0, 1));
    }

    [Fact]
    public void A_namespace_the_shorter_side_does_not_import_is_not_left_out_of_it()
    {
        var before = Code("void M()\n{\n    A(Random.value);\n}", S(3, 0, 1));
        var after = Code("using UnityEngine;\n\nvoid M()\n{\n    A(UnityEngine.Random.value);\n    H();\n}", S(5, 0, 1), S(6, 1, 2));

        Assert.Empty(StatementChange.Added(before, after, 1, 0, 1));
    }

    [Fact]
    public void Where_instructions_are_removed_a_longer_name_may_be_another_one()
    {
        var before = Code("using UnityEngine;\n\nvoid M()\n{\n    A(Random.value);\n}", S(5, 0, 1));
        var after = Code("using UnityEngine;\n\nvoid M()\n{\n    A(UnityEngine.Random.value);\n    H();\n}", S(5, 0, 1), S(6, 1, 2));

        Assert.Empty(StatementChange.Added(before, after, 0, 1, 2));
    }

    [Fact]
    public void A_name_is_the_same_only_in_a_line_that_stands_for_the_same_instructions()
    {
        // "Debug" can be a type of the game, and the line with the namespace a call of the hook's to the other one.
        var before = Code("using UnityEngine;\n\nvoid M()\n{\n    Debug.Log(1);\n}", S(5, 0, 1));
        var after = Code(
            "using UnityEngine;\n\nvoid M()\n{\n    UnityEngine.Debug.Log(1);\n    if (x)\n    {\n        Debug.Log(1);\n    }\n}",
            S(5, 0, 1), S(6, 1, 2), S(8, 2, 3));

        Assert.Empty(StatementChange.Added(before, after, 0, 0, 2));
        Assert.True(StatementChange.Differs(before, after, 0, 0, 2));
    }

    [Fact]
    public void A_line_without_instructions_is_compared_as_written()
    {
        var before = Code("using UnityEngine;\n\nvoid M()\n{\n    Random value;\n    A();\n}", S(6, 0, 1));
        var after = Code("using UnityEngine;\n\nvoid M()\n{\n    UnityEngine.Random value;\n    A();\n    H();\n}", S(6, 0, 1), S(7, 1, 2));

        Assert.Empty(StatementChange.Added(before, after, 1, 0, 1));
    }

    [Fact]
    public void A_name_inside_a_comment_of_several_lines_is_not_one()
    {
        static StatementSpan Lines(int from, int to) => new(from, to, 0, 1, 0, 1, 0);

        var before = Code("using UnityEngine;\n\nvoid M()\n{\n    A( /*\n    Random\n    */ );\n}", Lines(5, 7));
        var after = Code("using UnityEngine;\n\nvoid M()\n{\n    A( /*\n    UnityEngine.Random\n    */ );\n    H();\n}", Lines(5, 7), S(8, 1, 2));

        Assert.Empty(StatementChange.Added(before, after, 1, 0, 1));
    }

    [Fact]
    public void Of_lines_that_read_alike_at_the_end_the_first_is_found_first()
    {
        var before = Code("void M()\n{\n    Y();\n    Z();\n}", S(3, 0, 1), S(4, 1, 2));
        var after = Code("void M()\n{\n    W();\n    Y();\n    Z();\n    V();\n    Z();\n}", S(3, 0, 1), S(4, 1, 2), S(5, 2, 3), S(6, 3, 4), S(7, 4, 5));

        var added = StatementChange.Added(before, after, 0, 0, 1);

        Assert.Equal([3, 5], added.Select(static block => block.Before));
        Assert.Equal(["    W();", "    V();", "    Z();"], added.SelectMany(static block => block.Lines));
    }

    [Fact]
    public void A_line_added_to_a_large_method_is_found_without_comparing_every_line_with_every_other()
    {
        var body = Enumerable.Range(0, 3000).Select(static i => $"    A{i}();").ToList();
        var spans = Enumerable.Range(0, body.Count).Select(static i => S(i + 3, i, i + 1)).ToArray();
        var before = Code("void M()\n{\n" + string.Join("\n", body) + "\n}", spans);
        body.Insert(1500, "    H();");
        var after = Code(
            "void M()\n{\n" + string.Join("\n", body) + "\n}",
            [.. Enumerable.Range(0, body.Count).Select(static i => S(i + 3, i, i + 1))]);

        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var added = Assert.Single(StatementChange.Added(before, after, 1500, 0, 1));
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;

        Assert.Equal(1503, added.Before);
        Assert.Equal(["    H();"], added.Lines);

        // A table of one side's lines by the other's is over 70 MB.
        Assert.InRange(allocated, 0, 20_000_000);
    }

    private static StatementSpan S(int line, int from, int to) => new(line, line, from, to, from, to, from);

    // Every instruction is one byte, so an offset is an index.
    private static DecompiledMethod Code(string text, params StatementSpan[] statements)
    {
        var count = statements.Max(static statement => statement.InstructionEnd);

        return new DecompiledMethod(text, [.. statements], default, [.. Enumerable.Range(0, count)], count);
    }
}
