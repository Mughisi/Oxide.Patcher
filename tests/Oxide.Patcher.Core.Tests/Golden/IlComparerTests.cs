using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Corpus;
using Xunit;

namespace Oxide.Patcher.Golden;

/// <summary>
/// The golden comparer must see every kind of change it claims to compare (runs everywhere; no legacy tool needed).
/// </summary>
public sealed class IlComparerTests
{
    private static readonly Lazy<byte[]> _game = new(() => CorpusCompiler.Compile(GoldenCorpus.Source, "Game"));

    private static AssemblyDefinition Load() => AssemblyDefinition.ReadAssembly(new MemoryStream(_game.Value));

    private static MethodDefinition Method(AssemblyDefinition assembly, string type, string name) =>
        assembly.MainModule.GetType(type).Methods.Single(m => m.Name == name);

    /// <summary>
    /// Writes and reads back an assembly, as the tools' outputs are compared.
    /// </summary>
    private static AssemblyDefinition RoundTrip(AssemblyDefinition assembly)
    {
        using var stream = new MemoryStream();
        assembly.Write(stream);

        return AssemblyDefinition.ReadAssembly(new MemoryStream(stream.ToArray()));
    }

    [Fact]
    public void Identical_assemblies_have_no_differences_and_every_member_is_compared()
    {
        using var left = Load();
        using var right = RoundTrip(Load());

        var comparison = IlComparer.CompareAssemblies(left, right);

        Assert.Empty(comparison.Diffs);
        Assert.Equal(left.MainModule.GetTypes().Count(), comparison.Members['T']);
        Assert.Equal(left.MainModule.GetTypes().Sum(t => t.Methods.Count), comparison.Members['M']);
        Assert.Equal(left.MainModule.GetTypes().Sum(t => t.Fields.Count), comparison.Members['F']);
        Assert.Equal(left.MainModule.GetTypes().Sum(t => t.Methods.Count(m => m.HasBody)), comparison.MethodBodies);
    }

    [Fact]
    public void Each_kind_of_change_is_reported_on_its_member_and_aspect()
    {
        using var left = Load();
        using var changed = Load();
        var module = changed.MainModule;

        // An opcode, a branch target, a handler boundary, a new local.
        var heal = Method(changed, "Player", "Heal").Body;
        heal.Instructions.Single(i => i.OpCode == OpCodes.Add).OpCode = OpCodes.Sub;
        var loop = Method(changed, "Player", "Loop").Body;
        var branch = loop.Instructions.First(i => i.OpCode.FlowControl == FlowControl.Branch);
        branch.Operand = loop.Instructions[0];
        var use = Method(changed, "Player", "Use").Body;
        use.ExceptionHandlers[0].TryStart = use.ExceptionHandlers[0].TryStart.Next;
        Method(changed, "Player", "Tick").Body.Variables.Add(new VariableDefinition(module.TypeSystem.Int32));
        // Flags: a field's access, a method's calling convention, a type's visibility.
        module.GetType("Player").Fields.Single(f => f.Name == "health").Attributes = FieldAttributes.Public;
        Method(changed, "Player", "Secret").HasThis = false;
        module.GetType("Hidden").Attributes |= TypeAttributes.Public;
        // A reference, a custom attribute, a new field.
        module.AssemblyReferences.Add(new AssemblyNameReference("Extra", new Version(1, 0)));
        var obsolete = module.ImportReference(typeof(ObsoleteAttribute).GetConstructor(Type.EmptyTypes));
        module.GetType("Boot").CustomAttributes.Add(new CustomAttribute(obsolete));
        module.GetType("Boot").Fields.Add(new FieldDefinition("added", FieldAttributes.Public, module.TypeSystem.Object));
        using var right = RoundTrip(changed);

        var diffs = IlComparer.Compare(left, right).Select(d => $"{d.Member} {d.Aspect}").Order(StringComparer.Ordinal);

        Assert.Equal(
        [
            "A:Game references",
            "F:System.Int32 Player::health attributes",
            "F:System.Object Boot::added missing",
            "M:System.Int32 Player::Heal(System.Int32) body",
            "M:System.Int32 Player::Loop(System.Int32) body",
            "M:System.Object Player::Use(System.Object) body",
            "M:System.Void Player::Secret() callingconvention",
            "M:System.Void Player::Tick() body",
            "T:Boot custom",
            "T:Boot order",
            "T:Hidden attributes",
        ], diffs);
    }

