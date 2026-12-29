using System.Globalization;
using Oxide.Patcher.Decompile.Models;
using Xunit;

namespace Oxide.Patcher.Decompile.Tests;

/// <summary>
/// <see cref="StatementSpan.AfterInstruction"/>, where a hook "after this line" goes, checked by running it: the real engine puts the hook at that index,
/// and the log of the patched method says whether it ran right after the statement, every time the statement completed and at no other time.
/// </summary>
public class AfterStatementTests
{
    private const string _members = """
        public static void Straight(int a) { Use(1); Use(2); Use(a + 100); Use(3); }

        public static void IfThen(int a) { Use(1); if (a > 0) { Use(2); Use(3); } Use(4); }

        public static void IfElse(int a) { Use(1); if (a > 0) { Use(2); } else { Use(3); } Use(4); }

        public static void Early(int a) { Use(1); if (a > 0) { Use(2); return; } Use(3); if (a < -5) { return; } Use(4); }

        public static void For(int a) { Use(1); for (int i = 0; i < a; i++) { Use(2); Use(3); } Use(4); }

        public static void Continue(int a) { for (int i = 0; i < a; i++) { if (i == 1) { continue; } Use(2); } Use(3); }

        public static void While(int a) { Use(7); int n = a * 3; while (n > 1) { n /= 2; Use(1); Use(5); } Use(2); }

        public static void DoWhile(int a) { int n = 0; do { Use(1); n += 2; Use(2); } while (n < a); Use(3); }

        public static void Catch(int a) { Use(1); try { Use(2); if (a > 0) { throw new InvalidOperationException(); } Use(3); } catch (InvalidOperationException) { Use(4); } Use(5); }

        public static void Finally(int a) { try { Use(1); Use(2); } finally { Use(3); Use(4); } Use(5); }

        public static void Switch(int a) { Use(1); switch (a) { case 0: Use(10); break; case 1: Use(11); break; case 2: Use(12); break; case 3: Use(13); break; } Use(2); }

        public static void Ternary(int a) { Use(a > 0 ? 8 : 9); Use(3); }

        public static void Each(int a) { Use(1); foreach (var x in new List<int> { 1, 2 }) { Use(x + 20); } Use(2); }

        public static void Nested(int a) { if (a > 0) { if (a > 1) { Use(1); } Use(2); } else { Use(3); } Use(4); }

        public static void Locked(int a) { object o = new object(); lock (o) { Use(1); } Use(2); }
        """;

    private static readonly HookRunner _optimized = new(_members, optimized: true);
    private static readonly HookRunner _debug = new(_members, optimized: false);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static StatementSpan Span(DecompiledMethod code, string statement)
    {
        var lines = code.Text.Split('\n');
        var line = Array.FindIndex(lines, l => l.Trim().StartsWith(statement, StringComparison.Ordinal)) + 1;
        Assert.True(line > 0, $"no line starts with '{statement}' in:{Environment.NewLine}{code.Text}");

        return code.StatementAtLine(line) ?? throw new InvalidOperationException($"line {line} '{statement}' has no statement");
    }

