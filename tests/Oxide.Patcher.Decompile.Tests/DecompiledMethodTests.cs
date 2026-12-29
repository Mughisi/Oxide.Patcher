using System.Collections.Concurrent;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Decompile.Models;
using Xunit;

namespace Oxide.Patcher.Decompile.Tests;

/// <summary>
/// The statement map over compiled corpus methods, each compiled twice: a debug build (<c>nop</c>s, conditions stored in locals) and an
/// optimised one (what games ship). Expected instructions are found in Cecil's body by what they are, never by asking the map.
/// </summary>
public class DecompiledMethodTests
{
    private const string _source = """
        using System;
        using System.Collections.Generic;
        using System.Threading.Tasks;

        public class Sample
        {
            private int _v;

            public static void Use(int x) { Console.WriteLine(x); }

            public void Straight(int a) { _v = a; _v += 2; Use(_v); }

            public int IfElse(int a) { if (a > 3) { Use(a); _v = 1; } else { Use(2); } return _v; }

            public void Guard(int a) { if (a > 3) { return; } Use(11); if (a < 0) { throw new Exception(); } Use(12); }

            public int EarlyReturn(int a) { if (a > 3) { return a * 7; } Use(11); return _v; }

            public void For(int n) { for (int i = 0; i < n; i++) { Use(i); if (i == 7) { break; } } Use(9); }

            public int TryFinally(int n) { try { Use(n); if (n > 2) { return n; } Use(11); } finally { Use(55); } return 0; }

            public void Each(List<int> l) { foreach (var x in l) { Use(x); } }

            public void Lambda(List<int> l) { Use(11); int k = _v; l.ForEach(x => { Use(x + k); Use(21); Use(22); Use(23); Use(24); Use(25); Use(26); }); Use(12); }

            public void Switch(int a) { switch (a) { case 0: Use(20); break; case 1: Use(21); break; case 2: Use(22); break; case 3: Use(23); break; default: Use(29); break; } Use(12); }

            public int LocalFunction(int n) { int F(int q) { Use(q); return q + n; } Use(11); return F(n); }

            public IEnumerable<int> Iterator(int n) { Use(n); yield return 1; Use(12); }

            public async Task Async(int n) { Use(n); await Task.Yield(); Use(12); }

            public void Compound(Sample s, int n) { s._v -= n; s._v++; Use(12); }

            public void NullCheck(Sample s) { Use(11); s?.Straight(3); Use(12); }

            public void Using(IDisposable d) { using (var e = Wrap(d)) { Use(11); e.ToString(); } Use(12); }

            public static IDisposable Wrap(IDisposable d) { return d; }

            public int Property { get { Use(11); return _v; } }

            public Sample(int x) { _v = x; }
        }
        """;

    private static readonly ConcurrentDictionary<bool, byte[]> _images = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<string, bool> Mapped()
    {
        var data = new TheoryData<string, bool>();
        foreach (var name in (string[])["Straight", "IfElse", "Guard", "EarlyReturn", "For", "TryFinally", "Each", "Lambda", "Switch", "LocalFunction", "Compound", "NullCheck", "Using", "get_Property", ".ctor"])
        {
            data.Add(name, false);
            data.Add(name, true);
        }

        return data;
    }

    private static async Task<Sample> LoadAsync(string method, bool optimized)
    {
        var image = _images.GetOrAdd(optimized, static o => o ? TestGame.CompileOptimized(_source, "Game") : TestGame.Compile(_source, "Game"));
        using var session = new DecompilerSession(TestGame.Folder(("Game.dll", image), ("System.Collections.dll", TestGame.Reference("System.Collections.dll"))));
        var result = await session.DecompileAsync(TestGame.KeyOf(image, "Game.dll", "Sample", method), Token);
        Assert.True(result.Outcome == DecompileOutcome.Ok, result.Message);
        var body = AssemblyDefinition.ReadAssembly(new MemoryStream(image)).MainModule.GetType("Sample").Methods.First(m => m.Name == method);

        return new Sample(result.Method!, body);
    }

