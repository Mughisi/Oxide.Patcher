using System.Collections.Immutable;
using System.Text;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.Legacy;
using Xunit;

namespace Oxide.Patcher.Serialization;

public class LegacyOpjReaderTests
{
    private static string SimpleHookJson => """
        {
          "Type": "Simple",
          "Hook": {
            "InjectionIndex": 12,
            "ReturnBehavior": 1,
            "ArgumentBehavior": 3,
            "ArgumentString": "p0, 1",
            "HookTypeName": "Simple",
            "Name": "OnThing",
            "HookName": "OnThingHappened",
            "HookDescription": "Called when a thing happens",
            "AssemblyName": "Assembly-CSharp.dll",
            "TypeName": "Outer/Inner",
            "Flagged": true,
            "FlagReason": "Body changed",
            "Signature": {
              "Exposure": 2,
              "Name": "DoThing",
              "ReturnType": "System.Boolean",
              "Parameters": [ "System.Int32", "System.String" ]
            },
            "MSILHash": "abc=",
            "BaseHookName": null,
            "HookCategory": "Player"
          }
        }
        """;

    private static string ProjectJson(string hooks, string manifestExtras = "", string target = "D:\\\\Servers\\\\Rust\\\\Managed") =>
        $$"""
        {
          "Name": "Rust",
          "TargetDirectory": "{{target}}",
          "Manifests": [
            {
              "AssemblyName": "Assembly-CSharp.dll",
              "Hooks": [
        {{hooks}}
              ]{{manifestExtras}}
            }
          ]
        }
        """;

    private static string HookEntry(string name, string extra = "", string baseHook = "null", string type = "Simple") =>
        $$"""
        { "Type": "{{type}}", "Hook": { "InjectionIndex": 5, "Name": "{{name}}", "HookName": "{{name}}", "AssemblyName": "Assembly-CSharp.dll", "TypeName": "Foo", "Flagged": false, "Signature": { "Exposure": 2, "Name": "Bar", "ReturnType": "System.Void", "Parameters": [] }, "MSILHash": "h", "BaseHookName": {{baseHook}}, "HookCategory": "_Patches"{{extra}} } }
        """;

    private static (Project? Project, ImmutableArray<Diagnostic> Diagnostics) Read(string json, string? target = null) =>
        LegacyOpjReader.Read(Encoding.UTF8.GetBytes(json), target);

    private static HookDefinition[] Hooks(Project project) =>
        [.. project.Layers.Single().Manifests.SelectMany(static m => m.Hooks)];

    private static (int Line, int Column) PositionOf(string text, string needle)
    {
        var index = text.IndexOf(needle, StringComparison.Ordinal);
        Assert.True(index >= 0, $"'{needle}' is not in the test json");
        var line = 1;
        var lineStart = 0;
        for (var i = 0; i < index; i++)
        {
            if (text[i] == '\n')
            {
                line++;
                lineStart = i + 1;
            }
        }

        return (line, index - lineStart + 1);
    }

    [Fact]
    public void Reads_a_minimal_project_with_one_simple_hook()
    {
        var (project, diagnostics) = Read(ProjectJson(SimpleHookJson));

        Assert.Empty(diagnostics);
        Assert.NotNull(project);
        Assert.Equal("Rust", project.Name);
        Assert.Equal("D:\\Servers\\Rust\\Managed", project.TargetDirectory);
        Assert.Null(project.OxideCorePath);

        var layer = Assert.Single(project.Layers);
        Assert.Equal("legacy", layer.Name);
        Assert.Equal(LayerRole.Base, layer.Role);
        Assert.False(layer.ReadOnly);
        Assert.Null(layer.TargetBuild);

        var manifest = Assert.Single(layer.Manifests);
        Assert.Equal("Assembly-CSharp.dll", manifest.AssemblyName);
        var hook = Assert.IsType<SimpleHook>(Assert.Single(manifest.Hooks));
        Assert.Equal(12, hook.InjectionIndex);
        Assert.Equal(IndexBase.Modified, hook.IndexBase);
        Assert.Equal(ReturnBehavior.ExitWhenValidType, hook.ReturnBehavior);
        Assert.Equal(ArgumentBehavior.All, hook.ArgumentBehavior);
        Assert.Equal("p0, 1", hook.ArgumentString);
        Assert.Equal(0, hook.Order);
        Assert.Null(hook.Deprecation);
        Assert.Equal("OnThing", hook.Name);
        Assert.Equal("OnThingHappened", hook.HookName);
        Assert.Equal("Called when a thing happens", hook.Description);
        Assert.Equal("Player", hook.Category);
        Assert.Equal("Assembly-CSharp.dll", hook.AssemblyName);
        Assert.Equal("Outer/Inner", hook.TypeName);
        Assert.True(hook.Flagged);
        Assert.Equal("Body changed", hook.FlagReason);
        Assert.Equal("abc=", hook.MsilHash);
        Assert.Null(hook.BaseHookName);
        Assert.Null(hook.ContextFingerprint);
        Assert.False(hook.Disabled);
        Assert.Equal(
            new MethodSignature(MethodExposure.Public, "System.Boolean", "DoThing", ["System.Int32", "System.String"]),
            hook.Signature);
        Assert.Equal(HookId.From("Assembly-CSharp.dll", "Outer/Inner", hook.Signature, "OnThing"), hook.Id);
    }

