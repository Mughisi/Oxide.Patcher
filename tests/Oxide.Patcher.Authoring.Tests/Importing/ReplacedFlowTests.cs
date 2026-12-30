using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Authoring.Importing;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Weaving;
using Xunit;

namespace Oxide.Patcher.Authoring.Tests.Importing;

/// <summary>
/// What a replaced range gave the code around it: the values of locals, and where control went next.
/// </summary>
public class ReplacedFlowTests
{
    private const string _new = "Log.Add(\"new\");";

    private const string _game = """
        using System;

        namespace Game
        {
            public static class Log
            {
                public static string Text = "";
                public static void Add(string value) { Text += value + ";"; }
                public static void Add(int value) { Add(value.ToString()); }
                public static string Get(string value) { Add(value); return value; }
                public static int Ten() { return 10; }
                public static void Give(out int value) { value = 6; }
                public static bool Try(out int value) { value = 6; return true; }
                public static void Many(string text, __arglist) { }
            }

            public struct Point { public int X; public int Y; public Point(int x) { X = x; Y = x; } }

            public struct Inner { public int B; public int C; }
            public struct Outer { public Inner A; }
            public class Foo { public Foo Next; public int N; }

            public class Item
            {
                public object O = new Foo { Next = new Foo { N = 4 } };

                public void Pattern(int a) { Log.Add("start"); if (!(O is Foo { Next: { N: 2 or 4 or 9 } g })) { throw new Exception(); } Log.Add("mid"); Log.Add(g.N); }
                public void Tried(int a) { int v; Log.Add("start"); if (a > 5 || !Log.Try(out v)) { throw new Exception(); } Log.Add("mid"); Log.Add(v); }
                public void Nested(int a) { Outer p; Log.Add("start"); p.A.B = 5; p.A.C = 7; Log.Add("mid"); Log.Add(p.A.B); Log.Add(p.A.C); }
                public void Pair(int a) { int v; int w; Log.Add("start"); v = 1; w = 2; Log.Add("mid"); Log.Add(v); Log.Add(w); Log.Add(v); Log.Add(w); }
                public void Chosen(int a) { Outer p; Outer q; p.A.C = 7; q.A.C = 7; Log.Add("start"); p.A.B = 5; q.A.B = 5; Log.Add("mid"); Log.Add((a == 1 ? ref p.A : ref q.A).B); }
                public void Two(int a) { Point p; Point q; Log.Add("start"); p.X = 5; q.X = 7; Log.Add("mid"); Log.Add(p.X); Log.Add(q.X); }
                public void Shown(int a) { Outer p; p.A.B = 5; p.A.C = 7; Log.Add("start"); Log.Add(p.ToString()); Log.Add("mid"); Log.Add(p.ToString()); }
                public void Variable(int a) { int v = 1; Log.Add("start"); v = 2; Log.Add("mid"); Log.Many("x", __arglist(ref v)); }
                public void CleanedUp(int a) { int v; try { try { Log.Add("start"); } finally { Log.Add("in"); v = 3; Log.Add("mid"); } } finally { Log.Add("out"); } Log.Add(v); }
                public void Use() { Log.Add("use"); }
                private Item Make() { return new Item(); }

                public void Either(int a) { Log.Add("start"); if (a > 0) { Log.Add("yes"); } else { Log.Add("no"); } Log.Add("end"); }
                public void Locked(int a) { Log.Add("start"); lock (this) { Log.Add("in"); } Log.Add("end"); }
                public int One(int a) { Log.Add("start"); return 1; }
                public void Made(int a) { Log.Add("start"); Item item = Make(); Log.Add("mid"); item.Use(); Log.Add("end"); }
                public void Looped(int a) { for (int i = 0; i < 3; i++) { Log.Add("pass"); int v = Log.Ten() + i; Log.Add("mid"); Log.Add(v); Log.Add(v + 1); } }
                public int Summed(int a) { int sum = 1; for (int i = 0; i < 3; i++) { Log.Add("pass"); sum += a; Log.Add("mid"); } return sum; }
                public void Given(int a) { int v = 1; Log.Add("start"); v = 2; Log.Add("mid"); Log.Add(v); }
                public void Late(int a) { int v; Log.Add("start"); Log.Give(out v); Log.Add("mid"); Log.Add(v); }
                public void Again(int a) { int v; Log.Add("start"); v = 1; Log.Add("mid"); Log.Give(out v); Log.Add(v); }
                public void Fields(int a) { Point p; Log.Add("start"); p.X = 5; p.Y = 7; Log.Add("mid"); Log.Add(p.X); Log.Add(p.Y); }
                public void Struct(int a) { Log.Add("start"); Point p = new Point(4); Log.Add("mid"); Log.Add(p.X); }
                public void Cleaned(int a) { int v; try { Log.Add("start"); } finally { v = 3; Log.Add("mid"); } Log.Add(v); }

                public void Cases(int a)
                {
                    Log.Add("start");
                    switch (a)
                    {
                        case 0: Log.Add("zero"); break;
                        case 1: Log.Add("one"); break;
                        case 2: Log.Add("two"); break;
                        case 3: Log.Add("three"); break;
                        default: Log.Add("other"); break;
                    }
                    Log.Add("end");
                }

                public string Named(int a)
                {
                    switch (a)
                    {
                        case 0: return Log.Get("r0");
                        case 1: return Log.Get("r1");
                        case 2: return Log.Get("r2");
                        case 3: return Log.Get("r3");
                    }
                    return "none";
                }

                public void InnerSwitch(int a)
                {
                    if (a < 5)
                    {
                        Log.Add("start");
                        switch (a) { case 0: Log.Add("zero"); break; case 1: Log.Add("one"); break; case 2: Log.Add("two"); break; case 3: Log.Add("three"); break; }
                    }
                    else { Log.Add("else"); }
                    Log.Add("end");
                }

                public void InnerIf(int a)
                {
                    if (a < 5) { Log.Add("start"); if (a == 1) { Log.Add("one"); } else { Log.Add("many"); } }
                    else { Log.Add("else"); }
                    Log.Add("end");
                }

                public void InnerLoop(int a)
                {
                    if (a < 5) { Log.Add("start"); while (a < 3) { Log.Add("pass"); a++; } }
                    else { Log.Add("else"); }
                    Log.Add("end");
                }

                public void Skips(int a)
                {
                    for (int i = 0; i < 3; i++)
                    {
                        if (i == a) { Log.Add("skip"); continue; }
                        if (i > a + 1) { Log.Add("stop"); break; }
                        Log.Add("pass");
                    }
                    Log.Add("end");
                }

                public void Checked(int a) { Log.Add("start"); if (a == 1) throw new InvalidOperationException(); Log.Add("end"); }
            }
        }
        """;

