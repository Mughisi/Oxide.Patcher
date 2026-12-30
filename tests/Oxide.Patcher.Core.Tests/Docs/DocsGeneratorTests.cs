using System.Text;
using System.Text.Json;
using Mono.Cecil;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Docs.Models;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Xunit;
using static Oxide.Patcher.Docs.DocsCorpus;
using static Oxide.Patcher.Patching.PatchEngineFixture;

namespace Oxide.Patcher.Docs;

/// <summary>
/// Docs generation: what the file says about each hook, how a hook that cannot be documented completely is shown, and that the output is stable.
/// </summary>
public sealed class DocsGeneratorTests
{
    private static async Task<(DocsData Data, DiagnosticList Diagnostics)> Generate(ResolvedProject project, Oxide.Patcher.Patching.EngineStore? store = null, ILocalNameSource? names = null)
    {
        var diagnostics = new DiagnosticList();
        store ??= Store((AssemblyFile, Source));

        // The CallHook overloads of the stand-in Oxide.Core name mscorlib types; a game folder has mscorlib.dll, so the in-memory patch run
        // (whose problems the docs pass on) can resolve them.
        if (!store.Exists("mscorlib.dll"))
        {
            store.Seed("mscorlib.dll", File.ReadAllBytes(Path.Combine(ReferenceDirectory(), "mscorlib.dll")));
        }

        var data = await new DocsGenerator(Engine(), names).GenerateAsync(project, store, diagnostics, null, TestContext.Current.CancellationToken);

        return (data, diagnostics);
    }

    private static ResolvedProject Corpus(params HookDefinition[] hooks) => Project(Manifest(AssemblyFile, hooks));

    private static DocsHook Documented(DocsData data, string name) => data.Hooks.Single(h => h.Name == name);

    private static string[] Pairs(IReadOnlyDictionary<string, string>? map) => map?.Select(p => $"{p.Key}={p.Value}").ToArray() ?? ["<null>"];

    // ------------------------------------------------------------------ the legacy file

