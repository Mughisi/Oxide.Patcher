using System.Text.RegularExpressions;
using Mono.Cecil.Cil;
using Oxide.Patcher.Decompile.Models;
using Xunit;

namespace Oxide.Patcher.Decompile.Tests;

/// <summary>
/// Whether a hook at <see cref="StatementSpan.EntryInstruction"/> really runs right before the statement: the real patch engine injects the hook and the patched method
/// is run. Also checks what the engine does at the places the map refuses. The edges of <c>try</c>, <c>catch</c> and <c>finally</c> blocks are not refused.
/// </summary>
public partial class HookEntryTests
{
    private const string _source = """
        public static void Nullable(int? a) { Use(10); long? z = a + 1; Use(12); if (z > 4) { Use(13); } Use(14); }
        public static void Conditional(int a) { Use(10); int k = a > 1 ? a : 7; Use(11); if (k > 2) { Use(12); } Use(13); }
        public static void Filter(int a) { try { Use(11); if (a == 1) { throw new ArgumentException("x"); } throw new InvalidOperationException("x"); } catch (InvalidOperationException e) when (e.Message == "x") { Use(12); } catch (Exception) { Use(13); } }
        public static void Finally(int a) { Use(10); try { Use(11); } finally { Use(14); } Use(15); }
        public static void Catch(int a) { Use(10); try { Use(11); if (a == 1) { throw new Exception(); } Use(12); } catch (Exception) { Use(13); } Use(15); }
        public static void CatchFinally(int a) { try { Use(11); } catch (Exception) { Use(13); } finally { Use(14); } Use(15); }
        public static void TwoTries(int a) { try { Use(11); } finally { Use(14); } try { Use(16); } catch (Exception) { Use(17); } try { Use(18); } finally { Use(19); } Use(15); }
        public static void NestedTries(int a) { try { try { Use(11); } catch (Exception) { Use(12); } Use(16); } finally { Use(13); } Use(15); }
        public static void TryInLoop(int a) { while (a > 0) { try { Use(11); } catch (Exception) { Use(12); } a--; } Use(15); }
        public static void LoopInTry(int a) { try { do { Use(11); a--; } while (a > 0); } catch (Exception) { Use(12); } Use(15); }
        public static void LoopInTryFinally(int a) { try { do { Use(11); a--; } while (a > 0); } finally { Use(12); } Use(15); }
        public static void LeaveToTry(int a) { try { again: try { Use(11); if (a-- > 1) { goto again; } } finally { Use(12); } Use(16); } finally { Use(13); } Use(15); }
        public static void LeaveToWhile(int a) { try { while (true) { if (a <= 0) { break; } try { Use(11); a--; continue; } finally { Use(12); } } } finally { Use(13); } Use(15); }
        public static void Retry(int a) { try { while (true) { try { Use(11); if (a-- > 1) { throw new Exception(); } break; } catch (Exception) { Use(12); } } Use(16); } finally { Use(13); } Use(15); }
        public static void ThrowInCatch(int a) { if (a > 1) { Use(10); } try { Use(11); } catch (Exception) { Use(12); throw; } Use(15); }
        public static void TryInFinally(int a) { try { Use(11); } finally { try { Use(12); } finally { Use(13); } Use(14); } Use(15); }
        public static void BranchToTry(int a) { if (a > 1) { Use(10); } try { Use(11); } finally { Use(12); } Use(15); }
        public static void Switch(int a) { switch (a) { case 0: Use(20); break; case 1: Use(21); break; case 2: Use(22); break; case 3: Use(23); break; } Use(12); }
        public static void Array(int a) { Use(10); foreach (var x in new int[a]) { if (x == 1) { continue; } if (x == 2) { continue; } Use(11); } Use(12); }
        public static void List(int a) { var l = new List<int>(); l.Add(a); l.Add(5); foreach (var x in l) { Use(11); } Use(12); }
        public static void Text(string a) { Use(10); foreach (var x in a) { Use(x); } Use(12); }
        public static void Forever(int a) { Use(10); while (true) { Use(11); if (a <= 0) { return; } a--; } }
        public static void While(int a) { Use(10); while (a > 0) { Use(11); a--; } Use(12); }
        public static void Guards(int a) { if (a == 0) { return; } Use(10); if (a == 1 || a == 5) { Use(11); return; } Use(12); for (var i = 0; i < a; i++) { if (i == 1) { break; } Use(13); } Use(14); }
        public static void Nested(int a) { var l = new List<int>(); l.Add(0); l.Add(a); l.Add(2); foreach (var x in l) { if (x == 0) { continue; } foreach (var y in new int[x]) { Use(11); Use(y); } } Use(12); }
        """;