    [Fact]
    public void Reads_modify_and_initoxide_hooks_and_deprecation()
    {
        var modify = HookEntry(
            "Patch",
            """
            , "RemoveCount": 2, "ArgumentOverride": "p0", "Instructions": [
              { "OpCode": "ldloc_0", "OpType": "None" },
              { "OpCode": "callvirt", "OpType": "Method", "Operand": "System|System.Net.Sockets.Socket|Close" },
              { "OpCode": "br_s", "OpType": "Instruction", "Operand": 3, "ReferencesNewInstruction": true },
              { "OpCode": "ldloc", "OpType": "Variable", "Operand": 4 },
              { "OpCode": "ldc_i4", "OpType": "Int32", "Operand": 9000000000 }
            ]
            """,
            type: "Modify").Replace("\"InjectionIndex\": 5", "\"InjectionIndex\": 22", StringComparison.Ordinal);
        var init = HookEntry("Init", type: "InitOxide").Replace("\"InjectionIndex\": 5", "\"InjectionIndex\": 81", StringComparison.Ordinal);
        var deprecated = HookEntry(
            "Old",
            """
            , "ReturnBehavior": 0, "ArgumentBehavior": 1, "Deprecation": { "ReplacementHook": "OnNew", "RemovalDate": "2026-03-01T00:00:00" }
            """);

        var (project, diagnostics) = Read(ProjectJson($"{modify},\n{init},\n{deprecated}"));

        Assert.Empty(diagnostics);
        Assert.NotNull(project);
        var hooks = Hooks(project);
        Assert.Equal(3, hooks.Length);

        var m = Assert.IsType<ModifyHook>(hooks[0]);
        Assert.Equal(22, m.InjectionIndex);
        Assert.Equal(2, m.RemoveCount);
        Assert.Equal("p0", m.ArgumentOverride);
        Assert.Equal(5, m.Instructions.Length);
        Assert.Equal(new InstructionData("ldloc_0", OpType.None, null, false), m.Instructions[0]);
        Assert.Equal(new InstructionData("callvirt", OpType.Method, "System|System.Net.Sockets.Socket|Close", false), m.Instructions[1]);
        Assert.Equal(new InstructionData("br_s", OpType.Instruction, 3L, true), m.Instructions[2]);
        Assert.Equal(new InstructionData("ldloc", OpType.Variable, 4L, false), m.Instructions[3]);
        Assert.Equal(9000000000L, m.Instructions[4].Operand);
        Assert.Equal(0, m.Order);

        var i = Assert.IsType<InitOxideHook>(hooks[1]);
        Assert.Equal(81, i.InjectionIndex);
        Assert.Equal(1, i.Order);

        var s = Assert.IsType<SimpleHook>(hooks[2]);
        Assert.Equal(2, s.Order);
        Assert.NotNull(s.Deprecation);
        Assert.Equal("OnNew", s.Deprecation.ReplacementHook);
        Assert.Equal(new DateTime(2026, 3, 1), s.Deprecation.RemovalDate);
        Assert.Equal(DateTimeKind.Utc, s.Deprecation.RemovalDate.Kind);
    }

