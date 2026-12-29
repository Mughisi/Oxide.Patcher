using System.Globalization;
using System.Text;
using System.Text.Json;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Serialization.Legacy;
using Oxide.Patcher.Serialization.Projects;
using Xunit;

namespace Oxide.Patcher.Serialization;

public sealed class OpjV1WriterTests : IDisposable
{
    private static readonly byte[] _bom = [0xEF, 0xBB, 0xBF];

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    private static ResolvedProject Merge(Project project) => new LayerMerger().Merge(project);

    private static Project ReadOk(byte[] bytes)
    {
        var (project, diagnostics) = LegacyOpjReader.Read(bytes);
        Assert.Empty(diagnostics);

        return Assert.IsType<Project>(project);
    }

    private static Project Fixture() => ReadOk(Encoding.UTF8.GetBytes(OpjSamples.V1Fixture));

    private static Project OneLayer(params Manifest[] manifests) =>
        new("Mini", @"D:\Servers\Managed", null, [new Layer("legacy", LayerRole.Base, false, null, [.. manifests])]);

    private static Manifest ManifestOf(string assembly, params HookDefinition[] hooks) => new(assembly, [.. hooks], [], []);

    [Fact]
    public void Writes_a_project_the_legacy_reader_reads_back_equal()
    {
        var original = Fixture();

        var bytes = OpjV1Writer.Write(Merge(original));
        var again = ReadOk(bytes);

        Assert.Equal(original, again);
        Assert.Equal(bytes, OpjV1Writer.Write(Merge(again)));
    }

    [Fact]
    public void Writes_a_v2_project_as_v1_keeping_the_merged_hooks_and_dropping_v2_only_data()
    {
        var layer = OpjSamples.Layer();
        var manifest = layer.Manifests[0];

        // The sample's Modify hook counts its index in the original body, which v1 cannot say; the other hooks are expressible.
        var modify = Assert.IsType<ModifyHook>(manifest.Hooks[1]) with { IndexBase = IndexBase.Modified };
        var project = new Project("v2 project", @"C:\Managed", null, [layer with { Manifests = layer.Manifests.SetItem(0, manifest with { Hooks = manifest.Hooks.SetItem(1, modify) }) }]);
        var resolved = Merge(project);

        var result = OpjV1Writer.WriteWithDiagnostics(resolved);
        var read = ReadOk(result.Content);

        Assert.Empty(result.Diagnostics);
        var written = read.Layers.Single().Manifests.Single(static m => m.AssemblyName == "Assembly-CSharp.dll");
        var merged = resolved.Manifests.Single(static m => m.AssemblyName == "Assembly-CSharp.dll").Hooks.Select(static h => h.Hook).ToArray();
        Assert.Equal(merged.Select(static h => h.Name).Order(StringComparer.Ordinal), written.Hooks.Select(static h => h.Name).Order(StringComparer.Ordinal));
        Assert.All(merged, hook => Assert.Equal(hook.GetType(), written.Hooks.Single(h => h.Name == hook.Name).GetType()));
        Assert.Equal(resolved.Manifests.Select(static m => m.Modifiers.Length), read.Layers.Single().Manifests.Select(static m => m.Modifiers.Length));
        Assert.DoesNotContain(written.Hooks, static h => h.Name == "OnPlayerHurtLater");
        Assert.All(written.Hooks, static h => Assert.Null(h.ContextFingerprint));
    }

    [Fact]
    public void Output_has_the_legacy_shape()
    {
        var bytes = OpjV1Writer.Write(Merge(Fixture()));

        Assert.False(bytes.AsSpan().StartsWith(_bom));
        Assert.DoesNotContain((byte)'\r', bytes);

        // The real Rust.opj (written by the legacy tool) is LF only and has no newline after the closing brace.
        Assert.Equal((byte)'}', bytes[^1]);

        var text = Text(bytes);
        Assert.StartsWith("{\n  \"Name\": \"Rust\",\n  \"TargetDirectory\": \"D:\\\\Servers\\\\Rust\\\\Managed\",\n  \"Manifests\": [\n    {\n      \"AssemblyName\": \"Assembly-CSharp.dll\",\n      \"Hooks\": [\n        {\n          \"Type\": \"Simple\",\n          \"Hook\": {\n            \"InjectionIndex\": 12,", text, StringComparison.Ordinal);

        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        Assert.Equal(["Name", "TargetDirectory", "Manifests"], root.EnumerateObject().Select(static p => p.Name));
        var manifest = root.GetProperty("Manifests")[0];
        Assert.Equal(["AssemblyName", "Hooks", "Modifiers", "Fields"], manifest.EnumerateObject().Select(static p => p.Name));
        Assert.All(manifest.GetProperty("Hooks").EnumerateArray(), static h =>
        {
            Assert.Equal(["Type", "Hook"], h.EnumerateObject().Select(static p => p.Name));
            Assert.Contains(h.GetProperty("Type").GetString(), new[] { "Simple", "Modify", "InitOxide" });
        });

        // Indentation is four spaces per level, nothing else.
        foreach (var line in text.Split('\n'))
        {
            var spaces = line.Length - line.TrimStart(' ').Length;
            Assert.Equal(0, spaces % 2);
        }
    }

