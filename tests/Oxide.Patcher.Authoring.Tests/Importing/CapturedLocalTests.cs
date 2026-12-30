using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Authoring.Importing;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Weaving;
using Xunit;

namespace Oxide.Patcher.Authoring.Tests.Importing;

/// <summary>
/// Code that uses locals the game's compiler moved into an object, because a lambda or a local function uses them.
/// </summary>
public class CapturedLocalTests
{
    private const string _game = """
        using System;
        using System.Runtime.CompilerServices;

        namespace Game
        {
            public static class Log
            {
                public static string Text = "";
                public static void Add(string value) { Text += value + ";"; }
                public static void Add(int value) { Add(value.ToString()); }
                public static void Bump(ref int value) { value += 100; }
                public static void Give(out int value) { value = 6; }
                public static void Run(Action action) { action(); }
            }

            public struct Point { public int X; public int Y; public Point(int x, int y) { X = x; Y = y; } public int Sum() => X + Y; }

            public class Holder<T> { public T Value; public static T Shared; }

            public class Item
            {
                public int Lambda(int a)
                {
                    int total = a + 1;
                    string name = "n";
                    Log.Add("start");
                    Action show = () => Log.Add(name + total);
                    Log.Add("mid");
                    show();
                    Log.Add(total);
                    if (a > 100) { total = 0; }
                    return total;
                }

                public int Local(int a)
                {
                    int total = a + 1;
                    Point place = new Point(1, 2);
                    Log.Add("start");
                    void Show() { Log.Add(total + "," + place.X + "," + place.Y); }
                    Log.Add("mid");
                    Show();
                    return total;
                }

                public void Placed(int a)
                {
                    Point place = new Point(a, 2);
                    Action show = () => Log.Add(place.X + "," + place.Y);
                    Log.Add("start");
                    show();
                    if (a > 100) { place.X = 0; }
                }

                public void Looped(int a)
                {
                    Log.Add("start");
                    for (int i = 0; i < 2; i++)
                    {
                        Log.Add("pass");
                        int value = i * 10;
                        Log.Run(() => Log.Add(value));
                        if (a > 100) { value = 0; }
                    }

                    Log.Add("end");
                }

                public void Set(int a)
                {
                    int total;
                    Log.Add("start");
                    total = 5;
                    Log.Add("mid");
                    Log.Run(() => Log.Add(total));
                    if (a > 100) { total = 0; }
                }

                public void Reset(int a)
                {
                    int total = 1;
                    Log.Add("start");
                    total = 5;
                    Log.Add("mid");
                    Log.Run(() => Log.Add(total));
                    if (a > 100) { total = 0; }
                }

                public void Direct(int a)
                {
                    int total;
                    Action none = () => total = 0;
                    Log.Add("start");
                    total = 5;
                    Log.Add("mid");
                    Log.Add(total);
                    if (a > 100) { total = 2; }
                }

                public void Nested(int a)
                {
                    int total;
                    for (int i = 0; i < 1; i++)
                    {
                        int x = i;
                        Log.Add("start");
                        total = 5;
                        Log.Add("mid");
                        Log.Run(() => Log.Add(total + x));
                        if (a > 100) { x = 0; }
                    }
                }

                public void Called(int a)
                {
                    int total;
                    Log.Add("start");
                    total = 5;
                    Log.Add("mid");
                    Show();
                    void Show() { Log.Add(total); }
                }

                public void Built(int a)
                {
                    Point place;
                    Log.Add("start");
                    place.X = 5;
                    place.Y = 6;
                    Log.Add("mid");
                    Log.Run(() => Log.Add(place.X + "," + place.Y));
                    if (a > 100) { place = default; }
                }

                public void Copied(int a, int b)
                {
                    Log.Add("start");
                    Log.Run(() => Log.Add(a));
                    Log.Add(b);
                    if (a > 100) { a = 0; }
                }

                public void Passed(int a)
                {
                    Log.Add("start");
                    Log.Run(() => Log.Add(a));
                }

                public void Helped(int a, int b)
                {
                    Log.Add("start");
                    Show();
                    Log.Add(b);
                    void Show() { Log.Add(a); }
                }

                public void Paired(int a)
                {
                    Point p;
                    Point q;
                    Log.Add("start");
                    p.X = 5;
                    q.X = 7;
                    Log.Add("mid");
                    Log.Run(() => Log.Add(p.X + "," + q.X));
                    if (a > 100) { p = default; q = default; }
                }

                public void Shared(int a)
                {
                    Point p;
                    Point q;
                    Log.Add("start");
                    p.X = 5;
                    q.X = 7;
                    Log.Add("mid");
                    Show();
                    void Show() { Log.Add(p.X + "," + q.X); }
                }

                public int Held(int a)
                {
                    Holder<int> holder = new Holder<int>();
                    holder.Value = a;
                    Log.Add("start");
                    Log.Add(holder.Value);
                    if (a > 100) { holder.Value = 0; }
                    return holder.Value;
                }

                public int Boxed(int a)
                {
                    StrongBox<int> box = new StrongBox<int>(a);
                    Log.Add("start");
                    Log.Add(box.Value);
                    if (a > 100) { box.Value = 0; }
                    return box.Value;
                }

                public void Listed(int a)
                {
                    Holder<int>[] holders = new Holder<int>[1];
                    Log.Add("start");
                    Log.Add(holders.Length);
                    Log.Add(holders.Length);
                }
            }
        }
        """;

