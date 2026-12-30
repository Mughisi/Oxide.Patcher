using System.Collections.Immutable;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Serialization;

/// <summary>
/// Layers used by the v2 format, layer store and project file tests. Everything here is in canonical (writer) order.
/// </summary>
internal static class OpjSamples
{
    public static readonly MethodSignature HurtSignature =
        new(MethodExposure.Public, "System.Void", "Hurt", ["System.Single", "System.String"]);

    public static readonly MethodSignature RunSignature =
        new(MethodExposure.Private, "System.Boolean", "Run", []);

    public static SimpleHook Simple(string name = "OnPlayerHurt", int order = 0, int index = 12) =>
        new(HookId.From("Assembly-CSharp.dll", "BasePlayer", HurtSignature, name), name, "OnPlayerHurt", "Called when hurt", "Player",
            "Assembly-CSharp.dll", "BasePlayer", HurtSignature, "hash1=", false, null, null, order, null)
        {
            InjectionIndex = index,
            ReturnBehavior = ReturnBehavior.ExitWhenValidType,
            ArgumentBehavior = ArgumentBehavior.All
        };

    public static ModifyHook Modify(string? argumentOverride = null) =>
        new(HookId.From("Assembly-CSharp.dll", "BasePlayer", HurtSignature, "PatchHurt"), "PatchHurt", "PatchHurt", null, "_Patches",
            "Assembly-CSharp.dll", "BasePlayer", HurtSignature, "hash2=", true, "Body changed", "OnPlayerHurt", 1, "fp-1")
        {
            InjectionIndex = 3,
            IndexBase = IndexBase.Original,
            RemoveCount = 1,
            ArgumentOverride = argumentOverride,
            Instructions =
            [
                new InstructionData("ldarg_0", OpType.None, null, false),
                new InstructionData("callvirt", OpType.Method, "System|System.Net.Sockets.Socket|Close", false),
                new InstructionData("br_s", OpType.Instruction, 3L, true),
                new InstructionData("ldc_i8", OpType.Int64, 9000000000L, false)
            ]
        };

    public static CSharpHook CSharp(string name = "OnPlayerHurtSnippet") =>
        new(HookId.From("Assembly-CSharp.dll", "BasePlayer", HurtSignature, name), name, "OnPlayerHurt", null, "Player",
            "Assembly-CSharp.dll", "BasePlayer", HurtSignature, "hash4=", false, null, null, 3, "fp-2")
        {
            InjectionIndex = 7,
            Mode = CSharpHookMode.Replace,
            ReplaceCount = 4,
            Source =
            [
                "if (Interface.CallHook(\"OnPlayerHurt\", this, amount) != null)",
                "{",
                "    return;",
                "}",
                ""
            ],
            Usings = ["Oxide.Core", "UnityEngine"],
            Locals = [new SnippetLocal("amount", 2, "System.Single"), new SnippetLocal("source", 0, "System.String", "source")]
        };

    public static InitOxideHook Init() =>
        new(HookId.From("Assembly-CSharp.dll", "Bootstrap/Nested", RunSignature, "InitOxide"), "InitOxide", "InitOxide", null, null,
            "Assembly-CSharp.dll", "Bootstrap/Nested", RunSignature, "hash3=", false, null, null, 0, null)
        {
            InjectionIndex = 0
        };

    public static ModifierDefinition Modifier(string name = "BasePlayer::health") =>
        new(name, "Assembly-CSharp.dll", "BasePlayer", ModifierType.Field, [Exposure.Public],
            new ModifierSignature([Exposure.Private, Exposure.Static], "health", "System.Single BasePlayer::health", []),
            "mh=", false, null);

    public static NewField Field() =>
        new("IPlayer", "Assembly-CSharp.dll", "BasePlayer", "Oxide.Core|Oxide.Core.Libraries.Covalence.IPlayer", false, null);

    /// <summary>
    /// A layer with Simple, Modify and Initialize Oxide hooks, a deprecated hook, a modifier and a new field; two assemblies.
    /// </summary>
    public static Layer Layer(string? argumentOverride = null) =>
        new("main", LayerRole.Base, false, "build-1234",
        [
            new Manifest(
                "Assembly-CSharp.dll",
                [
                    Simple(),
                    Modify(argumentOverride),
                    Simple("OnPlayerHurtLater", order: 2, index: 40) with
                    {
                        Deprecation = new Deprecation("OnEntityTakeDamage", new DateTime(2027, 3, 1, 12, 30, 15, DateTimeKind.Utc)),
                        Disabled = true
                    },
                    Init()
                ],
                [Modifier()],
                [Field()]),
            new Manifest("Rust.Data.dll", [], [], [])
        ]);

