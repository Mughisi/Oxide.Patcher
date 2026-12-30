using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Authoring.Compiling;
using Oxide.Patcher.Authoring.References;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.Authoring.Tests.Compiling;

public class SnippetCompilerTests
{
    private const string _game = """
        using System;
        using System.Collections.Generic;
        using System.Runtime.CompilerServices;

        namespace Game
        {
            public class Entity
            {
                protected static int _spawned;
                private int _id;
                public Entity(int id, ref string label, out bool ok, in long stamp) { _id = id; ok = true; }
                public virtual void Kill() { }
            }

            public class Item : Entity
            {
                private int _amount;
                private readonly string _tag = "";
                private static int _count;
                public Item Parent;
                private Item(int id, ref string label, out bool ok) : base(id, ref label, out ok, 1) { }
                public int this[int index] => index;

                private Item Split(int amount)
                {
                    int half = amount / 2;
                    string text = half.ToString();
                    List<int[]> parts = new List<int[]>();
                    Console.WriteLine(text + parts.Count);
                    return half > 0 ? this : null;
                }

                public void Use(string user) { Console.WriteLine(user); }
                public int Count() => _amount;
                public bool TryTake(int amount, out int taken) { taken = amount; return true; }
                public void Look(in long stamp) { Console.WriteLine(stamp); }
                public void Shapes(int[][,] jagged, Dictionary<string, List<int>>.Enumerator pairs, int? maybe, Outer<int>.Inner<string> nested) { }
                public static int Total(int extra) => _count + extra;
                public void Generic<T>() { }
                public ref int Slot() => ref _amount;
                public unsafe void Raw(int* pointer) { }
                public override void Kill() { Console.WriteLine(); }
                public void Capture(int seed) { int kept = seed; Action a = () => kept++; a(); Console.WriteLine(kept); }
                public static void Handler() { }
                public Span<int> Window() => default;
                public static void Take(object value) { }
                public static void TakeEntity(Entity value) { }
                public static T Same<T>(T value) => value;
            }

            public sealed class Tool : Item2 { public void Swing() { Console.WriteLine(); } }
            public class Item2 { public void Hold() { Console.WriteLine(); } }

            public static class Rules
            {
                private static int _limit;
                public static int Limit(int by) => _limit + by;
            }

            public static class Extensions
            {
                public static T Chain<T>(this T value) => value;
                public static void Log(this Item value) { }
            }

            public static class Config { public static string Name = "game"; }
            public static class Stats { public static int Hits; }
            public class HolderBase<T>
            {
                protected static T _shared;
                public static int Level;
                public static class Stats { public static int Hits; }
            }

            public class HolderMiddle<T> : HolderBase<List<T>> { }

            public class Holder : HolderMiddle<string>
            {
                private static int _outer;
                private static new int Level;
                private static string Pick(int value) => "holder";
                public static class Config { public static string Name = "holder"; }

                public class Inner
                {
                    private static string Pick(int value) => "inner";
                    public void Run() { Console.WriteLine(); }

                    public static class Deep
                    {
                        public static class Config { public static string Name = "deep"; }
                        public static void Dive() { Console.WriteLine(); }
                        public class Leaf { public void Drop() { Console.WriteLine(); } }
                    }
                }
            }

            public struct Frame
            {
                private static int _ticks;
                public static class Config { public static string Name = "frame"; }
                public class Part { public void Turn() { Console.WriteLine(); } }
            }

            public class Caller
            {
                public Caller([CallerLineNumber] int line = 0) { }
                public int this[int index, [CallerMemberName] string member = ""] { get => index; set { } }
                public void Log(string text, [CallerMemberName] string member = "", [CallerLineNumber] int line = 0) { }
                public Caller File([CallerFilePath] string file = "") => this;
                public void Check(bool condition, [CallerArgumentExpression("condition")] string text = "", int plain = 1) { }
                public void Work() { Console.WriteLine(); }
            }

            public class Chars { }
            public static class CharsExtensions
            {
                public static IEnumerator<char> GetEnumerator(this Chars chars, [CallerMemberName] string member = "") => null;
            }

            public class Outer<T> { public class Inner<U> { } public void Go() { } }
            public struct Point { public int X; public int Read() => X; }
            public interface IThing { void Do() { } }
            public abstract class Shape { public abstract void Draw(); }
            public record Card(int Number) { public void Deal() { Console.WriteLine(); } }
        }

        public class Rootless { public int Go(int value) => value; }
        """;