    private static readonly AuthoringHarness _debug = new(_game);
    private static readonly AuthoringHarness _release = new(_game, optimize: true);

    public static TheoryData<bool> Builds => [false, true];

    [Theory]
    [MemberData(nameof(Builds))]
    public void A_captured_local_is_read_from_its_closure(bool optimize)
    {
        var at = Open(optimize, "Lambda");
        var locals = new[] { at.Captured("total"), at.Captured("name") };

        Assert.Null(at.Insert("mid", "Log.Add(total);\nLog.Add(name + name);", locals).Problem);

        var woven = at.Finish();
        Assert.Equal("start;2;nn;mid;n2;2;=2", woven.Run(1));
        Assert.DoesNotContain(woven.Method.Body.Instructions, i => i.OpCode.Code is Code.Ldflda);
        Assert.Contains(woven.Method.Body.Instructions, i => i.OpCode.Code is Code.Ldfld && ((FieldReference)i.Operand).Name == "name" && IsLoad(i.Previous));
    }

    [Theory]
    [MemberData(nameof(Builds))]
    public void A_captured_local_is_written_with_stfld(bool optimize)
    {
        var at = Open(optimize, "Lambda");
        var locals = new[] { at.Captured("total"), at.Captured("name") };
        const string source = """
            total = 40;
            total += 2;
            total++;
            var before = total++;
            total = before > 0 ? total + 1 : 0;
            for (int i = 0; i < 3; i++) total++;
            name += "x";
            name = name ?? "none";
            total = total > 100 ? 1 : total;
            """;

        // In front of "start": a released build holds the delegate on the stack at "mid", where code with a loop cannot go.
        Assert.Null(at.Insert("start", source, locals).Problem);

        var woven = at.Finish();
        Assert.Equal("start;mid;nx48;48;=48", woven.Run(1));
        Assert.DoesNotContain(woven.Method.Body.Instructions, i => i.OpCode.Code is Code.Ldflda or Code.Stind_I4 or Code.Stind_Ref or Code.Ldind_I4);
        Assert.Contains(woven.Method.Body.Instructions, i => i.OpCode.Code is Code.Stfld && ((FieldReference)i.Operand).Name == "total");
    }

    [Theory]
    [MemberData(nameof(Builds))]
    public void A_captured_local_passed_by_ref_uses_its_address(bool optimize)
    {
        var at = Open(optimize, "Lambda");
        const string source = """
            Log.Bump(ref total);
            ref var same = ref total;
            same += 10;
            var other = 0;
            (a > 0 ? ref total : ref other) = total + 1;
            int.TryParse(total.ToString(), out total);
            """;

        Assert.Null(at.Insert("mid", source, at.Captured("total")).Problem);

        var woven = at.Finish();
        Assert.Equal("start;mid;n113;113;=113", woven.Run(1));
        Assert.Contains(woven.Method.Body.Instructions, i => i.OpCode.Code is Code.Ldflda);
    }

    [Theory]
    [MemberData(nameof(Builds))]
    public void A_captured_struct_is_changed_in_its_closure(bool optimize)
    {
        var at = Open(optimize, "Placed");
        const string source = """
            place.X = 9;
            place.Y += place.Sum();
            Log.Add(place.X);
            var copy = place;
            copy.X = 100;
            """;

        Assert.Null(at.Insert("start", source, at.Captured("place")).Problem);
        Assert.Equal("9;start;9,13;", at.Finish().Run(1));

        at = Open(optimize, "Placed");
        Assert.Null(at.Insert("start", "place = new Point(7, 8);", at.Captured("place")).Problem);
        Assert.Equal("start;7,8;", at.Finish().Run(1));

        at = Open(optimize, "Placed");
        Assert.Null(at.Insert("start", "place = default;\nLog.Add(place.Sum());", at.Captured("place")).Problem);
        Assert.Equal("0;start;0,0;", at.Finish().Run(1));
    }