    [Fact]
    public void Operands_are_normalised_to_null_string_or_long_and_other_shapes_fail_the_hook()
    {
        string Instruction(string name, string operand) =>
            HookEntry(name, $$"""
                , "Instructions": [ { "OpCode": "ldc_r4", "OpType": "Single"{{operand}} } ]
                """, type: "Modify");

        var (project, diagnostics) = Read(ProjectJson(
            $"{Instruction("A", ", \"Operand\": null")},\n{Instruction("B", ", \"Operand\": \"1.5\"")},\n{Instruction("C", ", \"Operand\": 7")}"));
        Assert.Empty(diagnostics);
        Assert.NotNull(project);
        var operands = Hooks(project).Select(static h => ((ModifyHook)h).Instructions[0].Operand).ToArray();
        Assert.Equal([null, "1.5", (object)7L], operands);
        Assert.IsType<long>(operands[2]);

        foreach (var bad in new[] { ", \"Operand\": 1.5", ", \"Operand\": true", ", \"Operand\": { }", ", \"Operand\": [1]" })
        {
            var (badProject, badDiagnostics) = Read(ProjectJson($"{Instruction("Bad", bad)},\n{HookEntry("Other")}"));
            Assert.NotNull(badProject);
            Assert.Equal(["Other"], Hooks(badProject).Select(static h => h.Name));
            var diagnostic = Assert.Single(badDiagnostics);
            Assert.Equal(DiagnosticCodes.InvalidHook, diagnostic.Code);
            Assert.Equal(Severity.Error, diagnostic.Severity);
            Assert.Contains("Bad", diagnostic.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Accepts_a_UTF8_BOM_and_CRLF_line_endings()
    {
        var json = ProjectJson(SimpleHookJson).Replace("\n", "\r\n", StringComparison.Ordinal);
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(json)).ToArray();
        Assert.Equal(0xEF, bytes[0]);

        var (project, diagnostics) = LegacyOpjReader.Read(bytes);

        Assert.Empty(diagnostics);
        Assert.NotNull(project);
        Assert.Single(Hooks(project));
    }

    [Fact]
    public void Target_directory_override_replaces_the_file_value()
    {
        var (project, diagnostics) = Read(ProjectJson(SimpleHookJson), "/srv/rust/Managed");
        Assert.Empty(diagnostics);
        Assert.Equal("/srv/rust/Managed", project!.TargetDirectory);

        var (kept, _) = Read(ProjectJson(SimpleHookJson), "  ");
        Assert.Equal("D:\\Servers\\Rust\\Managed", kept!.TargetDirectory);
    }

    [Fact]
    public void A_windows_style_target_directory_is_just_a_string_and_the_layer_name_is_configurable()
    {
        var (project, diagnostics) = LegacyOpjReader.Read(Encoding.UTF8.GetBytes(ProjectJson(SimpleHookJson)), layerName: "base");

        Assert.Empty(diagnostics);
        Assert.Equal("D:\\Servers\\Rust\\Managed", project!.TargetDirectory);
        Assert.Equal("base", project.Layers.Single().Name);
    }

    [Fact]
    public void Malformed_json_reports_line_and_column_and_the_hook_name()
    {
        var json = ProjectJson($"{HookEntry("Good1")},\n{HookEntry("Bad", ", \"ReturnBehavior\": 99")},\n{HookEntry("Good2")}");

        var (project, diagnostics) = Read(json);

        Assert.NotNull(project);
        Assert.Equal(["Good1", "Good2"], Hooks(project).Select(static h => h.Name));
        Assert.Equal([0, 2], Hooks(project).Select(static h => h.Order));

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticCodes.InvalidEnumValue, diagnostic.Code);
        Assert.Equal(Severity.Error, diagnostic.Severity);
        Assert.Contains("Bad", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("ReturnBehavior", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal("Assembly-CSharp.dll", diagnostic.Assembly);
        Assert.NotNull(diagnostic.Hook);
        Assert.Equal(
            HookId.From("Assembly-CSharp.dll", "Foo", new MethodSignature(MethodExposure.Public, "System.Void", "Bar", []), "Bad"),
            diagnostic.Hook.Value);
        var (line, column) = PositionOf(json, "99");
        Assert.Equal(line, diagnostic.Line);
        Assert.Equal(column, diagnostic.Column);
    }

    [Fact]
    public void A_hook_with_a_missing_name_or_unknown_type_is_reported_and_the_rest_load()
    {
        var noName = HookEntry("x").Replace("\"Name\": \"x\", ", string.Empty, StringComparison.Ordinal);
        var unknown = HookEntry("Weird", type: "Teleport");

        var (project, diagnostics) = Read(ProjectJson($"{noName},\n{unknown},\n{HookEntry("Fine")}"));

        Assert.NotNull(project);
        Assert.Equal(["Fine"], Hooks(project).Select(static h => h.Name));
        Assert.Equal(2, diagnostics.Length);
        Assert.All(diagnostics, static d =>
        {
            Assert.Equal(DiagnosticCodes.InvalidHook, d.Code);
            Assert.Equal(Severity.Error, d.Severity);
            Assert.NotNull(d.Line);
            Assert.NotNull(d.Column);
        });
        Assert.Contains("Teleport", diagnostics[1].Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Syntactically_invalid_json_returns_no_project_with_a_position()
    {
        var json = "{\n  \"Name\": \"Rust\",\n  \"Manifests\": [ oops ]\n}";

        var (project, diagnostics) = Read(json);

        Assert.Null(project);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticCodes.MalformedJson, diagnostic.Code);
        Assert.Equal(Severity.Error, diagnostic.Severity);
        Assert.Equal(3, diagnostic.Line);
        Assert.InRange(diagnostic.Column!.Value, 17, 22);
    }

    [Theory]
    [InlineData("4294967297")] // 2^32 + 1 would wrap to ExitWhenValidType through Enum.ToObject
    [InlineData("-4294967295")]
    [InlineData("1.5")]
    [InlineData("\"Continue, ExitWhenValidType\"")] // a flag list
    [InlineData("\"1\"")] // names only for string input
    [InlineData("\"\"")]
    [InlineData("true")]
    [InlineData("[]")]
    public void Out_of_range_and_non_name_enum_values_are_rejected_not_wrapped(string value)
    {
        var json = ProjectJson($"{HookEntry("Good1")},\n{HookEntry("Bad", $", \"ReturnBehavior\": {value}")}");

        var (project, diagnostics) = Read(json);

        Assert.Equal(["Good1"], Hooks(project!).Select(static h => h.Name));
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticCodes.InvalidEnumValue, diagnostic.Code);
        Assert.NotNull(diagnostic.Line);
    }

    [Theory]
    [InlineData("1", ReturnBehavior.ExitWhenValidType)]
    [InlineData("\"ExitWhenValidType\"", ReturnBehavior.ExitWhenValidType)]
    [InlineData("\"exitwhenvalidtype\"", ReturnBehavior.ExitWhenValidType)]
    [InlineData("0", ReturnBehavior.Continue)]
    [InlineData("4", ReturnBehavior.ExitWhenNonNull)]
    public void In_range_numbers_and_names_are_accepted(string value, ReturnBehavior expected)
    {
        var (project, diagnostics) = Read(ProjectJson(HookEntry("Good", $", \"ReturnBehavior\": {value}")));

        Assert.Empty(diagnostics);
        Assert.Equal(expected, Assert.IsType<SimpleHook>(Assert.Single(Hooks(project!))).ReturnBehavior);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("42")]
    [InlineData("{")]
    [InlineData("{\"Manifests\": 5}")]
    [InlineData("{\"Manifests\": [5, null, {}]}")]
    [InlineData("{\"Manifests\": [{\"AssemblyName\": \"a.dll\", \"Hooks\": [1, null, {}, {\"Type\": 5}, {\"Type\": \"Simple\"}, {\"Type\": \"Simple\", \"Hook\": 5}]}]}")]
    [InlineData("{\"Name\": 5, \"TargetDirectory\": [], \"Manifests\": []}")]
    [InlineData("\"\\ud800\"")]
    public void Garbage_never_throws(string json)
    {
        var (project, diagnostics) = Read(json);

        Assert.True(project is not null || diagnostics.Any(static d => d.Severity == Severity.Error));
    }

    [Fact]
    public void Invalid_utf8_and_binary_noise_never_throw()
    {
        var (project, diagnostics) = LegacyOpjReader.Read(new byte[] { 0x7B, 0x22, 0xFF, 0xFE, 0x22, 0x3A, 0x00, 0x80 });
        Assert.Null(project);
        Assert.Contains(diagnostics, static d => d.Code == DiagnosticCodes.MalformedJson);

        var deep = new string('[', 5000);
        var (deepProject, deepDiagnostics) = Read(deep);
        Assert.Null(deepProject);
        Assert.Contains(deepDiagnostics, static d => d.Code == DiagnosticCodes.MalformedJson);

        var (lone, loneDiagnostics) = Read("{\"Name\": \"\\ud800\", \"Manifests\": []}");
        Assert.True(lone is not null || loneDiagnostics.Length > 0);
    }

    [Fact]
    public void Property_names_are_matched_case_insensitively_like_the_legacy_loader()
    {
        var json = """
            { "name": "Lower", "targetdirectory": "/x", "manifests": [ { "assemblyname": "A.dll", "hooks": [
              { "type": "Simple", "hook": { "injectionindex": 3, "name": "H", "hookname": "H", "typename": "T",
                "signature": { "exposure": 2, "name": "M", "returntype": "System.Void", "parameters": [] } } } ] } ] }
            """;

        var (project, diagnostics) = Read(json);

        Assert.Empty(diagnostics);
        Assert.Equal("Lower", project!.Name);
        var hook = Assert.IsType<SimpleHook>(Assert.Single(Hooks(project)));
        Assert.Equal(3, hook.InjectionIndex);
        Assert.Equal("A.dll", hook.AssemblyName);
        Assert.Equal(string.Empty, hook.MsilHash);
    }

    [Fact]
    public void ModifyRefArg_hooks_are_reported_and_skipped()
    {
        var json = ProjectJson($"{HookEntry("Keep1")},\n{HookEntry("Retired", ", \"ReturnBehavior\": 2, \"ArgumentBehavior\": 1")},\n{HookEntry("Keep2")}");

        var (project, diagnostics) = Read(json);

        Assert.NotNull(project);
        Assert.Equal(["Keep1", "Keep2"], Hooks(project).Select(static h => h.Name));
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticCodes.RetiredReturnBehavior, diagnostic.Code);
        Assert.StartsWith("OXP1", diagnostic.Code, StringComparison.Ordinal);
        Assert.Equal(Severity.Warning, diagnostic.Severity);
        Assert.Contains("Retired", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("ModifyRefArg", diagnostic.Message, StringComparison.Ordinal);
        Assert.NotNull(diagnostic.Hook);
        Assert.Equal(PositionOf(json, "2, \"ArgumentBehavior\"").Line, diagnostic.Line);
    }