    private static readonly byte[] _oxideCore = FakeOxideCore.Build();
    private static readonly AssemblyDefinition _target = AssemblyDefinition.ReadAssembly(new MemoryStream(CorpusCompiler.Compile(_game, "Game")));
    private static readonly SnippetCompiler _compiler = new(References([]));

    [Fact]
    public void A_snippet_binds_private_members_without_this()
    {
        using var compiled = Compile("Use", "_amount = _amount + _tag.Length + _count;");

        AssertCompiled(compiled);
        Assert.True(compiled.Body!.HasThis);
        Assert.Contains(compiled.Body.Body.Instructions, i => i.Operand is FieldReference { Name: "_amount", DeclaringType.FullName: "Game.Item" });
        Assert.False(compiled.Body.DebugInformation.HasSequencePoints);
    }

    [Fact]
    public void Parameters_and_named_locals_are_in_scope()
    {
        using var compiled = Compile("Split", "half = amount + text.Length + parts[0][0];", locals: _splitLocals);

        AssertCompiled(compiled);
        Assert.Equal(["amount", "half", "text", "parts"], compiled.Body!.Parameters.Select(p => p.Name));
        Assert.Equal(
            ["System.Int32", "System.Int32&", "System.String&", "System.Collections.Generic.List`1<System.Int32[]>&"],
            compiled.Body.Parameters.Select(p => p.ParameterType.FullName));
    }

    [Fact]
    public void An_out_parameter_need_not_be_assigned_on_the_way_through()
    {
        using var compiled = Compile("TryTake", "if (amount > 5)\n{\n    taken = 0;\n    return false;\n}");

        AssertCompiled(compiled);
    }

    [Fact]
    public void An_in_parameter_stays_read_only()
    {
        using var reading = Compile("Look", "_amount = (int)stamp;");
        using var writing = Compile("Look", "stamp = 1;");

        AssertCompiled(reading);
        Assert.Equal("CS8331", Assert.Single(writing.Diagnostics).Code);
    }