    [Theory]
    [MemberData(nameof(Builds))]
    public void What_a_local_function_captures_is_written_into_the_local_itself(bool optimize)
    {
        var at = Open(optimize, "Local");
        var locals = new[] { at.Captured("total"), at.Captured("place") };
        Assert.True(at.Method.Body.Variables[locals[0].Index].VariableType.Resolve().IsValueType);
        const string source = """
            total = 50;
            total++;
            Log.Bump(ref total);
            place.X = 9;
            place.Y += total;
            Log.Add(total);
            """;

        Assert.Null(at.Insert("mid", source, locals).Problem);

        Assert.Equal("start;151;mid;151,9,153;=151", at.Finish().Run(1));
    }

    [Theory]
    [MemberData(nameof(Builds))]
    public void A_field_of_a_generic_object_is_used_with_its_declaring_type(bool optimize)
    {
        foreach (var (name, holder) in new[] { ("Held", "Game.Holder`1<System.Int32>"), ("Boxed", "System.Runtime.CompilerServices.StrongBox`1<System.Int32>") })
        {
            var at = Open(optimize, name);
            var index = at.Method.Body.Variables.ToList().FindIndex(v => v.VariableType.FullName == holder);
            SnippetLocal held = new("held", index, "System.Int32", "Value");

            Assert.Null(at.Insert("start", "held += 2;\nLog.Bump(ref held);\nLog.Add(held);", held).Problem);

            var woven = at.Finish();
            Assert.Equal("103;start;103;=103", woven.Run(1));
            Assert.All(
                woven.Method.Body.Instructions.Where(i => i.Operand is FieldReference { Name: "Value" }),
                i => Assert.Equal(holder, ((FieldReference)i.Operand).DeclaringType.FullName));
        }
    }

    [Fact]
    public void A_local_that_is_no_object_with_the_field_cannot_be_compiled()
    {
        var at = Open(false, "Lambda");
        var total = at.Captured("total");
        var listed = Open(false, "Listed");
        var array = listed.Method.Body.Variables.ToList().FindIndex(v => v.VariableType is ArrayType);

        Assert.Contains("has no local number 9", at.CompileError(total with { Index = 9 }), StringComparison.Ordinal);
        Assert.Contains("has no field 'gone'", at.CompileError(total with { Field = "gone" }), StringComparison.Ordinal);
        Assert.Contains("has no field 'Value'", listed.CompileError(new SnippetLocal("total", array, "System.Int32", "Value")), StringComparison.Ordinal);
        var held = Open(false, "Held");
        Assert.Contains("has no field 'Shared'", held.CompileError(new SnippetLocal("total", 0, "System.Int32", "Shared")), StringComparison.Ordinal);
    }

    [Fact]
    public void A_local_that_does_not_fit_the_method_is_a_problem()
    {
        var at = Open(false, "Lambda");
        var total = at.Captured("total");
        var other = at.Method.Body.Variables.ToList().FindIndex(v => v.VariableType.FullName == "System.Action");
        using var compiled = _debug.Compile(at.Method, "total = 1;", total);
        at.Weaver.Pointer = at.At("mid");
        var unchanged = at.Dump();

        foreach (var (local, expected) in new[]
        {
            (total with { Index = 9 }, "it has no local number 9"),
            (total with { Index = other }, "has no field 'total'"),
            (total with { Field = "gone" }, "has no field 'gone'"),
            (total with { Field = "name" }, "is a System.String, not a System.Int32"),
            (total with { Field = null }, "not a System.Int32")
        })
        {
            var result = SnippetImporter.Import(at.Weaver, at.Method, compiled, [local]);

            Assert.Contains("'total'", result.Problem, StringComparison.Ordinal);
            Assert.Contains(expected, result.Problem, StringComparison.Ordinal);
            Assert.Null(result.First);
        }

        Assert.Equal(unchanged, at.Dump());
    }