    private static readonly AuthoringHarness _debug = new(_game);
    private static readonly AuthoringHarness _release = new(_game, optimize: true);

    [Theory]
    [InlineData("Either", "yes")]
    [InlineData("Cases", "zero")]
    public void The_line_of_a_condition_kept_in_a_local_cannot_be_replaced(string name, string text)
    {
        // A debug build stores the condition or the value in a local, and the jump behind it reads that.
        var at = Open(_debug, name);
        var start = at.After("start");
        var stored = at.Weaver.Instructions.FindIndex(start, SnippetLocals.IsStore);
        Assert.True(stored > start && stored < at.At(text));

        Assert.Contains("still reads local number", at.Refused(start, stored + 1, _new), StringComparison.Ordinal);
    }

    [Fact]
    public void The_line_of_a_lock_cannot_be_replaced()
    {
        foreach (var game in new[] { _debug, _release })
        {
            var at = Open(game, "Locked");
            var start = at.After("start");
            var end = at.Weaver.Instructions.IndexOf(at.Weaver.ExceptionHandlers[0].TryStart);

            Assert.Contains("still reads local number", at.Refused(start, end, _new), StringComparison.Ordinal);
            Assert.Null(at.Replace(start, at.At("end"), _new).Problem);
            Assert.Equal("start;new;end;", at.Finish().Run(0));
        }
    }

