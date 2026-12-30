using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Authoring.Importing;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;
using Xunit;

namespace Oxide.Patcher.Authoring.Tests.Importing;

public class SnippetReplaceTests
{
    private const string _game = """
        using System;
        using System.Collections.Generic;

        namespace Game
        {
            public static class Log
            {
                public static string Text = "";
                public static void Add(string value) { Text += value + ";"; }
                public static void Add(int value) { Add(value.ToString()); }
                public static int Count(string value) { Add(value); return 1; }
                public static bool Yes(string value) { Add(value); return true; }
                public static int Fail() { throw new InvalidOperationException(); }
            }

            public class Item
            {
                public void Steps(int a) { Log.Add("a"); Log.Add("b"); Log.Add("c"); }

                public int Choose(int a)
                {
                    if (a > 1)
                    {
                        Log.Add("big");
                    }

                    Log.Add("end");
                    return a;
                }

                public void Cases(int a)
                {
                    switch (a)
                    {
                        case 0: Log.Add("zero"); break;
                        case 1: Log.Add("one"); break;
                        case 2: Log.Add("two"); break;
                        case 3: Log.Add("three"); break;
                    }

                    Log.Add("after");
                }

                public void Pick(int a) { Log.Add("first"); Log.Add(a > 1 ? "more" : "less"); Log.Add("last"); }

                private Item Find() { Log.Add("find"); return this; }
                public void Maybe() { Log.Add("before"); Find()?.Twins(); Log.Add("last"); }

                public void Choices(int a, string b, bool c)
                {
                    if (a > 5) { if (c) { Log.Add("in"); } } else if (c) { Log.Add("else"); }
                    Log.Add(c ? "x" : "y");
                    Log.Add("m1");
                    Log.Add(b ?? "none");
                    Log.Add("m2");
                    bool both = c && a > 1;
                    Log.Add("m3");
                    Log.Add(c && a > 1 ? (a > 2 ? 3 : 2) : 1);
                    Log.Add("m4");
                    Log.Add(both ? "both" : "not");
                    switch (a) { case 0: Log.Add("s0"); break; case 1: Log.Add("s1"); break; case 2: Log.Add("s2"); break; }
                    Log.Add(a > 3 ? "p" : "q");
                }

                public int Split(int amount)
                {
                    int half = amount / 2;
                    string text = "t" + half;
                    Log.Add("split");
                    Log.Add(text + half);
                    return half;
                }

                public int Guarded(int a)
                {
                    int seen = 0;
                    Log.Add("start");
                    try
                    {
                        Log.Add("try");
                        seen = a;
                        if (a == 0) throw new Exception();
                    }
                    catch (Exception)
                    {
                        Log.Add("catch");
                        seen = 5;
                    }
                    finally
                    {
                        Log.Add("finally");
                        seen++;
                    }

                    Log.Add("after");
                    return seen;
                }

                public void Again(int a)
                {
                    while (true)
                    {
                        Log.Add("head");
                        try
                        {
                            if (++a < 3) continue;
                            return;
                        }
                        finally
                        {
                            Log.Add("fin");
                        }
                    }
                }

                public void Twins()
                {
                    try { Log.Fail(); throw new Exception(); }
                    catch (InvalidOperationException) { Log.Add("first"); }

                    try { Log.Add("second"); }
                    finally { Log.Add("end"); }
                }

                public void Filtered()
                {
                    try { Log.Fail(); }
                    catch (Exception ex) when (Log.Yes("filter")) { Log.Add("caught"); }
                }

                public void Told(int a)
                {
                    try
                    {
                        if (a == 0) throw new Exception("why");
                    }
                    catch (Exception ex)
                    {
                        Log.Add("told");
                        throw new InvalidOperationException(ex.Message);
                    }
                }

                public int Parse(string text, out int value) { value = 0; for (int i = 0; i < text.Length; i++) { value += i; } return value; }
                public IEnumerable<int> Numbers() { yield return 1; }
            }

            public class Made
            {
                private int _made = Log.Count("before");
                public Made() { Log.Add("made"); }
            }

            public class Linked : Made
            {
                public Linked(int a) : this(Log.Count("before").ToString()) { Log.Add("made"); }
                private Linked(string a) { }
            }

            public static class Ready
            {
                public static int Value = Log.Count("ready");
                static Ready() { Log.Add("static"); }
                public static int Get() => Value;
            }
        }
        """;

