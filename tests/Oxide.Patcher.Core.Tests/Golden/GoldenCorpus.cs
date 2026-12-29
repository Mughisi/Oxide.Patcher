using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;

namespace Oxide.Patcher.Golden;

/// <summary>
/// One corpus project: hooks, modifiers and new fields on <see cref="GoldenCorpus.Source"/>.
/// </summary>
/// <param name="Name">The case name (the theory data).</param>
/// <param name="Hooks">The hooks, in file order.</param>
/// <param name="Modifiers">The modifiers.</param>
/// <param name="Fields">The new fields.</param>
internal sealed record GoldenCase(string Name, IReadOnlyList<HookDefinition> Hooks, IReadOnlyList<ModifierDefinition> Modifiers, IReadOnlyList<NewField> Fields)
{
    public override string ToString() => Name;
}

/// <summary>
/// The corpus of the golden comparison: one C# assembly (<c>Game.dll</c>) and projects that put every hook kind, every return and
/// argument behaviour, every Modify operand type, every modifier kind and new fields on it. Each project is written as a legacy (v1)
/// <c>.opj</c> file, the one input both tools read.
/// </summary>
internal static class GoldenCorpus
{
    public const string AssemblyFile = "Game.dll";

    public const string Source = """
        using System.Collections.Generic;
        public class Connection { public string Name; public int Id; }
        public class Player
        {
            public string name;
            private int health;
            protected float speed;
            private static int count;
            public Connection Conn;
            internal bool hidden;
            public Player(string n) { name = n; health = 100; }
            public void Hurt(float amount, string source) { health -= (int)amount; if (health < 0) { health = 0; } }
            public bool CanLoot(Player other) { return other != null && other.health > 0; }
            public object Use(object item) { try { if (item == null) { return null; } return item.ToString(); } finally { count++; } }
            public int Score(int a, ref int b, out string c) { c = "x"; b++; return a + b; }
            public static void Reset(int level) { count = level; }
            public int Loop(int n) { int s = 0; for (int i = 0; i < n; i++) { s += i; } return s; }
            public string Greet(string who) { string text = "hi " + who; return text; }
            public int Heal(int amount) { health += amount; return health; }
            public void Tick() { speed += 1f; }
            public void Join(string reason, Connection connection) { Conn = connection; count += reason.Length; }
            public int Combat(int damage, Player attacker)
            {
                int dealt = 0;
                for (int i = 0; i < damage; i++)
                {
                    if (attacker == null) { break; }
                    dealt += i % 3 == 0 ? 2 : 1;
                }
                if (dealt > health) { health = 0; return -1; }
                health -= dealt;
                return dealt;
            }
            private static string Describe(Player p) { return p.name + p.health; }
            private void Secret() { hidden = true; }
            private int Armor { get { return health / 2; } }
            public int Level { get; private set; }
            private static float Ratio() { return 0.5f; }
        }
        internal class Hidden
        {
            public void Run() { Value = 1; }
            public int Value;
            private class Inner { }
            internal class Deep { }
        }
        public static class Boot { private static int started; public static void Start() { started++; } }
        public struct Vec { public float x; public float Length() { return x * 2; } }
        public class Box<T>
        {
            public T Value;
            public T Get(int i) { return Value; }
            public void Put(T item, List<T> all) { all.Add(item); }
            public class Slot { public void Fill(int value) { } }
        }
        """;

    private const string _callHook1 = "Oxide.Core|Oxide.Core.Interface|CallHook(System.String,System.Object)";
    private const string _callHook2 = "Oxide.Core|Oxide.Core.Interface|CallHook(System.String,System.Object,System.Object)";

    /// <summary>
    /// The cases of <c>Corpus_projects_patch_to_the_same_IL_with_legacy_and_new_engine</c>.
    /// </summary>
    public static IEnumerable<GoldenCase> Cases()
    {
        yield return new GoldenCase("simple", SimpleHooks(), [], []);
        yield return new GoldenCase("modify", ModifyHooks(), [], []);
        yield return new GoldenCase("init-oxide", [Init("InitOxide", "Boot", Sig("Start", MethodExposure.Public))], [], []);
        yield return new GoldenCase("modifiers-and-fields", [FieldOperandHook()], Modifiers(), Fields());
    }