    [Fact]
    public void A_return_that_leaves_its_value_in_a_local_cannot_be_replaced_by_code_that_goes_on()
    {
        var at = Open(_debug, "One");
        var start = at.After("start");
        var end = at.Weaver.Instructions.FindIndex(start, i => i.OpCode.Code is Code.Br_S) + 1;

        Assert.Contains("still reads local number", at.Refused(start, end, _new), StringComparison.Ordinal);
        Assert.Null(at.Replace(start, end, "return 8;").Problem);
        Assert.Equal("start;=8", at.Finish().Run(0));
    }

    [Theory]
    [InlineData("Made", "start", "System.Console.Write(\"\");")]
    [InlineData("Looped", "pass", _new)]
    [InlineData("Late", "start", _new)]
    [InlineData("Struct", "start", _new)]
    [InlineData("Fields", "start", _new)]
    [InlineData("Late", "start", "if (a == 1) return;")]
    public void A_local_that_later_code_reads_has_to_be_set(string name, string before, string source)
    {
        foreach (var game in new[] { _debug, _release })
        {
            // The released build keeps these values on the stack.
            if (game == _release && name is ("Made" or "Looped" or "Struct"))
            {
                continue;
            }

            var at = Open(game, name);

            Assert.Contains("still reads local number", at.Refused(at.After(before), at.At("mid"), source), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("Pattern", _new)]
    [InlineData("Pattern", "if (a == 1) throw new Exception();")]
    [InlineData("Tried", _new)]
    [InlineData("Tried", "if (a > 5) throw new Exception();")]
    [InlineData("Nested", _new)]
    [InlineData("Pair", _new)]
    public void A_local_set_by_a_condition_or_in_parts_has_to_be_set(string name, string source)
    {
        foreach (var game in new[] { _debug, _release })
        {
            // A released build keeps one of the two on the stack.
            if (game == _release && name is "Pair")
            {
                continue;
            }

            var at = Open(game, name);
            var (start, end) = (at.After("start"), at.At("mid"));

            Assert.Contains("still reads local number", at.Refused(start, end, source), StringComparison.Ordinal);
            Assert.Null(at.Replace(start, end, "throw new ArgumentException();").Problem);
            Assert.Equal("start;ArgumentException", at.Finish().Run(1));
        }
    }

    [Fact]
    public void A_part_of_a_nested_struct_is_followed_by_itself()
    {
        foreach (var game in new[] { _debug, _release })
        {
            var at = Open(game, "Nested");
            var start = at.After("start");
            var end = at.Weaver.Instructions.FindIndex(i => i.OpCode.Code is Code.Stfld) + 1;
            SnippetLocal[] locals = [new("p", 0, "Game.Outer")];

            Assert.Contains("the local 'p'", at.Refused(start, end, "p.A.C = 1;", locals), StringComparison.Ordinal);
            Assert.Null(at.Replace(start, end, "p.A.B = 50;", locals).Problem);
            Assert.Equal("start;mid;50;7;", at.Finish().Run(0));
        }
    }

    [Fact]
    public void A_local_read_through_a_choice_of_two_has_to_be_set()
    {
        foreach (var game in new[] { _debug, _release })
        {
            var at = Open(game, "Chosen");
            var start = at.After("start");
            var end = at.Weaver.Instructions.FindIndex(start, i => i.OpCode.Code is Code.Stfld) + 1;

            Assert.Contains("still reads local number 0", at.Refused(start, end, _new), StringComparison.Ordinal);
            Assert.Contains("still reads local number 1", at.Refused(end, at.At("mid"), _new), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_call_on_a_struct_that_was_set_field_by_field_can_be_replaced()
    {
        foreach (var game in new[] { _debug, _release })
        {
            var at = Open(game, "Shown");

            Assert.Null(at.Replace(at.After("start"), at.At("mid"), _new).Problem);
            Assert.Equal("start;new;mid;Game.Outer;", at.Finish().Run(0));
        }
    }

    [Fact]
    public void Setting_one_of_two_locals_does_not_set_both()
    {
        // A released build keeps one of the two on the stack.
        var at = Open(_debug, "Pair");
        var (start, end) = (at.After("start"), at.At("mid"));
        SnippetLocal[] locals = [new("v", 0, "System.Int32"), new("w", 1, "System.Int32")];

        Assert.Contains("the local 'v'", at.Refused(start, end, "(a == 1 ? ref v : ref w) = 5;", locals), StringComparison.Ordinal);
        Assert.Null(at.Replace(start, end, "v = w = 0;\n(a == 1 ? ref v : ref w) = 5;", locals).Problem);
        Assert.Equal("start;mid;5;0;5;0;", at.Finish().Run(1));
    }

    [Fact]
    public void Code_that_reads_a_local_only_the_replaced_code_would_have_set_is_refused()
    {
        SnippetLocal[] locals = [new("v", 0, "System.Int32")];
        foreach (var game in new[] { _debug, _release })
        {
            var at = Open(game, "Late");
            var (start, end) = (at.After("start"), at.At("mid"));

            foreach (var source in new[] { "Log.Add(v);\nv = 2;", "v++;", "if (a == 1) v = 2;\nLog.Add(v);\nv = 3;", "Log.Add(v);\nreturn;" })
            {
                Assert.Contains("The code reads the local 'v' (number 0) before it is certain to have a value", at.Refused(start, end, source, locals), StringComparison.Ordinal);
            }

            Assert.Null(at.Replace(start, end, "v = 2;\nLog.Add(v);\nv++;", locals).Problem);
            Assert.Equal("start;2;mid;3;", at.Finish().Run(1));
        }
    }

    [Fact]
    public void A_call_that_cannot_be_looked_up_counts_as_setting_the_local()
    {
        foreach (var game in new[] { _debug, _release })
        {
            var at = Open(game, "Late");
            var call = at.Weaver.Instructions.Single(i => i.Operand is MethodReference { Name: "Give" });
            var module = at.Method.Module;
            var gone = new MethodReference("Give", module.TypeSystem.Void, new TypeReference("Gone", "Type", module, new AssemblyNameReference("Gone", new Version(1, 0))));
            gone.Parameters.Add(new ParameterDefinition(new ByReferenceType(module.TypeSystem.Int32)));
            call.Operand = gone;

            Assert.Contains("still reads local number 0", at.Refused(at.After("start"), at.At("mid"), _new), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_call_with_a_variable_number_of_arguments_is_understood()
    {
        foreach (var game in new[] { _debug, _release })
        {
            var at = Open(game, "Variable");

            Assert.Null(at.Replace(at.After("start"), at.At("mid"), _new).Problem);
        }
    }

    [Fact]
    public void A_local_set_in_a_nested_finally_block_and_read_behind_it_has_to_be_set()
    {
        foreach (var game in new[] { _debug, _release })
        {
            var at = Open(game, "CleanedUp");

            Assert.Contains("still reads local number 0", at.Refused(at.After("in"), at.At("mid"), _new), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_local_set_in_a_finally_block_and_read_behind_it_has_to_be_set()
    {
        foreach (var game in new[] { _debug, _release })
        {
            var at = Open(game, "Cleaned");
            var store = at.Weaver.Instructions.FindIndex(SnippetLocals.IsStore);

            Assert.Contains("still reads local number 0", at.Refused(store - 1, store + 1, _new), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void One_field_of_a_struct_that_later_code_reads_has_to_be_set()
    {
        var at = Open(_debug, "Fields");
        var start = at.After("start");
        var end = at.Weaver.Instructions.FindIndex(i => i.OpCode.Code is Code.Stfld) + 1;
        SnippetLocal[] locals = [new("p", 0, "Game.Point")];

        Assert.Contains("the local 'p'", at.Refused(start, end, _new, locals), StringComparison.Ordinal);
        Assert.Null(at.Replace(start, end, "p.X = 50;", locals).Problem);
        Assert.Equal("start;mid;50;7;", at.Finish().Run(0));
    }

    [Fact]
    public void A_field_of_one_of_two_structs_is_not_set_for_certain()
    {
        SnippetLocal[] locals = [new("p", 0, "Game.Point"), new("q", 1, "Game.Point")];
        foreach (var game in new[] { _debug, _release })
        {
            var at = Open(game, "Two");
            var (start, end) = (at.After("start"), at.At("mid"));

            foreach (var source in new[] { "Log.Give(out (a == 9 ? ref p : ref q).X);", "(a == 9 ? ref p : ref q).X = 1;" })
            {
                Assert.Contains("the local '", at.Refused(start, end, source, locals), StringComparison.Ordinal);
            }

            Assert.Null(at.Replace(start, end, "Log.Give(out p.X);\nq.X = 8;\n(a == 9 ? ref p : ref q).X = 1;", locals).Problem);
            Assert.Equal("start;mid;6;1;", at.Finish().Run(0));
        }
    }

    [Theory]
    [InlineData("Made", "start", "item = new Item();", "item", "Game.Item", 0, "start;mid;use;end;")]
    [InlineData("Looped", "pass", "v = i;", "v", "System.Int32", 1, "pass;mid;0;1;pass;mid;1;2;pass;mid;2;3;")]
    [InlineData("Late", "start", "int.TryParse(\"9\", out v);", "v", "System.Int32", 0, "start;mid;9;")]
    [InlineData("Late", "start", "if (a == 1) v = 8; else v = 7;", "v", "System.Int32", 0, "start;mid;8;")]
    [InlineData("Struct", "start", "p = new Point(3);", "p", "Game.Point", 0, "start;mid;3;")]
    public void Code_that_sets_the_local_itself_is_accepted(string name, string before, string source, string local, string type, int index, string expected)
    {
        var at = Open(_debug, name);
        List<SnippetLocal> locals = [new(local, index, type)];
        if (name is "Looped")
        {
            locals.Add(new SnippetLocal("i", 0, "System.Int32"));
        }

        Assert.Null(at.Replace(at.After(before), at.At("mid"), source, [.. locals]).Problem);

        Assert.Equal(expected, at.Finish().Run(1));
    }

    [Fact]
    public void Code_that_sets_the_local_on_some_ways_only_is_refused()
    {
        var at = Open(_debug, "Late");
        SnippetLocal[] locals = [new("v", 0, "System.Int32")];

        Assert.Contains("the local 'v'", at.Refused(at.After("start"), at.At("mid"), "if (a == 1) v = 8;", locals), StringComparison.Ordinal);
        Assert.Contains("the local 'v'", at.Refused(at.After("start"), at.At("mid"), "try { v = int.Parse(\"x\"); } catch (Exception) { }", locals), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Summed", "pass", "pass;new;mid;pass;new;mid;pass;new;mid;=1")]
    [InlineData("Given", "start", "start;new;mid;1;")]
    [InlineData("Again", "start", "start;new;mid;6;")]
    public void A_local_that_has_a_value_already_or_gets_one_later_does_not_count(string name, string before, string expected)
    {
        var at = Open(_debug, name);

        Assert.Null(at.Replace(at.After(before), at.At("mid"), _new).Problem);

        Assert.Equal(expected, at.Finish().Run(5));
    }

    [Theory]
    [InlineData("InnerSwitch", "start;zero;end;")]
    [InlineData("InnerIf", "start;many;end;")]
    [InlineData("InnerLoop", "start;pass;pass;pass;end;")]
    public void A_whole_statement_in_an_if_never_runs_on_into_the_else(string name, string original)
    {
        foreach (var game in new[] { _debug, _release })
        {
            Assert.Equal(original, game.Unchanged("Game.Item", name).Run(0));
            var at = Open(game, name);
            var start = at.After("start");
            var other = at.At("else");

            // With the jump over the else.
            while (at.Weaver.Instructions[other - 1].OpCode.Code is Code.Nop)
            {
                other--;
            }

            Assert.Contains("Replace the whole statement", at.Refused(start, other, _new), StringComparison.Ordinal);
            Assert.Null(at.Replace(start, other, "Log.Add(\"new\");\nreturn;").Problem);
            var woven = at.Finish();
            Assert.Equal("start;new;", woven.Run(0));
            Assert.Equal("else;end;", woven.Run(7));

            // Without it.
            at = Open(game, name);
            Assert.Equal(FlowControl.Branch, at.Weaver.Instructions[other - 1].OpCode.FlowControl);
            Assert.Null(at.Replace(start, other - 1, _new).Problem);
            woven = at.Finish();
            Assert.Equal("start;new;end;", woven.Run(0));
            Assert.Equal("else;end;", woven.Run(7));
        }
    }

    [Theory]
    [InlineData("Cases", "zero", "one")]
    [InlineData("Cases", "one", "two")]
    [InlineData("Skips", "skip", null)]
    [InlineData("Skips", "stop", "pass")]
    public void Code_in_place_of_a_break_or_continue_does_not_run_on(string name, string text, string? next)
    {
        foreach (var game in new[] { _debug, _release })
        {
            foreach (var whole in new[] { true, false })
            {
                var at = Open(game, name);
                var jump = at.Weaver.Instructions.FindIndex(at.At(text), i => i.OpCode.FlowControl is FlowControl.Branch);
                Assert.True(next is null || jump < at.At(next));
                var start = whole ? at.At(text) : jump;

                Assert.Contains("leave the jump out", at.Refused(start, jump + 1, _new), StringComparison.Ordinal);
                Assert.Contains("leave the jump out", at.Refused(start, jump + 1, "if (a == 9) return;"), StringComparison.Ordinal);

                Assert.Null(at.Replace(start, jump + 1, "Log.Add(\"new\");\nreturn;").Problem);
                Assert.EndsWith(whole ? "new;" : text + ";new;", at.Finish().Run(text is "zero" or "skip" ? 0 : text is "stop" ? -1 : 1), StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void Code_in_place_of_a_case_that_returns_does_not_run_the_next_case()
    {
        var at = Open(_release, "Named");
        var (start, end) = (at.At("r0"), at.At("r1"));

        Assert.Contains("on every path", at.Refused(start, end, _new), StringComparison.Ordinal);
        Assert.Null(at.Replace(start, end, "return \"mine\";").Problem);
        var woven = at.Finish();
        Assert.Equal("=mine", woven.Run(0));
        Assert.Equal("r1;=r1", woven.Run(1));

        at = Open(_debug, "Named");
        Assert.NotNull(at.Refused(at.At("r0"), at.At("r1"), _new));
    }

    [Fact]
    public void The_line_of_a_switch_does_not_run_on_into_the_first_case()
    {
        var at = Open(_release, "Cases");

        Assert.Contains("end with a jump", at.Refused(at.After("start"), at.At("zero"), _new), StringComparison.Ordinal);
        Assert.Null(at.Replace(at.After("start"), at.At("zero"), "Log.Add(\"new\");\nreturn;").Problem);
        Assert.Equal("start;new;", at.Finish().Run(2));
    }

    [Fact]
    public void A_whole_switch_or_if_is_replaced()
    {
        foreach (var game in new[] { _debug, _release })
        {
            foreach (var name in new[] { "Cases", "Either", "Checked" })
            {
                var at = Open(game, name);

                Assert.Null(at.Replace(at.After("start"), at.At("end"), _new).Problem);

                var woven = at.Finish();
                Assert.Equal("start;new;end;", woven.Run(0));
                Assert.Equal("start;new;end;", woven.Run(1));
            }
        }
    }

    [Fact]
    public void Only_the_throw_of_a_condition_cannot_be_replaced_by_code_that_goes_on()
    {
        foreach (var game in new[] { _debug, _release })
        {
            var at = Open(game, "Checked");
            var start = at.Weaver.Instructions.FindIndex(i => i.OpCode.Code is Code.Newobj);

            Assert.Contains("Replace the whole statement", at.Refused(start, start + 2, _new), StringComparison.Ordinal);
            Assert.Null(at.Replace(start, start + 2, "Log.Add(\"new\");\nthrow new ArgumentException();").Problem);
            Assert.Equal("start;new;ArgumentException", at.Finish().Run(1));
        }
    }

    [Fact]
    public void The_code_of_an_earlier_hook_is_not_replaced()
    {
        foreach (var game in new[] { _debug, _release })
        {
            // At the start, inside a statement of the game, and with a count that only fits the statement as it was.
            foreach (var (offset, length) in new[] { (0, 2), (0, 4), (1, 2), (1, 4) })
            {
                var at = Open(game, "Either");
                var yes = at.At("yes");
                at.Weaver.Pointer = yes + offset;
                at.Weaver.Add(Instruction.Create(OpCodes.Nop));
                at.Weaver.Add(Instruction.Create(OpCodes.Nop));

                Assert.Contains("earlier hook", at.Refused(yes, yes + length, _new), StringComparison.Ordinal);

                var weaver = at.Weaver;
                using var body = game.Compile(at.Method, CSharpHookMode.ReplaceBody, _new);
                var before = Dump(weaver);
                Assert.Contains("earlier hook", SnippetImporter.ReplaceBody(weaver, at.Method, body, []).Problem, StringComparison.Ordinal);
                Assert.Equal(before, Dump(weaver));
            }

            // A hook took an instruction out, so the count reaches into the next statement.
            var cut = Open(game, "Fields");
            var start = cut.After("start");
            cut.Weaver.Pointer = start + 3;
            Assert.True(cut.Weaver.RemoveAfter(3));
            Assert.Contains("earlier hook", cut.Refused(start, start + 5, _new), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void What_the_engine_changes_by_itself_is_not_an_earlier_hook()
    {
        // A long hook elsewhere turns short jumps into long ones, and the returns of a written body are moved out of its blocks.
        var at = Open(_release, "Cases");
        Assert.Null(_release.Import(at.Weaver, at.Method, at.At("one"), string.Join('\n', Enumerable.Range(0, 60).Select(i => $"if (a == {i + 100}) Log.Add({i});"))).Problem);
        Assert.Contains(at.Weaver.OriginalInstructions, i => i.OpCode.Code is Code.Br);
        var jump = at.Weaver.Instructions.FindIndex(at.At("zero"), i => i.OpCode.FlowControl is FlowControl.Branch);
        Assert.Null(at.Replace(at.At("zero"), jump + 1, "Log.Add(\"new\");\nreturn;").Problem);
        Assert.Equal("start;new;", at.Finish().Run(0));

        var locked = Open(_release, "Locked");
        Assert.Null(_release.Import(locked.Weaver, locked.Method, locked.At("in"), "if (a == 1) return;").Problem);
        locked.Finish();
        var again = new ILWeaver(locked.Method.Body, locked.Method.Module);
        Assert.Null(_release.ReplaceBody(again, locked.Method, _new).Problem);
        Assert.Equal("new;", _release.Finish(locked.Game, locked.Method, again).Run(1));
    }

    private static Place Open(AuthoringHarness harness, string name)
    {
        var game = harness.Load();
        var method = AuthoringHarness.Method(game, "Game.Item", name);

        return new Place(harness, game, method, new ILWeaver(method.Body, method.Module));
    }

    private static string Dump(ILWeaver weaver) => IlAssert.DumpFull(weaver.Instructions, weaver.Variables, weaver.ExceptionHandlers);

    /// <summary>
    /// A method being changed; ranges are positions with an exclusive end.
    /// </summary>
    private sealed record Place(AuthoringHarness Harness, AssemblyDefinition Game, MethodDefinition Method, ILWeaver Weaver)
    {
        public int At(string text) => Weaver.Instructions.FindIndex(i => i.Operand is string value && value == text);

        /// <summary>
        /// The position behind the statement that logs a text.
        /// </summary>
        public int After(string text) => At(text) + 2;

        public ImportResult Replace(int start, int end, string source, params SnippetLocal[] locals) => Harness.Replace(Weaver, Method, start, end - start, source, locals);

        public string Refused(int start, int end, string source, params SnippetLocal[] locals)
        {
            var before = Dump(Weaver);
            var result = Replace(start, end, source, locals);

            Assert.True(result.Problem is not null, $"{start} to {end - 1} was accepted\n{before}");
            Assert.Equal(before, Dump(Weaver));

            return result.Problem;
        }

        public WovenGame Finish() => Harness.Finish(Game, Method, Weaver);
    }
}