    private static readonly AuthoringHarness _debug = new(_game);
    private static readonly AuthoringHarness _release = new(_game, optimize: true);

    [Fact]
    public void Replacing_a_statement_removes_exactly_its_instructions()
    {
        foreach (var game in new[] { _debug, _release })
        {
            var (assembly, method, weaver) = Open(game, "Steps");
            var at = AuthoringHarness.At(method, "b");
            var kept = weaver.Instructions.Where((_, i) => i < at || i >= at + 2).ToList();

            var result = game.Replace(weaver, method, at, 2, "Log.Add(\"new\");");

            Assert.Null(result.Problem);
            Assert.Same(weaver.Instructions[at], result.First);
            Assert.Equal(at + 2, weaver.Pointer);
            Assert.Equal(kept, weaver.Instructions.Where((_, i) => i < at || i >= at + 2));
            Assert.Equal("a;new;c;", game.Finish(assembly, method, weaver).Run(1));
        }
    }

    [Fact]
    public void A_branch_to_the_replaced_statement_reaches_the_snippet()
    {
        var (assembly, method, weaver) = Open(_release, "Choose");
        var at = AuthoringHarness.At(method, "end");
        Assert.Contains(method.Body.Instructions, i => i.Operand == method.Body.Instructions[at]);

        Assert.Null(_release.Replace(weaver, method, at, 2, "Log.Add(\"new\");\na += 10;").Problem);
        var woven = _release.Finish(assembly, method, weaver);

        Assert.Equal("new;=11", woven.Run(1));
        Assert.Equal("big;new;=12", woven.Run(2));
    }

    [Fact]
    public void A_switch_case_at_the_replaced_statement_reaches_the_snippet()
    {
        var (assembly, method, weaver) = Open(_release, "Cases");

        Assert.Null(_release.Replace(weaver, method, AuthoringHarness.At(method, "one"), 2, "Log.Add(\"new\");").Problem);
        var woven = _release.Finish(assembly, method, weaver);

        Assert.Equal("new;after;", woven.Run(1));
        Assert.Equal("two;after;", woven.Run(2));
    }

    [Theory]
    [InlineData("Choose", "big", "end")]
    [InlineData("Cases", "zero", "one")]
    [InlineData("Cases", "one", "after")]
    public void A_branch_into_the_middle_of_the_range_is_refused(string name, string first, string last)
    {
        var (_, method, weaver) = Open(_release, name);
        var at = AuthoringHarness.At(method, first);

        Assert.Contains("jumps into the middle", Refused(_release, method, weaver, at, AuthoringHarness.At(method, last) + 2 - at), StringComparison.Ordinal);
    }

    [Fact]
    public void A_leave_into_the_middle_of_the_range_is_refused()
    {
        var (_, method, weaver) = Open(_release, "Steps");
        var c = weaver.Instructions[AuthoringHarness.At(method, "c")];
        weaver.Pointer = 0;
        weaver.Add(Instruction.Create(OpCodes.Leave, c));

        Assert.Contains("jumps into the middle", Refused(_release, method, weaver, 3, 4), StringComparison.Ordinal);
    }