    [Fact]
    public void Errors_report_the_line_and_column_of_the_snippet()
    {
        using var compiled = Compile("Use", "int a = 1;\n\n    Use(a, missing);\nwrong = a;");

        Assert.Null(compiled.Body);
        Assert.Equal([(3, 12, "CS0103", true), (4, 1, "CS0103", true)], compiled.Diagnostics.Select(d => (d.Line, d.Column, d.Code, d.IsError)));
        Assert.Contains("missing", compiled.Diagnostics[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_syntax_error_is_reported_where_it_is()
    {
        using var compiled = Compile("Use", "int a = 1;\nint b = 2");

        var error = Assert.Single(compiled.Diagnostics);
        Assert.Equal((2, 10, "CS1002"), (error.Line, error.Column, error.Code));
    }

    [Fact]
    public void A_warning_does_not_stop_the_code()
    {
        using var compiled = Compile("Use", "int unused;");

        Assert.NotNull(compiled.Body);
        var warning = Assert.Single(compiled.Diagnostics);
        Assert.Equal((1, 5, "CS0168", false), (warning.Line, warning.Column, warning.Code, warning.IsError));
    }

    [Theory]
    [InlineData("System.Func<int> f = () => 1;", 1, 22, "Lambdas")]
    [InlineData("System.Func<int> f = () => user.Length;", 1, 22, "Lambdas")]
    [InlineData("System.Action f = delegate { };", 1, 19, "Lambdas")]
    [InlineData("int Twice() => user.Length * 2;\nUse(Twice().ToString());", 1, 1, "Local functions")]
    [InlineData("var q = from c in user select c;", 1, 9, "Query expressions")]
    [InlineData("await System.Threading.Tasks.Task.Delay(1);", 1, 1, "await")]
    [InlineData("await foreach (var x in y) { }", 1, 1, "await")]
    [InlineData("yield return 1;", 1, 1, "yield")]
    [InlineData("yield break;", 1, 1, "yield")]
    [InlineData("unsafe { }", 1, 1, "Unsafe")]
    [InlineData("int* p = null;", 1, 1, "Unsafe")]
    [InlineData("System.Span<int> s = stackalloc int[4];", 1, 22, "stackalloc")]
    [InlineData("goto done;\ndone: ;", 1, 1, "goto")]
    [InlineData("var self = this;", 1, 12, "(Game.Item)this")]
    [InlineData("var all = new[] { this };", 1, 19, "(Game.Item)this")]
    [InlineData("Same(this);", 1, 6, "(Game.Item)this")]
    [InlineData("var self = (this);", 1, 13, "(Game.Item)this")]
    [InlineData("this.Chain();", 1, 1, "(Game.Item)this")]
    [InlineData("base.Kill();", 1, 1, "base")]
    public void Each_unsupported_construct_is_refused_with_its_own_message(string source, int line, int column, string message)
    {
        using var compiled = Compile("Use", source, usings: ["System.Linq"]);

        Assert.Null(compiled.Body);
        var error = Assert.Single(compiled.Diagnostics, d => d.IsError);
        Assert.Equal((line, column, SnippetCodes.UnsupportedCode), (error.Line, error.Column, error.Code));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_type_test_on_this_is_refused_because_it_would_always_be_false()
    {
        using var refused = Compile("Hold", "if (this is Tool)\n{\n    return;\n}", type: "Game.Item2");
        using var cast = Compile("Hold", "if ((Game.Item2)this is Tool)\n{\n    return;\n}", type: "Game.Item2");

        var error = Assert.Single(refused.Diagnostics);
        Assert.Equal((1, 5, SnippetCodes.UnsupportedCode), (error.Line, error.Column, error.Code));
        AssertCompiled(cast);
        Assert.Contains(cast.Body!.Body.Instructions, i => i.OpCode == OpCodes.Isinst);
    }

    [Theory]
    [InlineData("var tool = (Tool)this;", 18)]
    [InlineData("var tool = this as Tool;", 12)]
    [InlineData("lock (this) { }", 7)]
    public void A_conversion_of_this_that_would_only_work_in_the_game_says_to_cast_first(string source, int column)
    {
        using var compiled = Compile("Hold", source, type: "Game.Item2");

        var error = Assert.Single(compiled.Diagnostics);
        Assert.Equal((1, column, SnippetCodes.UnsupportedCode), (error.Line, error.Column, error.Code));
        Assert.Contains("(Game.Item2)this", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("var tool = (Tool)(Game.Item2)this;")]
    [InlineData("var thing = this as IThing;\nSystem.Console.WriteLine(thing);")]
    [InlineData("this?.Hold();")]
    [InlineData("System.Action hold = Hold;\nhold();")]
    [InlineData("System.Console.WriteLine(\"{0}\", this);")]
    [InlineData("try\n{\n    Hold();\n}\ncatch (System.Exception e) when (e.Message != null)\n{\n    return;\n}\nfinally\n{\n    Hold();\n}")]
    [InlineData("foreach (var c in \"abc\")\n{\n    if (c == 'b') continue;\n    using var s = new System.IO.MemoryStream();\n}")]
    [InlineData("string? text = null;\nSystem.Console.WriteLine(text ?? $\"{1 + 1}\");")]
    [InlineData("int[] a = new int[2];\na[0] = 1;\nvar pair = (a[0], a[1]);\nSystem.Console.WriteLine(pair.Item1);")]
    public void Ordinary_code_compiles(string source)
    {
        using var compiled = Compile("Hold", source, type: "Game.Item2");

        Assert.DoesNotContain(compiled.Diagnostics, d => d.IsError);
        Assert.NotNull(compiled.Body);
    }

    [Fact]
    public void An_argument_of_a_call_that_does_not_bind_is_explained_by_the_compiler()
    {
        using var wrong = Compile("Use", "Use(this);");
        using var missing = Compile("Use", "Missing(this);");

        Assert.Equal("CS1503", Assert.Single(wrong.Diagnostics).Code);
        Assert.Equal("CS0103", Assert.Single(missing.Diagnostics).Code);
        AssertNoGeneratedNames(wrong);
    }

    [Theory]
    [InlineData("int[] a = { 1, 2, 3, 4, 5, 6 };", "array")]
    [InlineData("Use(\"a\");\nvar a = new { X = 1 };\nUse(a.ToString());", "anonymous")]
    [InlineData("System.Action a = Handler;\na();", "static method")]
    public void Code_the_compiler_puts_outside_of_the_method_is_refused(string source, string message)
    {
        using var compiled = Compile("Use", source);

        Assert.Null(compiled.Body);
        var error = Assert.Single(compiled.Diagnostics, d => d.IsError);
        Assert.Equal(SnippetCodes.UnsupportedCode, error.Code);
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.Equal(source.StartsWith("Use", StringComparison.Ordinal) ? 2 : 1, error.Line);
    }

    [Fact]
    public void Passing_this_to_a_hook_is_allowed()
    {
        using var compiled = Compile(
            "Split",
            """
            object obj = Interface.CallHook("OnItemSplit", this, amount);
            if (obj is Item)
            {
                return (Item)obj;
            }
            TakeEntity(this);
            Take(this);
            this.Log();
            this.Use(this._tag);
            Parent = this[0] > 0 ? this : Parent;
            Item self = this;
            if (self == this)
            {
                return this;
            }
            """,
            usings: ["Oxide.Core"]);

        AssertCompiled(compiled);
    }

    [Theory]
    [InlineData("Game.Point", "Read", "struct")]
    [InlineData("Game.Outer`1", "Go", "generic")]
    [InlineData("Game.Item", "Generic", "generic")]
    [InlineData("Game.IThing", "Do", "interface")]
    [InlineData("Game.Shape", "Draw", "no code")]
    [InlineData("Game.Item", "Slot", "reference")]
    [InlineData("Game.Item", "Raw", "pointer")]
    [InlineData("Game.Item/<>c__DisplayClass22_0", "<Capture>b__0", "compiler")]
    public void A_struct_or_generic_target_is_refused_before_compiling(string type, string method, string message)
    {
        var name = type.Contains("DisplayClass", StringComparison.Ordinal)
            ? _target.MainModule.GetType("Game.Item").NestedTypes.Single(t => t.Name.Contains("DisplayClass", StringComparison.Ordinal)).FullName
            : type;
        using var compiled = Compile(method, "this is not C#", type: name);

        Assert.Null(compiled.Body);
        var error = Assert.Single(compiled.Diagnostics);
        Assert.Equal((1, 1, SnippetCodes.UnsupportedTarget, true), (error.Line, error.Column, error.Code, error.IsError));
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_target_the_compiler_refuses_to_wrap_is_a_diagnostic()
    {
        using var compiled = Compile("Deal", "return;", type: "Game.Card");

        Assert.Null(compiled.Body);
        Assert.All(compiled.Diagnostics, d => Assert.Equal((1, 1), (d.Line, d.Column)));
        Assert.Contains("cannot be compiled for this method", compiled.Diagnostics[0].Message, StringComparison.Ordinal);
        AssertNoGeneratedNames(compiled);
    }

    [Fact]
    public void A_method_that_returns_a_ref_struct_can_only_be_replaced()
    {
        using var insert = Compile("Window", "_amount = 1;");
        using var replace = Compile("Window", "return default;", mode: CSharpHookMode.ReplaceBody);

        Assert.Contains("ref struct", Assert.Single(insert.Diagnostics).Message, StringComparison.Ordinal);
        AssertNoGeneratedNames(insert);
        AssertCompiled(replace);
    }

    [Fact]
    public void A_return_value_must_match_the_method()
    {
        using var wrongType = Compile("Count", "return \"x\";");
        using var missing = Compile("Count", "return;");
        using var unwanted = Compile("Use", "return 1;");

        var error = Assert.Single(wrongType.Diagnostics);
        Assert.Equal((1, 8, "CS0029"), (error.Line, error.Column, error.Code));
        Assert.Equal("CS0126", Assert.Single(missing.Diagnostics).Code);
        Assert.Equal("CS0127", Assert.Single(unwanted.Diagnostics).Code);
        AssertNoGeneratedNames(unwanted);
        Assert.Contains("Item.Use", unwanted.Diagnostics[0].Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Count", "return 1;")]
    [InlineData("Use", "return;")]
    public void A_snippet_that_always_returns_compiles_without_a_warning(string method, string source)
    {
        using var compiled = Compile(method, source);

        AssertCompiled(compiled);
        Assert.Empty(Markers(compiled));
    }

    [Fact]
    public void A_snippet_that_falls_through_ends_with_the_marker()
    {
        using var value = Compile("Count", "_amount++;");
        using var nothing = Compile("Use", "_amount++;");
        using var replace = Compile("Use", "_amount++;", mode: CSharpHookMode.Replace);
        using var body = Compile("Use", "_amount++;", mode: CSharpHookMode.ReplaceBody);

        AssertCompiled(value);
        Assert.Equal("System.Int32", Assert.IsType<GenericInstanceMethod>(Assert.Single(Markers(value))).GenericArguments.Single().FullName);
        Assert.Equal("System.Void", Assert.Single(Markers(nothing)).ReturnType.FullName);
        Assert.Single(Markers(replace));
        AssertCompiled(body);
        Assert.Empty(Markers(body));
    }

    [Fact]
    public void A_replaced_body_has_to_return_on_every_path()
    {
        using var compiled = Compile("Count", "if (_amount > 1)\n    return 1;", mode: CSharpHookMode.ReplaceBody);

        var error = Assert.Single(compiled.Diagnostics);
        Assert.Equal((2, 14, "CS0161", "Not all code paths return a value."), (error.Line, error.Column, error.Code, error.Message));
    }

    [Fact]
    public void UsedLocals_lists_only_what_the_snippet_mentions()
    {
        using var some = Compile("Split", "// parts\nUse(\"text\" + half);", locals: _splitLocals);
        using var hidden = Compile("Split", "Use(this.ToString());\nvar x = new System.Text.StringBuilder { Length = 1 };", locals: _splitLocals);
        using var several = Compile("Split", "parts.Clear();\nhalf = text.Length;\nhalf = 2;", locals: _splitLocals);

        Assert.Equal(["half"], some.UsedLocals);
        Assert.Empty(hidden.UsedLocals);
        Assert.Equal(["half", "text", "parts"], several.UsedLocals);
    }

    [Fact]
    public void A_local_in_a_closure_has_the_type_of_its_field()
    {
        using var compiled = Compile("Capture", "kept = kept + 1;", locals: [new SnippetLocal("kept", 0, "System.Int32", "kept")]);

        AssertCompiled(compiled);
        Assert.Equal("System.Int32&", compiled.Body!.Parameters[1].ParameterType.FullName);
    }

    [Theory]
    [InlineData("half", 99, null, "half")]
    [InlineData("half", -1, null, "half")]
    [InlineData("half", 0, "gone", "gone")]
    [InlineData("not a name", 0, null, "not a name")]
    [InlineData("amount", 0, null, "amount")]
    public void A_local_that_cannot_be_declared_is_a_diagnostic(string name, int index, string? field, string message)
    {
        using var compiled = Compile("Split", "return null;", locals: [new SnippetLocal(name, index, "System.Int32", field)]);

        Assert.Null(compiled.Body);
        var error = Assert.Single(compiled.Diagnostics);
        Assert.Equal(SnippetCodes.InvalidLocal, error.Code);
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("}\nvoid Extra()\n{", 1, 1)]
    [InlineData("Use(user);\n} static int _x; void Extra() {", 2, 1)]
    [InlineData("} {", 1, 1)]
    [InlineData("} if (user == null) {", 1, 1)]
    [InlineData("}}}", 1, 1)]
    [InlineData("}\n}\npublic class Extra\n{\nvoid M()\n{", 1, 1)]
    public void A_snippet_cannot_close_the_method_it_is_in(string source, int line, int column)
    {
        using var compiled = Compile("Use", source);

        Assert.Null(compiled.Body);
        var error = Assert.Single(compiled.Diagnostics);
        Assert.Equal((line, column, SnippetCodes.InvalidCode), (error.Line, error.Column, error.Code));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("if (user == null)")]
    [InlineData("if (user == null) { } else")]
    [InlineData("/* open")]
    [InlineData("Use(\"\"\"")]
    [InlineData("return")]
    [InlineData("Use(")]
    public void An_unfinished_snippet_is_refused(string source)
    {
        using var compiled = Compile("Use", source);

        Assert.Null(compiled.Body);
        Assert.NotEmpty(compiled.Diagnostics);
        Assert.All(compiled.Diagnostics, d => Assert.True(d.Line == 1 && d.Column >= 1 && d.Column <= source.Length + 1, d.ToString()));
        AssertNoGeneratedNames(compiled);
    }

    [Theory]
    [InlineData("#if false")]
    [InlineData("#line 40")]
    [InlineData("#pragma warning disable")]
    [InlineData("#region x\n#endregion")]
    public void A_preprocessor_directive_is_refused(string directive)
    {
        using var compiled = Compile("Use", "Use(user);\n  " + directive);

        Assert.Null(compiled.Body);
        var error = Assert.Single(compiled.Diagnostics);
        Assert.Equal((2, 3, SnippetCodes.InvalidCode), (error.Line, error.Column, error.Code));
    }

    [Theory]
    [InlineData("__Marker.Continue();")]
    [InlineData("global::@__Marker.Continue();")]
    [InlineData("__Body(user);")]
    [InlineData("__\\u0042ody(user);")]
    [InlineData("var t = typeof(__Snippet);")]
    public void The_names_of_the_generated_code_are_reserved(string source)
    {
        using var compiled = Compile("Use", source);

        Assert.Null(compiled.Body);
        Assert.Equal(SnippetCodes.InvalidCode, Assert.Single(compiled.Diagnostics).Code);
    }

    [Fact]
    public void Messages_name_the_games_type_and_not_the_generated_code()
    {
        using var compiled = Compile("Use", "this.Missing();\nstring s = this;");

        Assert.Equal(["CS1061", "CS0029"], compiled.Diagnostics.Select(d => d.Code));
        Assert.All(compiled.Diagnostics, d => Assert.Contains("Item", d.Message, StringComparison.Ordinal));
        AssertNoGeneratedNames(compiled);
    }

    [Fact]
    public void A_static_method_sees_inherited_statics_and_has_no_this()
    {
        using var compiled = Compile("Total", "_spawned = _count + extra;");
        using var instance = Compile("Total", "Take(this);");

        AssertCompiled(compiled);
        Assert.True(compiled.Body!.IsStatic);
        Assert.Equal("CS0026", Assert.Single(instance.Diagnostics).Code);
    }

    [Fact]
    public void A_method_of_a_static_class_sees_the_members_of_the_class()
    {
        using var compiled = Compile("Limit", "if (_limit > by)\n{\n    return Limit(1);\n}", type: "Game.Rules");

        AssertCompiled(compiled);
    }

    [Theory]
    [InlineData("Game.Holder/Inner", "Run", "Config.Name = null;", "Game.Holder/Config::Name")]
    [InlineData("Game.Holder/Inner", "Run", "_outer = 1;", "Game.Holder::_outer")]
    [InlineData("Game.Holder/Inner", "Run", "Level = 1;", "Game.Holder::Level")]
    [InlineData("Game.Holder/Inner", "Run", "_shared = null;", "Game.HolderBase`1<System.Collections.Generic.List`1<System.String>>::_shared")]
    [InlineData("Game.Holder/Inner", "Run", "Stats.Hits = 1;", "Game.HolderBase`1/Stats<System.Collections.Generic.List`1<System.String>>::Hits")]
    [InlineData("Game.Holder/Inner", "Run", "System.Console.WriteLine(Pick(1));", "Game.Holder/Inner::Pick")]
    [InlineData("Game.Holder/Inner/Deep", "Dive", "Config.Name = null;", "Game.Holder/Inner/Deep/Config::Name")]
    [InlineData("Game.Holder/Inner/Deep", "Dive", "System.Console.WriteLine(Pick(1));", "Game.Holder/Inner::Pick")]
    [InlineData("Game.Holder/Inner/Deep/Leaf", "Drop", "Config.Name = null;", "Game.Holder/Inner/Deep/Config::Name")]
    [InlineData("Game.Holder/Inner/Deep/Leaf", "Drop", "_outer = 1;", "Game.Holder::_outer")]
    [InlineData("Game.Frame/Part", "Turn", "Config.Name = null;", "Game.Frame/Config::Name")]
    [InlineData("Game.Frame/Part", "Turn", "_ticks = 1;", "Game.Frame::_ticks")]
    [InlineData("Game.Frame/Part", "Turn", "Stats.Hits = 1;", "Game.Stats::Hits")]
    public void A_nested_type_sees_the_members_of_the_types_around_it_first(string type, string method, string source, string member)
    {
        using var compiled = Compile(method, source, type: type);

        AssertCompiled(compiled);
        Assert.Contains(
            compiled.Body!.Body.Instructions.Select(i => i.Operand).OfType<MemberReference>(),
            reference => reference.DeclaringType.FullName + "::" + reference.Name == member);
    }

    [Fact]
    public void A_missing_base_of_a_type_around_the_target_is_a_diagnostic()
    {
        var library = CorpusCompiler.Compile("public class Root { public static int Hits; }", "MissingLibrary");
        var image = CorpusCompiler.Compile("public class Outside : Root { public class Inner { public void Run() { } } }", "Nested", library);
        using var target = AssemblyDefinition.ReadAssembly(new MemoryStream(image));
        var compiler = new SnippetCompiler(SnippetReferences.Create(AssemblyPublicizer.Publicize(image, []), [library]));

        using var compiled = compiler.Compile(new SnippetRequest(target.MainModule.GetType("Outside/Inner").Methods.Single(m => m.Name == "Run"), CSharpHookMode.Insert, [], [], []));

        var error = Assert.Single(compiled.Diagnostics);
        Assert.Equal(SnippetCodes.UnsupportedTarget, error.Code);
        Assert.Contains("Root", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Log(\"m\");", 1, 1, "'member' and 'line'")]
    [InlineData("Work();\nthis.Log(\"m\", line: 4);", 2, 6, "'member'")]
    [InlineData("this?.Log(\"m\", \"Work\");", 1, 7, "'line'")]
    [InlineData("var c = new Caller();", 1, 9, "'line'")]
    [InlineData("Caller c = new();", 1, 12, "'line'")]
    [InlineData("var c = this[1];", 1, 13, "'member'")]
    [InlineData("this[1] = 2;", 1, 5, "'member'")]
    [InlineData("var c = new Caller(1) { [2] = 3 };", 1, 25, "'member'")]
    [InlineData("File().Work();", 1, 1, "'file'")]
    [InlineData("foreach (var c in new Chars()) { }", 1, 1, "'member'")]
    public void An_argument_the_compiler_fills_in_from_the_caller_has_to_be_written(string source, int line, int column, string names)
    {
        using var compiled = Compile("Work", source, type: "Game.Caller");

        Assert.Null(compiled.Body);
        var error = Assert.Single(compiled.Diagnostics, d => d.IsError);
        Assert.Equal((line, column, SnippetCodes.UnsupportedCode), (error.Line, error.Column, error.Code));
        Assert.Contains(names, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Written_caller_arguments_and_the_text_of_an_argument_are_allowed()
    {
        using var compiled = Compile(
            "Work",
            "Log(\"m\", \"Work\", 0);\nthis[1, \"Work\"] = new Caller(2)[3, \"Work\"];\nCheck(1 + 1 == 2);",
            type: "Game.Caller");

        AssertCompiled(compiled);
        Assert.Contains(compiled.Body!.Body.Instructions, i => i.Operand is "1 + 1 == 2");
    }

    [Fact]
    public void An_error_inside_a_call_with_an_omitted_caller_argument_is_still_reported()
    {
        using var compiled = Compile("Work", "Check(missing);\nFile().Log(missing);", type: "Game.Caller");

        Assert.Equal([(1, "CS0103"), (2, SnippetCodes.UnsupportedCode), (2, "CS0103")], compiled.Diagnostics.Select(d => (d.Line, d.Code)));
    }

    [Fact]
    public void Types_of_the_namespace_of_the_target_need_no_using()
    {
        using var compiled = Compile("Use", "Rules._limit = Item._count;");
        using var rootless = Compile("Go", "return value + Game.Rules._limit;", type: "Rootless");

        AssertCompiled(compiled);
        AssertCompiled(rootless);
    }

    [Fact]
    public void Parameter_types_are_written_as_csharp()
    {
        using var compiled = Compile("Shapes", "_amount = jagged[0][1, 2] + maybe.Value;");

        AssertCompiled(compiled);
        var target = Method("Game.Item", "Shapes");
        Assert.Equal(target.Parameters.Select(p => p.ParameterType.FullName), compiled.Body!.Parameters.Select(p => p.ParameterType.FullName));
    }

    [Fact]
    public void An_unknown_using_is_reported_by_name()
    {
        using var compiled = Compile("Use", "return;", usings: ["System", "Nowhere.Atall"]);

        var error = Assert.Single(compiled.Diagnostics);
        Assert.Equal((1, 1, "CS0246"), (error.Line, error.Column, error.Code));
        Assert.Contains("Nowhere.Atall", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("System; class Extra { }")]
    [InlineData("using System;")]
    [InlineData("static System.Math")]
    [InlineData("X = System.Math")]
    [InlineData("System.Collections.Generic.List<int>")]
    [InlineData("System\n#if false")]
    [InlineData("System /*")]
    public void A_using_that_is_no_namespace_is_refused(string value)
    {
        using var compiled = Compile("Use", "return;", usings: [value]);

        Assert.Null(compiled.Body);
        Assert.Equal(SnippetCodes.InvalidUsing, Assert.Single(compiled.Diagnostics).Code);
    }

    [Fact]
    public void Repeated_and_blank_usings_are_harmless()
    {
        using var compiled = Compile("Use", "Console.WriteLine(user);", usings: ["System", " System ", ""]);

        AssertCompiled(compiled);
    }

    [Fact]
    public void An_empty_request_compiles()
    {
        using var compiled = _compiler.Compile(new SnippetRequest(Method("Game.Item", "Use"), CSharpHookMode.Insert, default, default, default));

        AssertCompiled(compiled);
        Assert.Single(Markers(compiled));
    }

    [Fact]
    public void The_same_code_compiles_to_the_same_bytes()
    {
        Assert.Equal(Image(), Image());

        static byte[] Image()
        {
            using var compiled = Compile("Use", "Use(user + _amount);");
            using var image = new MemoryStream();
            compiled.Body!.Module.Write(image, new WriterParameters { DeterministicMvid = true });

            return image.ToArray();
        }
    }

    [Fact]
    public void Files_that_are_no_assembly_and_repeated_assemblies_are_skipped()
    {
        var compiler = new SnippetCompiler(References([[1, 2, 3], [], [0x4D, 0x5A, 0, 0], _oxideCore, CorpusCompiler.Compile(_game, "Game")]));

        using var compiled = compiler.Compile(new SnippetRequest(Method("Game.Item", "Use"), CSharpHookMode.Insert, ["_amount = 1;"], [], []));

        AssertCompiled(compiled);
    }

    [Fact]
    public void A_target_that_is_no_assembly_is_refused() =>
        Assert.Throws<BadImageFormatException>(() => SnippetReferences.Create([1, 2, 3], []));

    [Fact]
    public void Missing_references_are_diagnostics()
    {
        var compiler = new SnippetCompiler(SnippetReferences.Create(AssemblyPublicizer.Publicize(CorpusCompiler.Compile(_game, "Game"), []), []));

        using var compiled = compiler.Compile(new SnippetRequest(Method("Game.Item", "Use"), CSharpHookMode.Insert, ["return;"], [], []));

        Assert.Null(compiled.Body);
        Assert.NotEmpty(compiled.Diagnostics);
        AssertNoGeneratedNames(compiled);
    }

    private static readonly SnippetLocal[] _splitLocals = Locals();

    private static SnippetLocal[] Locals()
    {
        var variables = Method("Game.Item", "Split").Body.Variables;

        return
        [
            new SnippetLocal("half", variables.First(v => v.VariableType.FullName == "System.Int32").Index, "System.Int32"),
            new SnippetLocal("text", variables.First(v => v.VariableType.FullName == "System.String").Index, "System.String"),
            new SnippetLocal("parts", variables.First(v => v.VariableType is GenericInstanceType).Index, "System.Collections.Generic.List`1<System.Int32[]>")
        ];
    }

    private static CompiledSnippet Compile(
        string method,
        string source,
        string type = "Game.Item",
        CSharpHookMode mode = CSharpHookMode.Insert,
        string[]? usings = null,
        SnippetLocal[]? locals = null) =>
        _compiler.Compile(new SnippetRequest(Method(type, method), mode, [.. source.Split('\n')], [.. usings ?? []], [.. locals ?? []]));

    private static MethodDefinition Method(string type, string method) =>
        _target.MainModule.GetTypes().Single(t => t.FullName == type).Methods.Single(m => m.Name == method);

    private static SnippetReferences References(byte[][] extra)
    {
        var directory = typeof(CorpusCompiler).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "CorpusReferenceDirectory").Value!;
        var libraries = Directory.EnumerateFiles(directory, "*.dll").Select(File.ReadAllBytes);

        return SnippetReferences.Create(AssemblyPublicizer.Publicize(CorpusCompiler.Compile(_game, "Game"), []), [.. extra, .. libraries, _oxideCore]);
    }

    private static IEnumerable<MethodReference> Markers(CompiledSnippet compiled) =>
        compiled.Body!.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().Where(m => m.DeclaringType.Name == "__Marker");

    private static void AssertCompiled(CompiledSnippet compiled)
    {
        Assert.Empty(compiled.Diagnostics);
        Assert.NotNull(compiled.Body);
    }

    private static void AssertNoGeneratedNames(CompiledSnippet compiled) =>
        Assert.All(compiled.Diagnostics, d => Assert.DoesNotContain("__", d.Message, StringComparison.Ordinal));
}