    private static readonly Lazy<HookRunner> _optimized = new(() => new HookRunner(_source, true));
    private static readonly Lazy<HookRunner> _debug = new(() => new HookRunner(_source, false));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static HookRunner Runner(bool optimized) => (optimized ? _optimized : _debug).Value;

    [GeneratedRegex(@"^\s*Use\((\d+)\);$")]
    private static partial Regex UseLine();

    [GeneratedRegex(@"void (\w+)\(")]
    private static partial Regex MethodName();

    public static TheoryData<string, bool> Methods()
    {
        var data = new TheoryData<string, bool>();
        foreach (var name in MethodName().Matches(_source).Select(m => m.Groups[1].Value).Where(n => n is not "Text"))
        {
            data.Add(name, true);
            data.Add(name, false);
        }

        return data;
    }

    private static int LineOf(DecompiledMethod code, string start) =>
        Array.FindIndex(code.Text.Split('\n'), l => l.TrimStart().StartsWith(start, StringComparison.Ordinal)) is var i and >= 0 ? i + 1 : throw new InvalidOperationException($"'{start}' starts no line of:\n{code.Text}");

    private static async Task<StatementSpan> StatementAsync(string method, bool optimized, string start)
    {
        var code = await Runner(optimized).DecompileAsync(method, Token);

        return code.StatementAtLine(LineOf(code, start)) ?? throw new InvalidOperationException($"'{start}' is not mapped");
    }

    [Theory]
    [MemberData(nameof(Methods))]
    public async Task A_hook_at_the_entry_of_a_statement_runs_exactly_before_every_run_of_it(string method, bool optimized)
    {
        var runner = Runner(optimized);
        var code = await runner.DecompileAsync(method, Token);
        var lines = code.Text.Split('\n');
        var wrong = new List<string>();
        var tried = 0;
        for (var line = 1; line <= lines.Length; line++)
        {
            if (UseLine().Match(lines[line - 1]) is not { Success: true } match || code.StatementAtLine(line)?.EntryInstruction is not { } entry)
            {
                continue;
            }

            foreach (var argument in (object?[])[null, 0, 1, 2, 3, 5])
            {
                if (argument is null && method is not "Nullable")
                {
                    continue;
                }

                tried++;
                var plain = await runner.RunAsync(method, null, [argument], Token);
                var hooked = await runner.RunAsync(method, entry, [argument], Token);
                var number = match.Groups[1].Value;
                if (hooked != Regex.Replace(plain, $@"\b{number}\b", $"999 {number}"))
                {
                    wrong.Add($"{match.Value.Trim()} at {entry}, argument {argument ?? "null"}: {plain} became {hooked}");
                }
            }
        }

        Assert.Empty(wrong);
        Assert.True(tried > 0, "no statement of the method has an entry");
    }