    [Fact]
    public void Base_hook_link_is_resolved_and_a_missing_base_is_reported()
    {
        var json = ProjectJson(
            $"{HookEntry("Base")},\n{HookEntry("Clone", baseHook: "\"Base\"")},\n{HookEntry("Orphan", baseHook: "\"Gone\"")}");

        var (project, diagnostics) = Read(json);

        Assert.NotNull(project);
        var hooks = Hooks(project);
        Assert.Equal(3, hooks.Length);
        Assert.Null(hooks[0].BaseHookName);
        Assert.Equal("Base", hooks[1].BaseHookName);
        Assert.Equal("Gone", hooks[2].BaseHookName);

        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticCodes.MissingBaseHook, diagnostic.Code);
        Assert.Equal(Severity.Warning, diagnostic.Severity);
        Assert.Contains("Gone", diagnostic.Message, StringComparison.Ordinal);
        Assert.Contains("Orphan", diagnostic.Message, StringComparison.Ordinal);
        Assert.Equal(hooks[2].Id, diagnostic.Hook);
        Assert.Equal(PositionOf(json, "\"Gone\"").Line, diagnostic.Line);
    }

    [Fact]
    public void A_base_hook_in_another_manifest_does_not_count()
    {
        var json = """
            { "Name": "P", "TargetDirectory": "", "Manifests": [
              { "AssemblyName": "A.dll", "Hooks": [ { "Type": "InitOxide", "Hook": { "InjectionIndex": 1, "Name": "Base", "HookName": "Base", "TypeName": "T", "Signature": { "Exposure": 2, "Name": "M", "ReturnType": "System.Void", "Parameters": [] } } } ] },
              { "AssemblyName": "B.dll", "Hooks": [ { "Type": "InitOxide", "Hook": { "InjectionIndex": 1, "Name": "Clone", "HookName": "Clone", "TypeName": "T", "BaseHookName": "Base", "Signature": { "Exposure": 2, "Name": "M", "ReturnType": "System.Void", "Parameters": [] } } } ] } ] }
            """;

        var (project, diagnostics) = Read(json);

        Assert.Equal(2, project!.Layers.Single().Manifests.Length);
        Assert.Equal(DiagnosticCodes.MissingBaseHook, Assert.Single(diagnostics).Code);
    }

    [Fact]
    public void Duplicate_names_in_one_assembly_are_reported_not_fatal()
    {
        var json = ProjectJson($"{HookEntry("Same")},\n{HookEntry("Same")},\n{HookEntry("Same (2)")},\n{HookEntry("Same")}");

        var (project, diagnostics) = Read(json);

        Assert.NotNull(project);
        var hooks = Hooks(project);
        Assert.Equal(["Same", "Same (3)", "Same (2)", "Same (4)"], hooks.Select(static h => h.Name));
        Assert.Equal(4, hooks.Select(static h => h.Id).Distinct().Count());
        Assert.Equal(4, hooks.Select(static h => h.Name).Distinct().Count());
        Assert.Equal([0, 1, 2, 3], hooks.Select(static h => h.Order));

        Assert.Equal(2, diagnostics.Length);
        Assert.All(diagnostics, static d =>
        {
            Assert.Equal(DiagnosticCodes.DuplicateHookName, d.Code);
            Assert.Equal(Severity.Warning, d.Severity);
            Assert.Contains("Same", d.Message, StringComparison.Ordinal);
            Assert.NotNull(d.Line);
        });
        Assert.Equal(hooks[1].Id, diagnostics[0].Hook);
        Assert.Equal(hooks[3].Id, diagnostics[1].Hook);
    }

    [Fact]
    public void Clones_resolve_to_the_first_hook_of_a_duplicated_name()
    {
        var json = ProjectJson($"{HookEntry("Same")},\n{HookEntry("Same")},\n{HookEntry("Clone", baseHook: "\"Same\"")}");

        var (project, diagnostics) = Read(json);

        Assert.Equal(DiagnosticCodes.DuplicateHookName, Assert.Single(diagnostics).Code);
        Assert.Equal("Same", Hooks(project!)[2].BaseHookName);
    }

    [Fact]
    public void Same_name_in_different_assemblies_is_not_a_duplicate()
    {
        var json = """
            { "Name": "P", "TargetDirectory": "", "Manifests": [
              { "AssemblyName": "A.dll", "Hooks": [ { "Type": "InitOxide", "Hook": { "InjectionIndex": 1, "Name": "Init", "HookName": "Init", "TypeName": "T", "Signature": { "Exposure": 2, "Name": "M", "ReturnType": "System.Void", "Parameters": [] } } } ] },
              { "AssemblyName": "B.dll", "Hooks": [ { "Type": "InitOxide", "Hook": { "InjectionIndex": 1, "Name": "Init", "HookName": "Init", "TypeName": "T", "Signature": { "Exposure": 2, "Name": "M", "ReturnType": "System.Void", "Parameters": [] } } } ] } ] }
            """;

        var (project, diagnostics) = Read(json);

        Assert.Empty(diagnostics);
        Assert.Equal(2, Hooks(project!).Select(static h => h.Id).Distinct().Count());
    }

    [Fact]
    public void Modifiers_and_new_fields_are_mapped_with_the_contract_signature_order()
    {
        var extras = """
            ,
              "Modifiers": [
                { "Name": "CodeLock::wrongCodes", "AssemblyName": "Assembly-CSharp.dll", "TypeName": "CodeLock", "Type": 0, "TargetExposure": [ 2 ], "Flagged": false,
                  "Signature": { "Exposure": [ 0, 4 ], "Name": "wrongCodes", "FullTypeName": "System.Int32 CodeLock::wrongCodes", "Parameters": [] }, "MSILHash": "" },
                { "Name": "Broken", "AssemblyName": "Assembly-CSharp.dll", "TypeName": "CodeLock", "Type": 17, "TargetExposure": [ 2 ],
                  "Signature": { "Exposure": [ 0 ], "Name": "x", "FullTypeName": "T", "Parameters": [] } },
                { "Name": "Bar::Run", "AssemblyName": "Assembly-CSharp.dll", "TypeName": "Outer/Bar", "Type": 1, "TargetExposure": [ 2 ], "Flagged": true, "FlagReason": "gone",
                  "Signature": { "Exposure": [ 1 ], "Name": "Run", "FullTypeName": "System.Void", "Parameters": [ "System.Int32" ] }, "MSILHash": "q=" }
              ],
              "Fields": [
                { "Name": "IPlayer", "AssemblyName": "Assembly-CSharp.dll", "TypeName": "BasePlayer", "FieldType": "Oxide.Core|Oxide.Core.Libraries.Covalence.IPlayer", "Flagged": false },
                { "Name": "NoType", "AssemblyName": "Assembly-CSharp.dll", "TypeName": "BasePlayer", "Flagged": false }
              ]
            """;

        var (project, diagnostics) = Read(ProjectJson(HookEntry("H"), extras));

        Assert.NotNull(project);
        var manifest = project.Layers.Single().Manifests.Single();

        Assert.Equal(2, manifest.Modifiers.Length);
        var field = manifest.Modifiers[0];
        Assert.Equal("CodeLock::wrongCodes", field.Name);
        Assert.Equal(ModifierType.Field, field.Type);
        Assert.Equal([Exposure.Public], field.TargetExposure);
        Assert.Equal(
            new ModifierSignature([Exposure.Private, Exposure.Static], "wrongCodes", "System.Int32 CodeLock::wrongCodes", []),
            field.Signature);
        Assert.Equal(string.Empty, field.MsilHash);
        Assert.False(field.Flagged);
        Assert.Null(field.FlagReason);

        var method = manifest.Modifiers[1];
        Assert.Equal("Outer/Bar", method.TypeName);
        Assert.Equal(ModifierType.Method, method.Type);
        Assert.True(method.Flagged);
        Assert.Equal("gone", method.FlagReason);
        Assert.Equal("Run", method.Signature.Name);
        Assert.Equal("System.Void", method.Signature.FullTypeName);
        Assert.Equal(["System.Int32"], method.Signature.Parameters);
        Assert.Equal([Exposure.Protected], method.Signature.Exposure);
        Assert.Equal("q=", method.MsilHash);

        var newField = Assert.Single(manifest.Fields);
        Assert.Equal(
            new NewField("IPlayer", "Assembly-CSharp.dll", "BasePlayer", "Oxide.Core|Oxide.Core.Libraries.Covalence.IPlayer", false, null),
            newField);

        Assert.Equal(2, diagnostics.Length);
        Assert.Equal(DiagnosticCodes.InvalidEnumValue, diagnostics[0].Code);
        Assert.Contains("Broken", diagnostics[0].Message, StringComparison.Ordinal);
        Assert.NotNull(diagnostics[0].Line);
        Assert.Equal(DiagnosticCodes.InvalidField, diagnostics[1].Code);
        Assert.Contains("NoType", diagnostics[1].Message, StringComparison.Ordinal);
        Assert.NotNull(diagnostics[1].Line);
    }

    [Fact]
    public void Real_Rust_opj_imports_867_hooks_with_unique_ids()
    {
        var path = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_OPJ");
        Assert.SkipWhen(string.IsNullOrEmpty(path), "OXIDE_TEST_RUST_OPJ is not set");

        var (project, diagnostics) = LegacyOpjReader.Read(File.ReadAllBytes(path!));

        Assert.NotNull(project);
        Assert.DoesNotContain(diagnostics, static d => d.Severity == Severity.Error);
        Assert.Empty(diagnostics);
        var manifests = project.Layers.Single().Manifests;
        Assert.Equal(7, manifests.Length);
        var hooks = Hooks(project);
        Assert.Equal(867, hooks.Length);
        Assert.Equal(867, hooks.Select(static h => h.Id).Distinct().Count());
        Assert.Equal(172, hooks.Count(static h => h.BaseHookName is not null));
        Assert.Equal(30, hooks.Count(static h => h.TypeName.Contains('/', StringComparison.Ordinal)));
        Assert.Equal(1508, manifests.Sum(static m => m.Modifiers.Length));
        Assert.Equal(4, manifests.Sum(static m => m.Fields.Length));
        Assert.All(manifests, static m =>
            Assert.Equal(m.Hooks.Length, m.Hooks.Select(static h => h.Name).Distinct().Count()));

        var operands = hooks.OfType<ModifyHook>().SelectMany(static h => h.Instructions).Select(static i => i.Operand);
        Assert.All(operands, static o => Assert.True(o is null or string or long));
    }
}