    private static string LegacyPath()
    {
        const string relative = "tests/Oxide.Patcher.Core.Tests/Docs/legacy-docs.json";
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, relative)))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);

        return Path.Combine(directory.FullName, relative);
    }

    private static JsonDocument LegacyFile() => JsonDocument.Parse(File.ReadAllBytes(LegacyPath()));

    private static SortedSet<string> PropertyNames(JsonElement element, string path, SortedSet<string>? into = null)
    {
        into ??= [];
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                into.Add(path + "." + property.Name);
                if (property.Name is not ("HookParameters" or "Arguments"))
                {
                    PropertyNames(property.Value, path + "." + property.Name, into);
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                PropertyNames(item, path + "[]", into);
            }
        }

        return into;
    }

    [Fact]
    public async Task Docs_for_a_corpus_hook_contain_the_same_field_names_as_the_legacy_output()
    {
        // legacy-docs.json is what the legacy tool wrote for legacy-corpus.opj (the hooks of DocsCorpus) with -docs.
        using var legacy = LegacyFile();
        var (data, diagnostics) = await Generate(Project(Manifest(AssemblyFile, Hooks())));
        using var ours = JsonDocument.Parse(DocsJson.Serialize(data));

        var legacyNames = PropertyNames(legacy.RootElement, "$");
        var ourNames = PropertyNames(ours.RootElement, "$");

        Assert.Empty(diagnostics.Items);
        Assert.Empty(ourNames.Except(legacyNames));
        // The one name the new file lacks is the decompiled code: Core has no decompiler (see DocsGenerator).
        Assert.Equal(["$.Hooks[].CodeAfterInjection"], legacyNames.Except(ourNames));
    }

    [Fact]
    public async Task Every_documented_value_equals_the_legacy_value_except_the_name_of_a_local()
    {
        using var legacy = LegacyFile();
        var (data, _) = await Generate(Project(Manifest(AssemblyFile, Hooks())));

        var legacyHooks = legacy.RootElement.GetProperty("Hooks").EnumerateArray().ToList();
        Assert.Equal(legacyHooks.Count, data.Hooks.Length);
        foreach (var expected in legacyHooks)
        {
            var name = expected.GetProperty("Name").GetString()!;
            var actual = Documented(data, name);
            string? Text(string property) => expected.TryGetProperty(property, out var value) ? value.GetString() : null;

            Assert.Equal(expected.GetProperty("Type").GetInt32(), (int)actual.Type);
            Assert.Equal(Text("HookName"), actual.HookName);
            Assert.Equal(Text("HookDescription"), actual.HookDescription);
            Assert.Equal(Text("ReturnTypeOverwrite"), actual.ReturnTypeOverwrite);
            Assert.Equal(expected.GetProperty("ReturnBehavior").GetInt32(), (int)actual.ReturnBehavior);
            Assert.Equal(Text("TargetType"), actual.TargetType);
            Assert.Equal(Text("Category"), actual.Category);
            var method = expected.GetProperty("MethodData");
            Assert.Equal(method.GetProperty("MethodName").GetString(), actual.MethodData!.MethodName);
            Assert.Equal(method.GetProperty("ReturnType").GetString(), actual.MethodData.ReturnType);
            Assert.Equal(method.GetProperty("Arguments").EnumerateObject().Select(p => $"{p.Name}={p.Value.GetString()}"), Pairs(actual.MethodData.Arguments));

            var legacyArguments = expected.TryGetProperty("HookParameters", out var parameters)
                ? parameters.EnumerateObject().Select(p => $"{p.Name}={p.Value.GetString()}").ToArray()
                : ["<null>"];
            if (name == "OnPlayerLocal")
            {
                // The decompiler named the local 'num'; without one it is named after its type.
                Assert.Equal(["num=int", "amount=int"], legacyArguments);
                Assert.Equal(["int32=int", "amount=int"], Pairs(actual.HookParameters));
            }
            else
            {
                Assert.Equal(legacyArguments, Pairs(actual.HookParameters));
            }
        }
    }

    // ------------------------------------------------------------------ what the arguments and the return behaviour say

    [Fact]
    public async Task Argument_list_and_return_behaviour_text_match_the_hook_settings()
    {
        var (data, diagnostics) = await Generate(Project(Manifest(AssemblyFile, Hooks())));

        Assert.Empty(diagnostics.Items);
        var hurt = Documented(data, "OnPlayerHurt [new]");
        Assert.Equal(["instance=Player", "amount=int", "reason=string"], Pairs(hurt.HookParameters));
        Assert.Equal("bool", hurt.ReturnTypeOverwrite);
        Assert.Equal(ReturnBehavior.ExitWhenNonNull, hurt.ReturnBehavior);
        Assert.Equal(DocsHookType.Simple, hurt.Type);

        Assert.Equal(["instance=Player"], Pairs(Documented(data, "OnPlayerThis [x]").HookParameters));
        Assert.Equal(["level=int"], Pairs(Documented(data, "OnLevelReset").HookParameters));

        var disconnected = Documented(data, "OnPlayerDisconnected");
        Assert.Equal(["instance=Player", "reason=string", "Name=string"], Pairs(disconnected.HookParameters));
        Assert.Null(disconnected.ReturnTypeOverwrite);
        Assert.Equal(ReturnBehavior.Continue, disconnected.ReturnBehavior);

        // The method is shown as it is in the assembly.
        Assert.Equal("Hurt", hurt.MethodData!.MethodName);
        Assert.Equal("bool", hurt.MethodData.ReturnType);
        Assert.Equal(["amount=int", "reason=string"], Pairs(hurt.MethodData.Arguments));
    }

    [Fact]
    public async Task A_modify_hook_gets_its_arguments_from_the_instructions_and_the_override_string_when_there_is_one()
    {
        var (data, _) = await Generate(Project(Manifest(AssemblyFile, Hooks())));

        var heal = Documented(data, "OnPlayerHeal");
        Assert.Equal(DocsHookType.Modify, heal.Type);
        Assert.Equal(["instance=Player", "amount=int"], Pairs(heal.HookParameters));
        Assert.Equal(ReturnBehavior.Continue, heal.ReturnBehavior);
        Assert.Null(heal.ReturnTypeOverwrite);

        // ldfld replaces the argument it loads from: 'this' becomes the field.
        Assert.Equal(["Conn=Connection"], Pairs(Documented(data, "OnPlayerConn").HookParameters));

        // ArgumentOverride (docs only, 3.3.9): 'type name, type name : returnType'.
        var overridden = Documented(data, "OnPlayerHurtOverride");
        Assert.Equal(["amount=int", "reason=string"], Pairs(overridden.HookParameters));
        Assert.Equal("bool", overridden.ReturnTypeOverwrite);
        Assert.Equal(ReturnBehavior.UseArgumentString, overridden.ReturnBehavior);
    }

    [Fact]
    public async Task An_argument_override_names_unnamed_and_repeated_arguments_and_may_have_no_return_type()
    {
        var hook = Modify("OnX", "Player", Sig("Reset", "System.Void", "System.Int32"), "int, string a, string a",
            Ins("ldstr", OpType.String, "OnX"), Ins("call", OpType.Method, "Oxide.Core|Oxide.Core.Interface|CallHook(System.String)"), Ins("pop"));
        var empty = Modify("OnY", "Player", Sig("Reset", "System.Void", "System.Int32"), ": bool",
            Ins("ldstr", OpType.String, "OnY"), Ins("pop"));

        var (data, _) = await Generate(Corpus(hook, empty));

        var documented = Documented(data, "OnX");
        Assert.Equal(["oxide_1=int", "a=string", "oxide_2=string"], Pairs(documented.HookParameters));
        Assert.Null(documented.ReturnTypeOverwrite);
        Assert.Equal(ReturnBehavior.Continue, documented.ReturnBehavior);

        var onlyReturn = Documented(data, "OnY");
        Assert.Empty(onlyReturn.HookParameters!);
        Assert.Equal("bool", onlyReturn.ReturnTypeOverwrite);
    }

    [Fact]
    public async Task A_modify_hook_without_a_call_to_callhook_has_no_arguments_and_one_that_tests_the_result_returns_a_value()
    {
        var none = Modify("OnNone", "Player", Sig("Reset", "System.Void", "System.Int32"), null, Ins("nop"), Ins("ret"));
        var tested = Modify("OnTested", "Player", Sig("Reset", "System.Void", "System.Int32"), null,
            Ins("ldstr", OpType.String, "OnTested"), Ins("ldarg_0"), Ins("ldc_i4_0"), Ins("ldstr", OpType.String, "text"),
            Ins("call", OpType.Method, "Oxide.Core|Oxide.Core.Interface|CallHook(System.String,System.Object)"), Ins("brfalse_s", OpType.Instruction, 0));

        var (data, _) = await Generate(Corpus(none, tested));

        Assert.Null(Documented(data, "OnNone").HookParameters);
        var documented = Documented(data, "OnTested");
        Assert.Equal(["level=int", "condition=int", "str=string"], Pairs(documented.HookParameters));
        Assert.Equal(ReturnBehavior.ExitWhenNonNull, documented.ReturnBehavior);
        Assert.Null(documented.ReturnTypeOverwrite);
    }

    [Fact]
    public async Task Arguments_with_a_member_chain_and_names_that_repeat_are_resolved_like_the_legacy_tool()
    {
        var hook = Simple("OnChain", "Player", Sig("Disconnect", "System.Void", "System.String", "Connection")) with
        {
            ArgumentBehavior = ArgumentBehavior.UseArgumentString,
            ArgumentString = "a1, a1.Id, this.Conn, this.Conn.Name, a0, a0, true, bogus, a1.Missing"
        };

        var (data, diagnostics) = await Generate(Corpus(hook));

        // The docs show 'bogus' as Unknown like the legacy tool, but the patch run cannot apply the hook, and that is passed on.
        var forwarded = Assert.Single(diagnostics.Items);
        Assert.Equal(DiagnosticCodes.InvalidArgumentToken, forwarded.Code);
        Assert.Equal(hook.Id, forwarded.Hook);
        Assert.Equal(
            ["connection=Connection", "Id=int", "Conn=Connection", "Name=string", "reason=string", "reason2=string", "flag=bool", "Unknown=object", "connection2=Connection"],
            Pairs(Documented(data, "OnChain").HookParameters));
    }

    [Fact]
    public async Task A_return_mapping_in_the_argument_string_gives_the_return_type()
    {
        var hook = Simple("OnMapped", "Player", Sig("Disconnect", "System.Void", "System.String", "Connection")) with
        {
            ArgumentBehavior = ArgumentBehavior.UseArgumentString,
            ReturnBehavior = ReturnBehavior.UseArgumentString,
            ArgumentString = "a0 => a1"
        };

        var (data, _) = await Generate(Corpus(hook));

        var documented = Documented(data, "OnMapped");
        Assert.Equal(["reason=string"], Pairs(documented.HookParameters));
        Assert.Equal("Connection", documented.ReturnTypeOverwrite);
        Assert.Equal(ReturnBehavior.UseArgumentString, documented.ReturnBehavior);
    }

    [Fact]
    public async Task A_local_is_named_by_the_name_source_when_there_is_one()
    {
        var hook = Simple("OnLocal", "Player", Sig("Hurt", "System.Boolean", "System.Int32", "System.String")) with
        {
            ArgumentBehavior = ArgumentBehavior.UseArgumentString,
            ArgumentString = "l0, l9"
        };
        var names = new FakeNames(("Hurt", 0, "healthLeft"));

        var (data, diagnostics) = await Generate(Corpus(hook), names: names);

        // l9 is not a local of the method: the hook is listed with the reason.
        Assert.Null(Documented(data, "OnLocal").HookParameters);
        Assert.Contains("local 9", Documented(data, "OnLocal").Error, StringComparison.Ordinal);
        Assert.Equal(DiagnosticCodes.InvalidArgumentToken, Assert.Single(diagnostics.Items, d => d.Message.Contains("documented", StringComparison.Ordinal)).Code);
        Assert.Equal(DiagnosticCodes.InvalidArgumentReference, Assert.Single(diagnostics.Items, d => !d.Message.Contains("documented", StringComparison.Ordinal)).Code);

        var ok = hook with { Name = "OnLocalOk", HookName = "OnLocalOk", ArgumentString = "l0" };
        var (okData, _) = await Generate(Corpus(ok), names: names);
        Assert.Equal(["healthLeft=int"], Pairs(Documented(okData, "OnLocalOk").HookParameters));
    }

    [Fact]
    public async Task Generic_and_nested_types_are_written_readably_and_the_target_type_loses_its_arity()
    {
        var (data, _) = await Generate(Project(Manifest(AssemblyFile, Hooks())));

        var put = Documented(data, "OnBoxPut");
        Assert.Equal("Box", put.TargetType);
        Assert.Equal(["item=Box.T", "all=List<Box.T>"], Pairs(put.HookParameters));
        Assert.Equal(["instance=Box.Slot"], Pairs(Documented(data, "OnSlotFill").HookParameters));
    }

    // ------------------------------------------------------------------ which hooks are documented

    [Fact]
    public async Task Flagged_hooks_and_clones_of_flagged_hooks_are_skipped_and_other_clones_are_documented()
    {
        var sig = Sig("Reset", "System.Void", "System.Int32");
        var flagged = Simple("Flagged", "Player", sig) with { Flagged = true, FlagReason = "changed" };
        var cloneOfFlagged = Simple("CloneOfFlagged", "Player", sig) with { BaseHookName = "Flagged" };
        var parent = Simple("Parent", "Player", sig);
        var clone = Simple("Clone", "Player", sig) with { BaseHookName = "Parent" };
        var orphan = Simple("Orphan", "Player", sig) with { BaseHookName = "NoSuchHook" };
        var disabled = Simple("Disabled", "Player", sig);

        var (data, diagnostics) = await Generate(Corpus(flagged, cloneOfFlagged, parent, clone, orphan, disabled));

        Assert.Equal(["Clone", "Disabled", "Orphan", "Parent"], data.Hooks.Select(h => h.Name).Order(StringComparer.Ordinal));
        Assert.All(data.Hooks, h => Assert.Null(h.Error));
        Assert.DoesNotContain(diagnostics.Items, d => d.Severity == Severity.Error);
    }

    [Fact]
    public async Task Initialize_oxide_hooks_and_the_logging_hook_are_not_documented()
    {
        var sig = Sig("Reset", "System.Void", "System.Int32");
        var init = new InitOxideHook(HookId.From(AssemblyFile, "Player", sig, "InitOxide"), "InitOxide", "InitOxide", null, null, AssemblyFile, "Player", sig, "hash", false, null, null, 0, null) { InjectionIndex = 0 };
        var logging = Simple("InitLogging", "Player", sig);
        var normal = Simple("OnNormal", "Player", sig);

        var (data, _) = await Generate(Corpus(init, logging, normal));

        Assert.Equal("OnNormal", Assert.Single(data.Hooks).Name);
    }

    [Fact]
    public async Task A_csharp_hook_is_documented_with_its_name_method_and_source()
    {
        var signature = Sig("Hurt", "System.Boolean", "System.Int32", "System.String");
        var hook = new CSharpHook(HookId.From(AssemblyFile, "Player", signature, "OnCode [x]"), "OnCode [x]", "OnCode", "Written in C#", "Player",
            AssemblyFile, "Player", signature, "hash", false, null, null, 0, null)
        {
            InjectionIndex = 0,
            Source = ["if (Interface.CallHook(\"OnCode\", this, amount) != null)", "    return false;"],
            Usings = ["Oxide.Core"]
        };

        var (data, diagnostics) = await Generate(Corpus(hook));

        var documented = Assert.Single(data.Hooks);
        Assert.Equal(DocsHookType.CSharp, documented.Type);
        Assert.Equal("OnCode [x]", documented.Name);
        Assert.Equal("OnCode", documented.HookName);
        Assert.Equal("Written in C#", documented.HookDescription);
        Assert.Equal("Player", documented.Category);
        Assert.Equal("Player", documented.TargetType);
        Assert.Equal("Hurt", documented.MethodData!.MethodName);
        Assert.Equal("bool", documented.MethodData.ReturnType);
        Assert.Equal(["amount=int", "reason=string"], Pairs(documented.MethodData.Arguments));
        Assert.Equal("if (Interface.CallHook(\"OnCode\", this, amount) != null)\n    return false;", documented.Source);
        Assert.Null(documented.HookParameters);
        Assert.Null(documented.ReturnTypeOverwrite);
        Assert.Null(documented.Error);
        Assert.DoesNotContain(diagnostics.Items, d => d.Severity == Severity.Error);

        var read = Assert.Single(DocsJson.Deserialize(DocsJson.Serialize(data))!.Hooks);
        Assert.Equal(DocsHookType.CSharp, read.Type);
        Assert.Equal(documented.Source, read.Source);
    }

    // ------------------------------------------------------------------ hooks that cannot be documented completely

    [Theory]
    [InlineData(AssemblyFile, "Vanished")]
    [InlineData("Missing.dll", "Reset")]
    public async Task A_csharp_hook_without_its_method_or_assembly_still_has_its_source(string assembly, string method)
    {
        var signature = Sig(method, "System.Void", "System.Int32");
        var hook = new CSharpHook(HookId.From(assembly, "Player", signature, "OnCode"), "OnCode", "OnCode", null, null, assembly, "Player", signature, "hash", false, null, null, 0, null)
        {
            InjectionIndex = 0,
            Source = ["int a = 1;", "int b = a;"],
        };

        var (data, _) = await Generate(Project(Manifest(assembly, [hook])));

        var documented = Assert.Single(data.Hooks);
        Assert.NotNull(documented.Error);
        Assert.Null(documented.MethodData);
        Assert.Equal(DocsHookType.CSharp, documented.Type);
        Assert.Equal("int a = 1;\nint b = a;", documented.Source);
    }

    [Fact]
    public async Task Hooks_with_a_missing_method_are_listed_with_an_error_not_dropped()
    {
        var good = Simple("Good", "Player", Sig("Reset", "System.Void", "System.Int32")) with { ArgumentBehavior = ArgumentBehavior.JustParams, Category = "World" };
        var noMethod = Simple("NoMethod", "Player", Sig("Vanished", "System.Void")) with { Description = "Still described" };
        var noType = Simple("NoType", "Gone", Sig("Reset", "System.Void", "System.Int32"));
        var changedParameters = Simple("ChangedParameters", "Player", Sig("Reset", "System.Void", "System.Int64"));
        var noAssembly = Simple("NoAssembly", "Player", Sig("Reset", "System.Void", "System.Int32")) with { AssemblyName = "Missing.dll" };
        var project = Project(Manifest(AssemblyFile, [good, noMethod, noType, changedParameters]), Manifest("Missing.dll", [noAssembly]));

        var (data, diagnostics) = await Generate(project);

        Assert.Equal(5, data.Hooks.Length);
        Assert.Null(Documented(data, "Good").Error);
        Assert.Equal(["level=int"], Pairs(Documented(data, "Good").HookParameters));

        var missing = Documented(data, "NoMethod");
        Assert.Contains("Vanished", missing.Error, StringComparison.Ordinal);
        Assert.Equal("Still described", missing.HookDescription);
        Assert.Equal("NoMethod", missing.HookName);
        Assert.Null(missing.MethodData);
        Assert.Null(missing.HookParameters);
        Assert.Contains("'Gone'", Documented(data, "NoType").Error, StringComparison.Ordinal);
        Assert.Contains("Reset", Documented(data, "ChangedParameters").Error, StringComparison.Ordinal);
        Assert.Contains("Missing.dll", Documented(data, "NoAssembly").Error, StringComparison.Ordinal);

        var methodProblems = diagnostics.Items.Where(d => d.Code == DiagnosticCodes.HookMethodMissing).ToList();
        Assert.Equal(3, methodProblems.Count);
        Assert.All(methodProblems, d => Assert.Equal(Severity.Error, d.Severity));
        Assert.Contains(methodProblems, d => d.Hook == HookId.From(AssemblyFile, "Player", Sig("Vanished", "System.Void"), "NoMethod"));
        Assert.Contains(diagnostics.Items, d => d.Code == DiagnosticCodes.AssemblyMissing && d.Assembly == "Missing.dll");
    }

    [Fact]
    public async Task A_method_is_found_when_only_its_exposure_or_return_type_changed_and_overloads_are_told_apart()
    {
        const string source = """
            public class Player
            {
                internal int Score(int x) { return x; }
                public static implicit operator int(Player p) { return 1; }
                public static implicit operator long(Player p) { return 1; }
            }
            """;
        var store = Store((AssemblyFile, source));
        var hooked = Simple("OnScore", "Player", Sig("Score", "System.Void", "System.Int32")) with { ArgumentBehavior = ArgumentBehavior.JustParams };
        var toInt = Simple("OnToInt", "Player", new MethodSignature(MethodExposure.Public, "System.Int32", "op_Implicit", ["Player"])) with { ArgumentBehavior = ArgumentBehavior.JustParams };
        var toLong = Simple("OnToLong", "Player", new MethodSignature(MethodExposure.Public, "System.Int64", "op_Implicit", ["Player"])) with { ArgumentBehavior = ArgumentBehavior.JustParams };
        var ambiguous = Simple("OnEither", "Player", new MethodSignature(MethodExposure.Public, "System.String", "op_Implicit", ["Player"]));

        var (data, diagnostics) = await Generate(Corpus(hooked, toInt, toLong, ambiguous), store);

        Assert.Equal("int", Documented(data, "OnScore").MethodData!.ReturnType);
        Assert.Equal("int", Documented(data, "OnToInt").MethodData!.ReturnType);
        Assert.Equal("long", Documented(data, "OnToLong").MethodData!.ReturnType);
        Assert.Contains("2 methods", Documented(data, "OnEither").Error, StringComparison.Ordinal);

        // The ambiguous hook is reported once (the patch run said it first); the patch run also cannot apply OnScore, whose exposure changed.
        Assert.Equal(2, diagnostics.Items.Count);
        Assert.Single(diagnostics.Items, d => d.Hook == ambiguous.Id);
        Assert.Single(diagnostics.Items, d => d.Hook == hooked.Id && d.Code == DiagnosticCodes.HookMethodMissing);
    }

    [Fact]
    public async Task A_method_without_a_body_is_documented_unless_an_argument_needs_a_local()
    {
        const string source = "public abstract class Shape { public abstract int Area(int scale); }";
        var store = Store((AssemblyFile, source));
        var sig = Sig("Area", "System.Int32", "System.Int32");
        var plain = Simple("OnArea", "Shape", sig) with { ArgumentBehavior = ArgumentBehavior.JustParams };
        var local = Simple("OnAreaLocal", "Shape", sig) with { ArgumentBehavior = ArgumentBehavior.UseArgumentString, ArgumentString = "l0" };

        var (data, _) = await Generate(Corpus(plain, local), store);

        Assert.Equal(["scale=int"], Pairs(Documented(data, "OnArea").HookParameters));
        Assert.Contains("local 0", Documented(data, "OnAreaLocal").Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_instruction_that_refers_to_something_the_method_does_not_have_lists_the_hook_with_an_error()
    {
        var bad = Modify("OnBad", "Player", Sig("Reset", "System.Void", "System.Int32"), null,
            Ins("ldstr", OpType.String, "OnBad"), Ins("ldarg_s", OpType.Parameter, 7), Ins("call", OpType.Method, "Oxide.Core|Oxide.Core.Interface|CallHook(System.String,System.Object)"), Ins("pop"));
        var notANumber = Modify("OnNotANumber", "Player", Sig("Reset", "System.Void", "System.Int32"), null,
            Ins("ldstr", OpType.String, "OnNotANumber"), Ins("ldloc_s", OpType.Variable, null), Ins("call", OpType.Method, "Oxide.Core|Oxide.Core.Interface|CallHook(System.String,System.Object)"), Ins("pop"));

        var (data, diagnostics) = await Generate(Corpus(bad, notANumber));

        Assert.Contains("parameter 7", Documented(data, "OnBad").Error, StringComparison.Ordinal);
        Assert.Contains("ldloc_s", Documented(data, "OnNotANumber").Error, StringComparison.Ordinal);
        // Both documentation problems, plus the patch run's own reason for not applying OnBad.
        Assert.Equal(2, diagnostics.Items.Count(d => d.Code == DiagnosticCodes.InvalidInstructionOperand));
        Assert.Equal(DiagnosticCodes.OperandTargetUnreachable, Assert.Single(diagnostics.Items, d => d.Code != DiagnosticCodes.InvalidInstructionOperand).Code);
    }

    [Fact]
    public async Task An_argument_may_name_a_local_that_an_earlier_hook_of_the_method_introduced()
    {
        // OnPlayerHurt [new] returns a value, so the patcher gives Hurt a second local (a bool, as the return type); the original has only one.
        var first = Simple("OnFirst", "Player", Sig("Hurt", "System.Boolean", "System.Int32", "System.String")) with { ReturnBehavior = ReturnBehavior.ExitWhenNonNull, ArgumentBehavior = ArgumentBehavior.JustThis, Order = 0 };
        var second = Simple("OnSecond", "Player", Sig("Hurt", "System.Boolean", "System.Int32", "System.String")) with
        {
            ArgumentBehavior = ArgumentBehavior.UseArgumentString,
            ArgumentString = "l0, l1",
            Order = 1
        };

        var (data, diagnostics) = await Generate(Corpus(first, second));

        Assert.Empty(diagnostics.Items);
        Assert.Equal(["int32=int", "boolean=bool"], Pairs(Documented(data, "OnSecond").HookParameters));
    }

    [Fact]
    public async Task A_hook_that_cannot_be_applied_is_still_documented_from_the_method_as_it_is()
    {
        // The stand-in Oxide.Core is missing, so the patcher fails every Simple hook; their documentation does not need the patch.
        var store = Store((AssemblyFile, Source));
        store.Delete("Oxide.Core.dll");
        var hook = Simple("OnPlayerHurt [new]", "Player", Sig("Hurt", "System.Boolean", "System.Int32", "System.String")) with { ArgumentBehavior = ArgumentBehavior.JustParams };

        var (data, diagnostics) = await Generate(Corpus(hook), store);

        Assert.Equal(["amount=int", "reason=string"], Pairs(Documented(data, "OnPlayerHurt [new]").HookParameters));
        Assert.Null(Documented(data, "OnPlayerHurt [new]").Error);
        Assert.DoesNotContain(diagnostics.Items, d => d.Severity == Severity.Error);

        // One Warning says why: the per-hook failures the missing file causes are not repeated.
        var warning = Assert.Single(diagnostics.Items);
        Assert.Equal(DiagnosticCodes.OxideCoreUnavailable, warning.Code);
        Assert.Contains("Simple and C# hooks", warning.Message, StringComparison.Ordinal);
        Assert.Equal(Severity.Warning, warning.Severity);
        Assert.Contains("Oxide.Core.dll", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_failure_of_an_earlier_hook_is_passed_on_so_a_later_hook_that_names_its_local_is_explained()
    {
        // OnFirst would add the second local of Hurt, but its argument string is broken, so the patch run fails it; OnSecond names that local.
        var first = Simple("OnFirst", "Player", Sig("Hurt", "System.Boolean", "System.Int32", "System.String")) with
        {
            ReturnBehavior = ReturnBehavior.ExitWhenNonNull,
            ArgumentBehavior = ArgumentBehavior.UseArgumentString,
            ArgumentString = "a9",
            Order = 0
        };
        var second = Simple("OnSecond", "Player", Sig("Hurt", "System.Boolean", "System.Int32", "System.String")) with
        {
            ArgumentBehavior = ArgumentBehavior.UseArgumentString,
            ArgumentString = "l1",
            Order = 1
        };

        var (data, diagnostics) = await Generate(Corpus(first, second));

        Assert.NotNull(Documented(data, "OnSecond"));
        var firstId = first.Id;
        var forwarded = Assert.Single(diagnostics.Items, d => d.Hook == firstId && d.Code == DiagnosticCodes.InvalidArgumentReference);
        Assert.Equal(Severity.Error, forwarded.Severity);
        Assert.Contains("OnFirst", forwarded.Message, StringComparison.Ordinal);
        Assert.Equal(DiagnosticCodes.InvalidArgumentReference, diagnostics.Items[0].Code);
    }

    [Fact]
    public async Task Generation_can_be_cancelled()
    {
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        var generator = new DocsGenerator(Engine());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            generator.GenerateAsync(Project(Manifest(AssemblyFile, Hooks())), Store((AssemblyFile, Source)), new DiagnosticList(), null, cancel.Token));
    }

    [Fact]
    public async Task Progress_of_the_in_memory_patch_run_is_reported()
    {
        var progress = new ListProgress();

        await new DocsGenerator(Engine()).GenerateAsync(Project(Manifest(AssemblyFile, Hooks())), Store((AssemblyFile, Source)), new DiagnosticList(), progress, TestContext.Current.CancellationToken);

        Assert.Contains(progress.Items, p => p.Stage == Oxide.Patcher.Patching.PatchEngine.HooksStage);
    }

    private sealed class ListProgress : IProgress<Oxide.Patcher.Patching.Models.PatchProgress>
    {
        public List<Oxide.Patcher.Patching.Models.PatchProgress> Items { get; } = [];

        public void Report(Oxide.Patcher.Patching.Models.PatchProgress value) => Items.Add(value);
    }

    // ------------------------------------------------------------------ the file

    [Fact]
    public async Task Output_is_byte_identical_on_two_runs()
    {
        var project = Project(Manifest(AssemblyFile, Hooks()));

        var first = DocsJson.Serialize((await Generate(project)).Data);
        var second = DocsJson.Serialize((await Generate(project, Store((AssemblyFile, Source)))).Data);

        Assert.Equal(first, second);
        Assert.NotEmpty(first);
    }

    [Fact]
    public async Task Output_does_not_depend_on_the_order_the_hooks_were_written_in()
    {
        var hooks = Hooks();
        var forwards = DocsJson.Serialize((await Generate(Project(Manifest(AssemblyFile, hooks)))).Data);
        var backwards = DocsJson.Serialize((await Generate(Project(Manifest(AssemblyFile, hooks.Reverse())))).Data);

        Assert.Equal(forwards, backwards);
    }

    [Fact]
    public async Task The_file_is_indented_with_two_spaces_has_lf_line_ends_no_byte_order_mark_and_no_null_properties()
    {
        var (data, _) = await Generate(Project(Manifest(AssemblyFile, Hooks())));

        var bytes = DocsJson.Serialize(data);
        var text = Encoding.UTF8.GetString(bytes);

        Assert.NotEqual(0xEF, bytes[0]);
        Assert.DoesNotContain('\r', text);
        Assert.StartsWith("{\n  \"Hooks\": [\n    {\n      \"Type\": ", text, StringComparison.Ordinal);
        Assert.DoesNotContain("null", text, StringComparison.Ordinal);
        Assert.DoesNotContain("CodeAfterInjection", text, StringComparison.Ordinal);
        Assert.DoesNotContain("\"Error\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_entries_of_simple_and_modify_hooks_are_written_with_exactly_these_bytes()
    {
        var simple = Simple("OnSimple", "Player", Sig("Hurt", "System.Boolean", "System.Int32", "System.String")) with
        {
            Description = "A simple hook",
            Category = "Player",
            ArgumentBehavior = ArgumentBehavior.JustParams,
            ReturnBehavior = ReturnBehavior.ExitWhenNonNull
        };
        var modify = Modify("OnModify", "Player", Sig("Reset", "System.Void", "System.Int32"), "int level : bool",
            Ins("ldstr", OpType.String, "OnModify"), Ins("pop"));

        var (data, _) = await Generate(Corpus(simple, modify));

        const string expected = """
            {
              "Hooks": [
                {
                  "Type": 1,
                  "Name": "OnModify",
                  "HookName": "OnModify",
                  "HookParameters": {
                    "level": "int"
                  },
                  "ReturnTypeOverwrite": "bool",
                  "ReturnBehavior": 3,
                  "TargetType": "Player",
                  "Category": "Player",
                  "MethodData": {
                    "MethodName": "Reset",
                    "ReturnType": "void",
                    "Arguments": {
                      "level": "int"
                    }
                  }
                },
                {
                  "Type": 0,
                  "Name": "OnSimple",
                  "HookName": "OnSimple",
                  "HookDescription": "A simple hook",
                  "HookParameters": {
                    "amount": "int",
                    "reason": "string"
                  },
                  "ReturnTypeOverwrite": "bool",
                  "ReturnBehavior": 4,
                  "TargetType": "Player",
                  "Category": "Player",
                  "MethodData": {
                    "MethodName": "Hurt",
                    "ReturnType": "bool",
                    "Arguments": {
                      "amount": "int",
                      "reason": "string"
                    }
                  }
                }
              ]
            }
            """;
        Assert.Equal(Encoding.UTF8.GetBytes(expected.ReplaceLineEndings("\n")), DocsJson.Serialize(data));
    }

    [Fact]
    public async Task Names_with_brackets_angle_brackets_quotes_and_non_ascii_are_written_as_they_are_and_read_back()
    {
        const string source = """
            public class Player { public void Run(System.Collections.Generic.List<string> names, System.Collections.Generic.Dictionary<string, int[]> map) { } }
            """;
        var hook = Simple("OnPlayerConnected [new]", "Player", Sig("Run", "System.Void", "System.Collections.Generic.List`1<System.String>", "System.Collections.Generic.Dictionary`2<System.String,System.Int32[]>")) with
        {
            HookName = "On \"Joué\" <b>&</b> \\ [new]",
            Description = "Line one\nLine two\ttabbed <i>é</i>",
            ArgumentBehavior = ArgumentBehavior.JustParams
        };

        var (data, _) = await Generate(Corpus(hook), Store((AssemblyFile, source)));
        var bytes = DocsJson.Serialize(data);
        var text = Encoding.UTF8.GetString(bytes);
        var back = DocsJson.Deserialize(bytes)!;

        Assert.Equal(["names=List<string>", "map=Dictionary<string, int[]>"], Pairs(Documented(data, "OnPlayerConnected [new]").HookParameters));
        Assert.Contains("\"HookName\": \"On \\\"Joué\\\" <b>&</b> \\\\ [new]\"", text, StringComparison.Ordinal);
        Assert.Contains("\"names\": \"List<string>\"", text, StringComparison.Ordinal);
        Assert.Contains("Line one\\nLine two\\ttabbed <i>é</i>", text, StringComparison.Ordinal);
        var read = Assert.Single(back.Hooks);
        Assert.Equal("On \"Joué\" <b>&</b> \\ [new]", read.HookName);
        Assert.Equal("Line one\nLine two\ttabbed <i>é</i>", read.HookDescription);
        Assert.Equal(["names=List<string>", "map=Dictionary<string, int[]>"], Pairs(read.HookParameters));
        Assert.Equal(bytes, DocsJson.Serialize(back));
    }

    [Fact]
    public void A_legacy_docs_file_reads_and_a_file_that_is_not_docs_gives_null()
    {
        using var legacy = LegacyFile();

        var data = DocsJson.Deserialize(File.ReadAllBytes(LegacyPath()));

        Assert.NotNull(data);
        Assert.Equal(legacy.RootElement.GetProperty("Hooks").GetArrayLength(), data.Hooks.Length);
        Assert.Contains("Interface.CallHook(\"OnLevelReset\"", data.Hooks.Single(h => h.Name == "OnLevelReset").CodeAfterInjection, StringComparison.Ordinal);
        Assert.Null(DocsJson.Deserialize("not json"u8));
        Assert.Null(DocsJson.Deserialize("null"u8));
    }

    [Fact]
    public async Task An_empty_project_gives_an_empty_file_and_null_arguments_throw()
    {
        var empty = Project();
        var (data, diagnostics) = await Generate(empty);

        Assert.Empty(data.Hooks);
        Assert.Empty(diagnostics.Items);
        Assert.StartsWith("{\n  \"Hooks\": []", Encoding.UTF8.GetString(DocsJson.Serialize(data)), StringComparison.Ordinal);
        var generator = new DocsGenerator(Engine());
        await Assert.ThrowsAsync<ArgumentNullException>(() => generator.GenerateAsync(null!, Store(), new DiagnosticList(), null, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentNullException>(() => generator.GenerateAsync(empty, null!, new DiagnosticList(), null, TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<ArgumentNullException>(() => generator.GenerateAsync(empty, Store(), null!, null, TestContext.Current.CancellationToken));
        Assert.Throws<ArgumentNullException>(() => DocsJson.Serialize(null!));
    }

    [Fact]
    public async Task The_generator_is_usable_through_its_interface_and_does_not_change_the_input()
    {
        var store = Store((AssemblyFile, Source));
        var before = store.Files();

        var data = await ThroughInterface(new DocsGenerator(Engine()), Project(Manifest(AssemblyFile, Hooks())), store);

        Assert.Equal(Hooks().Length, data.Hooks.Length);
        Assert.Empty(store.Writes);
        Assert.Equal(before.Keys, store.Files().Keys);
    }

#pragma warning disable CA1859 // The test is about the interface.
    private static Task<DocsData> ThroughInterface(IDocsGenerator generator, ResolvedProject project, Oxide.Patcher.Patching.EngineStore store) =>
        generator.GenerateAsync(project, store, new DiagnosticList(), null, TestContext.Current.CancellationToken);
#pragma warning restore CA1859

    [Fact]
    public async Task Read_only_use_never_leaves_the_assembly_open_or_modified()
    {
        var store = Store((AssemblyFile, Source));
        var original = store.Read(AssemblyFile);

        _ = await Generate(Project(Manifest(AssemblyFile, Hooks())), store);

        Assert.Equal(original, store.Read(AssemblyFile));
        using var reread = store.Assembly(AssemblyFile);
        Assert.NotNull(reread.MainModule.GetType("Player"));
        Assert.IsType<ModuleDefinition>(reread.MainModule);
    }

    private sealed class FakeNames(params (string Method, int Index, string Name)[] names) : ILocalNameSource
    {
        public string? GetLocalName(MethodDefinition method, int index) =>
            names.Where(n => n.Method == method.Name && n.Index == index).Select(n => n.Name).FirstOrDefault();
    }
}