    [Fact]
    public void The_exact_text_of_every_kind_follows_the_legacy_serializer()
    {
        var simple = new SimpleHook(
            HookId.From("A.dll", "Outer/Inner", OpjSamples.HurtSignature, "OnThing"), "OnThing", "OnThingHappened", "Line 1\nLine 2", "Player",
            "A.dll", "Outer/Inner", OpjSamples.HurtSignature, "abc=", true, "Body \"changed\"", null, 0, null)
        {
            InjectionIndex = 12,
            ReturnBehavior = ReturnBehavior.ExitWhenValidType,
            ArgumentBehavior = ArgumentBehavior.UseArgumentString,
            ArgumentString = "a0, this",
            Deprecation = new Deprecation("OnOther", new DateTime(2027, 3, 1, 12, 30, 15, 500, DateTimeKind.Utc))
        };
        var clone = new SimpleHook(
            HookId.From("A.dll", "Outer/Inner", OpjSamples.HurtSignature, "OnThingClone"), "OnThingClone", "OnThingHappened", null, null,
            "A.dll", "Outer/Inner", OpjSamples.HurtSignature, "abc=", false, null, "OnThing", 1, null)
        {
            InjectionIndex = 14
        };
        var modify = new ModifyHook(
            HookId.From("A.dll", "Boot", OpjSamples.RunSignature, "Patch"), "Patch", "Patch", "", "_Patches",
            "A.dll", "Boot", OpjSamples.RunSignature, "m=", false, null, null, 2, null)
        {
            InjectionIndex = 3,
            RemoveCount = 1,
            ArgumentOverride = "a\tb",
            Instructions =
            [
                new InstructionData("ldarg_0", OpType.None, null, false),
                new InstructionData("callvirt", OpType.Method, "System|X|Close", false),
                new InstructionData("br_s", OpType.Instruction, 3L, true),
                new InstructionData("ldc_i4", OpType.Int32, -7, false)
            ]
        };
        var empty = modify with
        {
            Id = HookId.From("A.dll", "Boot", OpjSamples.RunSignature, "Empty"),
            Name = "Empty",
            HookName = "Empty",
            Description = null,
            Category = null,
            ArgumentOverride = null,
            Instructions = [],
            Order = 3
        };
        var init = new InitOxideHook(
            HookId.From("A.dll", "Boot", OpjSamples.RunSignature, "Init"), "Init", "Init", null, null,
            "A.dll", "Boot", OpjSamples.RunSignature, "i=", false, null, null, 4, null)
        {
            InjectionIndex = 0
        };
        var modifier = new ModifierDefinition(
            "CodeLock::wrongCodes", "A.dll", "CodeLock", ModifierType.Field, [Exposure.Public],
            new ModifierSignature([Exposure.Private, Exposure.Static], "wrongCodes", "System.Int32 CodeLock::wrongCodes", ["System.Int32"]),
            "mh=", true, "why");
        var field = new NewField("IPlayer", "A.dll", "BasePlayer", "Oxide.Core|IPlayer", true, "because");
        var project = OneLayer(new Manifest("A.dll", [simple, clone, modify, empty, init], [modifier], [field]));

        var text = Text(OpjV1Writer.Write(Merge(project)));

        var expected = """
            {
              "Name": "Mini",
              "TargetDirectory": "D:\\Servers\\Managed",
              "Manifests": [
                {
                  "AssemblyName": "A.dll",
                  "Hooks": [
                    {
                      "Type": "Simple",
                      "Hook": {
                        "InjectionIndex": 12,
                        "ReturnBehavior": 1,
                        "ArgumentBehavior": 4,
                        "ArgumentString": "a0, this",
                        "Deprecation": {
                          "ReplacementHook": "OnOther",
                          "RemovalDate": "2027-03-01T12:30:15.5"
                        },
                        "HookTypeName": "Simple",
                        "Name": "OnThing",
                        "HookName": "OnThingHappened",
                        "HookDescription": "Line 1\nLine 2",
                        "AssemblyName": "A.dll",
                        "TypeName": "Outer/Inner",
                        "Flagged": true,
                        "FlagReason": "Body \"changed\"",
                        "Signature": {
                          "Exposure": 2,
                          "Name": "Hurt",
                          "ReturnType": "System.Void",
                          "Parameters": [
                            "System.Single",
                            "System.String"
                          ]
                        },
                        "MSILHash": "abc=",
                        "HookCategory": "Player"
                      }
                    },
                    {
                      "Type": "Simple",
                      "Hook": {
                        "InjectionIndex": 14,
                        "ReturnBehavior": 0,
                        "ArgumentBehavior": 0,
                        "HookTypeName": "Simple",
                        "Name": "OnThingClone",
                        "HookName": "OnThingHappened",
                        "AssemblyName": "A.dll",
                        "TypeName": "Outer/Inner",
                        "Flagged": false,
                        "Signature": {
                          "Exposure": 2,
                          "Name": "Hurt",
                          "ReturnType": "System.Void",
                          "Parameters": [
                            "System.Single",
                            "System.String"
                          ]
                        },
                        "MSILHash": "abc=",
                        "BaseHookName": "OnThing"
                      }
                    },
                    {
                      "Type": "Modify",
                      "Hook": {
                        "InjectionIndex": 3,
                        "RemoveCount": 1,
                        "Instructions": [
                          {
                            "OpCode": "ldarg_0",
                            "OpType": "None"
                          },
                          {
                            "OpCode": "callvirt",
                            "OpType": "Method",
                            "Operand": "System|X|Close"
                          },
                          {
                            "OpCode": "br_s",
                            "OpType": "Instruction",
                            "Operand": 3,
                            "ReferencesNewInstruction": true
                          },
                          {
                            "OpCode": "ldc_i4",
                            "OpType": "Int32",
                            "Operand": -7
                          }
                        ],
                        "ArgumentOverride": "a\tb",
                        "HookTypeName": "Modify",
                        "Name": "Patch",
                        "HookName": "Patch",
                        "HookDescription": "",
                        "AssemblyName": "A.dll",
                        "TypeName": "Boot",
                        "Flagged": false,
                        "Signature": {
                          "Exposure": 0,
                          "Name": "Run",
                          "ReturnType": "System.Boolean",
                          "Parameters": []
                        },
                        "MSILHash": "m=",
                        "HookCategory": "_Patches"
                      }
                    },
                    {
                      "Type": "Modify",
                      "Hook": {
                        "InjectionIndex": 3,
                        "RemoveCount": 1,
                        "Instructions": [],
                        "HookTypeName": "Modify",
                        "Name": "Empty",
                        "HookName": "Empty",
                        "AssemblyName": "A.dll",
                        "TypeName": "Boot",
                        "Flagged": false,
                        "Signature": {
                          "Exposure": 0,
                          "Name": "Run",
                          "ReturnType": "System.Boolean",
                          "Parameters": []
                        },
                        "MSILHash": "m="
                      }
                    },
                    {
                      "Type": "InitOxide",
                      "Hook": {
                        "InjectionIndex": 0,
                        "HookTypeName": "Initialize Oxide",
                        "Name": "Init",
                        "HookName": "Init",
                        "AssemblyName": "A.dll",
                        "TypeName": "Boot",
                        "Flagged": false,
                        "Signature": {
                          "Exposure": 0,
                          "Name": "Run",
                          "ReturnType": "System.Boolean",
                          "Parameters": []
                        },
                        "MSILHash": "i="
                      }
                    }
                  ],
                  "Modifiers": [
                    {
                      "Name": "CodeLock::wrongCodes",
                      "AssemblyName": "A.dll",
                      "TypeName": "CodeLock",
                      "Type": 0,
                      "TargetExposure": [
                        2
                      ],
                      "Flagged": true,
                      "FlagReason": "why",
                      "Signature": {
                        "Exposure": [
                          0,
                          4
                        ],
                        "Name": "wrongCodes",
                        "FullTypeName": "System.Int32 CodeLock::wrongCodes",
                        "Parameters": [
                          "System.Int32"
                        ]
                      },
                      "MSILHash": "mh="
                    }
                  ],
                  "Fields": [
                    {
                      "Name": "IPlayer",
                      "AssemblyName": "A.dll",
                      "TypeName": "BasePlayer",
                      "FieldType": "Oxide.Core|IPlayer",
                      "Flagged": true,
                      "FlagReason": "because"
                    }
                  ]
                }
              ]
            }
            """;

        Assert.Equal(expected, text);
    }