    /// <summary>
    /// Five Simple and Modify hooks on one method (a loop with a branch and an early return), chained as clones, applied in order on one body.
    /// </summary>
    public static GoldenCase SeveralHooksOnOneMethod()
    {
        var combat = Sig("Combat", MethodExposure.Public, "System.Int32", "System.Int32", "Player");

        return new GoldenCase("several", [
            Simple("OnCombat", "Player", combat, 0) with { ArgumentBehavior = ArgumentBehavior.All, ReturnBehavior = ReturnBehavior.ExitWhenValidType },
            Simple("OnCombatLoop", "Player", combat, 20, baseHook: "OnCombat") with { ArgumentBehavior = ArgumentBehavior.UseArgumentString, ArgumentString = "this, l0, l1" },
            Modify("PatchCombat", "Player", combat, 30, 0, baseHook: "OnCombatLoop",
                Ins("ldstr", OpType.String, "OnCombatPatch"), Ins("ldarg_0"), Ins("call", OpType.Method, _callHook1), Ins("pop")),
            Simple("OnCombatEnd", "Player", combat, 60, baseHook: "PatchCombat") with { ArgumentBehavior = ArgumentBehavior.JustParams, ReturnBehavior = ReturnBehavior.ExitWhenNonNull },
            Simple("OnCombatLate", "Player", combat, 75, baseHook: "OnCombatEnd") with { ArgumentBehavior = ArgumentBehavior.UseArgumentString, ArgumentString = "a1.name, l0" },
        ], [], []);
    }

