using System.Collections.Immutable;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;

namespace Oxide.Patcher.Docs;

/// <summary>
/// The C# the documentation tests compile and the hooks they put on it. The same project was run through the legacy tool to make <c>Docs/legacy-docs.json</c>.
/// </summary>
internal static class DocsCorpus
{
    public const string AssemblyFile = "Game.dll";

    public const string Source = """
        public class Connection { public string Name; public int Id; }
        public class Player
        {
            public Connection Conn;
            public bool Hurt(int amount, string reason) { int local = amount; return local > 0 && reason != null; }
            public void Disconnect(string reason, Connection connection) { Conn = connection; }
            public static void Reset(int level) { }
            public int Heal(int amount) { return amount + Conn.Id; }
        }
        public class Box<T>
        {
            public void Put(T item, System.Collections.Generic.List<T> all) { }
            public class Slot { public void Fill(int value) { } }
        }
        """;

    /// <summary>
    /// The hooks of <c>legacy-corpus.opj</c>, which the legacy tool turned into <c>legacy-docs.json</c>.
    /// </summary>
    public static ImmutableArray<HookDefinition> Hooks() =>
    [
        Simple("OnPlayerHurt [new]", "Player", Sig("Hurt", "System.Boolean", "System.Int32", "System.String")) with
        {
            Description = "Called when a player is hurt",
            Category = "Player",
            ReturnBehavior = ReturnBehavior.ExitWhenNonNull,
            ArgumentBehavior = ArgumentBehavior.All
        },
        Simple("OnPlayerDisconnected", "Player", Sig("Disconnect", "System.Void", "System.String", "Connection")) with
        {
            Category = "Player",
            ArgumentBehavior = ArgumentBehavior.UseArgumentString,
            ArgumentString = "this, a0, a1.Name"
        },
        Simple("OnLevelReset", "Player", Sig("Reset", "System.Void", "System.Int32")) with { Category = "World", ArgumentBehavior = ArgumentBehavior.JustParams },
        Simple("OnPlayerThis [x]", "Player", Sig("Hurt", "System.Boolean", "System.Int32", "System.String"), "OnPlayerThis") with
        {
            Category = "Player",
            ReturnBehavior = ReturnBehavior.ExitWhenValidType,
            ArgumentBehavior = ArgumentBehavior.JustThis
        },
        Modify("OnPlayerHeal", "Player", Sig("Heal", "System.Int32", "System.Int32"), null,
            Ins("ldstr", OpType.String, "OnPlayerHeal"), Ins("ldarg_0"), Ins("ldarg_1"), Ins("box", OpType.Type, "System.Runtime|System.Int32"), Ins("call", OpType.Method, _callHook2), Ins("pop")),
        Modify("OnPlayerHurtOverride", "Player", Sig("Hurt", "System.Boolean", "System.Int32", "System.String"), "int amount, string reason : bool",
            Ins("ldstr", OpType.String, "OnPlayerHurtOverride"), Ins("ldarg_0"), Ins("call", OpType.Method, _callHook1), Ins("pop")),
        Modify("OnPlayerConn", "Player", Sig("Heal", "System.Int32", "System.Int32"), null,
            Ins("ldstr", OpType.String, "OnPlayerConn"), Ins("ldarg_0"), Ins("ldfld", OpType.Field, "Game|Player|Conn"), Ins("call", OpType.Method, _callHook1), Ins("pop")),
        Simple("OnPlayerLocal", "Player", Sig("Hurt", "System.Boolean", "System.Int32", "System.String")) with
        {
            Category = "Player",
            ArgumentBehavior = ArgumentBehavior.UseArgumentString,
            ArgumentString = "l0, a0"
        },
        Simple("OnBoxPut", "Box`1", Sig("Put", "System.Void", "T", "System.Collections.Generic.List`1<T>")) with { Category = "World", ArgumentBehavior = ArgumentBehavior.JustParams },
        Simple("OnSlotFill", "Box`1/Slot", Sig("Fill", "System.Void", "System.Int32")) with { Category = "World", ArgumentBehavior = ArgumentBehavior.JustThis }
    ];

    /// <summary>
    /// A Simple hook of the corpus assembly.
    /// </summary>
    public static SimpleHook Simple(string name, string type, MethodSignature signature, string? hookName = null) =>
        PatchEngineFixture.Simple(AssemblyFile, type, signature, name) with { HookName = hookName ?? name };

    /// <summary>
    /// A Modify hook of the corpus assembly.
    /// </summary>
    public static ModifyHook Modify(string name, string type, MethodSignature signature, string? argumentOverride, params InstructionData[] instructions) =>
        PatchEngineFixture.Modify(AssemblyFile, type, signature, name, 0, instructions) with { ArgumentOverride = argumentOverride, Category = "Player" };

    /// <summary>
    /// A public method signature.
    /// </summary>
    public static MethodSignature Sig(string method, string returnType, params string[] parameters) => PatchEngineFixture.Signature(method, MethodExposure.Public, returnType, parameters);

    /// <summary>
    /// An instruction.
    /// </summary>
    public static InstructionData Ins(string opCode, OpType opType = OpType.None, object? operand = null) => new(opCode, opType, operand, false);

    private const string _callHook1 = "Oxide.Core|Oxide.Core.Interface|CallHook(System.String,System.Object)";
    private const string _callHook2 = "Oxide.Core|Oxide.Core.Interface|CallHook(System.String,System.Object,System.Object)";
}