    [Fact]
    public void A_scope_naming_the_assembly_itself_through_a_reference_is_the_module_and_is_counted()
    {
        using var left = Load();
        using var changed = Load();
        var module = changed.MainModule;
        var self = new AssemblyNameReference(changed.Name.Name, changed.Name.Version);
        module.AssemblyReferences.Add(self);
        // A call to the assembly's own method through a reference whose scope is the self reference, as the legacy tool imported it.
        var player = new TypeReference(string.Empty, "Player", module, self);
        var reference = new MethodReference("Describe", module.TypeSystem.String, player) { HasThis = false };
        reference.Parameters.Add(new ParameterDefinition(player));
        CallFirst(Method(changed, "Player", "Heal").Body, reference);
        CallFirst(Method(left, "Player", "Heal").Body, Method(left, "Player", "Describe"));
        using var legacy = RoundTrip(changed);
        using var current = RoundTrip(left);

        var comparison = IlComparer.CompareAssemblies(legacy, current);

        Assert.Empty(comparison.Diffs);
        Assert.Contains(legacy.MainModule.AssemblyReferences, r => r.Name == "Game");
        Assert.True(comparison.LegacySelfScopes >= 2, $"legacy self scopes {comparison.LegacySelfScopes}");
        Assert.Equal(0, comparison.NewSelfScopes);
    }

    [Fact]
    public void Two_methods_with_the_same_full_name_are_both_compared()
    {
        using var left = Load();
        using var changed = Load();
        AddTwins(left.MainModule, changeFirst: false);
        AddTwins(changed.MainModule, changeFirst: true);
        using var right = RoundTrip(changed);
        using var legacy = RoundTrip(left);

        var comparison = IlComparer.CompareAssemblies(legacy, right);

        Assert.Equal(["M:System.Void Boot::Twin() body"], comparison.Diffs.Select(d => $"{d.Member} {d.Aspect}"));
        Assert.Equal(legacy.MainModule.GetTypes().Sum(t => t.Methods.Count), comparison.Members['M']);
    }