    [Theory]
    [MemberData(nameof(Mapped))]
    public async Task Statements_are_ordered_and_do_not_overlap_in_IL(string method, bool optimized)
    {
        var sample = await LoadAsync(method, optimized);

        Assert.NotEmpty(sample.Code.Statements);
        Assert.All(sample.Code.Statements, s => Assert.True(s.IlStart < s.IlEnd));
        Assert.All(sample.Code.Statements.Zip(sample.Code.Statements.Skip(1)), pair => Assert.True(pair.First.IlEnd <= pair.Second.IlStart));
    }

    [Theory]
    [MemberData(nameof(Mapped))]
    public async Task Every_visible_statement_line_range_is_inside_the_text(string method, bool optimized)
    {
        var sample = await LoadAsync(method, optimized);

        Assert.Equal(sample.Lines.Length, sample.Code.LineCount);
        Assert.All(sample.Code.Statements, s =>
        {
            Assert.InRange(s.StartLine, 1, s.EndLine);
            Assert.InRange(s.EndLine, 1, sample.Code.LineCount);
            Assert.NotEmpty(sample.TextOf(s));
            Assert.False(sample.TextOf(s).StartsWith("using System", StringComparison.Ordinal), "the using lines on top must be counted");
        });
        Assert.All(sample.Code.UnmappedStatements, s => Assert.InRange(s.EndLine, s.StartLine, sample.Code.LineCount));
    }

    [Theory]
    [MemberData(nameof(Mapped))]
    public async Task Instruction_indexes_are_the_positions_Cecil_and_the_IL_viewer_number(string method, bool optimized)
    {
        var sample = await LoadAsync(method, optimized);
        var viewer = MethodListing.Read(sample.Method);

        Assert.Equal(viewer.Length, sample.Code.InstructionCount);
        Assert.All(viewer, row =>
        {
            Assert.Equal(row.Index, sample.Code.InstructionIndexOf(row.Offset));
            Assert.Equal(row.Offset, sample.Code.IlOffsetOf(row.Index));
            Assert.Equal(sample.Code.MapAnchor(row.Offset), sample.Code.MapInstruction(row.Index));
        });
        Assert.All(sample.Code.Statements, s =>
        {
            Assert.Equal(viewer[s.InstructionStart].Offset, s.IlStart);
            Assert.Equal(s.InstructionEnd == viewer.Length ? sample.Method.Body.CodeSize : viewer[s.InstructionEnd].Offset, s.IlEnd);
            Assert.InRange(s.EntryInstruction ?? s.InstructionStart, s.InstructionStart, s.InstructionEnd - 1);
            Assert.Equal(s.EntryInstruction is null, s.NoEntryReason is not null);
        });
    }

    [Fact]
    public async Task An_offset_or_index_that_is_no_instruction_has_no_counterpart()
    {
        var sample = await LoadAsync("Straight", true);
        var stfld = sample.Il.Single(i => i.OpCode.Code == Code.Stfld && i.Previous.OpCode.Code == Code.Ldarg_1);

        Assert.Null(sample.Code.InstructionIndexOf(stfld.Offset + 1));
        Assert.Null(sample.Code.InstructionIndexOf(-1));
        Assert.Null(sample.Code.InstructionIndexOf(sample.Method.Body.CodeSize));
        Assert.Null(sample.Code.IlOffsetOf(-1));
        Assert.Null(sample.Code.IlOffsetOf(sample.Il.Count));
        Assert.Equal(AnchorKind.Unmapped, sample.Code.MapInstruction(-1).Kind);
        var beyond = sample.Code.MapInstruction(sample.Il.Count);
        Assert.Equal(AnchorKind.Unmapped, beyond.Kind);
        Assert.Contains("has no instruction", beyond.Reason);
        Assert.Equal(sample.Code.Statements[^1], beyond.Previous);
        Assert.Null(beyond.Next);
    }