    // Where "after" is offered: the log of the run with the hook, per argument.
    [Theory]
    [InlineData("Straight", "Use(1);", 7, "1 999 2 107 3")]
    [InlineData("Straight", "Use(2);", 7, "1 2 999 107 3")]
    [InlineData("Straight", "Use(a + 100);", 7, "1 2 107 999 3")]
    [InlineData("Straight", "Use(3);", 7, "1 2 107 3 999")]
    [InlineData("IfThen", "Use(1);", 0, "1 999 4")]
    [InlineData("IfThen", "Use(1);", 1, "1 999 2 3 4")]
    [InlineData("IfThen", "Use(2);", 1, "1 2 999 3 4")]
    [InlineData("IfThen", "Use(2);", 0, "1 4")]
    [InlineData("IfThen", "Use(4);", 0, "1 4 999")]
    [InlineData("IfThen", "Use(4);", 1, "1 2 3 4 999")]
    [InlineData("IfElse", "Use(2);", 1, "1 2 999 4")]
    [InlineData("IfElse", "Use(2);", 0, "1 3 4")]
    [InlineData("Early", "Use(2);", 1, "1 2 999")]
    [InlineData("Early", "Use(2);", 0, "1 3 4")]
    [InlineData("Early", "Use(3);", 0, "1 3 999 4")]
    [InlineData("Early", "Use(3);", -9, "1 3 999")]
    [InlineData("For", "Use(1);", 2, "1 999 2 3 2 3 4")]
    [InlineData("For", "Use(2);", 2, "1 2 999 3 2 999 3 4")]
    [InlineData("For", "Use(3);", 2, "1 2 3 999 2 3 999 4")]
    [InlineData("For", "Use(3);", 0, "1 4")]
    [InlineData("For", "Use(4);", 1, "1 2 3 4 999")]
    [InlineData("While", "Use(7);", 2, "7 999 1 5 1 5 2")]
    [InlineData("While", "int num = a * 3;", 2, "7 999 1 5 1 5 2")]
    [InlineData("While", "Use(1);", 2, "7 1 999 5 1 999 5 2")]
    [InlineData("While", "Use(2);", 2, "7 1 5 1 5 2 999")]
    [InlineData("DoWhile", "Use(1);", 4, "1 999 2 1 999 2 3")]
    [InlineData("DoWhile", "Use(2);", 4, "1 2 999 1 2 999 3")]
    [InlineData("DoWhile", "Use(3);", 4, "1 2 1 2 3 999")]
    [InlineData("Catch", "Use(1);", 0, "1 999 2 3 5")]
    [InlineData("Catch", "Use(1);", 1, "1 999 2 4 5")]
    [InlineData("Catch", "Use(2);", 0, "1 2 999 3 5")]
    [InlineData("Catch", "Use(2);", 1, "1 2 999 4 5")]
    [InlineData("Catch", "Use(3);", 0, "1 2 3 999 5")]
    [InlineData("Catch", "Use(3);", 1, "1 2 4 5")]
    [InlineData("Catch", "Use(4);", 1, "1 2 4 999 5")]
    [InlineData("Catch", "Use(4);", 0, "1 2 3 5")]
    [InlineData("Catch", "Use(5);", 0, "1 2 3 5 999")]
    [InlineData("Finally", "Use(1);", 0, "1 999 2 3 4 5")]
    [InlineData("Finally", "Use(2);", 0, "1 2 999 3 4 5")]
    [InlineData("Finally", "Use(3);", 0, "1 2 3 999 4 5")]
    [InlineData("Finally", "Use(4);", 0, "1 2 3 4 999 5")]
    [InlineData("Finally", "Use(5);", 0, "1 2 3 4 5 999")]
    [InlineData("Switch", "Use(1);", 0, "1 999 10 2")]
    [InlineData("Switch", "Use(1);", 9, "1 999 2")]
    [InlineData("Switch", "Use(10);", 0, "1 10 999 2")]
    [InlineData("Switch", "Use(10);", 1, "1 11 2")]
    [InlineData("Switch", "Use(2);", 2, "1 12 2 999")]
    [InlineData("Ternary", "Use((a > 0)", 1, "8 999 3")]
    [InlineData("Ternary", "Use((a > 0)", 0, "9 999 3")]
    [InlineData("Ternary", "Use(3);", 0, "9 3 999")]
    [InlineData("Each", "Use(1);", 0, "1 999 21 22 2")]
    [InlineData("Each", "Use(2);", 0, "1 21 22 2 999")]
    [InlineData("Nested", "Use(2);", 2, "1 2 999 4")]
    [InlineData("Nested", "Use(2);", 0, "3 4")]
    [InlineData("Nested", "Use(4);", 0, "3 4 999")]
    [InlineData("Locked", "Use(1);", 0, "1 999 2")]
    [InlineData("Locked", "Use(2);", 0, "1 2 999")]
    public async Task A_hook_after_a_statement_runs_right_after_it_and_only_then(string method, string statement, int argument, string log)
    {
        var code = await _optimized.DecompileAsync(method, Token);
        var span = Span(code, statement);
        Assert.True(span.AfterInstruction is not null, span.NoAfterReason);

        Assert.Equal(log, await _optimized.RunAsync(method, span.AfterInstruction, [argument], Token));
    }

