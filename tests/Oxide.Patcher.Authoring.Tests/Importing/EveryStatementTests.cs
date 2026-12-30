using Oxide.Patcher.Authoring.Importing;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Weaving;
using Xunit;

namespace Oxide.Patcher.Authoring.Tests.Importing;

/// <summary>
/// Puts one snippet in front of every statement of methods full of blocks, loops and jumps, and compares what each patched method does with the
/// original: the same, with the snippet's own output in front of each run of the statement.
/// </summary>
public class EveryStatementTests
{
    private const string _game = """
        using System;
        namespace Game
        {
            public static class Log
            {
                public static string Text = "";
                public static void Add(string value) { Text += value + ";"; }
            }

            public class Item
            {
                public int Mixed(int a)
                {
                    int total = 0;
                    for (int i = 0; i < 3; i++)
                    {
                        try
                        {
                            Log.Add("s1");
                            if (i == a) continue;
                            Log.Add("s2");
                            try
                            {
                                Log.Add("s3");
                                if (a == 4) throw new InvalidOperationException();
                            }
                            catch (InvalidOperationException) when (a > 3)
                            {
                                Log.Add("s4");
                                if (i == 1) break;
                            }
                            finally
                            {
                                Log.Add("s5");
                                total += i;
                            }
                            Log.Add("s6");
                        }
                        finally
                        {
                            Log.Add("s7");
                        }
                        switch (a)
                        {
                            case 0: Log.Add("s8"); break;
                            case 1: Log.Add("s9"); continue;
                            case 2: Log.Add("s10"); goto case 0;
                            case 3: Log.Add("s11"); return total;
                        }
                        Log.Add("s12");
                    }
                    Log.Add("s13");
                    return total;
                }

                public void Tight(int a)
                {
                    while (true)
                    {
                        try
                        {
                            Log.Add("s1");
                            if (a-- > 0) continue;
                            if (a < -2) throw new Exception();
                            return;
                        }
                        catch
                        {
                            Log.Add("s2");
                            try { Log.Add("s3"); } catch { Log.Add("s4"); } finally { Log.Add("s5"); }
                        }
                        finally
                        {
                            try { Log.Add("s6"); } finally { Log.Add("s7"); }
                        }
                        Log.Add("s8");
                        do { Log.Add("s9"); a++; } while (a < 0);
                        try { Log.Add("s10"); if (a > 5) return; } catch (Exception ex) { Log.Add("s11"); Log.Add("s12"); throw new Exception(ex.Message); }
                        if (a >= 0) return;
                    }
                }
            }
        }
        """;

    private const string _snippet = """
        int seen;
        try
        {
            Log.Add("H");
            seen = a;
            if (a == 99) throw new Exception();
        }
        catch (Exception)
        {
            seen = 1;
        }
        finally
        {
            Log.Add("F");
        }
        System.Runtime.CompilerServices.Unsafe.SkipInit(out int kept);
        if (++kept != 1) Log.Add("stale");
        """;

    private static readonly AuthoringHarness[] _games = [new(_game), new(_game, optimize: true)];

    [Theory]
    [InlineData("Mixed", 0)]
    [InlineData("Mixed", 1)]
    [InlineData("Tight", 0)]
    [InlineData("Tight", 1)]
    public void Code_in_front_of_any_statement_runs_each_time_the_statement_does(string method, int build)
    {
        var game = _games[build];
        var original = game.Unchanged("Game.Item", method);
        foreach (var statement in Statements(original))
        {
            if (HoldsValue(method, build, statement))
            {
                continue;
            }

            var woven = game.Weave("Game.Item", method, statement, _snippet);
            for (var a = -3; a <= 5; a++)
            {
                var expected = string.Concat(original.Run(a).Split(';').Select((part, i) => (i == 0 ? "" : ";") + (part == statement ? "H;F;" + part : part)));
                Assert.Equal((statement, a, expected), (statement, a, woven.Run(a)));
            }
        }
    }