    [Theory]
    [MemberData(nameof(Mapped))]
    public async Task LineOfIlOffset_of_a_statement_start_is_that_statements_first_line(string method, bool optimized)
    {
        var sample = await LoadAsync(method, optimized);

        Assert.All(sample.Code.Statements, s =>
        {
            Assert.Equal(s.StartLine, sample.Code.LineOfIlOffset(s.IlStart));
            Assert.Equal(s.StartLine, sample.Code.LineOfIlOffset(s.IlEnd - 1));
        });
        Assert.Null(sample.Code.LineOfIlOffset(-1));
        Assert.Null(sample.Code.LineOfIlOffset(sample.Method.Body.CodeSize));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StatementAtLine_returns_the_innermost_statement_of_a_nested_block(bool optimized)
    {
        var sample = await LoadAsync("IfElse", optimized);

        var outer = sample.At("if (a > 3)");
        var inner = sample.At("Use(a);");

        Assert.NotEqual(outer, inner);
        Assert.Equal("Use(a);", sample.TextOf(inner!));
        Assert.Equal(Code.Ldarg_1, sample.EntryOf(inner!).OpCode.Code);
        Assert.Equal(sample.EntryOf(inner!).Next, sample.CallTo("Use", 0));
    }

    [Fact]
    public async Task StatementAtLine_is_null_for_a_brace_only_or_blank_line()
    {
        var sample = await LoadAsync("Guard", false);

        for (var line = -1; line <= sample.Lines.Length + 2; line++)
        {
            var text = line >= 1 && line <= sample.Lines.Length ? sample.Lines[line - 1].Trim() : "";
            if (text is "" or "{" or "}")
            {
                Assert.Null(sample.Code.StatementAtLine(line));
                Assert.Null(sample.Code.UnmappedAtLine(line));
            }
        }

        Assert.Null(sample.At("using System;"));
        Assert.Null(sample.At("public void Guard(int a)"));

        // The closing brace does own instructions, and IL on it still leads to its line.
        Assert.Contains(sample.Code.Statements, s => sample.TextOf(s) == "}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MapAnchor_at_a_statement_start_is_Boundary_with_neighbours(bool optimized)
    {
        var sample = await LoadAsync("Straight", optimized);
        var statement = sample.At("_v += 2;")!;

        var mapping = sample.Code.MapAnchor(statement.IlStart);

        Assert.Equal(AnchorKind.Boundary, mapping.Kind);
        Assert.True(mapping.IsEntry);
        Assert.Null(mapping.Reason);
        Assert.Equal(statement, mapping.Statement);
        Assert.Equal("_v = a;", sample.TextOf(mapping.Previous!));
        Assert.Equal("Use(_v);", sample.TextOf(mapping.Next!));
        Assert.Equal(sample.Il.First(i => i.OpCode.Code == Code.Stfld).Next, sample.EntryOf(statement));
    }

    [Fact]
    public async Task MapAnchor_one_byte_into_a_statement_is_InsideStatement()
    {
        var sample = await LoadAsync("Straight", true);
        var statement = sample.At("_v += 2;")!;

        var mapping = sample.Code.MapAnchor(statement.IlStart + 1);

        Assert.Equal(AnchorKind.InsideStatement, mapping.Kind);
        Assert.False(mapping.IsEntry);
        Assert.Equal(statement, mapping.Statement);
        Assert.Equal("_v = a;", sample.TextOf(mapping.Previous!));
        Assert.Equal("Use(_v);", sample.TextOf(mapping.Next!));
    }

    [Fact]
    public async Task MapAnchor_beyond_the_last_statement_and_before_the_first_is_Unmapped_or_Boundary_as_the_IL_dictates()
    {
        // Optimised: the first instruction belongs to the first statement, and the final "ret" of a void method to the closing brace.
        var optimized = await LoadAsync("Straight", true);
        Assert.Equal("_v = a;", optimized.TextOf(optimized.Code.MapInstruction(0).Statement!));
        Assert.Null(optimized.Code.MapInstruction(0).Previous);
        var end = optimized.Code.MapInstruction(optimized.Il.Count - 1);
        Assert.Equal(AnchorKind.Boundary, end.Kind);
        Assert.Equal("}", optimized.TextOf(end.Statement!));
        Assert.Null(end.Next);

        // Debug: a "nop" for the opening brace comes first.
        var debug = await LoadAsync("Straight", false);
        Assert.Equal("{", debug.TextOf(debug.Code.MapInstruction(0).Statement!));

        // A return inside try is a jump to a shared "ldloc; ret" after the last statement, which no statement owns.
        var shared = await LoadAsync("TryFinally", true);
        var ret = shared.Code.MapInstruction(shared.Il.Count - 1);
        Assert.Equal(AnchorKind.Unmapped, ret.Kind);
        Assert.NotNull(ret.Reason);
        Assert.Equal("return 0;", shared.TextOf(ret.Previous!));
        Assert.Null(ret.Next);

        var outside = optimized.Code.MapAnchor(optimized.Method.Body.CodeSize);
        Assert.Equal(AnchorKind.Unmapped, outside.Kind);
        Assert.Contains("outside", outside.Reason);
        Assert.Equal(AnchorKind.Unmapped, optimized.Code.MapAnchor(-1).Kind);
        Assert.Equal(optimized.Code.Statements[0], optimized.Code.MapAnchor(-1).Next);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_main_method_is_mapped_not_its_lambda(bool optimized)
    {
        // The lambda has more statements than the method, so "the longest list" would pick the wrong one.
        var sample = await LoadAsync("Lambda", optimized);

        Assert.Equal(sample.LoadOf(11), sample.EntryOf(sample.At("Use(11);")!));
        Assert.Equal(sample.LoadOf(12), sample.EntryOf(sample.At("Use(12);")!));
        var inLambda = sample.LineOf("Use(23);");
        Assert.Null(sample.Code.StatementAtLine(inLambda));
        Assert.Contains("'Sample/<>c__DisplayClass", sample.Code.UnmappedAtLine(inLambda)!.Reason);
        Assert.Contains("lambda", sample.Code.UnmappedAtLine(inLambda)!.Reason);

        // The statement that passes the lambda is the method's own and spans the lambda's lines.
        var forEach = sample.At("l.ForEach((int x) =>")!;
        Assert.True(forEach.EndLine > inLambda);
        Assert.Equal(Code.Ldarg_1, sample.EntryOf(forEach).OpCode.Code);

        // The call that ends it comes after a gap in ILSpy's record, so optimised IL has it at the front of the range of "Use(12)".
        if (optimized)
        {
            var next = sample.At("Use(12);")!;
            Assert.Equal(sample.CallTo("ForEach", 0), sample.Il[next.InstructionStart]);
            Assert.False(sample.Code.MapInstruction(next.InstructionStart).IsEntry);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Statements_of_a_local_function_are_unmapped_and_name_the_method_that_has_them(bool optimized)
    {
        var sample = await LoadAsync("LocalFunction", optimized);

        Assert.Equal(sample.LoadOf(11), sample.EntryOf(sample.At("Use(11);")!));
        foreach (var text in (string[])["int F(int q)", "Use(q);", "return q + n;"])
        {
            Assert.Null(sample.At(text));
            var reason = sample.Code.UnmappedAtLine(sample.LineOf(text))!.Reason;
            Assert.Contains("a local function", reason);
            Assert.Contains("'Sample::<LocalFunction>g__F|", reason);
        }
    }

    [Theory]
    [InlineData("Iterator", "an iterator", "'Sample/<Iterator>d__", false)]
    [InlineData("Iterator", "an iterator", "'Sample/<Iterator>d__", true)]
    [InlineData("Async", "an async", "'Sample/<Async>d__", false)]
    [InlineData("Async", "an async", "'Sample/<Async>d__", true)]
    public async Task An_iterator_or_async_method_maps_nothing_and_says_where_its_code_is(string method, string kind, string home, bool optimized)
    {
        // The decompiler's offsets are those of MoveNext: used here they would point at unrelated instructions of the method that starts it.
        var sample = await LoadAsync(method, optimized);

        Assert.Empty(sample.Code.Statements);
        Assert.Contains(kind, sample.Code.NoMapReason);
        Assert.Contains(home, sample.Code.NoMapReason);
        Assert.Contains("::MoveNext'", sample.Code.NoMapReason);
        Assert.Equal(sample.Il.Count, sample.Code.InstructionCount);
        Assert.All(Enumerable.Range(0, sample.Il.Count), i =>
        {
            Assert.Equal(AnchorKind.Unmapped, sample.Code.MapInstruction(i).Kind);
            Assert.Equal(sample.Code.NoMapReason, sample.Code.MapInstruction(i).Reason);
        });
        Assert.Null(sample.At("Use(12);"));
        Assert.Equal(sample.Code.NoMapReason, sample.Code.UnmappedAtLine(sample.LineOf("Use(12);"))!.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_entry_of_a_statement_after_a_guard_is_the_target_of_the_guards_branch(bool optimized)
    {
        // "if (a <= 3) {": the range before "Use(11)" ends with the ret (or jump) of the return, which must not become its entry.
        var sample = await LoadAsync("Guard", optimized);

        var statement = sample.At("Use(11);")!;

        Assert.Equal(sample.LoadOf(11), sample.EntryOf(statement));
        Assert.Contains(sample.Il, i => i.OpCode.FlowControl == FlowControl.Cond_Branch && i.Operand == sample.EntryOf(statement));
        Assert.Equal(Code.Newobj, sample.EntryOf(sample.At("throw new Exception();")!).OpCode.Code);
        Assert.Equal(sample.LoadOf(12), sample.EntryOf(sample.At("Use(12);")!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_entry_of_a_guarded_return_is_after_the_guards_branch(bool optimized)
    {
        // A debug build tests the stored condition ("ldloc; brfalse") inside the range of the return: a hook there would run every time.
        var sample = await LoadAsync("EarlyReturn", optimized);

        var entry = sample.EntryOf(sample.At("return a * 7;")!);

        Assert.Equal(Code.Ldarg_1, entry.OpCode.Code);
        Assert.Equal(Code.Ldc_I4_7, entry.Next.OpCode.Code);
        Assert.Equal(sample.LoadOf(11), sample.EntryOf(sample.At("Use(11);")!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_entry_of_a_compound_assignment_is_before_its_first_load(bool optimized)
    {
        var sample = await LoadAsync("Compound", optimized);

        var subtract = sample.EntryOf(sample.At("s._v -= n;")!);
        var increment = sample.EntryOf(sample.At("s._v++;")!);

        Assert.Equal(sample.Il.First(i => i.OpCode.Code == Code.Ldarg_1), subtract);
        Assert.Equal(sample.Il.First(i => i.OpCode.Code == Code.Stfld).Next, increment);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_entry_of_a_null_conditional_call_is_never_after_its_null_check(bool optimized)
    {
        // After the check a hook would run only when the object is not null.
        var sample = await LoadAsync("NullCheck", optimized);
        var check = sample.Il.First(i => i.OpCode.FlowControl == FlowControl.Cond_Branch);

        var statement = sample.At("s?.Straight(3);")!;

        Assert.True(statement.EntryInstruction is null || sample.EntryOf(statement).Offset < check.Offset, $"entry {statement.EntryInstruction}");
        Assert.Equal(sample.LoadOf(12), sample.EntryOf(sample.At("Use(12);")!));
    }

    [Fact]
    public async Task A_statement_that_starts_with_a_value_on_the_stack_has_no_entry_and_says_so()
    {
        // The optimiser leaves the loop variable on the stack: the range of the body is just the call that consumes it.
        var sample = await LoadAsync("Each", true);

        var statement = sample.At("Use(item);")!;

        Assert.Equal(sample.CallTo("Use", 0), sample.Il[statement.InstructionStart]);
        Assert.Null(statement.EntryInstruction);
        Assert.NotNull(statement.NoEntryReason);
        Assert.False(sample.Code.MapInstruction(statement.InstructionStart).IsEntry);
        Assert.NotNull((await LoadAsync("Each", false)).At("Use(item);")!.EntryInstruction);
    }

    [Fact]
    public async Task A_loop_body_does_not_start_at_the_jump_into_the_loop()
    {
        var sample = await LoadAsync("For", true);
        var jump = sample.Il.First(i => i.OpCode.Code == Code.Br_S);
        var body = sample.At("Use(i);")!;

        // The decompiler counts the jump to the condition to the first statement of the body.
        Assert.Equal(sample.IndexOf(jump), body.InstructionStart);
        Assert.Equal(jump.Next, sample.EntryOf(body));
        var atJump = sample.Code.MapInstruction(body.InstructionStart);
        Assert.Equal((AnchorKind.Boundary, false), (atJump.Kind, atJump.IsEntry));
        var atEntry = sample.Code.MapInstruction(body.EntryInstruction!.Value);
        Assert.Equal((AnchorKind.InsideStatement, true), (atEntry.Kind, atEntry.IsEntry));

        // The backward branch of the condition targets that entry.
        Assert.Contains(sample.Il, i => i.OpCode.Code == Code.Blt_S && i.Operand == sample.EntryOf(body));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_line_of_a_loop_header_is_the_part_that_runs_first(bool optimized)
    {
        var loop = await LoadAsync("For", optimized);
        var header = loop.At("for (int i = 0; i < n; i++)")!;
        Assert.Equal(Code.Ldc_I4_0, loop.EntryOf(header).OpCode.Code);
        Assert.Equal(3, loop.Code.Statements.Count(s => s.StartLine == header.StartLine));

        var each = await LoadAsync("Each", optimized);
        Assert.Equal(each.CallTo("GetEnumerator", 0), each.Il[each.At("foreach (int item in l)")!.InstructionEnd - 2]);
    }

    [Fact]
    public async Task A_statement_without_instructions_is_unmapped_with_a_reason()
    {
        // Optimised, "break" is the target of the condition's branch and nothing else.
        var sample = await LoadAsync("For", true);

        Assert.Null(sample.At("break;"));
        Assert.Contains("no instructions of its own", sample.Code.UnmappedAtLine(sample.LineOf("break;"))!.Reason);
        Assert.NotNull((await LoadAsync("For", false)).At("break;"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_using_header_is_one_mapped_statement(bool optimized)
    {
        var sample = await LoadAsync("Using", optimized);

        Assert.Equal(Code.Ldarg_1, sample.EntryOf(sample.At("using (IDisposable disposable = Wrap(d))")!).OpCode.Code);
        Assert.Equal(sample.LoadOf(11), sample.EntryOf(sample.At("Use(11);")!));
        Assert.Empty(sample.Code.UnmappedStatements);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Every_case_of_a_switch_covers_its_branch_target_and_takes_no_hook(bool optimized)
    {
        var sample = await LoadAsync("Switch", optimized);
        var targets = (Instruction[])sample.Il.Single(i => i.OpCode.Code == Code.Switch).Operand;

        // The statement is mapped to where the switch lands; a hook there would be jumped past (see HookEntryTests).
        for (var i = 0; i < 4; i++)
        {
            var statement = sample.At($"Use({20 + i});")!;
            Assert.InRange(sample.IndexOf(targets[i]), statement.InstructionStart, statement.InstructionEnd - 1);
            Assert.Null(statement.EntryInstruction);
            Assert.False(sample.Code.MapInstruction(sample.IndexOf(targets[i])).IsEntry);
        }

        Assert.Equal(sample.LoadOf(29), sample.EntryOf(sample.At("Use(29);")!));
        Assert.Equal(sample.LoadOf(12), sample.EntryOf(sample.At("Use(12);")!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Statements_in_try_and_finally_map_into_their_own_region(bool optimized)
    {
        var sample = await LoadAsync("TryFinally", optimized);
        var region = Assert.Single(sample.Method.Body.ExceptionHandlers);

        var inTry = sample.EntryOf(sample.At("Use(11);")!);
        var inFinally = sample.At("Use(55);")!;
        var returned = sample.EntryOf(sample.At("return n;")!);

        Assert.Equal(sample.LoadOf(11), inTry);
        Assert.InRange(inTry.Offset, region.TryStart.Offset, region.TryEnd.Offset - 1);
        Assert.InRange(sample.LoadOf(55).Offset, inFinally.IlStart, inFinally.IlEnd - 1);
        Assert.InRange(inFinally.IlStart, region.HandlerStart.Offset, region.HandlerEnd.Offset - 1);

        // Optimised, the statement is the first of the block; debug code has the brace's "nop" first. A hook can go in front of it either way.
        Assert.Equal(sample.IndexOf(sample.LoadOf(55)), inFinally.EntryInstruction);
        Assert.Equal(Code.Ldarg_1, returned.OpCode.Code);
        Assert.InRange(returned.Offset, region.TryStart.Offset, region.TryEnd.Offset - 1);
        Assert.Equal(region.HandlerEnd, sample.EntryOf(sample.At("return 0;")!));
    }

    [Fact]
    public async Task The_text_is_pinned()
    {
        // An ILSpy upgrade may change this text. Then review the difference and update the snapshot deliberately: line numbers users see move with it.
        const string expected = """
            public int IfElse(int a)
            {
                if (a > 3)
                {
                    Use(a);
                    _v = 1;
                }
                else
                {
                    Use(2);
                }
                return _v;
            }

            """;

        var sample = await LoadAsync("IfElse", true);

        Assert.Equal(expected.ReplaceLineEndings("\n"), sample.Code.Text);
    }

    [Fact]
    public void A_method_built_from_text_alone_has_no_statements()
    {
        var code = new DecompiledMethod("a\nb");

        Assert.Equal(2, code.LineCount);
        Assert.Empty(code.Statements);
        Assert.Empty(code.UnmappedStatements);
        Assert.Null(code.StatementAtLine(1));
        Assert.Equal(AnchorKind.Unmapped, code.MapAnchor(0).Kind);
        Assert.Throws<ArgumentNullException>(() => new DecompiledMethod(null!));
    }

    /// <summary>
    /// A decompiled corpus method beside the same method read by Cecil.
    /// </summary>
    private sealed record Sample(DecompiledMethod Code, MethodDefinition Method)
    {
        public string[] Lines { get; } = Code.Text.Split('\n');

        public Mono.Collections.Generic.Collection<Instruction> Il => Method.Body.Instructions;

        public int LineOf(string text) => Array.FindIndex(Lines, l => l.Trim() == text) is var i and >= 0 ? i + 1 : throw new InvalidOperationException($"'{text}' is not a line of:\n{Code.Text}");

        public StatementSpan? At(string text) => Code.StatementAtLine(LineOf(text));

        public string TextOf(StatementSpan statement) => Lines[statement.StartLine - 1].Trim();

        public Instruction EntryOf(StatementSpan statement) => Il[statement.EntryInstruction!.Value];

        public int IndexOf(Instruction instruction) => Il.IndexOf(instruction);

        /// <summary>
        /// The instruction that loads a constant only one statement of the source uses.
        /// </summary>
        public Instruction LoadOf(int constant) => Il.Single(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Ldc_I4_S && (sbyte)i.Operand == constant);

        public Instruction CallTo(string name, int occurrence) => Il.Where(i => i.Operand is MethodReference m && m.Name == name).ElementAt(occurrence);
    }
}