    private static List<HookDefinition> SimpleHooks()
    {
        var all = ArgumentBehavior.All;

        return
        [
            Simple("OnPlayerHurt", "Player", Sig("Hurt", MethodExposure.Public, "System.Void", "System.Single", "System.String"), 0) with { ArgumentBehavior = all },
            Simple("CanLootPlayer", "Player", Sig("CanLoot", MethodExposure.Public, "System.Boolean", "Player"), 0) with { ArgumentBehavior = all, ReturnBehavior = ReturnBehavior.ExitWhenValidType },
            Simple("OnPlayerUse", "Player", Sig("Use", MethodExposure.Public, "System.Object", "System.Object"), 2) with { ArgumentBehavior = ArgumentBehavior.JustParams, ReturnBehavior = ReturnBehavior.ExitWhenNonNull },
            Simple("OnScore", "Player", Sig("Score", MethodExposure.Public, "System.Int32", "System.Int32", "System.Int32&", "System.String&"), 0) with { ArgumentBehavior = ArgumentBehavior.JustParams },
            Simple("OnLevelReset", "Player", Sig("Reset", MethodExposure.Public, "System.Void", "System.Int32"), 0) with { ArgumentBehavior = ArgumentBehavior.JustParams },
            Simple("OnLoop", "Player", Sig("Loop", MethodExposure.Public, "System.Int32", "System.Int32"), 4) with { ArgumentBehavior = ArgumentBehavior.UseArgumentString, ArgumentString = "this, a0, l0" },
            Simple("OnGreet", "Player", Sig("Greet", MethodExposure.Public, "System.String", "System.String"), 6) with
            {
                ArgumentBehavior = ArgumentBehavior.UseArgumentString, ArgumentString = "this.name, a0, l0 => l0", ReturnBehavior = ReturnBehavior.UseArgumentString,
            },
            Simple("OnHeal", "Player", Sig("Heal", MethodExposure.Public, "System.Int32", "System.Int32"), 0) with { ArgumentBehavior = ArgumentBehavior.JustThis, ReturnBehavior = ReturnBehavior.ExitWhenValidType },
            Simple("OnJoin", "Player", Sig("Join", MethodExposure.Public, "System.Void", "System.String", "Connection"), 0) with { ArgumentBehavior = ArgumentBehavior.UseArgumentString, ArgumentString = "this, a0, a1.Name" },
            Simple("OnTick", "Player", Sig("Tick", MethodExposure.Public), 0) with { Deprecation = new Deprecation("OnTickNew", new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Unspecified)) },
            Simple("OnVecLength", "Vec", Sig("Length", MethodExposure.Public, "System.Single"), 0) with { ArgumentBehavior = all },
            Simple("OnBoxGet", "Box`1", Sig("Get", MethodExposure.Public, "T", "System.Int32"), 0) with { ArgumentBehavior = all, ReturnBehavior = ReturnBehavior.ExitWhenValidType },
            Simple("OnBoxPut", "Box`1", Sig("Put", MethodExposure.Public, "System.Void", "T", "System.Collections.Generic.List`1<T>"), 0) with { ArgumentBehavior = ArgumentBehavior.JustParams },
            Simple("OnSlotFill", "Box`1/Slot", Sig("Fill", MethodExposure.Public, "System.Void", "System.Int32"), 0) with { ArgumentBehavior = ArgumentBehavior.JustThis },
            Simple("OnHiddenRun", "Hidden", Sig("Run", MethodExposure.Public), 0),
        ];
    }

    private static List<HookDefinition> ModifyHooks()
    {
        var tick = Sig("Tick", MethodExposure.Public);
        var loop = Sig("Loop", MethodExposure.Public, "System.Int32", "System.Int32");
        var heal = Sig("Heal", MethodExposure.Public, "System.Int32", "System.Int32");

        return
        [
            Modify("PatchTickNumbers", "Player", tick, 0, 0, null,
                // The legacy editor stores the operands of the number kinds as the text typed in (ModifyForm.UpdateInstruction); one is a JSON number.
                Ins("ldarg_0"), Ins("ldc_r4", OpType.Single, "2.5"), Ins("stfld", OpType.Field, "Game|Player|speed"),
                Ins("ldc_i4_s", OpType.SByte, "-5"), Ins("pop"),
                Ins("ldc_i4", OpType.Int32, 1000L), Ins("pop"),
                Ins("ldc_i8", OpType.Int64, "9000000000"), Ins("pop"),
                Ins("ldc_r8", OpType.Double, "1.25"), Ins("pop"),
                Ins("ldstr", OpType.VerbatimString, "a\\tb"), Ins("pop"),
                Ins("ldstr", OpType.String, "OnTick"), Ins("ldarg_0"), Ins("call", OpType.Method, _callHook1), Ins("pop")),
            Modify("PatchLoop", "Player", loop, 2, 0, null,
                Ins("ldloc_s", OpType.Variable, 0L), Ins("pop"),
                Ins("ldarg_s", OpType.Parameter, 0L), Ins("box", OpType.Type, "System.Runtime|System.Int32"), Ins("pop"),
                Ins("br_s", OpType.Instruction, 7L, referencesNew: true), Ins("nop"), Ins("nop"),
                Ins("ldarg_0"), Ins("ldfld", OpType.Field, "Game|Player|name"), Ins("stloc_s", OpType.VariableIndex, 2L),
                Ins("ldarg_0"), Ins("ldfld", OpType.Field, "Game|Player|Conn"), Ins("brfalse", OpType.Instruction, 0L)),
            Modify("PatchHeal", "Player", heal, 1, 4, null,
                Ins("ldarg_0"), Ins("call", OpType.Method, "Game|Player|Describe(Game|Player)"), Ins("pop"),
                Ins("ldarg_0"), Ins("ldarg_0"), Ins("ldfld", OpType.Field, "Game|Player|health"), Ins("ldarg_1")),
            Modify("PatchHealCall", "Player", heal, 0, 0, null,
                Ins("ldstr", OpType.String, "OnHealCall"), Ins("ldarg_0"), Ins("ldarg_1"), Ins("box", OpType.Type, "System.Runtime|System.Int32"), Ins("call", OpType.Method, _callHook2), Ins("pop")),
        ];
    }

    /// <summary>
    /// A Modify hook whose operand is a field the project adds (the engine adds fields before any hook).
    /// </summary>
    private static ModifyHook FieldOperandHook() =>
        Modify("PatchUsesNewField", "Player", Sig("Tick", MethodExposure.Public), 0, 0, null,
            Ins("ldarg_0"), Ins("ldc_i4_7"), Ins("stfld", OpType.Field, "Game|Player|extraCount"),
            Ins("ldarg_0"), Ins("ldnull"), Ins("stfld", OpType.Field, "Game|Player|lastConnection"));

    private static List<ModifierDefinition> Modifiers() =>
    [
        Modifier(ModifierType.Field, "Player", "health", "System.Int32 Player::health", [Exposure.Private], [Exposure.Public]),
        Modifier(ModifierType.Field, "Player", "count", "System.Int32 Player::count", [Exposure.Private], [Exposure.Public, Exposure.Static]),
        Modifier(ModifierType.Field, "Player", "speed", "System.Single Player::speed", [Exposure.Protected], [Exposure.Public, Exposure.Static]),
        Modifier(ModifierType.Field, "Player", "hidden", "System.Boolean Player::hidden", [Exposure.Internal], [Exposure.Public]),
        Modifier(ModifierType.Method, "Player", "Describe", "System.String", [Exposure.Private], [Exposure.Public, Exposure.Static], "Player"),
        Modifier(ModifierType.Method, "Player", "Secret", "System.Void", [Exposure.Private], [Exposure.Public]),
        Modifier(ModifierType.Method, "Player", "Ratio", "System.Single", [Exposure.Private], [Exposure.Public]),
        Modifier(ModifierType.Property, "Player", "Armor", "System.Int32 Player::Armor()", [Exposure.Private, Exposure.Null], [Exposure.Public]),
        Modifier(ModifierType.Property, "Player", "Level", "System.Int32 Player::Level()", [Exposure.Public, Exposure.Private], [Exposure.Public, Exposure.Public]),
        Modifier(ModifierType.Type, "Hidden", "Hidden", "Hidden", [Exposure.Private], [Exposure.Public]),
        Modifier(ModifierType.Type, "Hidden/Inner", "Inner", "Hidden/Inner", [Exposure.Private], [Exposure.Public]),
        Modifier(ModifierType.Type, "Hidden/Deep", "Deep", "Hidden/Deep", [Exposure.Null], [Exposure.Public]),
    ];

    private static List<NewField> Fields() =>
    [
        new("extraCount", AssemblyFile, "Player", "mscorlib|System.Int32", false, null),
        new("lastConnection", AssemblyFile, "Player", "Game|Connection", false, null),
        new("placeholder", AssemblyFile, "Boot", "mscorlib|System.Object", false, null),
    ];

    private static MethodSignature Sig(string name, MethodExposure exposure, string returnType = "System.Void", params string[] parameters) =>
        new(exposure, returnType, name, [.. parameters]);

    private static SimpleHook Simple(string name, string type, MethodSignature signature, int index, string? baseHook = null) =>
        PatchEngineFixture.Simple(AssemblyFile, type, signature, name, index, baseHook: baseHook) with { Category = "Test" };

    private static ModifyHook Modify(string name, string type, MethodSignature signature, int index, int removeCount, string? baseHook, params InstructionData[] instructions) =>
        PatchEngineFixture.Modify(AssemblyFile, type, signature, name, index, instructions) with { RemoveCount = removeCount, BaseHookName = baseHook, Category = "_Patches" };

    private static InitOxideHook Init(string name, string type, MethodSignature signature) =>
        new(HookId.From(AssemblyFile, type, signature, name), name, name, null, null, AssemblyFile, type, signature, "x", false, null, null, 0, null) { InjectionIndex = 0 };

    private static InstructionData Ins(string opCode, OpType opType = OpType.None, object? operand = null, bool referencesNew = false) => new(opCode, opType, operand, referencesNew);

    private static ModifierDefinition Modifier(ModifierType kind, string typeName, string name, string fullTypeName, Exposure[] from, Exposure[] to, params string[] parameters) =>
        new($"{typeName}::{name}", AssemblyFile, typeName, kind, [.. to], new ModifierSignature([.. from], name, fullTypeName, [.. parameters]), string.Empty, false, null);

    /// <summary>
    /// Writes a case as a legacy (v1) project file, in the shape the legacy tool reads and writes.
    /// </summary>
    /// <param name="golden">The case.</param>
    /// <returns>The UTF-8 JSON.</returns>
    public static byte[] WriteOpj(GoldenCase golden)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteString("Name", "Golden " + golden.Name);
            json.WriteString("TargetDirectory", ".");
            json.WriteStartArray("Manifests");
            json.WriteStartObject();
            json.WriteString("AssemblyName", AssemblyFile);
            json.WriteStartArray("Hooks");
            foreach (var hook in golden.Hooks)
            {
                WriteHook(json, hook);
            }

            json.WriteEndArray();
            json.WriteStartArray("Modifiers");
            foreach (var modifier in golden.Modifiers)
            {
                WriteModifier(json, modifier);
            }

            json.WriteEndArray();
            json.WriteStartArray("Fields");
            foreach (var field in golden.Fields)
            {
                json.WriteStartObject();
                json.WriteString("Name", field.Name);
                json.WriteString("AssemblyName", field.AssemblyName);
                json.WriteString("TypeName", field.TypeName);
                json.WriteString("FieldType", field.FieldType);
                json.WriteBoolean("Flagged", field.Flagged);
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteEndObject();
        }

        return buffer.ToArray();
    }

    private static void WriteHook(Utf8JsonWriter json, HookDefinition hook)
    {
        var type = hook switch
        {
            SimpleHook => "Simple",
            ModifyHook => "Modify",
            InitOxideHook => "InitOxide",
            _ => throw new ArgumentException("unknown hook kind " + hook.GetType().Name, nameof(hook)),
        };
        json.WriteStartObject();
        json.WriteString("Type", type);
        json.WriteStartObject("Hook");
        json.WriteString("Name", hook.Name);
        json.WriteString("HookName", hook.HookName);
        json.WriteString("AssemblyName", hook.AssemblyName);
        json.WriteString("TypeName", hook.TypeName);
        json.WriteBoolean("Flagged", hook.Flagged);
        json.WriteStartObject("Signature");
        json.WriteNumber("Exposure", (int)hook.Signature.Exposure);
        json.WriteString("Name", hook.Signature.Name);
        json.WriteString("ReturnType", hook.Signature.ReturnType);
        json.WriteStartArray("Parameters");
        foreach (var parameter in hook.Signature.Parameters)
        {
            json.WriteStringValue(parameter);
        }

        json.WriteEndArray();
        json.WriteEndObject();
        json.WriteString("MSILHash", hook.MsilHash);
        if (hook.BaseHookName is not null)
        {
            json.WriteString("BaseHookName", hook.BaseHookName);
        }

        if (hook.Category is not null)
        {
            json.WriteString("HookCategory", hook.Category);
        }

        switch (hook)
        {
            case SimpleHook simple:
                json.WriteNumber("InjectionIndex", simple.InjectionIndex);
                json.WriteNumber("ReturnBehavior", (int)simple.ReturnBehavior);
                json.WriteNumber("ArgumentBehavior", (int)simple.ArgumentBehavior);
                if (simple.ArgumentString is not null)
                {
                    json.WriteString("ArgumentString", simple.ArgumentString);
                }

                if (simple.Deprecation is { } deprecation)
                {
                    json.WriteStartObject("Deprecation");
                    json.WriteString("ReplacementHook", deprecation.ReplacementHook);
                    json.WriteString("RemovalDate", deprecation.RemovalDate.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture));
                    json.WriteEndObject();
                }

                break;
            case ModifyHook modify:
                json.WriteNumber("InjectionIndex", modify.InjectionIndex);
                json.WriteNumber("RemoveCount", modify.RemoveCount);
                json.WriteStartArray("Instructions");
                foreach (var instruction in modify.Instructions)
                {
                    json.WriteStartObject();
                    json.WriteString("OpCode", instruction.OpCode);
                    json.WriteString("OpType", instruction.OpType.ToString());
                    json.WritePropertyName("Operand");
                    JsonSerializer.Serialize(json, instruction.Operand, instruction.Operand?.GetType() ?? typeof(object), GoldenJson.Options);
                    if (instruction.ReferencesNewInstruction)
                    {
                        json.WriteBoolean("ReferencesNewInstruction", true);
                    }

                    json.WriteEndObject();
                }

                json.WriteEndArray();
                break;
            case InitOxideHook init:
                json.WriteNumber("InjectionIndex", init.InjectionIndex);
                break;
        }

        json.WriteEndObject();
        json.WriteEndObject();
    }

    private static void WriteModifier(Utf8JsonWriter json, ModifierDefinition modifier)
    {
        json.WriteStartObject();
        json.WriteString("Name", modifier.Name);
        json.WriteString("AssemblyName", modifier.AssemblyName);
        json.WriteString("TypeName", modifier.TypeName);
        json.WriteNumber("Type", (int)modifier.Type);
        json.WriteStartArray("TargetExposure");
        foreach (var exposure in modifier.TargetExposure)
        {
            json.WriteNumberValue((int)exposure);
        }

        json.WriteEndArray();
        json.WriteBoolean("Flagged", modifier.Flagged);
        json.WriteStartObject("Signature");
        json.WriteStartArray("Exposure");
        foreach (var exposure in modifier.Signature.Exposure)
        {
            json.WriteNumberValue((int)exposure);
        }

        json.WriteEndArray();
        json.WriteString("Name", modifier.Signature.Name);
        json.WriteString("FullTypeName", modifier.Signature.FullTypeName);
        json.WriteStartArray("Parameters");
        foreach (var parameter in modifier.Signature.Parameters)
        {
            json.WriteStringValue(parameter);
        }

        json.WriteEndArray();
        json.WriteEndObject();
        json.WriteString("MSILHash", modifier.MsilHash);
        json.WriteEndObject();
    }

    /// <summary>
    /// The reference assemblies the corpus is compiled against; copied into each corpus folder so both tools resolve the same files.
    /// </summary>
    /// <returns>The folder.</returns>
    public static string ReferenceDirectory() =>
        typeof(GoldenCorpus).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == "CorpusReferenceDirectory").Value!;

    /// <summary>
    /// Writes the corpus folder: <c>Game.dll</c>, the stand-in Oxide.Core and the reference assemblies.
    /// </summary>
    /// <param name="folder">The empty folder.</param>
    /// <returns>The path of the stand-in <c>Oxide.Core.dll</c>.</returns>
    public static string WriteFolder(string folder)
    {
        Directory.CreateDirectory(folder);
        foreach (var file in Directory.EnumerateFiles(ReferenceDirectory(), "*.dll"))
        {
            File.Copy(file, Path.Combine(folder, Path.GetFileName(file)));
        }

        var oxideCore = FakeOxideCore.Build();
        File.WriteAllBytes(Path.Combine(folder, "Oxide.Core.dll"), oxideCore);
        File.WriteAllBytes(Path.Combine(folder, AssemblyFile), CorpusCompiler.Compile(Source, "Game"));

        return Path.Combine(folder, "Oxide.Core.dll");
    }
}

/// <summary>
/// JSON options for operands.
/// </summary>
internal static class GoldenJson
{
    public static readonly JsonSerializerOptions Options = new();
}