    [Theory]
    [MemberData(nameof(Builds))]
    public void A_captured_local_cannot_be_used_where_its_object_is_not_created_yet(bool optimize)
    {
        var at = Open(optimize, "Looped");
        var value = at.Captured("value");
        var unchanged = at.Dump();

        var problem = at.Insert("start", "value = 3;", value).Problem;

        Assert.Contains("'value'", problem, StringComparison.Ordinal);
        Assert.Contains("not created yet", problem, StringComparison.Ordinal);
        Assert.Contains("not created yet", at.Replace(at.At("start"), at.At("start") + 2, "Log.Add(value);", value).Problem, StringComparison.Ordinal);
        Assert.Equal(unchanged, at.Dump());

        // Inside the loop the object of the pass exists; behind the loop that of the last pass may.
        Assert.Null(at.Insert("pass", "Log.Add(value);", value).Problem);
        Assert.Null(at.Insert("end", "Log.Add(value);", value).Problem);
        Assert.Equal("start;0;pass;0;0;pass;10;10;end;", at.Finish().Run(1));
    }

    [Theory]
    [MemberData(nameof(Builds))]
    public void The_replaced_body_takes_the_captured_local_with_it(bool optimize)
    {
        foreach (var (name, local) in new[] { ("Lambda", "total"), ("Local", "total") })
        {
            var at = Open(optimize, name);
            var captured = at.Captured(local);

            foreach (var source in new[] { "return total;", "total = 1;\nreturn 1;", "Log.Bump(ref total);\nreturn 1;" })
            {
                var result = at.Harness.ReplaceBody(at.Weaver, at.Method, source, captured);

                Assert.Contains("'total', which is gone together with the replaced body", result.Problem, StringComparison.Ordinal);
            }

            Assert.Null(at.Harness.ReplaceBody(at.Weaver, at.Method, "return 1;", captured).Problem);
        }
    }