    /// <summary>
    /// Two static <c>void Twin()</c> methods on <c>Boot</c> (valid metadata, not expressible in C#); the first one's body changed when asked.
    /// </summary>
    private static void AddTwins(ModuleDefinition module, bool changeFirst)
    {
        var boot = module.GetType("Boot");
        for (var i = 0; i < 2; i++)
        {
            var twin = new MethodDefinition("Twin", MethodAttributes.Public | MethodAttributes.Static, module.TypeSystem.Void);
            var il = twin.Body.GetILProcessor();
            if (i == 0 && changeFirst)
            {
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Pop);
            }

            il.Emit(OpCodes.Ret);
            boot.Methods.Add(twin);
        }
    }

    public static TheoryData<string> Mutations() =>
    [
        "operand value", "opcode", "call target", "operand scope", "local type", "handler kind", "handler range", "catch type", "max stack", "init locals",
        "method attributes", "return type", "parameter type", "parameter name", "field constant", "field type", "base type", "interface removed",
        "generic parameter", "property accessor", "event accessors", "resource added", "custom attribute removed",
    ];

    /// <summary>
    /// One change of each kind the comparer claims to compare, on a small assembly with an interface, a catch, an event and a constant.
    /// </summary>
    [Theory]
    [MemberData(nameof(Mutations))]
    public void Each_mutation_is_reported_exactly(string mutation)
    {
        using var left = AssemblyDefinition.ReadAssembly(new MemoryStream(_mutable.Value));
        var changed = AssemblyDefinition.ReadAssembly(new MemoryStream(_mutable.Value));
        var (roundTrip, expected) = Mutate(mutation, changed.MainModule);
        using var right = roundTrip ? RoundTrip(changed) : changed;
        if (roundTrip)
        {
            changed.Dispose();
        }

        var diffs = IlComparer.Compare(left, right).Select(d => $"{d.Member} {d.Aspect}").Order(StringComparer.Ordinal);

        Assert.Equal(expected.Order(StringComparer.Ordinal), diffs);
    }

    private const string _mutableSource = """
        using System;
        public interface IThing { void Do(); }
        public class Base { }
        public class Thing : Base, IThing
        {
            public const int Limit = 5;
            public int value;
            public event EventHandler Changed;
            public int Prop { get { return value; } set { this.value = value; } }
            public void Do() { value = 1; }
            public int Calc(int a, string b) { int x = a + 1; return x + b.Length; }
            public void Guard() { try { Do(); } catch (InvalidOperationException) { value = 2; } }
            public void Fin() { try { Do(); } finally { value = 3; } }
            public void Fire() { Changed?.Invoke(this, EventArgs.Empty); }
            public T Pick<T>(T a) where T : class { return a; }
            [Obsolete("old")] public string Name() { return "n"; }
        }
        """;

    private static readonly Lazy<byte[]> _mutable = new(() => CorpusCompiler.Compile(_mutableSource, "Mutable"));

    private const string _calc = "M:System.Int32 Thing::Calc(System.Int32,System.String)";

    /// <summary>
    /// Applies one mutation; returns whether the result is written and read back first, and the differences expected.
    /// </summary>
    private static (bool RoundTrip, string[] Expected) Mutate(string mutation, ModuleDefinition module)
    {
        var thing = module.GetType("Thing");
        MethodDefinition Get(string name) => thing.Methods.Single(m => m.Name == name);
        var calc = Get("Calc").Body;
        switch (mutation)
        {
            case "operand value":
                Get("Name").Body.Instructions.Single(i => i.OpCode == OpCodes.Ldstr).Operand = "m";

                return (true, ["M:System.String Thing::Name() body"]);
            case "opcode":
                calc.Instructions.First(i => i.OpCode == OpCodes.Add).OpCode = OpCodes.Sub;

                return (true, [_calc + " body"]);
            case "call target":
                Get("Guard").Body.Instructions.Single(i => i.Operand is MethodReference { Name: "Do" }).Operand = Get("Fin");

                return (true, ["M:System.Void Thing::Guard() body"]);
            case "operand scope":
                {
                    // String::get_Length from another assembly: the body names the scope; the new reference is listed.
                    var otherCore = new AssemblyNameReference("OtherCore", new Version(1, 0));
                    module.AssemblyReferences.Add(otherCore);
                    var other = new TypeReference("System", "String", module, otherCore);
                    calc.Instructions.Single(i => i.Operand is MethodReference { Name: "get_Length" }).Operand =
                        new MethodReference("get_Length", module.TypeSystem.Int32, other) { HasThis = true };

                    return (true, [_calc + " body", "A:Mutable references"]);
                }
            case "local type":
                calc.Variables[0].VariableType = module.TypeSystem.Int64;

                return (true, [_calc + " body"]);
            case "handler kind":
                Get("Fin").Body.ExceptionHandlers.Single().HandlerType = ExceptionHandlerType.Fault;

                return (true, ["M:System.Void Thing::Fin() body"]);
            case "handler range":
                {
                    var handler = Get("Fin").Body.ExceptionHandlers.Single();
                    handler.TryStart = handler.TryStart.Next;

                    return (true, ["M:System.Void Thing::Fin() body"]);
                }
            case "catch type":
                {
                    var handler = Get("Guard").Body.ExceptionHandlers.Single();
                    handler.CatchType = new TypeReference("System", "ArgumentException", module, handler.CatchType.Scope);

                    return (true, ["M:System.Void Thing::Guard() body"]);
                }
            case "max stack":
                // Cecil computes the max stack when it writes; compared as loaded.
                calc.MaxStackSize += 3;

                return (false, [_calc + " body"]);
            case "init locals":
                calc.InitLocals = !calc.InitLocals;

                return (true, [_calc + " body"]);
            case "method attributes":
                Get("Do").Attributes ^= MethodAttributes.HideBySig;

                return (true, ["M:System.Void Thing::Do() attributes"]);
            case "return type":
                // The signature is part of the key: the method is missing on each side, and the type's member order changes.
                Get("Name").ReturnType = module.TypeSystem.Object;

                return (true, ["M:System.String Thing::Name() missing", "M:System.Object Thing::Name() missing", "T:Thing order"]);
            case "parameter type":
                Get("Calc").Parameters[1].ParameterType = module.TypeSystem.Object;

                return (true, [_calc + " missing", "M:System.Int32 Thing::Calc(System.Int32,System.Object) missing", "T:Thing order"]);
            case "parameter name":
                Get("Calc").Parameters[0].Name = "z";

                return (true, [_calc + " parameters"]);
            case "field constant":
                thing.Fields.Single(f => f.Name == "Limit").Constant = 6;

                return (true, ["F:System.Int32 Thing::Limit constant"]);
            case "field type":
                thing.Fields.Single(f => f.Name == "Limit").FieldType = module.TypeSystem.Int64;

                return (true, ["F:System.Int32 Thing::Limit missing", "F:System.Int64 Thing::Limit missing"]);
            case "base type":
                thing.BaseType = module.TypeSystem.Object;

                return (true, ["T:Thing base"]);
            case "interface removed":
                thing.Interfaces.Clear();

                return (true, ["T:Thing interfaces"]);
            case "generic parameter":
                Get("Pick").GenericParameters[0].Attributes = GenericParameterAttributes.NonVariant;

                return (true, ["M:T Thing::Pick(T) generic"]);
            case "property accessor":
                {
                    // The setter loses its semantics too. (Cecil loads the accessors on the first get; a set before it would be undone.)
                    var property = thing.Properties.Single();
                    Assert.NotNull(property.SetMethod);
                    property.SetMethod = null;

                    return (true, ["P:System.Int32 Thing::Prop() accessors", "M:System.Void Thing::set_Prop(System.Int32) attributes"]);
                }
            case "event accessors":
                {
                    var changed = thing.Events.Single();
                    (changed.AddMethod, changed.RemoveMethod) = (changed.RemoveMethod, changed.AddMethod);

                    return (true,
                    [
                        "E:System.EventHandler Thing::Changed accessors", "M:System.Void Thing::add_Changed(System.EventHandler) attributes",
                    "M:System.Void Thing::remove_Changed(System.EventHandler) attributes",
                ]);
                }
            case "resource added":
                module.Resources.Add(new EmbeddedResource("extra.bin", ManifestResourceAttributes.Public, [1, 2, 3]));

                return (true, ["A:Mutable resources"]);
            case "custom attribute removed":
                Get("Name").CustomAttributes.Clear();

                return (true, ["M:System.String Thing::Name() custom"]);
            default:
                throw new ArgumentOutOfRangeException(nameof(mutation), mutation, null);
        }
    }

    /// <summary>
    /// Puts <c>ldnull; call method; pop</c> in front of a body.
    /// </summary>
    private static void CallFirst(MethodBody body, MethodReference method)
    {
        var il = body.GetILProcessor();
        var first = body.Instructions[0];
        il.InsertBefore(first, Instruction.Create(OpCodes.Ldnull));
        il.InsertBefore(first, Instruction.Create(OpCodes.Call, method));
        il.InsertBefore(first, Instruction.Create(OpCodes.Pop));
    }
}