    /// <summary>
    /// The same layer with every array (and the hooks of each manifest) in a different order.
    /// </summary>
    public static Layer Shuffled(Layer layer) =>
        layer with
        {
            Manifests =
            [
                .. layer.Manifests.Reverse().Select(static m => m with
                {
                    Hooks = [.. m.Hooks.Reverse()],
                    Modifiers = [.. m.Modifiers.Reverse()],
                    Fields = [.. m.Fields.Reverse()]
                })
            ]
        };


    public const string V1Fixture = """
        {
          "Name": "Rust",
          "TargetDirectory": "D:\\Servers\\Rust\\Managed",
          "Manifests": [
            {
              "AssemblyName": "Assembly-CSharp.dll",
              "Hooks": [
                { "Type": "Simple", "Hook": { "InjectionIndex": 12, "ReturnBehavior": 1, "ArgumentBehavior": 3, "ArgumentString": "p0, 1", "Name": "OnThing", "HookName": "OnThingHappened", "HookDescription": "Called\nwhen a thing happens", "AssemblyName": "Assembly-CSharp.dll", "TypeName": "Outer/Inner", "Flagged": true, "FlagReason": "Body changed", "Signature": { "Exposure": 2, "Name": "DoThing", "ReturnType": "System.Boolean", "Parameters": [ "System.Int32", "System.String" ] }, "MSILHash": "abc=", "BaseHookName": null, "HookCategory": "Player", "Deprecation": { "ReplacementHook": "OnOther", "RemovalDate": "2027-03-01T00:00:00" } } },
                { "Type": "Simple", "Hook": { "InjectionIndex": 14, "Name": "OnThingClone", "HookName": "OnThingHappened", "AssemblyName": "Assembly-CSharp.dll", "TypeName": "Outer/Inner", "Signature": { "Exposure": 2, "Name": "DoThing", "ReturnType": "System.Boolean", "Parameters": [ "System.Int32", "System.String" ] }, "MSILHash": "abc=", "BaseHookName": "OnThing", "HookCategory": "Player" } },
                { "Type": "Modify", "Hook": { "InjectionIndex": 2, "RemoveCount": 1, "ArgumentOverride": "a\nb", "Instructions": [ { "OpCode": "ldarg_0", "OpType": "None", "Operand": null }, { "OpCode": "callvirt", "OpType": "Method", "Operand": "System|X|Close" }, { "OpCode": "br_s", "OpType": "Instruction", "Operand": 3, "ReferencesNewInstruction": true } ], "Name": "Patch", "HookName": "Patch", "AssemblyName": "Assembly-CSharp.dll", "TypeName": "Boot", "Signature": { "Exposure": 0, "Name": "Start", "ReturnType": "System.Void", "Parameters": [] }, "MSILHash": "m=", "HookCategory": "_Patches" } },
                { "Type": "InitOxide", "Hook": { "InjectionIndex": 0, "Name": "Init", "HookName": "Init", "AssemblyName": "Assembly-CSharp.dll", "TypeName": "Boot", "Signature": { "Exposure": 0, "Name": "Awake", "ReturnType": "System.Void", "Parameters": [] }, "MSILHash": "i=" } }
              ],
              "Modifiers": [
                { "Name": "CodeLock::wrongCodes", "AssemblyName": "Assembly-CSharp.dll", "TypeName": "CodeLock", "Type": 0, "TargetExposure": [ 2 ], "Signature": { "Exposure": [ 0, 4 ], "Name": "wrongCodes", "FullTypeName": "System.Int32 CodeLock::wrongCodes", "Parameters": [] }, "MSILHash": "", "Flagged": false }
              ],
              "Fields": [
                { "Name": "IPlayer", "AssemblyName": "Assembly-CSharp.dll", "TypeName": "BasePlayer", "FieldType": "Oxide.Core|IPlayer" }
              ]
            }
          ]
        }
        """;

    public static ImmutableArray<T> Arr<T>(params T[] items) => [.. items];
}
