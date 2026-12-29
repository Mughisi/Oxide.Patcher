using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Verification.Il;
using Xunit;
using static Oxide.Patcher.Patching.PatchEngineFixture;

namespace Oxide.Patcher.Patching;

/// <summary>
/// Which member a name of an argument string picks: legacy's pick (case-insensitive, fields before properties, own type before interfaces and base
/// types) unless the hooked method cannot access it, then the first member of that name, in the same order, that it can.
/// </summary>
public sealed class SimpleHookMemberAccessTests
{
    private const string _game = "Game.dll";
    private const string _other = "Other.dll";

    private static PatchEngine VerifyingEngine() =>
        new([new SimpleHookApplier()], new ModifierApplier(), new FieldInjector(), new IlVerifierFactory(), new CapturingLogger<PatchEngine>());

    private static SimpleHook Hook(string type, string method, string arguments, params string[] parameters) =>
        Simple(_game, type, Signature(method, MethodExposure.Public, "System.Void", parameters), "OnGo") with
        {
            ArgumentBehavior = ArgumentBehavior.UseArgumentString,
            ArgumentString = arguments,
        };

    /// <summary>
    /// Patches <paramref name="hook"/> with verification on and returns the instructions that read the chain.
    /// </summary>
    private static async Task<string[]> Reads(EngineStore store, SimpleHook hook, IEnumerable<ModifierDefinition>? modifiers = null)
    {
        var report = await Run(VerifyingEngine(), Project(Manifest(_game, [hook], modifiers)), store, new PatchOptions(Verify: true));

        // Applied with verification on: ILVerify accepts what was picked.
        Assert.All(report.Hooks, h => Assert.True(h.Outcome == HookOutcome.Applied, h.Reason));

        return [.. Lines(store, _game, hook.TypeName, hook.Signature.Name).Where(l => l.StartsWith("ldfld ", StringComparison.Ordinal) || l.StartsWith("callvirt ", StringComparison.Ordinal))];
    }