    [Theory]
    [InlineData(false, "Lambda")]
    [InlineData(true, "Lambda")]
    [InlineData(false, "Looped")]
    [InlineData(true, "Looped")]
    public void The_creation_of_a_closure_that_later_code_uses_cannot_be_replaced(bool optimize, string name)
    {
        var at = Open(optimize, name);
        var create = at.Weaver.Instructions.FindIndex(i => i.OpCode.Code is Code.Newobj);
        var end = at.Weaver.Instructions.FindIndex(create, SnippetLocals.IsStore) + 1;

        Assert.Contains("which holds captured locals", at.Refused(create, end, "Log.Add(\"new\");"), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Builds))]
    public void A_captured_local_only_the_replaced_code_sets_has_to_be_set(bool optimize)
    {
        foreach (var name in new[] { "Set", "Direct", "Nested", "Called" })
        {
            var at = Open(optimize, name);
            var (start, end) = (at.At("start") + 2, at.At("mid"));
            var total = at.Captured("total");

            Assert.Contains("the captured local 'total'", at.Refused(start, end, "Log.Add(\"new\");"), StringComparison.Ordinal);
            Assert.Contains("the captured local 'total'", at.Refused(start, end, "Log.Add(\"new\");", total), StringComparison.Ordinal);
            Assert.Contains("the captured local 'total'", at.Refused(start, end, "if (a == 9) total = 1;", total), StringComparison.Ordinal);

            Assert.Contains("before it is certain to have a value", at.Refused(start, end, "total++;", total), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("Set", "total = 7;", "start;mid;7;")]
    [InlineData("Set", "Log.Give(out total);", "start;mid;6;")]
    [InlineData("Set", "total = a > 0 ? 8 : 9;\ntotal++;", "start;mid;9;")]
    [InlineData("Direct", "total = 7;", "start;mid;7;")]
    [InlineData("Nested", "total = 7;", "start;mid;7;")]
    [InlineData("Called", "total = 7;", "start;mid;7;")]
    [InlineData("Reset", "Log.Add(\"new\");", "start;new;mid;1;")]
    [InlineData("Reset", "total++;", "start;mid;2;")]
    public void Code_that_gives_the_captured_local_its_value_is_accepted(string name, string source, string expected)
    {
        foreach (var optimize in new[] { false, true })
        {
            var at = Open(optimize, name);

            Assert.Null(at.Replace(at.At("start") + 2, at.At("mid"), source, at.Captured("total")).Problem);

            Assert.Equal(expected, at.Finish().Run(1));
        }
    }

    [Theory]
    [MemberData(nameof(Builds))]
    public void Every_field_of_a_captured_struct_the_replaced_code_sets_has_to_be_set(bool optimize)
    {
        var at = Open(optimize, "Built");
        var (start, end) = (at.At("start") + 2, at.At("mid"));
        var place = at.Captured("place");

        foreach (var source in new[] { "Log.Add(\"new\");", "place.X = 1;" })
        {
            Assert.Contains("the captured local 'place'", at.Refused(start, end, source, place), StringComparison.Ordinal);
        }

        foreach (var source in new[] { "place.X = 1;\nplace.Y = 2;", "place = new Point(1, 2);" })
        {
            at = Open(optimize, "Built");
            Assert.Null(at.Replace(at.At("start") + 2, at.At("mid"), source, place).Problem);
            Assert.Equal("start;mid;1,2;", at.Finish().Run(1));
        }
    }

    [Theory]
    [InlineData(false, "Copied")]
    [InlineData(true, "Copied")]
    [InlineData(false, "Helped")]
    [InlineData(true, "Helped")]
    public void A_captured_parameter_cannot_be_used_behind_the_copy_the_game_makes(bool optimize, string name)
    {
        var at = Open(optimize, name);
        var held = at.Captured("a");
        var unchanged = at.Dump();

        foreach (var source in new[] { "a = 42;", "Log.Add(a);", "a++;", "Log.Bump(ref a);", "Log.Add(a.ToString());" })
        {
            var problem = at.Insert("start", source).Problem;

            Assert.Contains("the parameter 'a'", problem, StringComparison.Ordinal);
            Assert.Contains($"local number {held.Index}", problem, StringComparison.Ordinal);
            Assert.Contains("under another name", problem, StringComparison.Ordinal);
            Assert.Contains("the parameter 'a'", at.Refused(at.At("start"), at.At("start") + 2, source), StringComparison.Ordinal);
        }

        // Between the load of the parameter and the store of the copy, the old value is on the stack already.
        Assert.Contains("the parameter 'a'", at.InsertAt(at.Copy("a"), "a = 42;").Problem, StringComparison.Ordinal);
        Assert.Equal(unchanged, at.Dump());

        // The copy, under another name, is what the game uses.
        Assert.Null(at.Insert("start", "held = 42;", held with { Name = "held" }).Problem);
        Assert.Equal("start;42;2;", at.Finish().Run(11, 2));
    }

    [Theory]
    [MemberData(nameof(Builds))]
    public void A_captured_parameter_is_the_parameter_in_front_of_the_copy(bool optimize)
    {
        foreach (var name in new[] { "Copied", "Helped" })
        {
            foreach (var offset in new[] { 0, -1 })
            {
                var at = Open(optimize, name);
                var position = offset == 0 ? 0 : at.Copy("a") + offset;

                Assert.Null(at.InsertAt(position, "a = 42;").Problem);

                Assert.Equal("start;42;2;", at.Finish().Run(11, 2));
            }
        }
    }

    [Theory]
    [MemberData(nameof(Builds))]
    public void A_parameter_that_is_not_captured_is_used_next_to_a_captured_one(bool optimize)
    {
        foreach (var name in new[] { "Copied", "Helped" })
        {
            var at = Open(optimize, name);

            Assert.Null(at.Insert("start", "b += 7;\nLog.Add(b);").Problem);

            Assert.Equal("9;start;11;9;", at.Finish().Run(11, 2));
        }
    }

    [Theory]
    [MemberData(nameof(Builds))]
    public void A_captured_parameter_that_no_local_holds_cannot_be_used_behind_the_copy(bool optimize)
    {
        var at = Open(optimize, "Passed");

        var problem = at.Insert("start", "a = 42;").Problem;

        Assert.Contains("the parameter 'a'", problem, StringComparison.Ordinal);

        // A released build keeps the object on the stack, so there is no local to name.
        Assert.Equal(optimize, at.Method.Body.Variables.Count == 0);
        Assert.Equal(!optimize, problem!.Contains("under another name", StringComparison.Ordinal));
        Assert.Null(at.InsertAt(0, "a = 42;").Problem);
        Assert.Equal("start;42;", at.Finish().Run(11));
    }

    [Theory]
    [MemberData(nameof(Builds))]
    public void The_replaced_body_has_the_captured_parameter_itself(bool optimize)
    {
        var at = Open(optimize, "Copied");

        Assert.Null(at.Harness.ReplaceBody(at.Weaver, at.Method, "a++;\nLog.Add(a);").Problem);

        Assert.Equal("12;", at.Finish().Run(11, 2));
    }

    [Theory]
    [InlineData("Copied")]
    [InlineData("Helped")]
    public void A_replaced_copy_of_a_parameter_has_to_be_made_by_the_code(string name)
    {
        foreach (var (source, expected) in new[] { ("held = a;", "start;11;2;"), ("a = 42;\nheld = a;", "start;42;2;") })
        {
            var at = Open(false, name);
            var held = at.Captured("a") with { Name = "held" };
            var (start, end) = (at.Copy("a") - 2, at.Copy("a") + 1);

            Assert.Contains("the captured local 'a'", at.Refused(start, end, "a = 42;"), StringComparison.Ordinal);
            Assert.Null(at.Replace(start, end, source, held).Problem);

            Assert.Equal(expected, at.Finish().Run(11, 2));
        }
    }

    [Theory]
    [InlineData(false, "Paired")]
    [InlineData(true, "Paired")]
    [InlineData(false, "Shared")]
    [InlineData(true, "Shared")]
    public void A_field_of_one_of_two_captured_structs_is_not_set_for_certain(bool optimize, string name)
    {
        var at = Open(optimize, name);
        var (start, end) = (at.At("start") + 2, at.At("mid"));
        SnippetLocal[] locals = [at.Captured("p"), at.Captured("q")];

        foreach (var source in new[] { "Log.Give(out (a == 9 ? ref p : ref q).X);", "(a == 9 ? ref p : ref q).X = 1;" })
        {
            Assert.Contains("the captured local", at.Refused(start, end, source, locals), StringComparison.Ordinal);
        }

        Assert.Null(at.Replace(start, end, "Log.Give(out p.X);\nq.X = 8;\n(a == 9 ? ref p : ref q).X = 1;", locals).Problem);
        Assert.Equal("start;mid;6,1;", at.Finish().Run(10));
    }

    private static bool IsLoad(Instruction instruction) =>
        instruction.OpCode.Code is Code.Ldloc or Code.Ldloc_S or Code.Ldloc_0 or Code.Ldloc_1 or Code.Ldloc_2 or Code.Ldloc_3;

    private static Place Open(bool optimize, string name)
    {
        var harness = optimize ? _release : _debug;
        var game = harness.Load();
        var method = AuthoringHarness.Method(game, "Game.Item", name);

        return new Place(harness, game, method, new ILWeaver(method.Body, method.Module));
    }

    /// <summary>
    /// A method being changed; ranges are positions with an exclusive end.
    /// </summary>
    private sealed record Place(AuthoringHarness Harness, AssemblyDefinition Game, MethodDefinition Method, ILWeaver Weaver)
    {
        public int At(string text) => Weaver.Instructions.FindIndex(i => i.Operand is string value && value == text);

        /// <summary>
        /// The local for a name, found in the object whose field has that name.
        /// </summary>
        public SnippetLocal Captured(string name)
        {
            var variable = Method.Body.Variables.Single(v => v.VariableType is TypeDefinition type && type.Fields.Any(f => f.Name == name));
            var field = ((TypeDefinition)variable.VariableType).Fields.Single(f => f.Name == name);

            return new SnippetLocal(name, variable.Index, field.FieldType.FullName, name);
        }

        /// <summary>
        /// The position of the instruction that stores a parameter in its field.
        /// </summary>
        public int Copy(string name) => Weaver.Instructions.FindIndex(i => i.OpCode.Code is Code.Stfld && i.Operand is FieldReference field && field.Name == name);

        public ImportResult Insert(string before, string source, params SnippetLocal[] locals) => InsertAt(At(before), source, locals);

        public ImportResult InsertAt(int position, string source, params SnippetLocal[] locals) => Harness.Import(Weaver, Method, position, source, locals);

        public ImportResult Replace(int start, int end, string source, params SnippetLocal[] locals) => Harness.Replace(Weaver, Method, start, end - start, source, locals);

        public string Refused(int start, int end, string source, params SnippetLocal[] locals)
        {
            var before = Dump();
            var result = Replace(start, end, source, locals);

            Assert.True(result.Problem is not null, $"{start} to {end - 1} was accepted\n{before}");
            Assert.Equal(before, Dump());

            return result.Problem;
        }

        public string CompileError(SnippetLocal local)
        {
            var exception = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => Harness.Compile(Method, "total = 1;", local));

            return exception.Message;
        }

        public WovenGame Finish() => Harness.Finish(Game, Method, Weaver);

        public string Dump() => IlAssert.DumpFull(Weaver.Instructions, Weaver.Variables, Weaver.ExceptionHandlers);
    }
}