    // Also for the statements and parts the run above does not reach, such as the "in" of a "foreach".
    [Theory]
    [MemberData(nameof(Methods))]
    public async Task No_jump_goes_around_the_entry_of_a_statement(string method, bool optimized)
    {
        var il = Runner(optimized).Method(method).Body.Instructions;
        var code = await Runner(optimized).DecompileAsync(method, Token);
        var jumps = il.SelectMany((instruction, from) => instruction.Operand switch
        {
            Instruction target => [(From: from, To: IndexIn(method, optimized, target))],
            Instruction[] table => table.Select(target => (From: from, To: IndexIn(method, optimized, target))),
            _ => []
        }).ToArray();

        // A brace line is never offered for a hook, and the last one of a method owns the shared "ret" others jump to.
        var lines = code.Text.Split('\n');
        foreach (var statement in code.Statements.Where(s => lines[s.StartLine - 1].Trim() is not ("{" or "}")))
        {
            if (statement.EntryInstruction is { } entry)
            {
                Assert.DoesNotContain(jumps, j => j.To > entry && j.To < statement.InstructionEnd && (j.From < entry || j.From >= statement.InstructionEnd));
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_statement_a_switch_table_jumps_to_has_no_entry_because_the_engine_skips_the_hook(bool optimized)
    {
        var target = ((Instruction[])Runner(optimized).Method("Switch").Body.Instructions.Single(i => i.OpCode.Code == Code.Switch).Operand)[1];
        Assert.Equal("21 12", await Runner(optimized).RunAsync("Switch", IndexIn("Switch", optimized, target), [1], Token));

        var statement = await StatementAsync("Switch", optimized, "Use(21);");

        Assert.Null(statement.EntryInstruction);
        Assert.Contains("switch", statement.NoEntryReason);
    }

    // Each statement starts at the edge of a block in an optimised build, which these positions pin; the run above covers the same methods with every
    // argument and in a debug build.
    [Theory]
    [InlineData("Finally", "Use(14);", "HandlerStart", 0, "10 11 999 14 15")]
    [InlineData("Catch", "Use(15);", "HandlerEnd", 0, "10 11 12 999 15")]
    [InlineData("Catch", "Use(15);", "HandlerEnd", 1, "10 11 13 999 15")]
    [InlineData("LoopInTry", "Use(11);", "TryStart", 2, "999 11 999 11 15")]
    [InlineData("LoopInTryFinally", "Use(11);", "TryStart", 2, "999 11 999 11 12 15")]
    // The jump back leaves a nested block; the outer "finally" must not run on the way.
    [InlineData("LeaveToWhile", "while (a > 0)", "TryStart", 2, "999 11 12 999 11 12 999 13 15")]
    public async Task A_statement_at_the_edge_of_a_block_has_an_entry_and_the_hook_runs_right_before_it(string method, string start, string edge, int argument, string expected)
    {
        var statement = await StatementAsync(method, true, start);

        Assert.True(statement.EntryInstruction is not null, statement.NoEntryReason);
        var body = Runner(true).Method(method).Body;
        var entry = body.Instructions[statement.EntryInstruction.Value];
        Assert.Contains(body.ExceptionHandlers, h => entry == edge switch
        {
            "TryStart" => h.TryStart,
            "HandlerStart" => h.HandlerStart,
            _ => h.HandlerEnd,
        });
        Assert.Equal(expected, await Runner(true).RunAsync(method, statement.EntryInstruction, [argument], Token));
    }

    [Theory]
    [InlineData("Array", "foreach (", true)]
    [InlineData("Array", "foreach (", false)]
    [InlineData("Text", "foreach (", false)]
    [InlineData("Forever", "while (true)", true)]
    public async Task A_loop_header_whose_set_up_is_not_mapped_has_no_entry(string method, string header, bool optimized)
    {
        var statement = await StatementAsync(method, optimized, header);

        Assert.Null(statement.EntryInstruction);
        Assert.Contains("loop", statement.NoEntryReason);
    }

    [Fact]
    public async Task A_hook_on_a_list_loop_runs_once_before_it_and_on_a_while_loop_before_every_test()
    {
        var list = await StatementAsync("List", false, "foreach (");
        Assert.Equal("999 11 11 12", await Runner(false).RunAsync("List", list.EntryInstruction, [3], Token));

        var loop = await StatementAsync("While", true, "while (a > 0)");
        Assert.Equal("10 999 11 999 11 999 12", await Runner(true).RunAsync("While", loop.EntryInstruction, [2], Token));
    }

    [Fact]
    public async Task A_statement_whose_value_comes_from_the_branches_of_the_one_before_has_no_entry()
    {
        // The optimiser keeps "z" on the stack: the stack is empty only in the branch for null, never on the way both branches share.
        Assert.Null((await StatementAsync("Nullable", true, "Use(12);")).EntryInstruction);
        Assert.Null((await StatementAsync("Filter", true, "catch (InvalidOperationException")).EntryInstruction);
    }

    private static int IndexIn(string method, bool optimized, Instruction instruction)
    {
        var il = Runner(optimized).Method(method).Body.Instructions;

        return il.IndexOf(il.Single(i => i.Offset == instruction.Offset));
    }
}