    private static void Reads(string[] lines, params string[] members)
    {
        Assert.True(lines.Length == members.Length, string.Join("\n", lines));
        for (var i = 0; i < members.Length; i++)
        {
            Assert.Contains(members[i], lines[i], StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task A_protected_field_of_another_type_gives_way_to_the_public_property_of_the_same_name()
    {
        var store = Store((_game, """
            public class Connection { protected string recordFilename = "x"; public string RecordFilename { get { return recordFilename; } } }
            public class Net { public Connection connection = new Connection(); }
            public class C { public Net net = new Net(); public void Go() { } }
            """));

        var lines = await Reads(store, Hook("C", "Go", "this.net.connection.RecordFilename"));

        Reads(lines, "C::net", "Net::connection", "Connection::get_RecordFilename()");
    }

    [Theory]
    // Private in the same type.
    [InlineData("public class C { private int count; public int Count { get { return count; } } public void Go() { count = 1; } }", "this.Count", "C::count")]
    // Protected, through derivation, read from this.
    [InlineData("public class B { protected int count; public int Count { get { return count; } } } public class C : B { public void Go() { } }", "this.Count", "B::count")]
    // Internal in the same assembly.
    [InlineData("public class T { internal int count; public int Count { get { return count; } } } public class C { public T t = new T(); public void Go() { } }", "this.t.Count", "T::count")]
    // Protected internal in the same assembly.
    [InlineData("public class T { protected internal int count; public int Count { get { return count; } } } public class C { public T t = new T(); public void Go() { } }", "this.t.Count", "T::count")]
    public async Task An_accessible_legacy_pick_is_kept(string source, string arguments, string field)
    {
        var lines = await Reads(Store((_game, source)), Hook("C", "Go", arguments));

        Assert.StartsWith("ldfld ", lines[^1], StringComparison.Ordinal);
        Assert.Contains(field, lines[^1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_private_field_of_an_enclosing_type_is_accessible_from_a_nested_type()
    {
        var store = Store((_game, """
            public class Outer
            {
                private int count;
                public int Count { get { return count; } }
                public class Inner { public void Go(Outer outer) { } }
            }
            """));
        var hook = Simple(_game, "Outer/Inner", Signature("Go", MethodExposure.Public, "System.Void", "Outer"), "OnGo") with
        {
            ArgumentBehavior = ArgumentBehavior.UseArgumentString,
            ArgumentString = "a0.Count",
        };

        var report = await Run(VerifyingEngine(), Project(Manifest(_game, [hook])), store, new PatchOptions(Verify: true));

        Assert.Equal(0, report.Problems);
        using var assembly = store.Assembly(_game);
        var go = assembly.MainModule.GetType("Outer/Inner").Methods.Single(m => m.Name == "Go");
        Assert.Contains(go.Body.Instructions, i => i.OpCode.Name == "ldfld" && i.Operand.ToString() == "System.Int32 Outer::count");
    }

    [Fact]
    public async Task A_protected_field_read_from_an_instance_of_the_base_type_is_not_accessible_from_a_derived_type()
    {
        // Family access needs an instance of the accessing type (or one derived from it): B's field read from a B, not from a C.
        var store = Store((_game, "public class B { protected int count; public int Count { get { return count; } } } public class C : B { public void Go(B other) { } }"));

        var lines = await Reads(store, Hook("C", "Go", "a0.Count", "B"));

        Reads(lines, "B::get_Count()");
    }

    [Fact]
    public async Task An_internal_field_of_another_assembly_gives_way_to_the_public_property()
    {
        var store = Store(
            (_other, "public class T { internal int count; public int Count { get { return count; } } }"));
        var game = Oxide.Patcher.Corpus.CorpusCompiler.Compile("public class C { public void Go(T t) { } }", "Game", store.Read("Oxide.Core.dll"), store.Read(_other));
        store.Seed(_game, game);

        var lines = await Reads(store, Hook("C", "Go", "a0.Count", "T"));

        Reads(lines, "T::get_Count()");
    }

    [Fact]
    public async Task An_internal_field_is_accessible_from_an_assembly_named_by_InternalsVisibleTo()
    {
        var store = Store(
            (_other, "[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"Game\")] public class T { internal int count; public int Count { get { return count; } } }"));
        var game = Oxide.Patcher.Corpus.CorpusCompiler.Compile("public class C { public void Go(T t) { } }", "Game", store.Read("Oxide.Core.dll"), store.Read(_other));
        store.Seed(_game, game);

        var lines = await Reads(store, Hook("C", "Go", "a0.Count", "T"));

        Reads(lines, "T::count");
    }

    [Fact]
    public async Task A_private_field_gives_way_to_the_property_of_an_interface()
    {
        var store = Store((_game, """
            public interface INamed { string Name { get; } }
            public class Thing : INamed { private string name = "x"; string INamed.Name { get { return name; } } }
            public class C { public void Go(Thing t) { } }
            """));

        var lines = await Reads(store, Hook("C", "Go", "a0.Name", "Thing"));

        Reads(lines, "INamed::get_Name()");
    }

    [Fact]
    public async Task A_private_field_gives_way_to_the_public_property_of_a_base_type()
    {
        var store = Store((_game, """
            public class B { public int Count { get { return 1; } } }
            public class T : B { private int count; public int Use() { return count; } }
            public class C { public void Go(T t) { } }
            """));

        var lines = await Reads(store, Hook("C", "Go", "a0.Count", "T"));

        Reads(lines, "B::get_Count()");
    }

    [Fact]
    public async Task A_private_parameterless_method_gives_way_to_the_public_one_of_a_base_type()
    {
        var store = Store((_game, """
            public class B { public int Get() { return 1; } }
            public class T : B { private new int Get() { return 2; } public int Use() { return Get(); } }
            public class C { public void Go(T t) { } }
            """));

        var lines = await Reads(store, Hook("C", "Go", "a0.Get()", "T"));

        Reads(lines, "B::Get()");
    }

    [Theory]
    // Only a private field.
    [InlineData("public class T { private int count; public int Use() { return count; } }")]
    // A private field and a private property.
    [InlineData("public class T { private int count; private int Count { get { return count; } } public int Use() { return Count; } }")]
    public async Task Without_an_accessible_member_the_legacy_pick_is_kept(string type)
    {
        var store = Store((_game, type + " public class C { public void Go(T t) { } }"));

        var report = await Run(PatchEngineFixture.Engine(), Project(Manifest(_game, [Hook("C", "Go", "a0.count", "T")])), store);

        Assert.Equal(0, report.Problems);
        Assert.Contains(Lines(store, _game, "C", "Go"), l => l.StartsWith("ldfld ", StringComparison.Ordinal) && l.Contains("T::count", StringComparison.Ordinal));
    }

    [Theory]
    // A static property: nothing to call it on.
    [InlineData("public class T { private int count; public static int Count { get { return 1; } } public int Use() { return count; } }")]
    // An indexer: its getter needs an index.
    [InlineData("public class T { private int count; [System.Runtime.CompilerServices.IndexerName(\"Count\")] public int this[int i] { get { return count; } } }")]
    // A property that returns a reference: the address would be passed instead of the value.
    [InlineData("public class T { private int count; public ref int Count { get { return ref count; } } }")]
    // The same, read-only: the metadata wraps the reference type in a modifier.
    [InlineData("public class T { private int count; public ref readonly int Count { get { return ref count; } } }")]
    // A struct: the value is on the stack, and a method needs its address.
    [InlineData("public struct T { private int count; public int Count { get { return count; } } }")]
    [InlineData("public interface I { int Count { get; } } public struct T : I { private int count; int I.Count { get { return count; } } }")]
    // A generic base type or interface: the chain does not know its type arguments.
    [InlineData("public class B<V> { public V Count { get { return default(V); } } } public class T : B<int> { private int count; public int Use() { return count; } }")]
    [InlineData("public class B<V> { public V Count; } public class T : B<int> { private int count; public int Use() { return count; } }")]
    [InlineData("public interface I<V> { V Count { get; } } public class T : I<int> { private int count; int I<int>.Count { get { return count; } } }")]
    // A static field.
    [InlineData("public class T { private int count; public static int Count; public int Use() { return count; } }")]
    public async Task An_accessible_member_that_cannot_be_read_from_the_instance_does_not_replace_the_legacy_pick(string type)
    {
        var store = Store((_game, type + " public class C { public void Go(T t) { } }"));

        var report = await Run(PatchEngineFixture.Engine(), Project(Manifest(_game, [Hook("C", "Go", "a0.count", "T")])), store);

        Assert.Equal(0, report.Problems);
        var lines = Lines(store, _game, "C", "Go");
        Assert.Contains(lines, l => l.StartsWith("ldfld ", StringComparison.Ordinal) && l.Contains("T::count", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.StartsWith("callvirt ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_search_goes_on_behind_a_member_that_cannot_be_read_from_the_instance()
    {
        var store = Store((_game, """
            public class B { public int Count { get { return 1; } } }
            public class T : B { private int count; public new static int Count { get { return 2; } } public int Use() { return count; } }
            public class C { public void Go(T t) { } }
            """));

        var lines = await Reads(store, Hook("C", "Go", "a0.Count", "T"));

        Reads(lines, "B::get_Count()");
    }

    [Fact]
    public async Task A_field_a_modifier_of_the_run_makes_public_stays_the_pick()
    {
        var store = Store((_game, "public class T { private int count; public int Count { get { return count; } } } public class C { public void Go(T t) { } }"));

        var lines = await Reads(store, Hook("C", "Go", "a0.Count", "T"), [Modifier(_game, ModifierType.Field, "T", "count", Exposure.Private, Exposure.Public)]);

        Reads(lines, "T::count");
    }

    [Fact]
    public async Task A_flagged_modifier_does_not_make_a_field_accessible()
    {
        var store = Store((_game, "public class T { private int count; public int Count { get { return count; } } } public class C { public void Go(T t) { } }"));

        var lines = await Reads(store, Hook("C", "Go", "a0.Count", "T"), [Modifier(_game, ModifierType.Field, "T", "count", Exposure.Private, Exposure.Public, flagged: true)]);

        Reads(lines, "T::get_Count()");
    }
}
