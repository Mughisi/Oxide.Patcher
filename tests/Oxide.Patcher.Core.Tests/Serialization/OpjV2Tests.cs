using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.Legacy;
using Oxide.Patcher.Serialization.V2;
using Xunit;

namespace Oxide.Patcher.Serialization;

public class OpjV2Tests
{
    private static Layer ReadOk(byte[] bytes)
    {
        var (layer, diagnostics) = OpjV2Reader.Read(bytes);
        Assert.Empty(diagnostics);

        return Assert.IsType<Layer>(layer);
    }

    private static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    private static JsonElement[] Hooks(JsonDocument document) =>
        [.. document.RootElement.GetProperty("manifests")[0].GetProperty("hooks").EnumerateArray().Select(static e => e.Clone())];

    private static string[] Keys(JsonElement element) => [.. element.EnumerateObject().Select(static p => p.Name)];

    private static Layer WithHook(Layer layer, int index, HookDefinition hook) =>
        layer with { Manifests = layer.Manifests.SetItem(0, layer.Manifests[0] with { Hooks = layer.Manifests[0].Hooks.SetItem(index, hook) }) };

    [Fact]
    public void Writing_is_deterministic_and_uses_LF_without_BOM()
    {
        var first = OpjV2Writer.Write(OpjSamples.Layer());
        var loaded = ReadOk(first);
        var second = OpjV2Writer.Write(loaded);

        Assert.Equal(first, second);
        Assert.DoesNotContain((byte)'\r', first);
        Assert.False(first.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));
        Assert.Equal(OpjSamples.Layer(), loaded);
    }

    [Fact]
    public void The_file_ends_with_exactly_one_line_feed()
    {
        var bytes = OpjV2Writer.Write(OpjSamples.Layer());

        Assert.Equal((byte)'\n', bytes[^1]);
        Assert.NotEqual((byte)'\n', bytes[^2]);
    }

    [Fact]
    public void Hooks_are_written_sorted_by_assembly_type_method_and_order_and_keys_in_fixed_order()
    {
        var canonical = OpjV2Writer.Write(OpjSamples.Layer());
        var shuffled = OpjV2Writer.Write(OpjSamples.Shuffled(OpjSamples.Layer()));

        Assert.Equal(Text(canonical), Text(shuffled));

        using var document = JsonDocument.Parse(canonical);
        var hooks = Hooks(document);
        Assert.Equal(["OnPlayerHurt", "PatchHurt", "OnPlayerHurtLater", "InitOxide"], hooks.Select(static h => h.GetProperty("name").GetString()));
        Assert.Equal(["Assembly-CSharp.dll", "Rust.Data.dll"], document.RootElement.GetProperty("manifests").EnumerateArray().Select(static m => m.GetProperty("assemblyName").GetString()));
        Assert.Equal(["schema", "layer", "manifests"], Keys(document.RootElement));
        Assert.Equal(["name", "readOnly", "targetBuild"], Keys(document.RootElement.GetProperty("layer")));

        Assert.Equal(
            [
                "type", "id", "name", "hookName", "description", "category", "assemblyName", "typeName", "signature", "msilHash",
                "order", "injectionIndex", "indexBase", "returnBehavior", "argumentBehavior"
            ],
            Keys(hooks[0]));
        Assert.Equal(
            [
                "type", "id", "name", "hookName", "category", "assemblyName", "typeName", "signature", "msilHash", "flagged",
                "flagReason", "baseHookName", "order", "contextFingerprint", "injectionIndex", "indexBase", "removeCount", "instructions"
            ],
            Keys(hooks[1]));
        Assert.Equal(
            [
                "type", "id", "name", "hookName", "description", "category", "assemblyName", "typeName", "signature", "msilHash", "order", "disabled",
                "injectionIndex", "indexBase", "returnBehavior", "argumentBehavior", "deprecation"
            ],
            Keys(hooks[2]));
        Assert.Equal(["exposure", "returnType", "name", "parameters"], Keys(hooks[0].GetProperty("signature")));
        Assert.Equal(["replacementHook", "removalDate"], Keys(hooks[2].GetProperty("deprecation")));
        Assert.Equal(["opCode", "opType", "operand", "referencesNewInstruction"], Keys(hooks[1].GetProperty("instructions")[2]));
    }

    [Fact]
    public void Hooks_with_equal_sort_keys_are_ordered_by_name_so_input_order_does_not_matter()
    {
        var a = OpjSamples.Simple("A", order: 0);
        var b = OpjSamples.Simple("B", order: 0);

        static Layer Make(params HookDefinition[] hooks) =>
            new("l", LayerRole.Base, false, null, [new Manifest("Assembly-CSharp.dll", [.. hooks], [], [])]);

        Assert.Equal(OpjV2Writer.Write(Make(a, b)), OpjV2Writer.Write(Make(b, a)));
    }

    [Fact]
    public void The_exact_text_of_a_small_layer_is_pinned()
    {
        var signature = new MethodSignature(MethodExposure.Public, "System.Void", "Run", ["System.Int32"]);
        var hook = new SimpleHook(HookId.From("A.dll", "T", signature, "OnThing"), "OnThing", "OnThing", null, null, "A.dll", "T", signature, "h", false, null, null, 0, null)
        {
            InjectionIndex = 5
        };
        var layer = new Layer(
            "base",
            LayerRole.Base,
            false,
            null,
            [new Manifest("A.dll", [hook], [], [new NewField("F", "A.dll", "T", "System.Int32", false, null)])]);

        var expected = $$"""
            {
              "schema": 2,
              "layer": {
                "name": "base",
                "readOnly": false
              },
              "manifests": [
                {
                  "assemblyName": "A.dll",
                  "hooks": [
                    {
                      "type": "Simple",
                      "id": "{{hook.Id.Value}}",
                      "name": "OnThing",
                      "hookName": "OnThing",
                      "assemblyName": "A.dll",
                      "typeName": "T",
                      "signature": {
                        "exposure": "Public",
                        "returnType": "System.Void",
                        "name": "Run",
                        "parameters": [
                          "System.Int32"
                        ]
                      },
                      "msilHash": "h",
                      "order": 0,
                      "injectionIndex": 5,
                      "indexBase": "Modified",
                      "returnBehavior": "Continue",
                      "argumentBehavior": "None"
                    }
                  ],
                  "modifiers": [],
                  "fields": [
                    {
                      "name": "F",
                      "assemblyName": "A.dll",
                      "typeName": "T",
                      "fieldType": "System.Int32"
                    }
                  ]
                }
              ]
            }

            """.ReplaceLineEndings("\n");

        Assert.Equal(expected, Text(OpjV2Writer.Write(layer)));
    }

    [Fact]
    public void A_one_hook_change_changes_only_that_hook_s_lines()
    {
        var before = Text(OpjV2Writer.Write(OpjSamples.Layer())).Split('\n');
        var changed = WithHook(OpjSamples.Layer(), 0, ((SimpleHook)OpjSamples.Layer().Manifests[0].Hooks[0]) with { InjectionIndex = 99 });
        var after = Text(OpjV2Writer.Write(changed)).Split('\n');

        Assert.Equal(before.Length, after.Length);
        var differing = before.Zip(after).Count(static pair => pair.First != pair.Second);
        Assert.InRange(differing, 1, 3);
    }

    [Fact]
    public void Multi_line_text_fields_are_stored_as_an_array_of_lines_and_round_trip_verbatim()
    {
        const string ThreeLines = "ldarg.0\ncall Foo\nret";
        var layer = OpjSamples.Layer(ThreeLines);

        var bytes = OpjV2Writer.Write(layer);

        using var document = JsonDocument.Parse(bytes);
        var lines = Hooks(document)[1].GetProperty("argumentOverride");
        Assert.Equal(JsonValueKind.Array, lines.ValueKind);
        Assert.Equal(["ldarg.0", "call Foo", "ret"], lines.EnumerateArray().Select(static e => e.GetString()));
        Assert.Equal(ThreeLines, ((ModifyHook)ReadOk(bytes).Manifests[0].Hooks[1]).ArgumentOverride);
    }

    [Theory]
    [InlineData("single line")]
    [InlineData("")]
    [InlineData("windows\r\nlines\r\nkept")]
    [InlineData("trailing\n")]
    [InlineData("\nleading")]
    [InlineData("a\n\nb")]
    public void Text_fields_round_trip_verbatim_whatever_their_line_structure(string value)
    {
        var layer = OpjSamples.Layer(value);
        layer = WithHook(layer, 0, ((SimpleHook)layer.Manifests[0].Hooks[0]) with { Description = value, FlagReason = value });

        var loaded = ReadOk(OpjV2Writer.Write(layer));

        Assert.Equal(layer, loaded);
    }

    [Fact]
    public void Single_line_text_stays_a_plain_string()
    {
        using var document = JsonDocument.Parse(OpjV2Writer.Write(OpjSamples.Layer("one line")));

        Assert.Equal(JsonValueKind.String, Hooks(document)[1].GetProperty("argumentOverride").ValueKind);
    }

    [Fact]
    public void Disabled_is_written_only_when_true()
    {
        var layer = OpjSamples.Layer();
        using var document = JsonDocument.Parse(OpjV2Writer.Write(layer));
        var hooks = Hooks(document);

        Assert.False(hooks[0].TryGetProperty("disabled", out _));
        Assert.False(hooks[1].TryGetProperty("disabled", out _));
        Assert.True(hooks[2].GetProperty("disabled").GetBoolean());

        var loaded = ReadOk(OpjV2Writer.Write(layer)).Manifests[0].Hooks;
        Assert.Equal([false, false, true, false], loaded.Select(static h => h.Disabled));
    }

    [Fact]
    public void Flagged_is_written_only_when_true_and_optional_text_only_when_set()
    {
        using var document = JsonDocument.Parse(OpjV2Writer.Write(OpjSamples.Layer()));
        var hooks = Hooks(document);

        Assert.False(hooks[0].TryGetProperty("flagged", out _));
        Assert.True(hooks[1].GetProperty("flagged").GetBoolean());
        Assert.False(hooks[0].TryGetProperty("flagReason", out _));
        Assert.False(hooks[0].TryGetProperty("baseHookName", out _));
    }

    [Fact]
    public void Default_arrays_are_written_as_empty_arrays()
    {
        var signature = new MethodSignature(MethodExposure.Public, "System.Void", "Run", default);
        var hook = new ModifyHook(HookId.From("A.dll", "T", signature, "M"), "M", "M", null, null, "A.dll", "T", signature, "h", false, null, null, 0, null)
        {
            InjectionIndex = 1,
            Instructions = default
        };
        var layer = new Layer("l", LayerRole.Base, false, null, [new Manifest("A.dll", [hook], default, default)]);

        var text = Text(OpjV2Writer.Write(layer));

        Assert.Contains("\"parameters\": []", text, StringComparison.Ordinal);
        Assert.Contains("\"instructions\": []", text, StringComparison.Ordinal);
        Assert.Contains("\"modifiers\": []", text, StringComparison.Ordinal);
        Assert.Contains("\"fields\": []", text, StringComparison.Ordinal);
        Assert.Equal(layer, ReadOk(Encoding.UTF8.GetBytes(text)));
    }

    [Fact]
    public void Exposure_arrays_are_numbers_and_OpType_and_other_enums_are_names()
    {
        using var document = JsonDocument.Parse(OpjV2Writer.Write(OpjSamples.Layer()));
        var manifest = document.RootElement.GetProperty("manifests")[0];
        var modifier = manifest.GetProperty("modifiers")[0];
        var hooks = Hooks(document);

        Assert.Equal([2], modifier.GetProperty("targetExposure").EnumerateArray().Select(static e => e.GetInt32()));
        Assert.Equal([0, 4], modifier.GetProperty("signature").GetProperty("exposure").EnumerateArray().Select(static e => e.GetInt32()));
        Assert.Equal("Field", modifier.GetProperty("type").GetString());
        Assert.Equal("Method", hooks[1].GetProperty("instructions")[1].GetProperty("opType").GetString());
        Assert.Equal("Original", hooks[1].GetProperty("indexBase").GetString());
    }

    [Theory]
    [InlineData("Base")]
    [InlineData("Custom")]
    public void Files_with_a_role_still_load_and_are_written_without_it(string role)
    {
        var text = $$"""{ "schema": 2, "layer": { "name": "l", "role": "{{role}}", "readOnly": false }, "manifests": [] }""";

        var layer = ReadOk(Encoding.UTF8.GetBytes(text));
        var written = Text(OpjV2Writer.Write(layer));

        Assert.Equal("l", layer.Name);
        Assert.DoesNotContain("role", written, StringComparison.Ordinal);
        Assert.Equal("l", ReadOk(Encoding.UTF8.GetBytes(written)).Name);
    }

    [Fact]
    public void Operands_round_trip_as_null_string_or_long()
    {
        var bytes = OpjV2Writer.Write(OpjSamples.Layer());
        using var document = JsonDocument.Parse(bytes);
        var instructions = Hooks(document)[1].GetProperty("instructions");

        Assert.False(instructions[0].TryGetProperty("operand", out _));
        Assert.Equal(JsonValueKind.String, instructions[1].GetProperty("operand").ValueKind);
        Assert.Equal(3L, instructions[2].GetProperty("operand").GetInt64());
        Assert.Equal(9000000000L, instructions[3].GetProperty("operand").GetInt64());
        Assert.True(instructions[2].GetProperty("referencesNewInstruction").GetBoolean());

        var loaded = (ModifyHook)ReadOk(bytes).Manifests[0].Hooks[1];
        Assert.Equal([null, "System|System.Net.Sockets.Socket|Close", 3L, 9000000000L], loaded.Instructions.Select(static i => i.Operand));
    }

    [Fact]
    public void Integral_operands_of_other_widths_are_written_as_numbers_and_unsupported_operands_throw()
    {
        var hook = OpjSamples.Modify() with
        {
            BaseHookName = null,
            Instructions = [new InstructionData("ldc_i4", OpType.Int32, 7, false), new InstructionData("ldc_i4", OpType.Int32, (byte)5, false)]
        };
        var layer = new Layer("l", LayerRole.Base, false, null, [new Manifest("Assembly-CSharp.dll", [hook], [], [])]);

        var loaded = (ModifyHook)ReadOk(OpjV2Writer.Write(layer)).Manifests[0].Hooks[0];
        Assert.Equal([7L, 5L], loaded.Instructions.Select(static i => i.Operand));

        var bad = hook with { Instructions = [new InstructionData("ldc_r8", OpType.None, 1.5, false)] };
        var badLayer = layer with { Manifests = [new Manifest("Assembly-CSharp.dll", [bad], [], [])] };
        Assert.Throws<InvalidOperationException>(() => OpjV2Writer.Write(badLayer));
    }

    [Theory]
    [InlineData(DateTimeKind.Utc, "2027-03-01T12:30:15Z")]
    [InlineData(DateTimeKind.Unspecified, "2027-03-01T12:30:15Z")]
    public void Removal_dates_are_written_as_ISO_8601_UTC(DateTimeKind kind, string expected)
    {
        var layer = OpjSamples.Layer();
        var hook = ((SimpleHook)layer.Manifests[0].Hooks[2]) with { Deprecation = new Deprecation("X", new DateTime(2027, 3, 1, 12, 30, 15, kind)) };
        layer = WithHook(layer, 2, hook);

        var bytes = OpjV2Writer.Write(layer);

        using var document = JsonDocument.Parse(bytes);
        Assert.Equal(expected, Hooks(document)[2].GetProperty("deprecation").GetProperty("removalDate").GetString());
        var loaded = (SimpleHook)ReadOk(bytes).Manifests[0].Hooks[2];
        Assert.Equal(new DateTime(2027, 3, 1, 12, 30, 15, DateTimeKind.Utc), loaded.Deprecation!.RemovalDate);
        Assert.Equal(DateTimeKind.Utc, loaded.Deprecation.RemovalDate.Kind);
    }

    [Fact]
    public void Removal_dates_keep_sub_second_precision()
    {
        var date = new DateTime(2027, 3, 1, 12, 30, 15, DateTimeKind.Utc).AddTicks(1234567);
        var layer = OpjSamples.Layer();
        layer = WithHook(layer, 2, ((SimpleHook)layer.Manifests[0].Hooks[2]) with { Deprecation = new Deprecation("X", date) });

        var loaded = (SimpleHook)ReadOk(OpjV2Writer.Write(layer)).Manifests[0].Hooks[2];

        Assert.Equal(date, loaded.Deprecation!.RemovalDate);
    }

    [Fact]
    public void Non_ASCII_text_is_written_as_UTF8_not_escapes()
    {
        var layer = OpjSamples.Layer("naïve – ünï é");

        var bytes = OpjV2Writer.Write(layer);

        Assert.Contains("naïve – ünï é", Text(bytes), StringComparison.Ordinal);
        Assert.Equal(layer, ReadOk(bytes));
    }

    [Fact]
    public void Stable_ids_are_stored_in_the_file_and_survive_a_rename()
    {
        var layer = OpjSamples.Layer();
        var original = layer.Manifests[0].Hooks[2];
        layer = WithHook(layer, 2, ((SimpleHook)original) with { Name = "OnPlayerHurtRenamed" });

        var bytes = OpjV2Writer.Write(layer);
        var loaded = ReadOk(bytes).Manifests[0].Hooks.Single(static h => h.Name == "OnPlayerHurtRenamed");

        Assert.Equal(original.Id, loaded.Id);
        Assert.NotEqual(HookId.From(loaded.AssemblyName, loaded.TypeName, loaded.Signature, loaded.Name), loaded.Id);
        Assert.Contains(original.Id.Value, Text(bytes), StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_id_is_computed_from_the_hook_s_identity_parts()
    {
        var text = Text(OpjV2Writer.Write(OpjSamples.Layer()));
        var id = OpjSamples.Simple().Id.Value;
        var withoutId = text.Replace($"\"id\": \"{id}\",", string.Empty, StringComparison.Ordinal);

        var loaded = ReadOk(Encoding.UTF8.GetBytes(withoutId));

        Assert.Equal(OpjSamples.Simple().Id, loaded.Manifests[0].Hooks[0].Id);
    }

    [Fact]
    public void Reading_tolerates_a_BOM_CRLF_line_endings_unknown_keys_and_keys_in_any_order()
    {
        var text = Text(OpjV2Writer.Write(OpjSamples.Layer()))
            .Replace("\n", "\r\n", StringComparison.Ordinal)
            .Replace("\"schema\": 2,", "\"extra\": {\"x\": [1, 2]},\r\n  \"schema\": 2,", StringComparison.Ordinal);
        byte[] bytes = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(text)];

        Assert.Equal(OpjSamples.Layer(), ReadOk(bytes));
    }

    // ------------------------------------------------------------------ v1 files

    private static Layer LegacyLayer()
    {
        var (project, diagnostics) = LegacyOpjReader.Read(Encoding.UTF8.GetBytes(OpjSamples.V1Fixture));
        Assert.Empty(diagnostics);

        return project!.Layers.Single();
    }

    [Fact]
    public void V1_file_round_trips_to_v2_and_back_without_losing_hooks()
    {
        var legacy = LegacyLayer();

        var loaded = ReadOk(OpjV2Writer.Write(legacy));

        var legacyManifest = legacy.Manifests.Single();
        var manifest = loaded.Manifests.Single();
        Assert.Equal(4, manifest.Hooks.Length);
        Assert.Equal(
            legacyManifest.Hooks.OrderBy(static h => h.Id.Value, StringComparer.Ordinal),
            manifest.Hooks.OrderBy(static h => h.Id.Value, StringComparer.Ordinal));
        Assert.Equal(legacyManifest.Modifiers, manifest.Modifiers);
        Assert.Equal(legacyManifest.Fields, manifest.Fields);
        Assert.Equal(legacy.Name, loaded.Name);

        // Writing again gives the same bytes: the order is canonical after the first write.
        Assert.Equal(OpjV2Writer.Write(legacy), OpjV2Writer.Write(loaded));
    }

    [Fact]
    public void Real_Rust_opj_round_trip_keeps_all_867_hooks()
    {
        var path = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_OPJ");
        Assert.SkipWhen(string.IsNullOrEmpty(path), "OXIDE_TEST_RUST_OPJ is not set");

        var (project, diagnostics) = LegacyOpjReader.Read(File.ReadAllBytes(path!));
        Assert.Empty(diagnostics);
        var legacy = project!.Layers.Single();

        var bytes = OpjV2Writer.Write(legacy);
        var loaded = ReadOk(bytes);

        var before = legacy.Manifests.SelectMany(static m => m.Hooks).OrderBy(static h => h.Id.Value, StringComparer.Ordinal).ToArray();
        var after = loaded.Manifests.SelectMany(static m => m.Hooks).OrderBy(static h => h.Id.Value, StringComparer.Ordinal).ToArray();
        Assert.Equal(867, after.Length);
        Assert.Equal(before, after);
        var legacyManifests = legacy.Manifests.OrderBy(static m => m.AssemblyName, StringComparer.Ordinal).ToArray();
        var loadedManifests = loaded.Manifests.OrderBy(static m => m.AssemblyName, StringComparer.Ordinal).ToArray();
        Assert.Equal(legacyManifests.Select(static m => m.AssemblyName), loadedManifests.Select(static m => m.AssemblyName));
        for (var i = 0; i < legacyManifests.Length; i++)
        {
            // The writer sorts modifiers and fields; the legacy file does not.
            Assert.Equal(legacyManifests[i].Modifiers.Length, loadedManifests[i].Modifiers.Length);
            Assert.True(legacyManifests[i].Modifiers.ToHashSet().SetEquals(loadedManifests[i].Modifiers));
            Assert.Equal(legacyManifests[i].Fields.Length, loadedManifests[i].Fields.Length);
            Assert.True(legacyManifests[i].Fields.ToHashSet().SetEquals(loadedManifests[i].Fields));
        }

        Assert.Equal(bytes, OpjV2Writer.Write(loaded));
        Assert.DoesNotContain((byte)'\r', bytes);
        TestContext.Current.SendDiagnosticMessage($"Rust.opj -> v2: {bytes.Length} bytes, {Text(bytes).Count(static c => c == '\n')} lines");
    }

    // ------------------------------------------------------------------ diagnostics

    private const string _oneHook = """
        {
          "schema": 2,
          "layer": { "name": "l", "role": "Base", "readOnly": false },
          "manifests": [
            { "assemblyName": "A.dll", "hooks": [
              { "type": "Simple", "id": "1111111111111111", "name": "Good", "hookName": "Good", "assemblyName": "A.dll", "typeName": "T", "signature": { "exposure": "Public", "returnType": "System.Void", "name": "Run", "parameters": [] }, "msilHash": "h", "order": 0, "injectionIndex": 1 },
              HOOK
            ] }
          ]
        }
        """;

    private static (Layer? Layer, ImmutableArray<Diagnostic> Diagnostics) ReadWithHook(string hook) =>
        OpjV2Reader.Read(Encoding.UTF8.GetBytes(_oneHook.Replace("HOOK", hook, StringComparison.Ordinal)));

    private static string Hook(string kind, string extra) =>
        $$"""{ "type": "{{kind}}", "id": "2222222222222222", "name": "Bad", "hookName": "Bad", "assemblyName": "A.dll", "typeName": "T", "signature": { "exposure": "Public", "returnType": "System.Void", "name": "Run", "parameters": [] }, "msilHash": "h", "order": 1 {{extra}} }""";

    [Fact]
    public void A_missing_InjectionIndex_is_a_diagnostic_with_a_position_and_the_other_hooks_still_load()
    {
        var (layer, diagnostics) = ReadWithHook(Hook("Simple", string.Empty));

        Assert.Equal(["Good"], layer!.Manifests.Single().Hooks.Select(static h => h.Name));
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticCodes.InvalidHook, diagnostic.Code);
        Assert.Equal(Severity.Error, diagnostic.Severity);
        Assert.Contains("injectionIndex", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal(7, diagnostic.Line);
        Assert.NotNull(diagnostic.Column);
        Assert.Equal("A.dll", diagnostic.Assembly);
    }

    [Fact]
    public void An_unknown_hook_type_a_wrong_property_type_and_a_bad_enum_each_skip_only_that_hook()
    {
        foreach (var bad in new[]
        {
            Hook("Weird", ", \"injectionIndex\": 1"),
            Hook("Simple", ", \"injectionIndex\": \"1\""),
            Hook("Simple", ", \"injectionIndex\": 1, \"returnBehavior\": 4294967297"),
            Hook("Simple", ", \"injectionIndex\": 1, \"returnBehavior\": \"Continue, ExitWhenValidType\""),
            Hook("Modify", ", \"injectionIndex\": 1, \"instructions\": [{ \"opCode\": \"nop\", \"opType\": \"Nope\" }]"),
            Hook("Modify", ", \"injectionIndex\": 1, \"instructions\": [{ \"opCode\": \"ldc_r8\", \"operand\": 1.5 }]"),
            "5",
            "null",
            "{}"
        })
        {
            var (layer, diagnostics) = ReadWithHook(bad);

            Assert.Equal(["Good"], layer!.Manifests.Single().Hooks.Select(static h => h.Name));
            var diagnostic = Assert.Single(diagnostics);
            Assert.StartsWith("OXP1", diagnostic.Code, StringComparison.Ordinal);
            Assert.NotNull(diagnostic.Line);
        }
    }

    [Theory]
    [InlineData("two\nlines")]
    [InlineData("windows\r\nlines")]
    [InlineData("trailing\n")]
    public void A_multi_line_FlagReason_of_a_modifier_or_new_field_round_trips(string reason)
    {
        var layer = OpjSamples.Layer();
        var manifest = layer.Manifests[0];
        layer = layer with
        {
            Manifests = layer.Manifests.SetItem(0, manifest with
            {
                Modifiers = [manifest.Modifiers[0] with { Flagged = true, FlagReason = reason }],
                Fields = [manifest.Fields[0] with { Flagged = true, FlagReason = reason }]
            })
        };

        Assert.Equal(layer, ReadOk(OpjV2Writer.Write(layer)));
    }

    [Fact]
    public void Modifiers_and_fields_that_differ_only_in_overload_details_are_ordered_independently_of_input_order()
    {
        var baseModifier = OpjSamples.Modifier("BasePlayer::Hurt") with { Type = ModifierType.Method };
        ModifierDefinition Overload(string parameter, string hash) => baseModifier with
        {
            MsilHash = hash,
            Signature = new ModifierSignature([Exposure.Public], "Hurt", "System.Void", [parameter])
        };

        ModifierDefinition[] modifiers =
        [
            Overload("System.Int32", "h1"),
            Overload("System.String", "h2"),
            Overload("System.Single", "h3"),
            baseModifier with { TargetExposure = [Exposure.Internal], Signature = baseModifier.Signature with { Exposure = [Exposure.Public] } },
            baseModifier with { TargetExposure = [Exposure.Public], Signature = baseModifier.Signature with { Exposure = [Exposure.Private] } }
        ];
        NewField[] fields =
        [
            new("F", "Assembly-CSharp.dll", "T", "System.Int32", false, null),
            new("F", "Assembly-CSharp.dll", "T", "System.String", false, null),
            new("F", "Assembly-CSharp.dll", "T", "System.Boolean", false, null)
        ];

        Layer Make(IEnumerable<ModifierDefinition> m, IEnumerable<NewField> f) =>
            new("l", LayerRole.Base, false, null, [new Manifest("Assembly-CSharp.dll", [], [.. m], [.. f])]);

        var expected = OpjV2Writer.Write(Make(modifiers, fields));
        foreach (var order in new[] { new[] { 4, 3, 2, 1, 0 }, new[] { 2, 0, 4, 1, 3 }, new[] { 1, 3, 0, 4, 2 } })
        {
            Assert.Equal(expected, OpjV2Writer.Write(Make(order.Select(i => modifiers[i]), order.Where(i => i < 3).Select(i => fields[i]))));
        }
    }

    [Fact]
    public void A_later_hook_with_the_same_id_is_skipped_with_a_positioned_error()
    {
        var (layer, diagnostics) = ReadWithHook(Hook("Simple", ", \"injectionIndex\": 1").Replace("2222222222222222", "1111111111111111", StringComparison.Ordinal));

        Assert.Equal(["Good"], layer!.Manifests.Single().Hooks.Select(static h => h.Name));
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticCodes.DuplicateHookId, diagnostic.Code);
        Assert.Equal(Severity.Error, diagnostic.Severity);
        Assert.Equal(7, diagnostic.Line);
        Assert.Equal(new HookId("1111111111111111"), diagnostic.Hook);
    }

    [Fact]
    public void A_later_hook_with_the_same_name_in_the_same_assembly_is_skipped_with_a_positioned_error()
    {
        var (layer, diagnostics) = ReadWithHook(Hook("Simple", ", \"injectionIndex\": 1").Replace("\"name\": \"Bad\"", "\"name\": \"Good\"", StringComparison.Ordinal));

        var hook = Assert.Single(layer!.Manifests.Single().Hooks);
        Assert.Equal("1111111111111111", hook.Id.Value);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticCodes.DuplicateHookName, diagnostic.Code);
        Assert.Equal(Severity.Error, diagnostic.Severity);
        Assert.Equal(7, diagnostic.Line);
    }

    [Fact]
    public void The_same_hook_name_in_different_assemblies_is_fine()
    {
        var second = OpjSamples.Layer();
        second = second with { Manifests = [second.Manifests[0], new Manifest("Other.dll", [OpjSamples.Simple() with { AssemblyName = "Other.dll", Id = new HookId("9999999999999999") }], [], [])] };

        Assert.Equal(second, ReadOk(OpjV2Writer.Write(second)));
    }

    [Fact]
    public void The_retired_ModifyRefArg_return_behavior_skips_the_hook_with_a_warning()
    {
        var (layer, diagnostics) = ReadWithHook(Hook("Simple", ", \"injectionIndex\": 1, \"returnBehavior\": \"ModifyRefArg\""));

        Assert.Single(layer!.Manifests.Single().Hooks);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticCodes.RetiredReturnBehavior, diagnostic.Code);
        Assert.Equal(Severity.Warning, diagnostic.Severity);
    }

    [Fact]
    public void A_missing_base_hook_is_reported_as_a_warning()
    {
        var (layer, diagnostics) = ReadWithHook(Hook("Simple", ", \"injectionIndex\": 1, \"baseHookName\": \"Nobody\""));

        Assert.Equal(2, layer!.Manifests.Single().Hooks.Length);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticCodes.MissingBaseHook, diagnostic.Code);
        Assert.Equal(Severity.Warning, diagnostic.Severity);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("42")]
    [InlineData("{\"schema\": 2}")]
    [InlineData("{\"schema\": 2, \"layer\": 5}")]
    [InlineData("{\"schema\": 2, \"layer\": {\"name\": \"l\"}, \"manifests\": 5}")]
    [InlineData("{\"schema\": \"two\", \"layer\": {\"name\": \"l\"}}")]
    public void Unusable_files_give_a_diagnostic_and_never_throw(string json)
    {
        var (_, diagnostics) = OpjV2Reader.Read(Encoding.UTF8.GetBytes(json));

        Assert.Contains(diagnostics, static d => d.Severity == Severity.Error);
    }

    [Fact]
    public void A_newer_schema_version_is_refused_with_its_own_code()
    {
        var (layer, diagnostics) = OpjV2Reader.Read("""{ "schema": 3, "layer": { "name": "l" }, "manifests": [] }"""u8.ToArray());

        Assert.Null(layer);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticCodes.UnsupportedSchema, diagnostic.Code);
        Assert.Equal(Severity.Error, diagnostic.Severity);
    }

    [Fact]
    public void Malformed_JSON_reports_line_and_column()
    {
        var (layer, diagnostics) = OpjV2Reader.Read(Encoding.UTF8.GetBytes("{\n  \"schema\": 2,\n  oops\n}"));

        Assert.Null(layer);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticCodes.MalformedJson, diagnostic.Code);
        Assert.Equal(3, diagnostic.Line);
    }

    [Fact]
    public void Schema_detection_tells_v1_from_v2_without_throwing()
    {
        Assert.Equal(2, OpjSchema.Detect(OpjV2Writer.Write(OpjSamples.Layer())));
        Assert.Null(OpjSchema.Detect(Encoding.UTF8.GetBytes(OpjSamples.V1Fixture)));
        Assert.Null(OpjSchema.Detect("{ nonsense"u8));
        Assert.Null(OpjSchema.Detect(ReadOnlySpan<byte>.Empty));
        Assert.Equal(7, OpjSchema.Detect("""{ "a": [1, {"schema": 9}], "schema": 7 }"""u8));
        Assert.Equal(2, OpjSchema.Detect([0xEF, 0xBB, 0xBF, .. "{\"schema\":2}"u8]));
    }
}
