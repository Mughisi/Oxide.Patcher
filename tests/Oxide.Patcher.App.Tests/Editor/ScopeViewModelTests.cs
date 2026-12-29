using System.Collections.Immutable;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Decompile.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

public sealed class ScopeViewModelTests
{
    private const string _text = """
        void Run(int amount)
        {
            Before();
            Before();
            Before();
            int total = Load();
            if (total > 0)
            {
                int inner = Load();
                Use(inner);
            }
            Use(total);
        }
        """;

    private static readonly ImmutableArray<ScopeSymbol> _symbols =
    [
        new(ScopeKind.This, "this", "this", "Game.Player"),
        new(ScopeKind.Parameter, "a0", "amount", "int"),
        new(ScopeKind.Local, "l0", null, "int"),
        new(ScopeKind.Local, "l1", null, "int"),
        new(ScopeKind.Local, "l2", null, "bool"),
    ];

    // Each instruction is one byte long, so an offset is an index.
    private static readonly ImmutableArray<ListedInstruction> _il = Instructions(
        ("call", ""), ("call", ""), ("stloc.1", ""), ("ldloc.1", ""), ("brfalse.s", "-> 9"), ("call", ""), ("stloc.0", ""), ("ldloc.0", ""), ("call", ""), ("ldloc.1", ""), ("ret", ""));

    private static DecompiledMethod Code(params DecompiledLocal[] locals) =>
        new(
            _text.ReplaceLineEndings("\n"),
            [Span(4, 0, 1), Span(6, 1, 3), Span(7, 3, 5), Span(9, 5, 7), Span(10, 7, 9), Span(12, 9, 11)],
            [],
            [.. Enumerable.Range(0, _il.Length)],
            _il.Length)
        {
            Locals = locals.Length > 0 ? [.. locals] : [new(0, "inner", 7, 11, "if"), new(1, "total", 2, 13, null)],
        };

    private static StatementSpan Span(int line, int start, int end) => new(line, line, start, end, start, end, start);

    private static ImmutableArray<ListedInstruction> Instructions(params (string OpCode, string Operand)[] rows) =>
        [.. rows.Select((row, index) => new ListedInstruction(index, index, row.OpCode, row.Operand, false, null))];

    private static ScopeViewModel Show(int? position, DecompiledMethod? code, ImmutableArray<ListedInstruction>? il = null)
    {
        var viewModel = new ScopeViewModel();
        viewModel.Update(_symbols, code, il ?? _il, position);

        return viewModel;
    }

    private static ScopeRow Row(ScopeViewModel viewModel, string token) => Assert.Single(viewModel.Rows, row => row.Token == token);

    [Fact]
    public void This_the_parameters_and_the_locals_are_listed_with_their_names_types_and_notes()
    {
        var viewModel = Show(7, Code());

        Assert.Equal(
            [
                new ScopeRow("this", "Game.Player", "this instance", "this", true),
                new ScopeRow("amount", "int", "parameter a0", "a0", true),
                new ScopeRow("inner", "int", "local l0, set at line 9", "l0", true),
                new ScopeRow("total", "int", "local l1, set at line 6", "l1", true),
                new ScopeRow("l2", "bool", "l2, not shown in the code", "l2", true),
            ],
            viewModel.Rows);
        Assert.Null(viewModel.Message);
    }

    [Fact]
    public void A_local_is_not_available_before_it_is_set()
    {
        // In front of the statement that sets it: the index of the store is not behind the position.
        var viewModel = Show(5, Code());

        Assert.Equal(new ScopeRow("inner", "int", "l0, not set until line 9", "l0", false), Row(viewModel, "l0"));
        Assert.True(Row(viewModel, "l1").IsAvailable);

        var atTheStore = Show(2, Code());
        Assert.Equal(new ScopeRow("total", "int", "l1, not set until line 6", "l1", false), Row(atTheStore, "l1"));
    }

    [Theory]
    [InlineData(3)] // the condition of the if, in front of its block
    [InlineData(9)] // behind the block
    public void A_local_of_a_block_is_not_available_outside_it(int position)
    {
        var viewModel = Show(position, Code());

        Assert.Equal(new ScopeRow("inner", "int", "l0, only in the if on line 7", "l0", false), Row(viewModel, "l0"));
        Assert.True(Row(viewModel, "l1").IsAvailable);
    }

    [Fact]
    public void A_local_declared_by_a_loop_header_is_in_scope_on_its_own_line()
    {
        var viewModel = Show(7, Code(new DecompiledLocal(0, "inner", 10, 11, "for")));

        Assert.Equal("local l0, set at line 9", Row(viewModel, "l0").Note);
        Assert.True(Row(viewModel, "l0").IsAvailable);
    }

    [Fact]
    public void A_local_the_code_does_not_show_is_not_available_before_it_is_set()
    {
        var il = Instructions(("ldc.i4.0", ""), ("stloc.2", ""), ("ret", ""));

        Assert.False(Row(Show(1, Code(), il), "l2").IsAvailable);
        Assert.True(Row(Show(2, Code(), il), "l2").IsAvailable);
    }

    [Theory]
    [InlineData("stloc.s", "1")]
    [InlineData("stloc", "1")]
    [InlineData("ldloca.s", "1")]
    [InlineData("ldloca", "1")]
    public void A_local_is_set_by_a_store_or_by_taking_its_address(string opCode, string operand)
    {
        var il = Instructions(("call", ""), (opCode, operand), ("ret", ""));

        var row = Row(Show(1, Code(), il), "l1");

        Assert.Equal("l1, not set until line 6", row.Note);
        Assert.False(row.IsAvailable);
    }