    [Fact]
    public void Empty_collections_are_written_as_empty_arrays()
    {
        var project = OneLayer(new Manifest("Empty.dll", [], [], []));

        var text = Text(OpjV1Writer.Write(Merge(project)));

        Assert.Contains("\"Hooks\": [],\n      \"Modifiers\": [],\n      \"Fields\": []\n", text, StringComparison.Ordinal);
        Assert.Equal("{\n  \"Name\": \"Empty\",\n  \"TargetDirectory\": \"\",\n  \"Manifests\": []\n}", Text(OpjV1Writer.Write(Merge(new Project("Empty", string.Empty, null, [])))));
    }

    [Fact]
    public void Strings_are_escaped_like_the_legacy_serializer()
    {
        var hook = OpjSamples.Simple() with { Description = "q\"b\\s\t\n\r\b\f\u0001\u001f\u007f\u0085\u2028\u2029é<>&'+😀" };

        var text = Text(OpjV1Writer.Write(Merge(OneLayer(ManifestOf("Assembly-CSharp.dll", hook)))));

        Assert.Contains("\"HookDescription\": \"q\\\"b\\\\s\\t\\n\\r\\b\\f\\u0001\\u001f\u007f\\u0085\\u2028\\u2029é<>&'+😀\",", text, StringComparison.Ordinal);
        var read = ReadOk(Encoding.UTF8.GetBytes(text));
        Assert.Equal(hook.Description, read.Layers.Single().Manifests.Single().Hooks.Single().Description);
    }