    [Theory]
    // The next instruction is reached by other paths too, so a hook there would also run when the line did not.
    [InlineData("IfThen", "Use(3);", "other code")]
    [InlineData("IfElse", "Use(3);", "other code")]
    [InlineData("Continue", "Use(2);", "other code")]
    [InlineData("While", "Use(5);", "other code")]
    [InlineData("DoWhile", "int num = 0;", "other code")]
    [InlineData("Nested", "Use(1);", "other code")]
    [InlineData("Nested", "Use(3);", "other code")]
    // A line that heads a condition or a loop has no single place after it.
    [InlineData("IfThen", "if (a > 0)", "block")]
    [InlineData("For", "for (", "block")]
    [InlineData("Switch", "switch (a)", "block")]
    // Nothing runs straight after a jump.
    [InlineData("Catch", "throw ", "jumps or returns")]
    [InlineData("Switch", "break;", "jumps or returns")]
    public async Task After_is_refused_with_a_reason_where_it_would_be_the_wrong_place(string method, string statement, string why)
    {
        var span = Span(await _optimized.DecompileAsync(method, Token), statement);

        Assert.Null(span.AfterInstruction);
        Assert.StartsWith("A hook cannot go after this line:", span.NoAfterReason, StringComparison.Ordinal);
        Assert.Contains(why, span.NoAfterReason, StringComparison.Ordinal);
    }

    public static TheoryData<string, bool> Bodies()
    {
        var data = new TheoryData<string, bool>();
        foreach (var method in new[] { "Straight", "IfThen", "IfElse", "Early", "For", "Continue", "While", "DoWhile", "Catch", "Finally", "Switch", "Each", "Nested", "Locked" })
        {
            data.Add(method, true);
            data.Add(method, false);
        }

        return data;
    }

    // Every "Use(n);" line that is offered at all, in a shipped and in a debug build: the hook's mark stands right after every n, and nowhere else.
    [Theory]
    [MemberData(nameof(Bodies))]
    public async Task Wherever_after_is_offered_the_hook_follows_every_run_of_the_line(string method, bool optimized)
    {
        var runner = optimized ? _optimized : _debug;
        var code = await runner.DecompileAsync(method, Token);
        var lines = code.Text.Split('\n');
        var offered = 0;
        for (var line = 1; line <= lines.Length; line++)
        {
            var text = lines[line - 1].Trim();
            if (!text.StartsWith("Use(", StringComparison.Ordinal) || !int.TryParse(text.AsSpan(4, text.Length - 6), CultureInfo.InvariantCulture, out var number)
                || code.StatementAtLine(line)?.AfterInstruction is not { } after)
            {
                continue;
            }

            offered++;
            foreach (var argument in new[] { -9, 0, 1, 2, 4 })
            {
                var original = await runner.RunAsync(method, null, [argument], Token);
                var expected = string.Join(' ', original.Split(' ').SelectMany(entry => entry == number.ToString(CultureInfo.InvariantCulture) ? new[] { entry, "999" } : [entry]));

                Assert.Equal(expected, await runner.RunAsync(method, after, [argument], Token));
            }
        }

        Assert.True(offered > 0, $"no line of {method} offers 'after':{Environment.NewLine}{code.Text}");
    }
}