    [Fact]
    public void One_IL_local_under_two_names_has_a_row_for_each_with_its_own_line()
    {
        var code = Code(new DecompiledLocal(1, "total", 2, 13, null), new DecompiledLocal(1, "inner", 7, 11, "if"));
        var il = Instructions(("call", ""), ("call", ""), ("stloc.1", ""), ("ldloc.1", ""), ("brfalse.s", "-> 9"), ("call", ""), ("stloc.1", ""), ("ldloc.1", ""), ("call", ""), ("ldloc.1", ""), ("ret", ""));

        var rows = Show(7, code, il).Rows.Where(static row => row.Token == "l1").ToList();

        // The slot holds what was stored last, so the earlier name would pass the other one's value.
        Assert.Equal(
            [
                new ScopeRow("total", "int", "l1, holds inner here", "l1", false),
                new ScopeRow("inner", "int", "local l1, set at line 9", "l1", true),
            ],
            rows);

        var between = Show(5, code, il).Rows.Where(static row => row.Token == "l1").ToList();
        Assert.Equal(
            [
                new ScopeRow("total", "int", "local l1, set at line 6", "l1", true),
                new ScopeRow("inner", "int", "l1, not set until line 9", "l1", false),
            ],
            between);
    }

    [Fact]
    public void A_name_without_a_store_of_its_own_is_not_given_the_other_names_store()
    {
        var code = Code(new DecompiledLocal(1, "total", 2, 13, null), new DecompiledLocal(1, "spare", 2, 13, null));

        var viewModel = Show(7, code);

        Assert.Equal(new ScopeRow("spare", "int", "l1, not set yet", "l1", false), Assert.Single(viewModel.Rows, static row => row.Name == "spare"));
        Assert.True(Assert.Single(viewModel.Rows, static row => row.Name == "total").IsAvailable);
    }

    [Fact]
    public void A_store_on_a_line_that_reads_the_other_name_belongs_to_the_name_it_writes()
    {
        const string text = "void Run()\n{\n    int total = Load();\n    int inner = total;\n    Use(inner);\n}";
        var il = Instructions(("call", ""), ("stloc.1", ""), ("ldloc.1", ""), ("stloc.1", ""), ("ldloc.1", ""), ("call", ""), ("ret", ""));
        var code = new DecompiledMethod(text, [Span(3, 0, 2), Span(4, 2, 4), Span(5, 4, 6)], [], [.. Enumerable.Range(0, il.Length)], il.Length)
        {
            Locals = [new DecompiledLocal(1, "total", 2, 6, null), new DecompiledLocal(1, "inner", 2, 6, null)],
        };

        var rows = Show(4, code, il).Rows.Where(static row => row.Token == "l1").ToList();

        Assert.Equal(["l1, holds inner here", "local l1, set at line 4"], rows.Select(static row => row.Note));
        Assert.Equal([false, true], rows.Select(static row => row.IsAvailable));
    }

    [Fact]
    public void A_store_the_decompiler_puts_with_the_next_statement_is_on_the_line_that_says_the_name()
    {
        // The statement of line 6 ends with its store, but the range of line 9 takes that store in, as after a short-circuit.
        var code = new DecompiledMethod(_text.ReplaceLineEndings("\n"), [Span(6, 1, 2), Span(9, 2, 5)], [], [.. Enumerable.Range(0, _il.Length)], _il.Length)
        {
            Locals = [new DecompiledLocal(1, "total", 2, 13, null)],
        };

        Assert.Equal("local l1, set at line 6", Row(Show(null, code), "l1").Note);
    }

    [Fact]
    public void Without_code_a_local_goes_by_its_number()
    {
        var viewModel = Show(3, null);

        Assert.Equal(new ScopeRow("l1", "int", "local l1", "l1", true), Row(viewModel, "l1"));
        Assert.Equal(new ScopeRow("amount", "int", "parameter a0", "a0", true), Row(viewModel, "a0"));
    }

    [Fact]
    public void Without_code_a_local_is_not_available_before_it_is_set()
    {
        Assert.Equal(new ScopeRow("l1", "int", "l1, not set yet", "l1", false), Row(Show(2, null), "l1"));
        Assert.Equal(new ScopeRow("l1", "int", "local l1", "l1", true), Row(Show(null, null), "l1"));
    }

    [Fact]
    public void Without_a_position_every_symbol_is_listed_as_available()
    {
        var viewModel = Show(null, Code());

        Assert.Equal(5, viewModel.Rows.Length);
        Assert.All(viewModel.Rows, static row => Assert.True(row.IsAvailable));
        Assert.Equal("local l0, set at line 9", Row(viewModel, "l0").Note);
    }

    [Fact]
    public void A_static_method_has_no_this()
    {
        var viewModel = new ScopeViewModel();

        viewModel.Update([_symbols[1]], null, _il, null);

        Assert.Equal("a0", Assert.Single(viewModel.Rows).Token);
    }

    [Fact]
    public void A_method_without_code_says_why_nothing_is_listed()
    {
        var viewModel = new ScopeViewModel();

        viewModel.Update([], null, [], null, "The game has no such method.");
        Assert.Empty(viewModel.Rows);
        Assert.Equal("The game has no such method.", viewModel.Message);

        viewModel.Update([], null, [], null);
        Assert.Equal("The method's code is not there, so what is in scope is not known.", viewModel.Message);

        viewModel.Update([], null, _il, null);
        Assert.Equal("Nothing is in scope: the method is static and has no parameters or locals.", viewModel.Message);

        viewModel.Update(_symbols, null, _il, null);
        Assert.Null(viewModel.Message);
    }
}