    [Theory]
    [InlineData("Mixed", 0, "return 50;")]
    [InlineData("Mixed", 1, "return 50;")]
    [InlineData("Tight", 0, "return;")]
    [InlineData("Tight", 1, "return;")]
    [InlineData("Mixed", 0, "throw new InvalidOperationException();")]
    [InlineData("Mixed", 1, "throw new InvalidOperationException();")]
    [InlineData("Tight", 0, "throw new InvalidOperationException();")]
    [InlineData("Tight", 1, "throw new InvalidOperationException();")]
    public void Leaving_in_front_of_any_statement_does_what_the_same_code_in_the_game_would(string method, int build, string exit)
    {
        var game = _games[build];
        var source = "Log.Add(\"H\");\ntry { if (a != 77) " + exit + " } finally { Log.Add(\"F\"); }";
        var ran = 0;
        foreach (var statement in Statements(game.Unchanged("Game.Item", method)))
        {
            if (HoldsValue(method, build, statement))
            {
                continue;
            }

            if (exit.StartsWith("return", StringComparison.Ordinal) && _inFinally[method].Contains(statement))
            {
                var target = AuthoringHarness.Method(game.Load(), "Game.Item", method);
                Assert.NotNull(game.Import(new ILWeaver(target.Body, target.Module), target, AuthoringHarness.At(target, statement), source).Problem);
                continue;
            }

            var written = new AuthoringHarness(WriteInFront(method, statement, source), optimize: build == 1).Unchanged("Game.Item", method);
            var woven = game.Weave("Game.Item", method, statement, source);
            for (var a = -3; a <= 5; a++)
            {
                Assert.Equal((statement, a, written.Run(a)), (statement, a, woven.Run(a)));
                ran++;
            }
        }

        Assert.True(ran > 50);
    }

    [Theory]
    [InlineData("Mixed", 0, "")]
    [InlineData("Mixed", 1, "")]
    [InlineData("Tight", 0, "")]
    [InlineData("Tight", 1, "")]
    [InlineData("Mixed", 0, "return 50;")]
    [InlineData("Mixed", 1, "return 50;")]
    [InlineData("Tight", 0, "return;")]
    [InlineData("Tight", 1, "return;")]
    [InlineData("Mixed", 0, "throw new InvalidOperationException();")]
    [InlineData("Mixed", 1, "throw new InvalidOperationException();")]
    [InlineData("Tight", 0, "throw new InvalidOperationException();")]
    [InlineData("Tight", 1, "throw new InvalidOperationException();")]
    public void Code_in_place_of_any_statement_does_what_the_same_code_in_the_game_would(string method, int build, string exit)
    {
        var game = _games[build];
        var source = exit.Length == 0 ? _snippet : "Log.Add(\"H\");\ntry { if (a != 77) " + exit + " } finally { Log.Add(\"F\"); }";
        var ran = 0;
        foreach (var statement in Statements(game.Unchanged("Game.Item", method)))
        {
            var assembly = game.Load();
            var target = AuthoringHarness.Method(assembly, "Game.Item", method);
            var weaver = new ILWeaver(target.Body, target.Module);
            var result = game.Replace(weaver, target, AuthoringHarness.At(target, statement), 2, source);
            if (HoldsValue(method, build, statement) || (exit.StartsWith("return", StringComparison.Ordinal) && _inFinally[method].Contains(statement)))
            {
                Assert.NotNull(result.Problem);
                continue;
            }

            Assert.Null(result.Problem);
            var woven = game.Finish(assembly, target, weaver);
            Assert.DoesNotContain(woven.Method.Body.Instructions, i => i.Operand is string text && text == statement);
            var written = new AuthoringHarness(WriteInPlace(method, statement, source), optimize: build == 1).Unchanged("Game.Item", method);
            for (var a = -3; a <= 5; a++)
            {
                // A local that nothing sets keeps its value between passes in the game's own code, but not in a snippet.
                Assert.Equal((statement, a, written.Run(a).Replace("stale;", "", StringComparison.Ordinal)), (statement, a, woven.Run(a)));
                ran++;
            }
        }

        Assert.True(ran > 50);
    }

