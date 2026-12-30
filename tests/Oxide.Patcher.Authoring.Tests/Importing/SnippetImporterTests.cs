using System.Collections.Immutable;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Authoring.Compiling;
using Oxide.Patcher.Authoring.Importing;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Weaving;
using Xunit;

namespace Oxide.Patcher.Authoring.Tests.Importing;

public class SnippetImporterTests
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
                public static int Fail() { throw new InvalidOperationException(); }
                public static bool Yes(string value) { Add(value); return true; }
                public static int Count(string value) { Add(value); return 1; }
                public static void Six(int a, int b, int c, int d, int e, int f) { Add(a + b + c + d + e + f); }
            }

            public struct Point { public int X; public int Y; public Point(int x, int y) { X = x; Y = y; } public int Sum() => X + Y; }
            public enum Kind : byte { None, Rare = 200 }

            public class Box<T>
            {
                public T Value;
                public int Uses;
                private int _hidden;
                public class Lid { public T Inside; }
                public T Swap(T value) { var old = Value; Value = value; Uses++; _hidden++; return old; }
                public void Pick(T value) { Log.Add("pick T"); }
                public void Pick<U>(U value) { Log.Add("pick U"); }
                public void Pick(List<T> value) { Log.Add("pick list"); }
            }

            public class Money
            {
                public int Cents;
                public static explicit operator int(Money value) => value.Cents;
                public static explicit operator long(Money value) => value.Cents * 1000L;
            }

            public class Entity
            {
                protected int _health = 9;
                protected virtual string Name() => "entity";
            }

            public class Item : Entity
            {
                private int _amount = 5;
                private static int _count = 3;
                public Box<Item> Held = new Box<Item>();
                public Point Place = new Point(1, 2);
                protected override string Name() => "item";
                private T Same<T>(T value) => value;
                private int Overload(ref int value) => 1;
                private int Overload(int value) => 2;
                private int Overload(string value) => 3;

                public void Use() { Log.Add("use"); }
                public int Take(int amount) { Log.Add("take"); return amount; }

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
                }

                public int Split(int amount)
                {
                    int half = amount / 2;
                    int rest = amount - half;
                    string text = "t" + half;
                    Kind kind = Kind.Rare;
                    Point point = new Point(half, rest);
                    Log.Add("split");
                    Log.Add(text + half + rest + (int)kind + point.X);
                    return half;
                }

                public int Guarded(int a)
                {
                    try
                    {
                        Log.Add("try");
                        a++;
                    }
                    finally
                    {
                        Log.Add("finally");
                        a = 0;
                    }

                    Log.Add("after");
                    return a;
                }

                public void Caught(int a)
                {
                    try
                    {
                        Log.Add("try");
                        if (a == 0) throw new Exception();
                    }
                    catch (Exception)
                    {
                        Log.Add("catch");
                    }

                    Log.Add("after");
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

                public void Loop(int times)
                {
                    for (int i = 0; i < times; i++)
                    {
                        Log.Add("pass");
                    }
                }

                public int Many(int a, long b, string c, double d, ref int e, out string f, in int g, Point h)
                {
                    f = "f";
                    Log.Add("many");
                    Log.Add(a + c + d + e + f + g + h.X + b);
                    return a;
                }

                public static int Fixed(int a, int b) { Log.Add("static"); return a - b; }
            }

            public class Token : IDisposable { public void Dispose() { Log.Add("disposed"); } }

            public class Blocks
            {
                public int Nested(int a)
                {
                    try
                    {
                        try { Log.Add("deep"); }
                        finally { Log.Add("in"); }
                    }
                    finally { Log.Add("out"); }

                    return a;
                }

                public void Steps(int a) { Log.Add("a"); Log.Add("b"); Log.Add("c"); }
                public void Tried(int a) { Log.Add("a"); try { Log.Add("b"); } finally { Log.Add("f"); } Log.Add("c"); }
                public void Looped(int a) { do { Log.Add("b"); a++; } while (a < 2); }
                public void Using() { using (new Token()) { Log.Add("using"); } }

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

            public class Outer
            {
                private static int _secret = 7;
                public class Inner { public void Run() { Log.Add("inner"); } }
            }

            public static class Rules { private static int _limit = 4; public static int Limit(int by) { Log.Add("limit"); return by; } }
        }
        """;

    private static readonly AuthoringHarness _debug = new(_game);
    private static readonly AuthoringHarness _release = new(_game, optimize: true);

    [Fact]
    public void An_inserted_call_runs_before_the_statement() =>
        Assert.Equal("hook;use;", _debug.Weave("Game.Item", "Use", "use", "Log.Add(\"hook\");").Run());

    [Fact]
    public void A_hook_call_is_passed_the_object_and_its_result_is_used()
    {
        var woven = _debug.Weave("Game.Item", "Take", "take", "if (Oxide.Core.Interface.CallHook(\"OnTake\", this, amount) is int result)\n{\n    return result;\n}\nLog.Add(\"null\");");

        Assert.Equal("null;take;=4", woven.Run(4));
        Assert.Contains(woven.Method.Module.AssemblyReferences, r => r.Name == "Oxide.Core");
    }

    [Fact]
    public void An_early_return_leaves_with_the_value()
    {
        var woven = _debug.Weave("Game.Item", "Take", "take", "if (amount > 5)\n{\n    return amount * 10;\n}");

        Assert.Equal("=60", woven.Run(6));
        Assert.Equal("take;=5", woven.Run(5));
    }

    [Fact]
    public void A_snippet_that_returns_on_every_path_ends_the_method() =>
        Assert.Equal("=-1", _debug.Weave("Game.Item", "Take", "take", "return -1;").Run(6));

    [Fact]
    public void A_non_void_method_that_falls_through_keeps_its_result() =>
        Assert.Equal("hook;take;=8", _debug.Weave("Game.Item", "Take", "take", "Log.Add(\"hook\");").Run(8));

    [Fact]
    public void A_branch_to_the_statement_runs_the_snippet_first()
    {
        var method = AuthoringHarness.Method(_release.Load(), "Game.Item", "Choose");
        var anchor = method.Body.Instructions[AuthoringHarness.At(method, "end")];
        Assert.Contains(method.Body.Instructions, i => i.Operand == anchor);

        var woven = _release.Weave("Game.Item", "Choose", "end", "Log.Add(\"hook\");");

        Assert.Equal("hook;end;=1", woven.Run(1));
        Assert.Equal("big;hook;end;=2", woven.Run(2));
    }

    [Fact]
    public void A_switch_case_that_starts_at_the_statement_runs_the_snippet_first()
    {
        var method = AuthoringHarness.Method(_release.Load(), "Game.Item", "Cases");
        var anchor = method.Body.Instructions[AuthoringHarness.At(method, "one")];
        Assert.Contains(method.Body.Instructions, i => i.Operand is Instruction[] table && table.Contains(anchor));

        var woven = _release.Weave("Game.Item", "Cases", "one", "Log.Add(\"hook\");");

        Assert.Equal("hook;one;", woven.Run(1));
        Assert.Equal("two;", woven.Run(2));
    }

    [Fact]
    public void Reading_and_writing_a_local_changes_the_method()
    {
        const string source = """
            half = half + 1;
            rest += half;
            text = text + kind;
            kind = Kind.None;
            point.X = 40;
            point = new Point(point.X + 2, 0);
            int.TryParse("77", out rest);
            """;

        var woven = _debug.Weave("Game.Item", "Split", "split", source, SplitLocals(_debug));

        Assert.Equal("split;t5Rare677042;=6", woven.Run(10));
    }

    [Fact]
    public void A_plain_read_of_a_local_loads_it()
    {
        var woven = _debug.Weave("Game.Item", "Split", "split", "Log.Add(half);", SplitLocals(_debug));

        Assert.Equal("5;split;t5552005;=5", woven.Run(10));
        var at = AuthoringHarness.At(woven.Method, "split");
        Assert.Equal(OpCodes.Ldloc_0, woven.Method.Body.Instructions[at - 2].OpCode);
    }

    [Theory]
    [InlineData(1, "1;split;t00402000;=0")]
    [InlineData(9, "4;split;t44052004;=40")]
    public void A_choice_between_two_locals_uses_the_chosen_one(int amount, string expected)
    {
        const string source = "int chosen = (amount > 5 ? ref half : ref rest);\nLog.Add(chosen);\n(amount > 5 ? ref half : ref rest) = 40;";

        Assert.Equal(expected, _debug.Weave("Game.Item", "Split", "split", source, SplitLocals(_debug)).Run(amount));
    }

    [Fact]
    public void A_requested_local_the_code_does_not_use_leaves_no_trace()
    {
        var with = _debug.Weave("Game.Item", "Split", "split", "Log.Add(\"hook\");", SplitLocals(_debug));
        var without = _debug.Weave("Game.Item", "Split", "split", "Log.Add(\"hook\");");

        Assert.Equal(IlAssert.DumpFull(without.Method), IlAssert.DumpFull(with.Method));
    }

    [Fact]
    public void A_try_catch_in_the_snippet_is_carried_over()
    {
        const string source = """
            try
            {
                Log.Fail();
            }
            catch (InvalidOperationException ex) when (ex.Message.Length > 0)
            {
                Log.Add("caught");
            }
            finally
            {
                Log.Add("done");
            }
            """;

        var woven = _debug.Weave("Game.Item", "Use", "use", source);

        Assert.Equal("caught;done;use;", woven.Run());
        Assert.Equal([ExceptionHandlerType.Filter, ExceptionHandlerType.Finally], woven.Method.Body.ExceptionHandlers.Select(h => h.HandlerType));
    }

    [Theory]
    [InlineData(0, "in;out;=100")]
    [InlineData(1, "in;caught;out;=200")]
    [InlineData(2, "in;out;take;=2")]
    [InlineData(3, "in;out;tail;take;=3")]
    public void Returning_and_going_on_from_the_snippets_own_try_blocks(int amount, string expected)
    {
        const string source = """
            try
            {
                Log.Add("in");
                if (amount == 0) return 100;
                if (amount == 1) Log.Fail();
            }
            catch (InvalidOperationException)
            {
                Log.Add("caught");
                return 200;
            }
            finally
            {
                Log.Add("out");
            }
            if (amount == 3)
            {
                Log.Add("tail");
            }
            """;

        Assert.Equal(expected, _debug.Weave("Game.Item", "Take", "take", source).Run(amount));
        Assert.Equal(expected, _release.Weave("Game.Item", "Take", "take", source).Run(amount));
    }

    [Theory]
    [InlineData(0, "zero;take;=0")]
    [InlineData(1, "take;=1")]
    [InlineData(2, "take;=2")]
    [InlineData(3, "0;1;take;=3")]
    [InlineData(4, "=9")]
    public void Every_way_to_the_end_of_the_snippet_reaches_the_statement(int amount, string expected)
    {
        const string source = """
            if (amount == 0)
            {
                Log.Add("zero");
            }
            else if (amount == 3)
            {
                for (int i = 0; ; i++)
                {
                    if (i == 2) break;
                    Log.Add(i);
                }
            }
            else if (amount != 1)
            {
                try { if (amount == 4) return 9; }
                finally { amount += 0; }
            }
            """;

        Assert.Equal(expected, _debug.Weave("Game.Item", "Take", "take", source).Run(amount));
    }

    [Fact]
    public void A_generic_call_and_a_private_field_bind_to_the_games_own_members()
    {
        const string source = "_amount = Same<int>(_amount) + _count + _health;\nLog.Add(_amount);\nLog.Add(Name());\nLog.Add(Same((Item)this) == this ? \"same\" : \"other\");";

        var woven = _debug.Weave("Game.Item", "Use", "use", source);

        Assert.Equal("17;item;same;use;", woven.Run());
        Assert.DoesNotContain(woven.Method.Module.AssemblyReferences, r => r.Name is "Game" or "__Snippet");
        Assert.All(woven.Method.Body.Instructions.Select(i => i.Operand).OfType<FieldReference>(), f => Assert.IsType<FieldDefinition>(f));
        Assert.Contains(woven.Method.Body.Instructions, i => i.Operand is GenericInstanceMethod { ElementMethod: MethodDefinition { Name: "Same" } });
    }

    [Fact]
    public void Instantiations_nested_types_and_arrays_of_game_types_are_carried_over()
    {
        const string source = """
            Held.Swap((Item)this);
            Log.Add(Held.Swap(null) == this ? "swapped" : "lost");
            Log.Add(Held.Uses);
            Held.Pick((Item)this);
            Held.Pick<Item>((Item)this);
            Held.Pick(5);
            Held.Pick(new List<Item>());
            var lid = new Box<Point>.Lid { Inside = new Point(3, 4) };
            Log.Add(lid.Inside.Sum());
            var grid = new Point[2, 3];
            grid[1, 2] = new Point(5, 6);
            grid[1, 2].X++;
            Log.Add(grid[1, 2].Sum());
            var rows = new Box<Item[]>[1][];
            Log.Add(rows.GetType().Name);
            var byKind = new Dictionary<Kind, List<Point>>();
            byKind[Kind.Rare] = new List<Point> { new Point(8, 1) };
            foreach (var pair in byKind)
            {
                foreach (var point in pair.Value) Log.Add(pair.Key.ToString() + point.Sum());
            }
            Point? maybe = null;
            Log.Add((maybe ?? Place).Sum());
            Log.Add(typeof(Box<>.Lid).Name);
            object boxed = Place;
            Log.Add(boxed is Point { X: 1 } ? "point" : "no");
            Log.Add(Array.IndexOf(new Item[] { null, (Item)this }, (Item)this));
            Func<string> name = Name;
            Log.Add(name());
            """;

        var woven = _debug.Weave("Game.Item", "Use", "use", source);

        Assert.Equal("swapped;2;pick T;pick U;pick U;pick list;7;12;Box`1[][];Rare9;3;Lid;point;1;item;use;", woven.Run());
        Assert.DoesNotContain(woven.Method.Module.AssemblyReferences, r => r.Name is "Game" or "__Snippet");
    }

    [Fact]
    public void A_private_member_of_another_type_is_used_as_written()
    {
        var method = AuthoringHarness.Method(_debug.Load(), "Game.Item", "Use");
        var weaver = new ILWeaver(method.Body, method.Module);

        Assert.Null(_debug.Import(weaver, method, 0, "Log.Add(Held._hidden);").Problem);

        var field = Assert.Single(weaver.Instructions.Select(i => i.Operand).OfType<FieldReference>(), f => f.Name == "_hidden");
        Assert.True(field.Resolve().IsPrivate);
        Assert.Same(method.Module, field.Resolve().Module);
    }

    [Fact]
    public void Overloads_are_told_apart_by_every_part_of_their_signature()
    {
        const string source = "int n = 1;\nLog.Add(Overload(ref n));\nLog.Add(Overload(n));\nLog.Add(Overload(\"\"));\nvar money = new Money { Cents = 2 };\nLog.Add((int)money);\nLog.Add(((long)money).ToString());";

        Assert.Equal("1;2;3;2;2000;use;", _debug.Weave("Game.Item", "Use", "use", source).Run());
    }

    [Fact]
    public void Every_kind_of_parameter_is_read_and_written()
    {
        const string source = """
            a = a + g + h.X;
            b = 6;
            c += "!";
            d *= 2;
            e = e + 1;
            f = f + e;
            h.X = 9;
            int.TryParse("33", out a);
            """;
        object?[] arguments = [1, 2L, "c", 1.5, 10, null, 4, null];
        var woven = _debug.Weave("Game.Item", "Many", "many", source);

        // The struct argument is left at its default.
        Assert.Equal("many;33c!311f11496;=33", woven.Run(arguments));
        Assert.Equal(11, arguments[4]);
        Assert.Equal("f11", arguments[5]);
    }

    [Fact]
    public void A_static_method_a_static_class_and_a_nested_type_are_woven()
    {
        Assert.Equal("3;static;=-1", _debug.Weave("Game.Item", "Fixed", "static", "Log.Add(_count);\nb++;").Run(3, 3));
        Assert.Equal("4;limit;=2", _debug.Weave("Game.Rules", "Limit", "limit", "Log.Add(_limit);").Run(2));
        Assert.Equal("7;inner;", _debug.Weave("Game.Outer/Inner", "Run", "inner", "Log.Add(_secret);").Run());
    }

    [Theory]
    [InlineData("try", "hook;end;try;finally;after;=0")]
    [InlineData("finally", "try;hook;end;finally;after;=0")]
    [InlineData("after", "try;finally;hook;end;after;=0")]
    public void A_snippet_at_the_edge_of_a_block_runs_once(string before, string expected)
    {
        const string source = "try { Log.Add(\"hook\"); } finally { a += 0; }\nLog.Add(\"end\");";
        foreach (var game in new[] { _debug, _release })
        {
            Assert.Equal(expected, game.Weave("Game.Item", "Guarded", before, source).Run(1));
        }
    }

    [Fact]
    public void An_insert_inside_try_finally_returns_through_the_finally()
    {
        var game = _debug.Load();
        var method = AuthoringHarness.Method(game, "Game.Item", "Guarded");
        var weaver = new ILWeaver(method.Body, method.Module);
        // In front of "a++", which stands behind the first statement of the block.
        var at = AuthoringHarness.At(method, "try") + 3;
        Assert.Equal(Code.Ldarg_1, method.Body.Instructions[at].OpCode.Code);

        Assert.Null(_debug.Import(weaver, method, at, "if (a > 5)\n{\n    return 77;\n}").Problem);
        var woven = _debug.Finish(game, method, weaver);

        Assert.Equal("try;finally;=77", woven.Run(6));
        Assert.Equal("try;finally;after;=0", woven.Run(5));
    }

    [Fact]
    public void Code_in_front_of_the_first_statement_of_a_block_is_inside_it()
    {
        const string source = "if (a > 6) throw new InvalidOperationException();\nif (a > 5) return 77;";
        var method = AuthoringHarness.Method(_release.Load(), "Game.Item", "Guarded");
        Assert.Equal("try", method.Body.ExceptionHandlers[0].TryStart.Operand);

        var woven = _release.Weave("Game.Item", "Guarded", "try", source);
        var nested = _release.Weave("Game.Blocks", "Nested", "deep", source);

        Assert.Equal("finally;InvalidOperationException", woven.Run(7));
        Assert.Equal("finally;=77", woven.Run(6));
        Assert.Equal("try;finally;after;=0", woven.Run(5));
        Assert.Equal("in;out;InvalidOperationException", nested.Run(7));
        Assert.Equal("in;out;=77", nested.Run(6));
        Assert.Equal("deep;in;out;=5", nested.Run(5));
        Assert.Equal("disposed;", _release.Weave("Game.Blocks", "Using", "using", "return;").Run());
        Assert.Equal("disposed;InvalidOperationException", _release.Weave("Game.Blocks", "Using", "using", "Log.Fail();").Run());
    }

    [Fact]
    public void Code_between_two_blocks_is_only_in_the_second()
    {
        const string source = "throw new InvalidOperationException();";

        Assert.Equal("first;end;InvalidOperationException", _release.Weave("Game.Blocks", "Twins", "second", source).Run());
        Assert.Equal("first;end;InvalidOperationException", _debug.Weave("Game.Blocks", "Twins", "second", source).Run());
    }

    [Fact]
    public void Code_at_the_start_of_a_finally_block_is_inside_it() =>
        Assert.Equal("try;InvalidOperationException", _release.Weave("Game.Item", "Guarded", "finally", "throw new InvalidOperationException();").Run(1));

    [Theory]
    [InlineData("try { Log.Add(\"x\"); } catch { Log.Add(\"y\"); }")]
    [InlineData("foreach (var x in new List<int>()) { }")]
    [InlineData("return;")]
    public void Code_with_a_block_or_a_return_is_refused_in_an_exception_filter(string source)
    {
        Assert.Contains("filter", Refused("Filtered", "filter", source, [], [], _release, "Game.Blocks"), StringComparison.Ordinal);
        Assert.Contains("filter", Refused("Filtered", "filter", source, [], [], _debug, "Game.Blocks"), StringComparison.Ordinal);
        Assert.Equal("0;1;filter;caught;", _release.Weave("Game.Blocks", "Filtered", "filter", "for (int i = 0; i < 2; i++) { Log.Add(i); }").Run());
    }

    [Fact]
    public void A_return_is_refused_in_a_finally_block()
    {
        foreach (var game in new[] { _debug, _release })
        {
            Assert.Contains("finally", Refused("Guarded", "finally", "if (a == 9) return 1;", [], [], game), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("Game.Made")]
    [InlineData("Game.Linked")]
    public void A_return_is_refused_in_front_of_the_call_to_another_constructor(string type)
    {
        foreach (var game in new[] { _debug, _release })
        {
            var constructor = game.Load().MainModule.GetType(type).Methods.First(m => m.IsConstructor);
            using var compiled = game.Compile(constructor, "if (Log.Text == null) return;");
            var weaver = new ILWeaver(constructor.Body, constructor.Module) { Pointer = AuthoringHarness.At(constructor, "before") };
            var before = Dump(weaver);

            Assert.Contains("constructor", SnippetImporter.Import(weaver, constructor, compiled, []).Problem, StringComparison.Ordinal);
            Assert.Equal(before, Dump(weaver));

            weaver.Pointer = AuthoringHarness.At(constructor, "made");
            Assert.Null(SnippetImporter.Import(weaver, constructor, compiled, []).Problem);
            game.Finish(constructor.Module.Assembly, constructor, weaver);
        }
    }

    [Fact]
    public void Code_behind_a_handler_is_not_covered_by_it()
    {
        // Each piece could throw into a handler that ends where the code goes in.
        const string source = "try { Log.Add(\"hook\"); } finally { Log.Add(\"own\"); }\nLog.Fail();";
        foreach (var game in new[] { _debug, _release })
        {
            var woven = game.Weave("Game.Item", "Caught", "after", source);

            Assert.Equal("try;catch;hook;own;InvalidOperationException", woven.Run(0));
            Assert.Equal("try;hook;own;InvalidOperationException", woven.Run(1));
        }
    }

    [Fact]
    public void A_handler_at_the_end_of_the_snippet_stops_at_the_statement()
    {
        var woven = _release.Weave("Game.Item", "Choose", "big", "try { throw new ArgumentException(); }\ncatch (ArgumentException) { throw new InvalidOperationException(); }");

        Assert.Equal("big", Assert.Single(woven.Method.Body.ExceptionHandlers).HandlerEnd?.Operand);
        Assert.Equal("InvalidOperationException", woven.Run(2));
        Assert.Equal("end;=1", woven.Run(1));
    }

    [Fact]
    public void A_local_of_the_snippet_starts_at_zero_in_every_pass_of_a_loop()
    {
        const string source = "System.Runtime.CompilerServices.Unsafe.SkipInit(out int seen);\nseen++;\nLog.Add(seen);";

        Assert.Equal("1;pass;1;pass;1;pass;", _debug.Weave("Game.Item", "Loop", "pass", source).Run(3));
        Assert.Equal("1;pass;1;pass;1;pass;", _release.Weave("Game.Item", "Loop", "pass", source).Run(3));
    }

    [Fact]
    public void A_local_that_is_always_set_first_is_not_cleared()
    {
        var woven = _debug.Weave("Game.Item", "Loop", "pass", "int seen = times;\nseen++;\nPoint p = default;\np.X = seen;\nLog.Add(p.X + seen);");

        Assert.Equal("8;pass;8;pass;8;pass;", woven.Run(3));
        Assert.Single(woven.Method.Body.Instructions, i => i.OpCode == OpCodes.Initobj);
    }

    [Fact]
    public void Locals_of_the_snippet_are_cleared_when_the_method_did_not_clear_its_own()
    {
        var game = _debug.Load();
        var method = AuthoringHarness.Method(game, "Game.Item", "Use");
        method.Body.InitLocals = false;
        var weaver = new ILWeaver(method.Body, method.Module);

        Assert.Null(_debug.Import(weaver, method, 0, "int.TryParse(\"1\", out int seen);\nLog.Add(seen);").Problem);

        Assert.True(method.Body.InitLocals);
    }

    [Fact]
    public void Branches_across_a_long_snippet_still_reach_their_target()
    {
        var source = string.Join('\n', Enumerable.Range(0, 60).Select(i => $"if (a == {i + 100}) {{ Log.Add({i}); }}"));

        var woven = _release.Weave("Game.Item", "Choose", "big", source);

        Assert.Equal("end;=1", woven.Run(1));
        Assert.Equal("big;end;=2", woven.Run(2));
        Assert.Equal("7;big;end;=107", woven.Run(107));
    }

    [Fact]
    public void Two_snippets_at_one_statement_run_in_the_order_they_stand_in()
    {
        var game = _release.Load();
        var method = AuthoringHarness.Method(game, "Game.Item", "Choose");
        var weaver = new ILWeaver(method.Body, method.Module);
        var at = AuthoringHarness.At(method, "end");

        // The second goes in front of the first.
        Assert.Null(_release.Import(weaver, method, at, "try { if (a == 7) return 0; } finally { Log.Add(\"first\"); }").Problem);
        Assert.Null(_release.Import(weaver, method, at, "int x = a;\nx++;\nLog.Add(x);\nLog.Add(x);").Problem);
        // The third goes behind it, directly in front of the statement.
        var end = weaver.Instructions.FindIndex(i => i.Operand is "end");
        Assert.Null(_release.Import(weaver, method, end, "Log.Add(\"third\");").Problem);
        var woven = _release.Finish(game, method, weaver);

        Assert.Equal("2;2;first;third;end;=1", woven.Run(1));
        Assert.Equal("big;8;8;first;=0", woven.Run(7));
    }

    [Theory]
    [InlineData("Steps", "a;InvalidOperationException", "a;h1;b;c;")]
    [InlineData("Tried", "a;f;InvalidOperationException", "a;h1;b;f;c;")]
    public void A_later_snippet_is_not_covered_by_the_catch_of_an_earlier_one(string method, string thrown, string passed) =>
        AssertStacked(method, ["try { Log.Add(\"h1\"); } catch { Log.Add(\"h1catch\"); }", "if (a == 1) Log.Fail();"], (1, thrown), (0, passed));

    [Theory]
    [InlineData("Steps", "", "a;", "a;h1;h1fin;b;c;")]
    [InlineData("Tried", "", "a;f;", "a;h1;h1fin;b;f;c;")]
    [InlineData("Steps", "catch (ArgumentException) { }", "a;", "a;h1;h1fin;b;c;")]
    [InlineData("Tried", "catch (ArgumentException) { }", "a;f;", "a;h1;h1fin;b;f;c;")]
    public void A_later_snippet_that_returns_does_not_run_the_finally_of_an_earlier_one(string method, string handler, string returned, string passed)
    {
        var first = "try { Log.Add(\"h1\"); } " + handler + " finally { Log.Add(\"h1fin\"); }";

        AssertStacked(method, [first, "if (a == 1) return;"], (1, returned), (0, passed));
        AssertStacked(method, ["Log.Add(\"pre\");\n" + first, "if (a == 1) return;"], (1, returned), (0, passed.Replace("h1;", "pre;h1;", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("try { do { Log.Add(\"h1\"); a++; } while (a < 3); } finally { Log.Add(\"h1fin\"); }", "h1;h1;h1fin;")]
    [InlineData("try { do { Log.Add(\"h1\"); a++; switch (a) { case 1: case 2: continue; case 3: break; case 4: Log.Add(4); break; } break; } while (true); } finally { Log.Add(\"h1fin\"); }", "h1;h1;h1fin;")]
    [InlineData("while (true) { try { a++; if (a < 3) Log.Fail(); break; } catch (InvalidOperationException) { Log.Add(\"again\"); } }", "again;")]
    [InlineData("while (true) { try { a++; if (a < 3) continue; break; } finally { Log.Add(\"h1fin\"); } }", "h1fin;h1fin;")]
    [InlineData("do { Log.Add(\"h1\"); a++; } while (a < 3);", "h1;h1;")]
    public void A_loop_of_an_earlier_snippet_does_not_repeat_a_later_one(string first, string output)
    {
        AssertStacked("Steps", [first, "Log.Add(\"h2\");"], (1, "a;h2;" + output + "b;c;"));
        AssertStacked("Tried", [first, "Log.Add(\"h2\");"], (1, "a;h2;" + output + "b;f;c;"));
        AssertStacked("Tried", [first, "if (a == 1) return;"], (1, "a;f;"));
    }

    [Fact]
    public void Three_snippets_at_one_statement_keep_out_of_each_other()
    {
        string[] sources = ["try { Log.Add(\"h1\"); } catch { Log.Add(\"c1\"); } finally { Log.Add(\"f1\"); }", "try { Log.Add(\"h2\"); if (a == 2) Log.Fail(); } finally { Log.Add(\"f2\"); }", "if (a == 1) Log.Fail();"];

        AssertStacked("Steps", sources, (0, "a;h2;f2;h1;f1;b;c;"), (1, "a;InvalidOperationException"), (2, "a;h2;f2;InvalidOperationException"));
        AssertStacked("Tried", sources, (0, "a;h2;f2;h1;f1;b;f;c;"), (1, "a;f;InvalidOperationException"), (2, "a;h2;f2;f;InvalidOperationException"));
    }

    [Fact]
    public void A_loop_of_the_game_repeats_every_snippet_at_its_start() =>
        AssertStacked("Looped", ["try { Log.Add(\"h1\"); } finally { Log.Add(\"f1\"); }", "Log.Add(\"h2\");"], (0, "h2;h1;f1;b;h2;h1;f1;b;"));

    [Fact]
    public void A_loop_of_the_game_whose_jump_another_hook_replaced_repeats_every_snippet_at_its_start()
    {
        foreach (var game in new[] { _debug, _release })
        {
            var assembly = game.Load();
            var target = AuthoringHarness.Method(assembly, "Game.Blocks", "Looped");
            var weaver = new ILWeaver(target.Body, target.Module);
            var jump = weaver.Instructions.FindIndex(i => i.Operand is Instruction to && weaver.Instructions.IndexOf(to) < weaver.Instructions.IndexOf(i));
            var start = (Instruction)weaver.Instructions[jump].Operand;
            weaver.Instructions[jump] = Instruction.Create(weaver.Instructions[jump].OpCode, start);
            var at = weaver.Instructions.IndexOf(start);
            Assert.Null(game.Import(weaver, target, at, "Log.Add(\"h1\");").Problem);
            Assert.Null(game.Import(weaver, target, at, "Log.Add(\"h2\");").Problem);

            Assert.Equal("h2;h1;b;h2;h1;b;", game.Finish(assembly, target, weaver).Run(0));
        }
    }

    [Theory]
    [InlineData("for (int i = 0; i < 2; i++) { Log.Add(\"h1\"); }", "h2;h1;h2;h1;")]
    [InlineData("for (int i = 0; i < 2; i++) { try { Log.Add(\"h1\"); } finally { Log.Add(\"f1\"); } }", "h2;h1;f1;h2;h1;f1;")]
    [InlineData("Log.Add(\"pre\"); try { do { Log.Add(\"h1\"); a++; } while (a < 2); } finally { Log.Add(\"f1\"); }", "pre;h2;h1;h1;f1;")]
    public void A_snippet_inside_an_earlier_one_runs_in_every_pass_of_a_loop_around_it(string first, string output)
    {
        foreach (var game in new[] { _debug, _release })
        {
            var assembly = game.Load();
            var target = AuthoringHarness.Method(assembly, "Game.Blocks", "Steps");
            var weaver = new ILWeaver(target.Body, target.Module);
            Assert.Null(game.Import(weaver, target, AuthoringHarness.At(target, "b"), first).Problem);
            Assert.Null(game.Import(weaver, target, weaver.Instructions.FindIndex(i => i.Operand is "h1"), "Log.Add(\"h2\");").Problem);

            Assert.Equal("a;" + output + "b;c;", game.Finish(assembly, target, weaver).Run(0));
        }
    }

    [Fact]
    public void Code_without_effect_changes_nothing()
    {
        var method = AuthoringHarness.Method(_debug.Load(), "Game.Item", "Use");
        var weaver = new ILWeaver(method.Body, method.Module);

        var result = _debug.Import(weaver, method, 0, "// nothing");

        Assert.Equal(new ImportResult(null, null), result);
        Assert.Equal(IlAssert.DumpFull(method), Dump(weaver));
    }

    [Fact]
    public void The_result_is_the_first_inserted_instruction_and_the_pointer_stands_behind_the_last()
    {
        var method = AuthoringHarness.Method(_debug.Load(), "Game.Item", "Use");
        var weaver = new ILWeaver(method.Body, method.Module);
        var at = AuthoringHarness.At(method, "use");

        var result = _debug.Import(weaver, method, at, "Log.Add(\"hook\");");

        Assert.Same(weaver.Instructions[at], result.First);
        Assert.Equal("use", weaver.Instructions[weaver.Pointer].Operand);
        Assert.Equal(at + 2, weaver.Pointer);
    }

    [Fact]
    public void The_same_code_gives_the_same_bytes()
    {
        Assert.Equal(Image(), Image());

        static byte[] Image() => _release.Weave("Game.Item", "Loop", "pass", "int.TryParse(\"1\", out var n);\nvar all = new List<Point> { new Point(n, 1) };\ntry { Log.Add(all.Count); } finally { Held.Swap(null); }").Image;
    }

    [Theory]
    [InlineData(-1, "no local number -1")]
    [InlineData(40, "no local number 40")]
    [InlineData(1, "System.Int32")]
    public void A_local_that_is_not_there_is_a_problem_that_names_it(int index, string message)
    {
        var good = SplitLocals(_debug)[2];

        var problem = Refused("Split", "split", "Log.Add(\"hook\");", [good], [good with { Index = index }]);

        Assert.Contains("'text'", problem, StringComparison.Ordinal);
        Assert.Contains(message, problem, StringComparison.Ordinal);
    }

    [Fact]
    public void A_local_in_a_closure_is_a_problem_that_names_it()
    {
        var good = SplitLocals(_debug)[2];

        Assert.Contains("'text'", Refused("Split", "split", "Log.Add(text);", [good], [good with { Field = "text" }]), StringComparison.Ordinal);
    }

    [Fact]
    public void Making_a_local_refer_to_another_variable_is_a_problem()
    {
        var locals = SplitLocals(_debug);

        Assert.Contains("'half'", Refused("Split", "split", "half = ref rest;\nhalf = 1;", locals, locals), StringComparison.Ordinal);
    }

    [Fact]
    public void Code_compiled_for_other_locals_is_a_problem() =>
        Assert.Contains("another method", Refused("Split", "split", "Log.Add(\"hook\");", SplitLocals(_debug), []), StringComparison.Ordinal);

    [Fact]
    public void Code_with_errors_is_a_problem()
    {
        using var broken = new CompiledSnippet(null, null, [], []);

        Assert.NotNull(Refused("Use", "use", broken, []));
    }

    [Theory]
    [InlineData("__Snippet")]
    [InlineData("__Marker")]
    public void A_reference_to_the_generated_code_is_a_problem(string name)
    {
        var method = AuthoringHarness.Method(_debug.Load(), "Game.Item", "Use");
        foreach (var wrap in new Func<TypeReference, TypeReference>[] { t => t, t => new ArrayType(t), t => new TypeReference(t.Namespace, t.Name, t.Module, new AssemblyNameReference("__Snippet", new Version())) })
        {
            using var compiled = _debug.Compile(method, "Log.Add(\"hook\");");
            var body = compiled.Body!.Body;
            var generated = wrap(body.Method.Module.GetTypes().Single(t => t.Name == name));
            body.Instructions.Insert(0, Instruction.Create(OpCodes.Pop));
            body.Instructions.Insert(0, Instruction.Create(OpCodes.Ldtoken, generated));

            var problem = Refused("Use", "use", compiled, []);

            Assert.DoesNotContain("__", problem, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void A_member_the_game_does_not_have_is_a_problem_that_names_it()
    {
        var game = _debug.Load();
        var method = AuthoringHarness.Method(game, "Game.Item", "Use");
        using var compiled = _debug.Compile(method, "Log.Add(_amount);");
        var weaver = new ILWeaver(method.Body, method.Module);
        method.DeclaringType.Fields.Single(f => f.Name == "_amount").Name = "_total";
        weaver.Pointer = 0;

        Assert.Contains("_amount", SnippetImporter.Import(weaver, method, compiled, []).Problem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("return;", "")]
    [InlineData("for (int i = 0; i < 2; i++) { Log.Six(i, 2, 3, 4, 5, 6); }", "20;21;told;InvalidOperationException")]
    [InlineData("foreach (var item in new List<int> { 1 }) { Log.Add(item); }", "1;told;InvalidOperationException")]
    public void Code_that_needs_an_empty_stack_is_refused_in_the_middle_of_a_statement(string source, string expected)
    {
        // The released game keeps "ex" on the stack here, the other one in a local.
        Assert.Contains("still holds a value", Refused("Told", "told", source, [], [], _release), StringComparison.Ordinal);
        Assert.Equal("hook;told;InvalidOperationException", _release.Weave("Game.Item", "Told", "told", "Log.Add(\"hook\");").Run(0));
        Assert.Equal(expected, _debug.Weave("Game.Item", "Told", "told", source).Run(0));
    }

    [Fact]
    public void A_place_outside_the_method_or_inside_an_instruction_is_a_problem()
    {
        var method = AuthoringHarness.Method(_debug.Load(), "Game.Item", "Use");
        var weaver = new ILWeaver(method.Body, method.Module);

        Assert.NotNull(_debug.Import(weaver, method, -1, "Log.Add(1);").Problem);
        Assert.NotNull(_debug.Import(weaver, method, weaver.Instructions.Count, "Log.Add(1);").Problem);

        weaver.Pointer = 0;
        weaver.Add(Instruction.Create(OpCodes.Volatile));
        Assert.NotNull(_debug.Import(weaver, method, 1, "Log.Add(1);").Problem);
    }

    /// <summary>
    /// Imports each code at the index of the statement that logs "b", so each later one stands in front of the earlier ones, and compares the output
    /// for some arguments.
    /// </summary>
    private static void AssertStacked(string method, string[] sources, params (int Argument, string Output)[] expected)
    {
        foreach (var game in new[] { _debug, _release })
        {
            var assembly = game.Load();
            var target = AuthoringHarness.Method(assembly, "Game.Blocks", method);
            var weaver = new ILWeaver(target.Body, target.Module);
            var at = AuthoringHarness.At(target, "b");
            foreach (var source in sources)
            {
                Assert.Null(game.Import(weaver, target, at, source).Problem);
            }

            var woven = game.Finish(assembly, target, weaver);
            Assert.Equal(expected, expected.Select(e => (e.Argument, woven.Run(e.Argument))));
        }
    }

    /// <summary>
    /// Imports in front of a statement, expecting a problem and an unchanged weaver.
    /// </summary>
    private static string Refused(string method, string before, string source, SnippetLocal[] compiledWith, SnippetLocal[] locals, AuthoringHarness? game = null, string type = "Game.Item")
    {
        game ??= _debug;
        using var compiled = game.Compile(AuthoringHarness.Method(game.Load(), type, method), source, compiledWith);

        return Refused(method, before, compiled, locals, game, type);
    }

    private static string Refused(string method, string before, CompiledSnippet compiled, SnippetLocal[] locals, AuthoringHarness? game = null, string type = "Game.Item")
    {
        var target = AuthoringHarness.Method((game ?? _debug).Load(), type, method);
        var weaver = new ILWeaver(target.Body, target.Module) { Pointer = AuthoringHarness.At(target, before) };
        var (dump, pointer, original, clears) = (Dump(weaver), weaver.Pointer, weaver.OriginalPointer, target.Body.InitLocals);

        var result = SnippetImporter.Import(weaver, target, compiled, [.. locals]);

        Assert.Null(result.First);
        Assert.NotNull(result.Problem);
        Assert.Equal((dump, pointer, original, clears), (Dump(weaver), weaver.Pointer, weaver.OriginalPointer, target.Body.InitLocals));

        return result.Problem;
    }

    private static string Dump(ILWeaver weaver) => IlAssert.DumpFull(weaver.Instructions, weaver.Variables, weaver.ExceptionHandlers);

    private static SnippetLocal[] SplitLocals(AuthoringHarness game)
    {
        var types = AuthoringHarness.Method(game.Load(), "Game.Item", "Split").Body.Variables.Select(v => v.VariableType.FullName).ToImmutableArray();
        Assert.Equal(["System.Int32", "System.Int32", "System.String", "Game.Kind", "Game.Point"], types[..5]);

        return [.. new[] { "half", "rest", "text", "kind", "point" }.Select((name, index) => new SnippetLocal(name, index, types[index]))];
    }
}