    [Theory]
    [InlineData(DateTimeKind.Utc, "2027-03-01T00:00:00")]
    [InlineData(DateTimeKind.Unspecified, "2027-03-01T00:00:00")]
    public void Deprecation_dates_are_written_without_a_zone_like_the_legacy_tool_does(DateTimeKind kind, string expected)
    {
        var hook = OpjSamples.Simple() with { Deprecation = new Deprecation("OnOther", new DateTime(2027, 3, 1, 0, 0, 0, kind)) };

        var text = Text(OpjV1Writer.Write(Merge(OneLayer(ManifestOf("Assembly-CSharp.dll", hook)))));

        Assert.Contains($"\"RemovalDate\": \"{expected}\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Hook_kinds_keep_their_fields()
    {
        var simple = OpjSamples.Simple("OnPlayerHurt", 0, 12) with { ArgumentString = "this, a0", Flagged = true, FlagReason = "moved" };
        var clone = OpjSamples.Simple("OnPlayerHurtClone", 1, 14) with { BaseHookName = "OnPlayerHurt", ReturnBehavior = ReturnBehavior.ExitWhenNonNull, ArgumentBehavior = ArgumentBehavior.JustThis };
        var modify = OpjSamples.Modify("a\nb") with { IndexBase = IndexBase.Modified, Order = 2, BaseHookName = "OnPlayerHurtClone" };
        var init = OpjSamples.Init() with { Order = 3 };
        var project = OneLayer(ManifestOf("Assembly-CSharp.dll", simple, clone, modify, init));

        var read = ReadOk(OpjV1Writer.Write(Merge(project)));

        var hooks = read.Layers.Single().Manifests.Single().Hooks;
        Assert.Equal(4, hooks.Length);

        var s = Assert.IsType<SimpleHook>(hooks[0]);
        Assert.Equal(12, s.InjectionIndex);
        Assert.Equal(ReturnBehavior.ExitWhenValidType, s.ReturnBehavior);
        Assert.Equal(ArgumentBehavior.All, s.ArgumentBehavior);
        Assert.Equal("this, a0", s.ArgumentString);
        Assert.True(s.Flagged);
        Assert.Equal("moved", s.FlagReason);
        Assert.Equal(simple.Signature, s.Signature);
        Assert.Equal("hash1=", s.MsilHash);
        Assert.Equal("Called when hurt", s.Description);
        Assert.Equal("Player", s.Category);
        Assert.Equal("OnPlayerHurt", s.HookName);

        var c = Assert.IsType<SimpleHook>(hooks[1]);
        Assert.Equal("OnPlayerHurt", c.BaseHookName);
        Assert.Equal(ReturnBehavior.ExitWhenNonNull, c.ReturnBehavior);
        Assert.Equal(ArgumentBehavior.JustThis, c.ArgumentBehavior);
        Assert.Equal(14, c.InjectionIndex);

        var m = Assert.IsType<ModifyHook>(hooks[2]);
        Assert.Equal(3, m.InjectionIndex);
        Assert.Equal(1, m.RemoveCount);
        Assert.Equal("a\nb", m.ArgumentOverride);
        Assert.Equal(modify.Instructions, m.Instructions);
        Assert.Equal("OnPlayerHurtClone", m.BaseHookName);
        Assert.True(m.Flagged);

        var i = Assert.IsType<InitOxideHook>(hooks[3]);
        Assert.Equal(0, i.InjectionIndex);
    }

    [Fact]
    public void Operands_of_every_integer_width_are_written_as_numbers()
    {
        var modify = OpjSamples.Modify() with
        {
            IndexBase = IndexBase.Modified,
            BaseHookName = null,
            Instructions =
            [
                new InstructionData("a", OpType.Int32, 5, false),
                new InstructionData("b", OpType.Byte, (byte)6, false),
                new InstructionData("c", OpType.SByte, (sbyte)-7, false),
                new InstructionData("d", OpType.Int64, 9_000_000_000L, false),
                new InstructionData("e", OpType.Int32, (ushort)8, false),
                new InstructionData("f", OpType.Int32, 4_000_000_000u, false)
            ]
        };

        var read = ReadOk(OpjV1Writer.Write(Merge(OneLayer(ManifestOf("Assembly-CSharp.dll", modify)))));

        var written = Assert.IsType<ModifyHook>(read.Layers.Single().Manifests.Single().Hooks.Single());
        Assert.Equal([5L, 6L, -7L, 9_000_000_000L, 8L, 4_000_000_000L], written.Instructions.Select(static i => Assert.IsType<long>(i.Operand)));
    }

    [Fact]
    public void Manifests_keep_the_order_of_the_layer_and_modifiers_and_fields_keep_theirs()
    {
        var zed = new Manifest(
            "Zed.dll",
            [OpjSamples.Simple("OnZed") with { AssemblyName = "Zed.dll", Id = HookId.From("Zed.dll", "BasePlayer", OpjSamples.HurtSignature, "OnZed") }],
            [OpjSamples.Modifier("Z::b") with { AssemblyName = "Zed.dll" }, OpjSamples.Modifier("A::a") with { AssemblyName = "Zed.dll" }],
            []);
        var alpha = new Manifest("Alpha.dll", [], [OpjSamples.Modifier("M::m") with { AssemblyName = "Alpha.dll" }], []);
        var project = OneLayer(zed, alpha);

        var read = ReadOk(OpjV1Writer.Write(Merge(project)));

        var manifests = read.Layers.Single().Manifests;
        Assert.Equal(["Zed.dll", "Alpha.dll"], manifests.Select(static m => m.AssemblyName));
        Assert.Equal(["Z::b", "A::a"], manifests[0].Modifiers.Select(static m => m.Name));
    }

    [Fact]
    public void Hooks_keep_the_order_they_were_listed_in_even_when_the_merge_moves_a_base_hook_to_its_clone()
    {
        var first = OpjSamples.Simple("First", 0);
        var second = OpjSamples.Simple("Second", 1);
        var clone = OpjSamples.Simple("FirstClone", 2) with { BaseHookName = "First" };
        var third = OpjSamples.Simple("Third", 3);
        var project = OneLayer(ManifestOf("Assembly-CSharp.dll", third, clone, second, first));

        var resolved = Merge(project);
        var read = ReadOk(OpjV1Writer.Write(resolved));

        // The merge applies the chain where its last clone is listed; the legacy engine does the same with the file, so the file keeps the listing.
        Assert.Equal(["Second", "First", "FirstClone", "Third"], resolved.Manifests.Single().Hooks.Select(static h => h.Hook.Name));
        Assert.Equal(["First", "Second", "FirstClone", "Third"], read.Layers.Single().Manifests.Single().Hooks.Select(static h => h.Name));
    }

    [Fact]
    public void A_hook_the_v1_format_cannot_express_is_skipped_with_a_warning_and_the_rest_is_written()
    {
        var good = OpjSamples.Simple("Good", 0, 5);
        var original = OpjSamples.Modify() with { Order = 1, BaseHookName = null };
        var badOperand = OpjSamples.Modify() with
        {
            Id = HookId.From("Assembly-CSharp.dll", "BasePlayer", OpjSamples.HurtSignature, "Odd"),
            Name = "Odd",
            HookName = "Odd",
            IndexBase = IndexBase.Modified,
            Order = 2,
            BaseHookName = null,
            Instructions = [new InstructionData("ldc_r8", OpType.Double, 1.5, false)]
        };
        var project = OneLayer(ManifestOf("Assembly-CSharp.dll", good, original, badOperand));

        var result = OpjV1Writer.WriteWithDiagnostics(Merge(project));

        var warnings = result.Diagnostics.OrderBy(static d => d.Hook!.Value.Value, StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { original.Id.Value, badOperand.Id.Value }.Order(StringComparer.Ordinal), warnings.Select(static d => d.Hook!.Value.Value));
        Assert.All(warnings, static d =>
        {
            Assert.Equal(DiagnosticCodes.LegacyExportHookSkipped, d.Code);
            Assert.Equal(Severity.Warning, d.Severity);
            Assert.Equal("Assembly-CSharp.dll", d.Assembly);
        });
        Assert.Contains(result.Diagnostics, static d => d.Message.Contains("PatchHurt", StringComparison.Ordinal) && d.Message.Contains("original", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Diagnostics, static d => d.Message.Contains("Odd", StringComparison.Ordinal) && d.Message.Contains("Double", StringComparison.Ordinal));

        var hooks = ReadOk(result.Content).Layers.Single().Manifests.Single().Hooks;
        Assert.Equal(["Good"], hooks.Select(static h => h.Name));
    }

    [Fact]
    public void A_clone_of_a_skipped_hook_is_skipped_too()
    {
        var baseHook = OpjSamples.Modify() with
        {
            Name = "Base",
            HookName = "Base",
            Order = 0,
            Id = HookId.From("Assembly-CSharp.dll", "BasePlayer", OpjSamples.HurtSignature, "Base"),
            BaseHookName = null,
            IndexBase = IndexBase.Modified,
            Instructions = [new InstructionData("ldc_r8", OpType.Double, 1.5, false)]
        };
        var clone = OpjSamples.Simple("Clone", 1) with { BaseHookName = "Base" };
        var grandClone = OpjSamples.Simple("GrandClone", 2) with { BaseHookName = "Clone" };
        var other = OpjSamples.Simple("Other", 3);
        var project = OneLayer(ManifestOf("Assembly-CSharp.dll", baseHook, clone, grandClone, other));

        var result = OpjV1Writer.WriteWithDiagnostics(Merge(project));

        Assert.Equal(3, result.Diagnostics.Length);
        Assert.All(result.Diagnostics, static d => Assert.Equal(DiagnosticCodes.LegacyExportHookSkipped, d.Code));
        Assert.Equal(["Other"], ReadOk(result.Content).Layers.Single().Manifests.Single().Hooks.Select(static h => h.Name));
    }

    [Fact]
    public void Write_without_diagnostics_gives_the_same_bytes()
    {
        var resolved = Merge(OneLayer(ManifestOf("Assembly-CSharp.dll", OpjSamples.Simple(), OpjSamples.Modify() with { Order = 1 })));

        Assert.Equal(OpjV1Writer.WriteWithDiagnostics(resolved).Content, OpjV1Writer.Write(resolved));
    }

    [Fact]
    public void Write_rejects_null()
    {
        Assert.Throws<ArgumentNullException>(static () => OpjV1Writer.Write(null!));
        Assert.Throws<ArgumentNullException>(static () => OpjV1Writer.WriteWithDiagnostics(null!));
    }

    // ---------------------------------------------------------------- indexes that count the original body

    private static SimpleHook Counting(string name, int order, int index = 0) => OpjSamples.Simple(name, order, index) with { IndexBase = IndexBase.Original };

    private static (string[] Written, Diagnostic[] Warnings) Export(Project project)
    {
        var result = OpjV1Writer.WriteWithDiagnostics(Merge(project));
        var manifest = ReadOk(result.Content).Layers.Single().Manifests.Single();

        return ([.. manifest.Hooks.Select(static h => h.Name)], [.. result.Diagnostics]);
    }

    private static Project Hooks(params HookDefinition[] hooks) => OneLayer(ManifestOf("Assembly-CSharp.dll", hooks));

    [Fact]
    public void An_original_index_is_written_as_it_is_when_no_hook_before_it_changes_the_method()
    {
        var elsewhere = OpjSamples.Simple("Elsewhere", 0, 2) with { TypeName = "Other" };
        var init = OpjSamples.Init() with { TypeName = "BasePlayer", Signature = OpjSamples.HurtSignature, Order = 1, IndexBase = IndexBase.Original };
        var after = OpjSamples.Simple("After", 2, 9);
        var project = Hooks(elsewhere, init, after);

        var result = OpjV1Writer.WriteWithDiagnostics(Merge(project));

        Assert.Empty(result.Diagnostics);
        var read = ReadOk(result.Content).Layers.Single().Manifests.Single().Hooks;
        var written = Assert.IsType<InitOxideHook>(read.Single(h => h.Name == init.Name));
        Assert.Equal(init.InjectionIndex, written.InjectionIndex);
        Assert.Equal(IndexBase.Modified, written.IndexBase);
    }

    [Fact]
    public void Hooks_that_leave_the_body_alone_do_not_keep_an_original_index_out_of_the_file()
    {
        var flagged = OpjSamples.Simple("Flagged", 0) with { Flagged = true };
        var clone = OpjSamples.Simple("CloneOfFlagged", 1) with { BaseHookName = "Flagged" };
        var empty = OpjSamples.Modify() with { Name = "Empty", Order = 2, IndexBase = IndexBase.Modified, RemoveCount = 0, Instructions = [], BaseHookName = null, Flagged = false };

        var (written, warnings) = Export(Hooks(flagged, clone, empty, Counting("Mine", 3, 4)));

        Assert.Empty(warnings);
        Assert.Contains("Mine", written);
    }

    [Fact]
    public void An_original_index_behind_a_hook_that_changes_the_method_is_left_out_and_reported()
    {
        var (written, warnings) = Export(Hooks(OpjSamples.Simple("First", 0, 3), Counting("Mine", 1, 8)));

        Assert.Equal(["First"], written);
        var warning = Assert.Single(warnings);
        Assert.Equal(DiagnosticCodes.LegacyExportHookSkipped, warning.Code);
        Assert.Contains("'Mine'", warning.Message, StringComparison.Ordinal);
        Assert.Contains("'First'", warning.Message, StringComparison.Ordinal);
        Assert.Contains("original method body", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void The_order_that_counts_is_the_one_the_file_is_applied_in()
    {
        // Listed behind the base hook, but applied before it: a base hook waits for its last clone.
        var baseHook = OpjSamples.Simple("Base", 0, 3);
        var mine = Counting("Mine", 1, 8);
        var clone = OpjSamples.Simple("Clone", 2, 5) with { BaseHookName = "Base" };

        var (written, warnings) = Export(Hooks(baseHook, mine, clone));

        Assert.Empty(warnings);
        Assert.Equal(["Base", "Mine", "Clone"], written);
    }

    [Fact]
    public void An_original_index_is_listed_first_when_the_old_patcher_would_apply_it_behind_a_change()
    {
        // The new engine holds the base back to its flagged clone; the old patcher applies it where it is listed.
        var baseHook = OpjSamples.Simple("Base", 0, 3);
        var mine = Counting("Mine", 1, 8);
        var clone = OpjSamples.Simple("Clone", 2, 5) with { BaseHookName = "Base", Flagged = true };

        var (written, warnings) = Export(Hooks(baseHook, mine, clone));

        Assert.Empty(warnings);
        Assert.Equal(["Mine", "Base", "Clone"], written);
    }

    [Fact]
    public void A_hook_that_counts_what_a_left_out_hook_adds_is_left_out_too()
    {
        var lower = new Layer("lower", LayerRole.Base, false, null, [ManifestOf("Assembly-CSharp.dll", OpjSamples.Simple("First", 0, 3), Counting("Mine", 1, 8))]);
        var upper = new Layer("upper", LayerRole.Custom, false, null, [ManifestOf("Assembly-CSharp.dll", OpjSamples.Simple("Later", 0, 10), OpjSamples.Simple("Far", 1) with { TypeName = "Other" })]);

        var (written, warnings) = Export(new Project("Mini", @"D:\Servers\Managed", null, [lower, upper]));

        Assert.Equal(["First", "Far"], written);
        Assert.Equal(2, warnings.Length);
        var later = Assert.Single(warnings, static w => w.Message.StartsWith("Hook 'Later'", StringComparison.Ordinal));
        Assert.Contains("'Mine'", later.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_original_index_is_left_out_when_the_file_would_move_it_in_front_of_a_hook_that_counts_the_body()
    {
        // The custom layer replaces a base hook, which keeps the base hook's place in the merge but is listed with its own layer in the file.
        var replaced = OpjSamples.Simple("Replaced", 0, 3);
        var lower = new Layer("lower", LayerRole.Base, false, null, [ManifestOf("Assembly-CSharp.dll", replaced)]);
        var upper = new Layer("upper", LayerRole.Custom, false, null, [ManifestOf("Assembly-CSharp.dll", Counting("Mine", 0, 8), replaced with { Order = 1, InjectionIndex = 6 })]);

        var (written, warnings) = Export(new Project("Mini", @"D:\Servers\Managed", null, [lower, upper]));

        Assert.Equal(["Replaced"], written);
        Assert.Contains("'Replaced'", Assert.Single(warnings).Message, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- ExportLegacyAsync

    [Theory]
    [InlineData(@"\\host\share\Rust.opj")]
    [InlineData("//host/share/Rust.opj")]
    [InlineData(@"\\?\C:\temp\Rust.opj")]
    [InlineData(@"\\.\pipe\Rust.opj")]
    [InlineData(@"\??\C:\Rust.opj")]
    public async Task Export_refuses_network_and_device_paths(string path)
    {
        var resolved = Merge(Fixture());

        await Assert.ThrowsAsync<ArgumentException>(async () => await ProjectFile.ExportLegacyAsync(path, resolved, Token));
    }

    [Theory]
    [InlineData("Rust.json")]
    [InlineData("Rust.opproj")]
    [InlineData("Rust.opj.txt")]
    [InlineData("Rust")]
    public async Task Export_writes_only_opj_files(string name)
    {
        var path = _temp.Combine(name);

        await Assert.ThrowsAsync<ArgumentException>(async () => await ProjectFile.ExportLegacyAsync(path, Merge(Fixture()), Token));

        Assert.False(File.Exists(path));
        Assert.Empty(Directory.GetFileSystemEntries(_temp.Path));
    }

    [Fact]
    public async Task Export_rejects_an_empty_path_and_a_null_project()
    {
        await Assert.ThrowsAsync<ArgumentException>(async () => await ProjectFile.ExportLegacyAsync(" ", Merge(Fixture()), Token));
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await ProjectFile.ExportLegacyAsync(_temp.Combine("a.opj"), null!, Token));
    }

    [Fact]
    public async Task Export_writes_the_file_and_creates_missing_folders()
    {
        var resolved = Merge(Fixture());
        var path = _temp.Combine("out", "deeper", "Rust.OPJ");

        var diagnostics = await ProjectFile.ExportLegacyAsync(path, resolved, Token);

        Assert.Empty(diagnostics);
        Assert.Equal(OpjV1Writer.Write(resolved), await File.ReadAllBytesAsync(path, Token));
        Assert.Equal([path], Directory.GetFiles(_temp.Path, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Export_keeps_a_bak_of_an_existing_file()
    {
        var path = _temp.Combine("Rust.opj");
        byte[] previous = [.. "old content"u8];
        await File.WriteAllBytesAsync(path, previous, Token);
        var resolved = Merge(Fixture());

        await ProjectFile.ExportLegacyAsync(path, resolved, Token);

        Assert.Equal(OpjV1Writer.Write(resolved), await File.ReadAllBytesAsync(path, Token));
        Assert.Equal(previous, await File.ReadAllBytesAsync(path + ".bak", Token));
        Assert.Equal(["Rust.opj", "Rust.opj.bak"], Directory.GetFiles(_temp.Path).Select(static f => System.IO.Path.GetFileName(f)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Export_returns_the_skipped_hook_warnings()
    {
        var resolved = Merge(OneLayer(ManifestOf("Assembly-CSharp.dll", OpjSamples.Simple(), OpjSamples.Modify() with { Order = 1 })));

        var diagnostics = await ProjectFile.ExportLegacyAsync(_temp.Combine("Rust.opj"), resolved, Token);

        var warning = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticCodes.LegacyExportHookSkipped, warning.Code);
        Assert.Equal(["OnPlayerHurt"], ReadOk(await File.ReadAllBytesAsync(_temp.Combine("Rust.opj"), Token)).Layers.Single().Manifests.Single().Hooks.Select(static h => h.Name));
    }

    [Fact]
    public async Task Export_honours_cancellation_without_writing()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var path = _temp.Combine("Rust.opj");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await ProjectFile.ExportLegacyAsync(path, Merge(Fixture()), cancelled.Token));

        Assert.False(File.Exists(path));
    }

    // ---------------------------------------------------------------- real data

    [Fact]
    public void Rust_opj_round_trips_byte_for_byte()
    {
        var path = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_OPJ");
        Assert.SkipWhen(string.IsNullOrEmpty(path), "OXIDE_TEST_RUST_OPJ is not set");

        var original = File.ReadAllBytes(path!);
        var project = ReadOk(original);

        var result = OpjV1Writer.WriteWithDiagnostics(Merge(project));

        Assert.Empty(result.Diagnostics);
        if (!original.AsSpan().SequenceEqual(result.Content))
        {
            Assert.Fail(Describe(original, result.Content));
        }
    }

    [Fact]
    public void Rust_opj_export_read_back_is_the_same_project()
    {
        var path = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_OPJ");
        Assert.SkipWhen(string.IsNullOrEmpty(path), "OXIDE_TEST_RUST_OPJ is not set");

        var project = ReadOk(File.ReadAllBytes(path!));

        var again = ReadOk(OpjV1Writer.Write(Merge(project)));

        Assert.Equal(project, again);
    }

    [Fact]
    public void Rust_opj_with_one_edited_hook_differs_from_the_file_only_in_that_hook()
    {
        var path = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_OPJ");
        Assert.SkipWhen(string.IsNullOrEmpty(path), "OXIDE_TEST_RUST_OPJ is not set");

        var original = File.ReadAllBytes(path!);
        var project = ReadOk(original);
        var manifest = project.Layers.Single().Manifests[0];
        var index = manifest.Hooks.ToList().FindIndex(static h => h.Name == "OnTick");
        var tick = Assert.IsType<SimpleHook>(manifest.Hooks[index]);
        var edited = tick with { InjectionIndex = tick.InjectionIndex + 3, ArgumentString = "this" };
        var changed = project with { Layers = [project.Layers[0] with { Manifests = project.Layers[0].Manifests.SetItem(0, manifest with { Hooks = manifest.Hooks.SetItem(index, edited) }) }] };

        var before = Text(original).Split('\n');
        var after = Text(OpjV1Writer.Write(Merge(changed))).Split('\n');

        var first = Enumerable.Range(0, before.Length).First(i => before[i] != after[i]);
        Assert.Equal("            \"Name\": \"OnTick\",", before[first + 4]);
        Assert.Equal(["            \"InjectionIndex\": 0,", "            \"ReturnBehavior\": 0,", "            \"ArgumentBehavior\": 0,"], before.Skip(first).Take(3));

        // Exactly two lines changed: the injection index, and the argument string that was inserted after the behaviors.
        string[] expected =
        [
            .. before.Take(first),
            "            \"InjectionIndex\": 3,",
            .. before.Skip(first + 1).Take(2),
            "            \"ArgumentString\": \"this\",",
            .. before.Skip(first + 3)
        ];
        Assert.Equal(expected, after);
    }

    // ---------------------------------------------------------------- the patch of the exported file

    private const string _game = """
        public class Holder
        {
            public int Counter;
            public void First(int a) { Counter = a; Counter++; }
            public void Behind(int a) { Counter = a; Counter++; }
            public void Guarded(int a) { if (a > 0) { Counter = a; } Counter--; }
        }
        """;

    private static SimpleHook At(string method, string name, int index, IndexBase indexBase, int order, bool flagged = false) =>
        PatchEngineFixture.Simple("Game.dll", "Holder", PatchEngineFixture.Signature(method, parameters: "System.Int32"), name, index, order, flagged: flagged) with { IndexBase = indexBase };

    private static async Task<(Dictionary<string, byte[]> Files, PatchReport Report)> Patch(ResolvedProject project)
    {
        var store = PatchEngineFixture.Store(("Game.dll", _game));
        var report = await PatchEngineFixture.Run(PatchEngineFixture.Engine(), project, store);

        return (store.Files(), report);
    }

    [Fact]
    public async Task The_exported_file_patches_what_the_project_patches()
    {
        var project = OneLayer(new Manifest(
            "Game.dll",
            [
                At("First", "AtStart", 0, IndexBase.Original, 0),
                At("First", "LaterInTheSameMethod", 7, IndexBase.Modified, 1),
                At("Behind", "Flagged", 0, IndexBase.Modified, 2, flagged: true),
                At("Behind", "AfterTheFlaggedOne", 3, IndexBase.Original, 3),
                At("Guarded", "BeforeTheBranchTarget", 7, IndexBase.Original, 4)
            ],
            [],
            []));

        var export = OpjV1Writer.WriteWithDiagnostics(Merge(project));
        var (expected, expectedReport) = await Patch(Merge(project));
        var (actual, actualReport) = await Patch(Merge(ReadOk(export.Content)));

        Assert.Empty(export.Diagnostics);
        Assert.Equal(["Flagged"], expectedReport.Hooks.Where(static h => h.Outcome != HookOutcome.Applied).Select(static h => h.Name));
        Assert.Equal(expectedReport.Hooks.Select(static h => (h.Name, h.Outcome)), actualReport.Hooks.Select(static h => (h.Name, h.Outcome)));
        Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), actual.Keys.Order(StringComparer.Ordinal));
        Assert.All(expected, file => Assert.Equal(file.Value, actual[file.Key]));
    }

    [Fact]
    public async Task What_is_left_out_is_all_that_the_exported_file_patches_differently()
    {
        var kept = new[] { At("First", "AtStart", 0, IndexBase.Original, 0), At("Behind", "Legacy", 0, IndexBase.Modified, 1) };
        var project = OneLayer(new Manifest("Game.dll", [.. kept, At("Behind", "Mine", 3, IndexBase.Original, 2)], [], []));

        var export = OpjV1Writer.WriteWithDiagnostics(Merge(project));
        var (expected, _) = await Patch(Merge(OneLayer(new Manifest("Game.dll", [.. kept], [], []))));
        var (actual, _) = await Patch(Merge(ReadOk(export.Content)));

        Assert.Single(export.Diagnostics);
        Assert.All(expected, file => Assert.Equal(file.Value, actual[file.Key]));
    }

    [Fact]
    public async Task The_real_Rust_project_counted_from_the_original_body_exports_to_the_same_file_and_patch()
    {
        var managed = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_MANAGED");
        var opj = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_OPJ");
        var patched = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_PATCHED");
        Assert.SkipWhen(string.IsNullOrEmpty(managed) || string.IsNullOrEmpty(opj) || string.IsNullOrEmpty(patched), "OXIDE_TEST_RUST_MANAGED, _OPJ and _PATCHED are not all set");
        var original = File.ReadAllBytes(opj!);
        var project = ReadOk(original);

        // Every index that is first on its method means the same counted from the original body: say it that way.
        var merged = Merge(project);
        var first = merged.Manifests
            .SelectMany(static m => m.Hooks.Select(static h => h.Hook).GroupBy(static h => (h.AssemblyName, h.TypeName, h.Signature)).Select(static g => g.First()))
            .Select(static h => h.Id)
            .ToHashSet();
        var layer = project.Layers.Single();
        var counted = project with
        {
            Layers = [layer with { Manifests = [.. layer.Manifests.Select(m => m with { Hooks = [.. m.Hooks.Select(h => first.Contains(h.Id) ? FromOriginal(h) : h)] })] }]
        };

        var export = OpjV1Writer.WriteWithDiagnostics(Merge(counted));

        Assert.True(first.Count > 500, $"only {first.Count.ToString(CultureInfo.InvariantCulture)} hooks are first on their method");
        Assert.Empty(export.Diagnostics);
        Assert.Equal(original, export.Content);

        var expected = await PatchRust(Merge(counted), managed!, patched!);
        var actual = await PatchRust(Merge(ReadOk(export.Content)), managed!, patched!);
        Assert.Equal(0, expected.Report.Problems);
        Assert.Equal(expected.Report.Hooks.Select(static h => (h.Name, h.Outcome)), actual.Report.Hooks.Select(static h => (h.Name, h.Outcome)));
        Assert.Equal(expected.Report.WrittenFiles, actual.Report.WrittenFiles);
        Assert.All(expected.Report.WrittenFiles, file => Assert.Equal(PatchEngineRealDataTests.Read(expected.Output, file), PatchEngineRealDataTests.Read(actual.Output, file)));
    }

    private static HookDefinition FromOriginal(HookDefinition hook) => hook switch
    {
        SimpleHook simple => simple with { IndexBase = IndexBase.Original },
        ModifyHook modify => modify with { IndexBase = IndexBase.Original },
        InitOxideHook init => init with { IndexBase = IndexBase.Original },
        _ => hook
    };

    private static async Task<(PatchReport Report, InMemoryAssemblyStore Output)> PatchRust(ResolvedProject project, string managed, string patched)
    {
        // Both folders are only read; every write stays in memory.
        var input = new PatchEngineRealDataTests.OverlaySource(new DiskAssemblyStore(managed), ("Oxide.Core.dll", new DiskAssemblyStore(patched)));
        var output = new InMemoryAssemblyStore();
        var report = await PatchEngineFixture.Engine().PatchAsync(project, new PatchOptions(Verify: false), input, output, null, Token);

        return (report, output);
    }

    /// <summary>
    /// Names the first difference: byte offset, line, the hook it is in and the two lines.
    /// </summary>
    private static string Describe(byte[] expected, byte[] actual)
    {
        var common = Math.Min(expected.Length, actual.Length);
        var offset = 0;
        while (offset < common && expected[offset] == actual[offset])
        {
            offset++;
        }

        var expectedText = Text(expected);
        var actualText = Text(actual);
        var line = 1 + expected.Take(offset).Count(static b => b == (byte)'\n');
        var expectedLines = expectedText.Split('\n');
        var actualLines = actualText.Split('\n');
        var hook = "(outside any hook)";
        for (var i = Math.Min(line - 1, expectedLines.Length - 1); i >= 0; i--)
        {
            if (expectedLines[i].StartsWith("            \"Name\": ", StringComparison.Ordinal))
            {
                hook = expectedLines[i].Trim();
                break;
            }
        }

        string Around(string[] lines) => string.Join('\n', Enumerable.Range(Math.Max(0, line - 4), 7).Where(i => i < lines.Length).Select(i => $"{(i + 1).ToString(CultureInfo.InvariantCulture),7}: {lines[i]}"));

        return $"The export differs from the file at byte {offset.ToString(CultureInfo.InvariantCulture)} (line {line.ToString(CultureInfo.InvariantCulture)}, last hook name before it: {hook}); "
            + $"file is {expected.Length.ToString(CultureInfo.InvariantCulture)} bytes, export {actual.Length.ToString(CultureInfo.InvariantCulture)} bytes.\n"
            + $"--- file\n{Around(expectedLines)}\n--- export\n{Around(actualLines)}";
    }
}