    [Theory]
    [InlineData("Mixed", 0, "Log.Add(\"H\");")]
    [InlineData("Mixed", 1, "Log.Add(\"H\");")]
    [InlineData("Tight", 0, "Log.Add(\"H\");")]
    [InlineData("Tight", 1, "Log.Add(\"H\");")]
    [InlineData("Mixed", 0, "// nothing")]
    [InlineData("Tight", 1, "// nothing")]
    [InlineData("Mixed", 1, "throw new InvalidOperationException();")]
    [InlineData("Tight", 0, "throw new InvalidOperationException();")]
    [InlineData("Mixed", 0, "try { Log.Add(\"H\"); return 5; } finally { Log.Add(\"F\"); }")]
    [InlineData("Tight", 1, "try { Log.Add(\"H\"); if (a == 1) return; } finally { Log.Add(\"F\"); }")]
    public void Any_range_is_refused_or_gives_a_method_that_can_run(string method, int build, string source)
    {
        var game = _games[build];
        using var compiled = game.Compile(AuthoringHarness.Method(game.Load(), "Game.Item", method), CSharpHookMode.Replace, source);
        var length = AuthoringHarness.Method(game.Load(), "Game.Item", method).Body.Instructions.Count;
        var (woven, refused) = (0, 0);
        for (var start = 0; start < length; start++)
        {
            for (var count = 1; count <= length - start; count++)
            {
                var assembly = game.Load();
                var target = AuthoringHarness.Method(assembly, "Game.Item", method);
                var weaver = new ILWeaver(target.Body, target.Module) { Pointer = start };
                var before = IlAssert.DumpFull(weaver.Instructions, weaver.Variables, weaver.ExceptionHandlers);
                if (SnippetImporter.Replace(weaver, target, compiled, [], count).Problem is not null)
                {
                    Assert.Equal(before, IlAssert.DumpFull(weaver.Instructions, weaver.Variables, weaver.ExceptionHandlers));
                    refused++;
                    continue;
                }

                game.Finish(assembly, target, weaver).Prepare();
                woven++;
            }
        }

        Assert.True(woven > 50 && refused > 50, $"{woven} woven, {refused} refused");
    }

    /// <summary>
    /// The statements in finally blocks, which C# does not let a return leave.
    /// </summary>
    private static readonly Dictionary<string, string[]> _inFinally = new() { ["Mixed"] = ["s5", "s7"], ["Tight"] = ["s5", "s6", "s7"] };

    /// <summary>
    /// The game with a block of code written in front of a statement of one method.
    /// </summary>
    private static string WriteInFront(string method, string statement, string code)
    {
        var start = _game.IndexOf(" " + method + "(", StringComparison.Ordinal);
        var at = _game.IndexOf($"Log.Add(\"{statement}\");", start, StringComparison.Ordinal);

        return _game.Insert(at, "{ " + code + " } ");
    }

    /// <summary>
    /// The game with a block of code written in place of a statement of one method.
    /// </summary>
    private static string WriteInPlace(string method, string statement, string code) =>
        WriteInFront(method, statement, code).Replace("} Log.Add(\"" + statement + "\");", "}", StringComparison.Ordinal);

    /// <summary>
    /// The one catch block whose exception the released build keeps on the stack instead of in a local.
    /// </summary>
    private static bool HoldsValue(string method, int build, string statement) => method == "Tight" && build == 1 && statement is ("s11" or "s12");

    private static List<string> Statements(WovenGame game) => [.. game.Method.Body.Instructions.Select(i => i.Operand).OfType<string>().Where(text => text.StartsWith('s'))];
}