    [Fact]
    public void A_range_that_crosses_a_protected_block_is_refused()
    {
        foreach (var game in new[] { _debug, _release })
        {
            var (_, method, weaver) = Open(game, "Guarded");
            int At(string text) => AuthoringHarness.At(method, text);

            // Into the try, from it into its catch, from the catch into the finally, and out of the finally.
            foreach (var (from, to) in new[] { ("start", "try"), ("try", "catch"), ("catch", "finally"), ("finally", "after"), ("start", "catch") })
            {
                Assert.Contains("only a part of a try", Refused(game, method, weaver, At(from), At(to) + 2 - At(from)), StringComparison.Ordinal);
            }

            // The try with its catch but without its finally.
            var inner = weaver.ExceptionHandlers.Single(h => h.HandlerType is ExceptionHandlerType.Catch);
            var outer = weaver.ExceptionHandlers.Single(h => h.HandlerType is ExceptionHandlerType.Finally);
            var start = weaver.Instructions.IndexOf(inner.TryStart);
            Assert.Contains("only a part of a try", Refused(game, method, weaver, start, At("finally") + 1 - start), StringComparison.Ordinal);
            var end = weaver.Instructions.IndexOf(outer.HandlerStart);
            Assert.Contains("the end of a try", Refused(game, method, weaver, start, end - start), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_range_across_the_edge_of_a_filter_is_refused()
    {
        var (_, method, weaver) = Open(_release, "Filtered");
        var at = AuthoringHarness.At(method, "filter");

        Assert.Contains("only a part of a try", Refused(_release, method, weaver, at, AuthoringHarness.At(method, "caught") + 2 - at), StringComparison.Ordinal);
    }

    [Fact]
    public void A_whole_protected_block_is_removed_with_its_handlers()
    {
        foreach (var game in new[] { _debug, _release })
        {
            var (assembly, method, weaver) = Open(game, "Guarded");
            var start = weaver.ExceptionHandlers.Min(h => weaver.Instructions.IndexOf(h.TryStart));
            var end = weaver.ExceptionHandlers.Max(h => weaver.Instructions.IndexOf(h.HandlerEnd));

            Assert.Null(game.Replace(weaver, method, start, end - start, "try { Log.Add(\"new\"); } finally { Log.Add(\"own\"); }").Problem);
            var woven = game.Finish(assembly, method, weaver);

            Assert.Equal("start;new;own;after;=0", woven.Run(0));
            Assert.Equal(ExceptionHandlerType.Finally, Assert.Single(woven.Method.Body.ExceptionHandlers).HandlerType);
        }
    }

    [Theory]
    [InlineData("try", "start;H;F;catch;finally;after;=6", "start;H;F;finally;after;=2")]
    [InlineData("catch", "start;try;H;F;finally;InvalidOperationException", "start;try;finally;after;=2")]
    [InlineData("finally", "start;try;catch;H;F;InvalidOperationException", "start;try;H;F;after;=2")]
    [InlineData("after", "start;try;catch;finally;H;F;InvalidOperationException", "start;try;finally;H;F;=2")]
    public void The_snippets_own_blocks_nest_in_the_block_of_the_statement(string text, string thrown, string passed)
    {
        foreach (var game in new[] { _debug, _release })
        {
            var (assembly, method, weaver) = Open(game, "Guarded");

            Assert.Null(game.Replace(weaver, method, AuthoringHarness.At(method, text), 2, "try { Log.Add(\"H\"); if (a == 0) Log.Fail(); } finally { Log.Add(\"F\"); }").Problem);
            var woven = game.Finish(assembly, method, weaver);

            Assert.Equal(thrown, woven.Run(0));
            Assert.Equal(passed, woven.Run(1));
        }
    }

    [Fact]
    public void The_end_of_a_block_can_only_go_when_the_code_does_not_go_on()
    {
        var (assembly, method, weaver) = Open(_release, "Twins");
        var handler = weaver.ExceptionHandlers[0];
        var (start, end) = (weaver.Instructions.IndexOf(handler.TryStart), weaver.Instructions.IndexOf(handler.TryEnd));

        Assert.Contains("the end of a try", Refused(_release, method, weaver, start, end - start), StringComparison.Ordinal);
        Assert.Contains("the end of a try", Refused(_release, method, weaver, start, end - start, "if (Log.Text == \"\") return;"), StringComparison.Ordinal);

        Assert.Null(_release.Replace(weaver, method, start, end - start, "Log.Add(\"new\");\nthrow new InvalidOperationException();").Problem);
        // A later hook in front of that code is still in the block of the game, whose own instructions are all gone.
        Assert.Null(_release.Import(weaver, method, start, "Log.Add(\"later\");\nif (Log.Text == \"later;\") Log.Fail();").Problem);

        Assert.Equal("later;first;second;end;", _release.Finish(assembly, method, weaver).Run());
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1000)]
    [InlineData(int.MaxValue)]
    public void A_range_past_the_end_is_refused(int count)
    {
        var (_, method, weaver) = Open(_release, "Steps");

        Refused(_release, method, weaver, 2, count);
        Refused(_release, method, weaver, 0, weaver.Instructions.Count + 1);
        Refused(_release, method, weaver, -1, 1);
        Refused(_release, method, weaver, weaver.Instructions.Count, 1);
    }

    [Fact]
    public void Code_that_goes_on_cannot_replace_the_end_of_the_method()
    {
        foreach (var game in new[] { _debug, _release })
        {
            var (assembly, method, weaver) = Open(game, "Steps");
            var at = AuthoringHarness.At(method, "b");
            var count = weaver.Instructions.Count - at;

            Assert.Contains("on every path", Refused(game, method, weaver, at, count), StringComparison.Ordinal);
            Assert.Contains("on every path", Refused(game, method, weaver, at, count, "if (a == 0) return;"), StringComparison.Ordinal);

            Assert.Null(game.Replace(weaver, method, at, count, "if (a == 0) return;\ntry { Log.Add(\"new\"); return; }\ncatch { throw; }").Problem);
            Assert.Equal(weaver.Instructions.Count, weaver.Pointer);
            var woven = game.Finish(assembly, method, weaver);
            Assert.Equal("a;", woven.Run(0));
            Assert.Equal("a;new;", woven.Run(1));
        }
    }

    [Fact]
    public void A_range_that_begins_or_ends_inside_a_statement_is_refused()
    {
        var (_, method, weaver) = Open(_release, "Pick");
        var (more, less, last) = (AuthoringHarness.At(method, "more"), AuthoringHarness.At(method, "less"), AuthoringHarness.At(method, "last"));
        var condition = AuthoringHarness.At(method, "first") + 2;

        Assert.Contains("in the middle of a statement", Refused(_release, method, weaver, last - 1, 1), StringComparison.Ordinal);
        Assert.Contains("in the middle of a statement", Refused(_release, method, weaver, last, 1), StringComparison.Ordinal);
        Assert.Contains("in the middle of a statement", Refused(_release, method, weaver, Math.Max(more, less), 1), StringComparison.Ordinal);

        // The stack is empty at both ends, but half of the choice between the two texts would be gone.
        Assert.Contains("in the middle of a statement", Refused(_release, method, weaver, Math.Min(more, less), 2), StringComparison.Ordinal);
        Assert.Contains("in the middle of a statement", Refused(_release, method, weaver, condition, Math.Max(more, less) - condition), StringComparison.Ordinal);
        Assert.Contains("in the middle of a statement", Refused(_release, method, weaver, condition, Math.Min(more, less) - condition), StringComparison.Ordinal);
    }

    [Fact]
    public void Every_part_of_a_choice_between_values_is_the_middle_of_a_statement()
    {
        foreach (var game in new[] { _debug, _release })
        {
            var (_, method, weaver) = Open(game, "Choices");
            int At(string text) => AuthoringHarness.At(method, text);
            foreach (var (from, to) in new[] { (At("m1") + 2, At("m2")), (At("m2") + 2, At("m3")), (At("m3") + 2, At("m4")) })
            {
                // Between two logged texts only the places that separate the statement from its neighbours may begin or end a range.
                var first = weaver.Instructions.FindIndex(from, i => i.OpCode.Code is not Code.Nop);
                for (var at = first + 1; at < to; at++)
                {
                    if (weaver.Instructions[at].OpCode.Code is Code.Nop || weaver.Instructions[at - 1].OpCode.Code is Code.Call or Code.Stloc_0 or Code.Stloc_1 or Code.Pop)
                    {
                        continue;
                    }

                    Assert.Contains("in the middle of a statement", Refused(game, method, weaver, first, at - first), StringComparison.Ordinal);
                    Assert.Contains("in the middle of a statement", Refused(game, method, weaver, at, to - at), StringComparison.Ordinal);
                }
            }
        }
    }

    [Fact]
    public void Half_of_a_conditional_call_cannot_be_replaced()
    {
        var (assembly, method, weaver) = Open(_release, "Maybe");
        var start = AuthoringHarness.At(method, "before") + 2;
        var drop = weaver.Instructions.FindIndex(i => i.OpCode.Code is Code.Pop);
        var last = AuthoringHarness.At(method, "last");

        // The object to call the method on is still on the stack where the range jumps to.
        Assert.Contains("in the middle of a statement", Refused(_release, method, weaver, start, drop + 1 - start), StringComparison.Ordinal);
        Assert.Null(_release.Replace(weaver, method, start, last - start, "Log.Add(\"new\");").Problem);

        Assert.Equal("before;new;last;", _release.Finish(assembly, method, weaver).Run());
    }

    [Theory]
    [InlineData("in", 6, "in;x;", "new;x;")]
    [InlineData("else", 0, "else;x;", "new;x;")]
    [InlineData("s0", 0, "s0;q;", "new;q;")]
    [InlineData("s1", 1, "s1;q;", "new;q;")]
    [InlineData("s2", 2, "s2;q;", "new;q;")]
    public void A_statement_in_front_of_a_choice_between_values_is_not_part_of_it(string text, int a, string original, string expected)
    {
        foreach (var game in new[] { _debug, _release })
        {
            var (assembly, method, weaver) = Open(game, "Choices");
            Assert.Contains(original, game.Unchanged("Game.Item", "Choices").Run(a, "b", true), StringComparison.Ordinal);

            Assert.Null(game.Replace(weaver, method, AuthoringHarness.At(method, text), 2, "Log.Add(\"new\");").Problem);

            Assert.Contains(expected, game.Finish(assembly, method, weaver).Run(a, "b", true), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void An_if_in_front_of_a_choice_between_values_can_be_replaced()
    {
        var (assembly, method, weaver) = Open(_release, "Choices");
        var inner = AuthoringHarness.At(method, "in") - 2;
        Assert.Equal(Code.Ldarg_3, weaver.Instructions[inner].OpCode.Code);

        Assert.Null(_release.Replace(weaver, method, inner, 4, "Log.Add(\"new\");").Problem);

        Assert.StartsWith("new;y;", _release.Finish(assembly, method, weaver).Run(6, "b", false), StringComparison.Ordinal);
    }

    [Fact]
    public void A_choice_is_replaced_as_a_whole()
    {
        foreach (var game in new[] { _debug, _release })
        {
            var (assembly, method, weaver) = Open(game, "Pick");
            var at = AuthoringHarness.At(method, "first") + 2;

            Assert.Null(game.Replace(weaver, method, at, AuthoringHarness.At(method, "last") - at, "Log.Add(a);").Problem);

            Assert.Equal("first;7;last;", game.Finish(assembly, method, weaver).Run(7));
        }
    }

    [Fact]
    public void A_statement_with_a_value_still_on_the_stack_is_refused()
    {
        var (_, method, weaver) = Open(_release, "Told");

        Assert.Contains("still holds a value", Refused(_release, method, weaver, AuthoringHarness.At(method, "told"), 2), StringComparison.Ordinal);
    }

    [Fact]
    public void A_prefix_stays_with_its_instruction()
    {
        var (_, method, weaver) = Open(_release, "Steps");
        weaver.Pointer = 2;
        weaver.Add(Instruction.Create(OpCodes.Volatile));

        Assert.Contains("volatile", Refused(_release, method, weaver, 0, 3), StringComparison.Ordinal);
        Assert.Contains("volatile", Refused(_release, method, weaver, 3, 2), StringComparison.Ordinal);
    }

    [Fact]
    public void Code_without_effect_takes_the_statement_out()
    {
        foreach (var game in new[] { _debug, _release })
        {
            var (assembly, method, weaver) = Open(game, "Again");

            Assert.Null(game.Replace(weaver, method, AuthoringHarness.At(method, "head"), 2, "// nothing").Problem);

            // The jump back to the statement must still leave the try block behind it.
            Assert.Equal("fin;fin;fin;", game.Finish(assembly, method, weaver).Run(0));
        }
    }

    [Fact]
    public void A_local_is_read_and_written_in_place_of_a_statement()
    {
        var (assembly, method, weaver) = Open(_debug, "Split");
        SnippetLocal[] locals = [new("half", 0, "System.Int32"), new("text", 1, "System.String")];

        Assert.Null(_debug.Replace(weaver, method, AuthoringHarness.At(method, "split"), 2, "int more = half + 1;\nhalf = more;\ntext += \"!\";", locals).Problem);

        Assert.Equal("t5!6;=6", _debug.Finish(assembly, method, weaver).Run(10));
    }

    [Fact]
    public void A_local_the_replaced_code_set_and_later_code_reads_is_refused()
    {
        var (_, method, weaver) = Open(_debug, "Split");

        Assert.Contains("local number 0", Refused(_debug, method, weaver, 0, AuthoringHarness.At(method, "split")), StringComparison.Ordinal);
    }

    [Fact]
    public void The_locals_are_cleared_in_a_method_with_replaced_code()
    {
        var (_, method, weaver) = Open(_debug, "Split");
        method.Body.InitLocals = false;

        Assert.Null(_debug.Replace(weaver, method, AuthoringHarness.At(method, "split"), 2, "Log.Add(\"new\");").Problem);

        Assert.True(method.Body.InitLocals);
    }

    [Theory]
    [InlineData("Game.Made")]
    [InlineData("Game.Linked")]
    public void The_call_to_another_constructor_cannot_be_replaced(string type)
    {
        foreach (var game in new[] { _debug, _release })
        {
            var assembly = game.Load();
            var constructor = assembly.MainModule.GetType(type).Methods.First(m => m.IsConstructor);
            var weaver = new ILWeaver(constructor.Body, constructor.Module);
            var call = weaver.Instructions.FindIndex(i => i.Operand is MethodReference { Name: ".ctor" });
            var made = AuthoringHarness.At(constructor, "made");

            foreach (var (start, count) in new[] { (0, call + 1), (0, made + 2), (call, 1), (0, weaver.Instructions.Count) })
            {
                Assert.Contains("constructor", Refused(game, constructor, weaver, start, count, "Log.Add(\"new\");"), StringComparison.Ordinal);
            }

            using var body = game.Compile(constructor, CSharpHookMode.ReplaceBody, "Log.Add(\"new\");");
            var before = Dump(weaver);
            Assert.Contains("constructor", SnippetImporter.ReplaceBody(weaver, constructor, body, []).Problem, StringComparison.Ordinal);
            Assert.Equal(before, Dump(weaver));

            Assert.Null(game.Replace(weaver, constructor, made, 2, "Log.Add(\"new\");\nreturn;").Problem);
            game.Finish(assembly, constructor, weaver);
        }
    }

    [Fact]
    public void The_body_of_a_static_constructor_can_be_replaced()
    {
        var assembly = _release.Load();
        var constructor = AuthoringHarness.Method(assembly, "Game.Ready", ".cctor");
        var weaver = new ILWeaver(constructor.Body, constructor.Module);

        Assert.Null(_release.ReplaceBody(weaver, constructor, "Value = 9;").Problem);
        var image = _release.Finish(assembly, constructor, weaver);

        Assert.Equal("=9", (image with { Method = AuthoringHarness.Method(assembly, "Game.Ready", "Get") }).Run());
    }

    [Fact]
    public void Replacing_the_body_drops_the_old_instructions_locals_and_handlers()
    {
        foreach (var game in new[] { _debug, _release })
        {
            var (assembly, method, weaver) = Open(game, "Guarded");
            Assert.NotEmpty(weaver.Variables);

            var result = game.ReplaceBody(weaver, method, "string text = \"new\" + a;\nLog.Add(text);\nreturn a * 2;");

            Assert.Null(result.Problem);
            Assert.Same(weaver.Instructions[0], result.First);
            Assert.Equal((weaver.Instructions.Count, 0), (weaver.Pointer, weaver.OriginalPointer));
            Assert.Empty(weaver.Instructions.Intersect(weaver.OriginalInstructions));
            Assert.Empty(weaver.ExceptionHandlers);
            Assert.All(weaver.Variables, v => Assert.True(v.VariableType.FullName is "System.String" or "System.Int32"));
            var woven = game.Finish(assembly, method, weaver);
            Assert.Equal("new4;=8", woven.Run(4));
            Assert.False(method.DebugInformation.HasSequencePoints);
            Assert.Null(method.DebugInformation.Scope);
            using var written = AssemblyDefinition.ReadAssembly(new MemoryStream(woven.Image));
            Assert.InRange(AuthoringHarness.Method(written, "Game.Item", "Guarded").Body.MaxStackSize, 1, 8);
        }
    }

    [Fact]
    public void A_new_body_keeps_its_own_blocks_loops_and_locals()
    {
        const string source = """
            int seen = 0;
            for (int i = 0; i < 2; i++)
            {
                try { if (a == i) Log.Fail(); Log.Add(i); seen += 10; }
                catch (InvalidOperationException) { Log.Add("caught"); }
                finally { Log.Add("fin"); }
            }
            try { return seen; }
            catch { throw; }
            """;
        foreach (var game in new[] { _debug, _release })
        {
            var (assembly, method, weaver) = Open(game, "Guarded");
            method.Body.InitLocals = false;

            Assert.Null(game.ReplaceBody(weaver, method, source).Problem);
            Assert.True(method.Body.InitLocals);
            var woven = game.Finish(assembly, method, weaver);

            Assert.Equal("0;fin;caught;fin;=10", woven.Run(1));
            Assert.Equal("0;fin;1;fin;=20", woven.Run(5));
        }
    }

    [Fact]
    public void An_out_parameter_is_set_by_a_new_body()
    {
        var (assembly, method, weaver) = Open(_debug, "Parse");
        object?[] arguments = ["abc", null];

        Assert.Null(_debug.ReplaceBody(weaver, method, "value = 7;\nreturn text.Length;").Problem);

        Assert.Equal("=3", _debug.Finish(assembly, method, weaver).Run(arguments));
        Assert.Equal(7, arguments[1]);
    }

    [Fact]
    public void A_local_of_the_replaced_body_is_refused_only_when_it_is_used()
    {
        SnippetLocal[] locals = [new("half", 0, "System.Int32")];
        foreach (var use in new[] { "Log.Add(half);\nreturn 1;", "half = 3;\nreturn 1;", "return int.TryParse(\"1\", out half) ? 1 : 0;" })
        {
            var (_, method, weaver) = Open(_debug, "Split");
            var before = Dump(weaver);

            Assert.Contains("'half'", _debug.ReplaceBody(weaver, method, use, locals).Problem, StringComparison.Ordinal);
            Assert.Equal(before, Dump(weaver));
        }

        var (assembly, split, other) = Open(_debug, "Split");
        Assert.Null(_debug.ReplaceBody(other, split, "return 1;", locals).Problem);
        Assert.Equal("=1", _debug.Finish(assembly, split, other).Run(10));
    }

    [Fact]
    public void Code_that_goes_on_cannot_be_a_body()
    {
        var (_, method, weaver) = Open(_debug, "Steps");
        using var compiled = _debug.Compile(method, "Log.Add(\"new\");");
        var before = Dump(weaver);

        Assert.Contains("on every path", SnippetImporter.ReplaceBody(weaver, method, compiled, []).Problem, StringComparison.Ordinal);
        Assert.Equal(before, Dump(weaver));
    }

    [Fact]
    public void Later_hooks_work_on_the_new_body_or_fail()
    {
        InstructionData[] call = [new("nop", OpType.None, null, false)];
        foreach (var game in new[] { _debug, _release })
        {
            foreach (var hook in new HookDefinition[] { HookHarness.Simple(2), HookHarness.Modify(2, call, removeCount: 2) })
            {
                var (assembly, method, weaver) = Open(game, "Guarded");
                Assert.Null(game.ReplaceBody(weaver, method, "Log.Add(\"x\");\nLog.Add(\"y\");\nreturn a;").Problem);
                var y = weaver.Instructions.FindIndex(i => i.Operand is "y");
                HookDefinition placed = hook is SimpleHook simple ? simple with { InjectionIndex = y } : (ModifyHook)hook with { InjectionIndex = y };

                Assert.Equal(HookOutcome.Applied, game.Apply(assembly, method, weaver, placed).Outcome);

                Assert.Equal(hook is SimpleHook ? "x;y;=4" : "x;=4", game.Finish(assembly, method, weaver).Run(4));
            }

            foreach (var hook in new HookDefinition[]
            {
                HookHarness.Simple(40), HookHarness.Simple(0, indexBase: IndexBase.Original), HookHarness.Simple(0, ArgumentBehavior.UseArgumentString, argumentString: "l7"),
                HookHarness.Modify(40, call), HookHarness.Modify(0, call, indexBase: IndexBase.Original), HookHarness.Modify(0, call, removeCount: 40)
            })
            {
                var (assembly, method, weaver) = Open(game, "Guarded");
                Assert.Null(game.ReplaceBody(weaver, method, "return a;").Problem);

                Assert.Equal(HookOutcome.Failed, game.Apply(assembly, method, weaver, hook).Outcome);
            }
        }
    }

    [Fact]
    public void Later_hooks_work_around_a_replaced_statement_or_fail()
    {
        foreach (var game in new[] { _debug, _release })
        {
            var (assembly, method, weaver) = Open(game, "Steps");
            var (b, c) = (AuthoringHarness.At(method, "b"), AuthoringHarness.At(method, "c"));
            Assert.Null(game.Replace(weaver, method, b, 2, "try { Log.Add(\"new\"); } finally { Log.Add(\"own\"); }").Problem);

            Assert.Equal(HookOutcome.Failed, game.Apply(assembly, method, weaver, HookHarness.Simple(b, indexBase: IndexBase.Original)).Outcome);
            Assert.Equal(HookOutcome.Applied, game.Apply(assembly, method, weaver, HookHarness.Simple(c, indexBase: IndexBase.Original)).Outcome);
            Assert.Equal(HookOutcome.Applied, game.Apply(assembly, method, weaver, HookHarness.Simple(b)).Outcome);
            Assert.Null(game.Replace(weaver, method, weaver.Instructions.FindIndex(i => i.Operand is "c"), 2, "Log.Add(\"d\");").Problem);

            Assert.Equal("a;new;own;d;", game.Finish(assembly, method, weaver).Run(0));
        }
    }

    private static (AssemblyDefinition Game, MethodDefinition Method, ILWeaver Weaver) Open(AuthoringHarness game, string method)
    {
        var assembly = game.Load();
        var target = AuthoringHarness.Method(assembly, "Game.Item", method);

        return (assembly, target, new ILWeaver(target.Body, target.Module));
    }

    /// <summary>
    /// Replaces a range, expecting a problem and an unchanged weaver.
    /// </summary>
    private static string Refused(AuthoringHarness game, MethodDefinition method, ILWeaver weaver, int at, int count, string source = "Log.Add(\"new\");")
    {
        using var compiled = game.Compile(method, CSharpHookMode.Replace, source);
        weaver.Pointer = at;
        weaver.OriginalPointer = at;
        var (dump, clears) = (Dump(weaver), method.Body.InitLocals);

        var result = SnippetImporter.Replace(weaver, method, compiled, [], count);

        Assert.Null(result.First);
        Assert.NotNull(result.Problem);
        Assert.Equal((dump, at, at, clears), (Dump(weaver), weaver.Pointer, weaver.OriginalPointer, method.Body.InitLocals));

        return result.Problem;
    }

    private static string Dump(ILWeaver weaver) => IlAssert.DumpFull(weaver.Instructions, weaver.Variables, weaver.ExceptionHandlers);
}
