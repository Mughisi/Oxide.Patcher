using System.Buffers.Binary;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Verification.Models;
using Oxide.Patcher.Verification.Review;
using Xunit;
using static Oxide.Patcher.Patching.PatchEngineFixture;

namespace Oxide.Patcher.Authoring.Tests;

/// <summary>
/// C# hooks in a patch run: the engine with the C# applier, over a small game folder.
/// </summary>
public sealed class CSharpHookApplierTests
{
    private const string _game = "Game.dll";

    // An unoptimised build: "half" is local 0 and "text" local 1.
    private const string _source = """
        public class Player
        {
            private int health = 10;
            public int Hurt(int amount) { int half = amount / 2; string text = "hurt"; Log(text); health -= half; return health; }
            public void Log(string text) { }
            public void Tick() { Log("tick"); }
        }
        """;

    private static readonly MethodSignature _hurt = Signature("Hurt", returnType: "System.Int32", parameters: "System.Int32");
    private static readonly MethodSignature _tick = Signature("Tick");
    private static readonly SnippetLocal _half = new("half", 0, "System.Int32");

    private static CSharpHook Hook(MethodSignature method, string name, string source, int index = 0, int order = 0, params SnippetLocal[] locals) =>
        new(HookId.From(_game, "Player", method, name), name, name, null, null, _game, "Player", method, string.Empty, false, null, null, order, null)
        {
            InjectionIndex = index,
            Source = [.. source.Split('\n')],
            Usings = ["Oxide.Core"],
            Locals = [.. locals],
        };

    private static Task<PatchReport> Patch(EngineStore store, params HookDefinition[] hooks) => Patch(store, Project(Manifest(_game, hooks)));

    private static Task<PatchReport> Patch(EngineStore store, Layers.Models.ResolvedProject project) =>
        Run(Engine(null, new CSharpHookApplier()), project, store, new PatchOptions(Verify: true));

    private static MethodDefinition Method(EngineStore store, string name) =>
        store.Assembly(_game).MainModule.GetType("Player").Methods.Single(m => m.Name == name);

    private static int At(EngineStore store, string method, Func<Instruction, bool> which)
    {
        var instructions = Method(store, method).Body.Instructions;

        return instructions.IndexOf(instructions.First(which));
    }

    // The statement that logs, behind the first use of "half".
    private static int LogCall(EngineStore store) => At(store, "Hurt", i => i.OpCode.Code == Code.Ldstr) + 2;

    private static void AssertApplied(PatchReport report)
    {
        Assert.All(report.Hooks, hook => Assert.True(hook.Outcome == HookOutcome.Applied, hook.Reason));
        Assert.Empty(report.Diagnostics);
    }

    private static HookResult AssertFailed(PatchReport report, string name, string code)
    {
        var result = Assert.Single(report.Hooks, hook => hook.Name == name);
        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.Contains(report.Diagnostics, d => d.Code == code && d.Hook == result.Id && d.Severity == Severity.Error);

        return result;
    }

    [Fact]
    public async Task A_patch_run_applies_a_csharp_hook_and_verify_accepts_it()
    {
        var store = Store((_game, _source));
        var hook = Hook(_hurt, "OnHurt", "if (Interface.CallHook(\"OnHurt\", this, half) != null)\n{\n    return health;\n}", LogCall(store), locals: _half);

        var report = await Patch(store, hook);

        AssertApplied(report);
        Assert.Contains(Lines(store, _game, "Player", "Hurt"), line => line.Contains("CallHook", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(CSharpHookMode.Insert, 0, "Log(\"new\");", true)]
    [InlineData(CSharpHookMode.Replace, 3, "Log(\"new\");", false)]
    [InlineData(CSharpHookMode.ReplaceBody, 0, "Log(\"new\");", false)]
    public async Task The_mode_decides_what_stays_of_the_method(CSharpHookMode mode, int count, string source, bool keepsTheOld)
    {
        var store = Store((_game, _source));
        var index = mode == CSharpHookMode.ReplaceBody ? 0 : At(store, "Tick", i => i.OpCode.Code == Code.Ldarg_0);

        var report = await Patch(store, Hook(_tick, "OnTick", source, index) with { Mode = mode, ReplaceCount = count });

        AssertApplied(report);
        var strings = Method(store, "Tick").Body.Instructions.Select(i => i.Operand).OfType<string>();
        Assert.Equal(keepsTheOld ? ["new", "tick"] : ["new"], strings);
    }

    [Fact]
    public async Task Two_csharp_hooks_on_one_method_both_apply()
    {
        var store = Store((_game, _source));
        var at = LogCall(store);
        var first = Hook(_hurt, "First", "int twice = half * 2;\nInterface.CallHook(\"First\", twice);", at, locals: _half);
        var second = Hook(_hurt, "Second", "string own = \"second\" + half;\nInterface.CallHook(\"Second\", own);", at, 1, _half);

        var report = await Patch(store, first, second);

        AssertApplied(report);
        var strings = Method(store, "Hurt").Body.Instructions.Select(i => i.Operand).OfType<string>().ToList();
        Assert.Contains("First", strings);
        Assert.Contains("Second", strings);
    }

    [Theory]
    [InlineData(1, "System.Int32", null)]
    [InlineData(9, "System.Int32", null)]
    [InlineData(-1, "System.Int32", null)]
    [InlineData(0, "System.String", null)]
    [InlineData(0, "System.Int32", "half")]
    public async Task A_local_that_moved_fails_the_hook_by_name(int index, string type, string? field)
    {
        var store = Store((_game, _source));
        var hook = Hook(_hurt, "OnHurt", "Interface.CallHook(\"OnHurt\", half);", LogCall(store), locals: new SnippetLocal("half", index, type, field));

        var report = await Patch(store, hook, Hook(_tick, "OnTick", "Interface.CallHook(\"OnTick\");"));

        Assert.Contains("'half'", AssertFailed(report, "OnHurt", DiagnosticCodes.SnippetLocalMoved).Reason, StringComparison.Ordinal);
        Assert.Equal(HookOutcome.Applied, report.Hooks[1].Outcome);
    }

    [Fact]
    public async Task A_local_is_gone_behind_a_hook_that_replaced_the_whole_body()
    {
        var store = Store((_game, _source));
        var first = Hook(_hurt, "First", "int other = 5;\nLog(\"new\");\nreturn other + amount;") with { Mode = CSharpHookMode.ReplaceBody };
        var second = Hook(_hurt, "Second", "Interface.CallHook(\"Second\", half);", 0, 1, _half);
        var third = Hook(_hurt, "Third", "Interface.CallHook(\"Third\", amount);", 0, 2);

        var report = await Patch(store, first, second, third);

        Assert.Contains("'half'", AssertFailed(report, "Second", DiagnosticCodes.SnippetLocalMoved).Reason, StringComparison.Ordinal);
        Assert.Equal([HookOutcome.Applied, HookOutcome.Failed, HookOutcome.Applied], Outcomes(report));
    }

    [Fact]
    public async Task A_compile_error_fails_only_that_hook_and_gives_its_line()
    {
        var store = Store((_game, _source));
        var good = Hook(_hurt, "Good", "Interface.CallHook(\"Good\");");
        var bad = Hook(_hurt, "Bad", "int a = 1;\nint b = nothing;\nint c = neither;", 0, 1);

        var report = await Patch(store, good, bad);

        var reason = AssertFailed(report, "Bad", DiagnosticCodes.SnippetDoesNotCompile).Reason;
        Assert.Contains("line 2", reason, StringComparison.Ordinal);
        Assert.Contains("nothing", reason, StringComparison.Ordinal);
        Assert.DoesNotContain("neither", reason, StringComparison.Ordinal);
        Assert.Equal(HookOutcome.Applied, report.Hooks[0].Outcome);
        Assert.DoesNotContain(Method(store, "Hurt").Body.Instructions, i => i.Operand is string text && text == "Bad");
    }

    [Fact]
    public async Task Code_that_cannot_be_woven_fails_as_not_supported()
    {
        var store = Store((_game, _source));
        var lambda = Hook(_hurt, "Lambda", "Log(\"a\");\nSystem.Action run = () => Log(\"b\");");
        var first = Hook(_tick, "First", "Log(\"first\");");
        var late = Hook(_tick, "Late", "Log(\"late\");", 0, 1) with { Mode = CSharpHookMode.ReplaceBody };

        var report = await Patch(store, lambda, first, late);

        Assert.Contains("line 2", AssertFailed(report, "Lambda", DiagnosticCodes.SnippetNotSupported).Reason, StringComparison.Ordinal);
        Assert.Contains("earlier hook", AssertFailed(report, "Late", DiagnosticCodes.SnippetNotSupported).Reason, StringComparison.Ordinal);
        Assert.Equal(HookOutcome.Applied, Assert.Single(report.Hooks, hook => hook.Name == "First").Outcome);
    }

    [Fact]
    public async Task Without_Oxide_Core_the_hook_fails_and_the_message_names_it()
    {
        var complete = Store((_game, _source));
        var store = new EngineStore();
        store.Seed("System.Runtime.dll", complete.Read("System.Runtime.dll"));
        store.Seed(_game, complete.Read(_game));
        var modify = Modify(_game, "Player", _tick, "Other", 0, [new InstructionData("nop", OpType.None, null, false)]);

        var report = await Patch(store, Hook(_hurt, "OnHurt", "Log(\"new\");"), modify);

        Assert.Contains("Oxide.Core", AssertFailed(report, "OnHurt", DiagnosticCodes.OxideCoreUnavailable).Reason, StringComparison.Ordinal);
        Assert.Equal(HookOutcome.Applied, Assert.Single(report.Hooks, hook => hook.Name == "Other").Outcome);
    }

    [Fact]
    public async Task A_snippet_can_use_a_new_field_of_the_project()
    {
        var store = Store((_game, _source));
        var hook = Hook(_hurt, "OnHurt", "lastHook = Interface.CallHook(\"OnHurt\");");
        var field = Field(_game, "Player", "lastHook", "System.Runtime|System.Object");

        var report = await Patch(store, Project(Manifest(_game, [hook], fields: [field])));

        AssertApplied(report);
        Assert.Contains(Method(store, "Hurt").Body.Instructions, i => i.Operand is FieldReference { Name: "lastHook" });
    }

    [Fact]
    public async Task Two_runs_write_identical_assemblies()
    {
        var hooks = new HookDefinition[]
        {
            Hook(_hurt, "First", "foreach (var c in \"ab\")\n{\n    Interface.CallHook(\"First\", c, half);\n}", LogCall(Store((_game, _source))), locals: _half),
            Hook(_tick, "Second", "Interface.CallHook(\"Second\", health.ToString());"),
        };
        var one = Store((_game, _source));
        var two = Store((_game, _source));

        AssertApplied(await Patch(one, hooks));
        AssertApplied(await Patch(two, hooks));
        var first = one.Read(_game);

        // In place again: the game's file is the patched one now.
        AssertApplied(await Patch(one, hooks));

        Assert.Equal(first, two.Read(_game));
        Assert.Equal(first, one.Read(_game));
    }

    [Fact]
    public async Task Code_sees_another_assembly_as_the_game_shipped_it_also_after_that_was_patched()
    {
        const string library = "Library.dll";
        const string shared = "public class Shared { private object Secret; public static int Open; }";
        var store = Store((_game, _source), (library, shared));
        var project = Project(
            Manifest(_game, [Hook(_tick, "Open", "Shared.Open = 1;"), Hook(_hurt, "Secret", "new Shared().Secret = null;")]),
            Manifest(library, modifiers: [Modifier(library, ModifierType.Field, "Shared", "Secret", Exposure.Private, Exposure.Public)]));

        var first = await Patch(store, project);
        var second = await Patch(store, project);

        Assert.All(first.Modifiers, modifier => Assert.Equal(HookOutcome.Applied, modifier.Outcome));
        Assert.True(store.Assembly(library).MainModule.GetType("Shared").Fields.Single(f => f.Name == "Secret").IsPublic);
        Assert.Equal([HookOutcome.Applied, HookOutcome.Failed], Outcomes(first));
        Assert.Equal(first.Hooks.Select(hook => hook.Reason), second.Hooks.Select(hook => hook.Reason));
        Assert.Contains("'Secret'", first.Hooks[1].Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_file_that_is_no_assembly_and_a_renamed_copy_do_not_disturb_the_references()
    {
        var store = Store((_game, _source), ("Library.dll", "public static class Shared { public static int Now; }"));
        store.Seed("native.dll", [0x4D, 0x5A, 1, 2, 3]);
        store.Seed("Library - Copy.dll", Store(("Library.dll", "public static class Shared { public static int Before; }")).Read("Library.dll"));

        AssertApplied(await Patch(store, Hook(_tick, "OnTick", "Shared.Now = 1;")));
    }

    [Theory]
    [InlineData("other=", CSharpHookMode.Insert, true, true)]
    [InlineData("other=", CSharpHookMode.Insert, false, false)]
    [InlineData("other=", CSharpHookMode.ReplaceBody, true, false)]
    [InlineData("", CSharpHookMode.Insert, true, false)]
    [InlineData(null, CSharpHookMode.Insert, true, false)]
    public async Task Code_that_reads_locals_of_a_method_it_was_not_written_for_applies_with_a_warning(string? hash, CSharpHookMode mode, bool readsLocals, bool warns)
    {
        var store = Store((_game, _source));
        var hook = Hook(_hurt, "Reads", mode == CSharpHookMode.Insert ? "Interface.CallHook(\"Reads\");" : "return amount;", locals: readsLocals ? [_half] : []) with
        {
            Mode = mode,
            MsilHash = hash ?? MethodHasher.Hash(Method(store, "Hurt")),
        };

        var report = await Patch(store, hook);

        Assert.Equal([HookOutcome.Applied], Outcomes(report));
        if (warns)
        {
            var warning = Assert.Single(report.Diagnostics);
            Assert.Equal((DiagnosticCodes.SnippetLocalsUnchecked, Severity.Warning, hook.Id), (warning.Code, warning.Severity, warning.Hook!.Value));
            Assert.Contains("half (local 0)", warning.Message, StringComparison.Ordinal);
        }
        else
        {
            Assert.Empty(report.Diagnostics);
        }
    }

    [Fact]
    public async Task The_code_of_an_earlier_hook_is_no_change_of_the_method()
    {
        const string source = """
            public class Player
            {
                public int Hurt(int amount) { int half = 0; while (half < amount) { half++; } return half; }
                public void Log(string text) { }
            }
            """;
        var store = Store((_game, source));
        var hash = MethodHasher.Hash(Method(store, "Hurt"));
        var replaced = At(store, "Hurt", i => i.OpCode.Code == Code.Ldloc_0);
        var target = Method(store, "Hurt").Body.Instructions.Select(i => i.Operand).OfType<Instruction>().Min(i => i.Offset);
        var branched = At(store, "Hurt", i => i.Offset == target);

        // In front of what the loop jumps back to, so that the jump is moved to the new code.
        var first = Hook(_hurt, "First", "Log(\"first\");", Math.Min(replaced, branched));
        var second = Hook(_hurt, "Second", "Interface.CallHook(\"Second\", half);", 0, 1, _half) with { MsilHash = hash };

        AssertApplied(await Patch(store, first, second));
    }

    [Fact]
    public async Task Locals_do_not_matter_to_code_that_replaces_the_whole_method()
    {
        var store = Store((_game, _source));
        var hook = Hook(_hurt, "Whole", "return amount;", locals: new SnippetLocal("gone", 9, "System.String")) with { Mode = CSharpHookMode.ReplaceBody };

        AssertApplied(await Patch(store, hook));
    }

    [Theory]
    [InlineData(2u, 1u, true)]
    [InlineData(1u, 1u, false)]
    [InlineData(0u, 1u, false)]
    [InlineData(2u, 0u, false)]
    public async Task A_pristine_copy_of_another_build_is_not_compiled_against(uint build, uint originalBuild, bool usesTheFile)
    {
        const string library = "Library.dll";
        var store = Store((_game, _source), (library, "public static class Shared { public static int Now; }"));
        store.Seed("Library_Original.dll", Stamp(Store((library, "public static class Shared { public static int Before; }")).Read(library), originalBuild));
        store.Seed(library, Stamp(store.Read(library), build));

        var report = await Patch(store, Hook(_hurt, "Now", "Shared.Now = 1;"), Hook(_tick, "Before", "Shared.Before = 1;"));

        Assert.Equal(usesTheFile ? [HookOutcome.Applied, HookOutcome.Failed] : [HookOutcome.Failed, HookOutcome.Applied], report.Hooks.OrderBy(hook => hook.Name == "Before").Select(hook => hook.Outcome));
    }

    // The image with another TimeDateStamp in its PE header, which stands eight bytes into it.
    private static byte[] Stamp(byte[] image, uint stamp)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(0x3C)) + 8), stamp);

        return image;
    }

    private static IHookApplier[] Appliers() => [new SimpleHookApplier(), new CSharpHookApplier()];

    private static Task<ReviewReport> Review(Layers.Models.ResolvedProject project, EngineStore store, StaleOriginalPolicy policy = StaleOriginalPolicy.Refuse) =>
        new GameUpdateReview(Appliers(), new Reanchorer(), new CandidateFinder()).ReviewAsync(project, store, new ReviewOptions(policy), null, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_review_and_the_stamper_replay_a_hook_that_uses_a_new_field(bool compare)
    {
        // The change is between the two hooks, so that only the second one moves.
        var updatedSource = _source.Replace("string text =", "Tick(); string text =", StringComparison.Ordinal);
        var old = Store((_game, _source));
        var first = Hook(_hurt, "First", "lastHook = Interface.CallHook(\"First\");") with { MsilHash = MethodHasher.Hash(Method(old, "Hurt")) };
        NewField[] fields = [Field(_game, "Player", "lastHook", "System.Runtime|System.Object")];
        var second = Simple(_game, "Player", _hurt, "Second", await HealthBehindFirst(_source), 1) with { MsilHash = first.MsilHash };
        var diagnostics = new DiagnosticList();

        var stamps = FingerprintStamper.Stamp(Appliers(), Project(Manifest(_game, [first, second], fields: fields)), old, diagnostics, TestContext.Current.CancellationToken);

        Assert.Empty(diagnostics.Items);
        Assert.Equal([first.Id, second.Id], stamps.Select(stamp => stamp.Id));

        // Comparing with the old build has to find the contexts itself.
        HookDefinition[] hooks = compare ? [first, second] : [first with { ContextFingerprint = stamps[0].Fingerprint }, second with { ContextFingerprint = stamps[1].Fingerprint }];
        var updated = Store((_game, updatedSource));
        if (compare)
        {
            updated.Seed("Game_Original.dll", old.Read(_game));
        }

        var report = await Review(Project(Manifest(_game, hooks, fields: fields)), updated, compare ? StaleOriginalPolicy.CompareWithCurrentAssembly : StaleOriginalPolicy.Refuse);

        Assert.Equal([ReviewStatus.Confirmed, ReviewStatus.Moved], report.Hooks.Select(hook => hook.Status));
        var review = report.Hooks[1];
        Assert.Equal(await HealthBehindFirst(updatedSource), review.Proposals[0].InjectionIndex);
        Assert.DoesNotContain(report.Diagnostics, d => d.Severity == Severity.Error);

        async Task<int> HealthBehindFirst(string source)
        {
            var store = Store((_game, source));
            AssertApplied(await Patch(store, Project(Manifest(_game, [first], fields: fields))));

            return At(store, "Hurt", i => i.OpCode.Code == Code.Ldfld);
        }
    }

    [Fact]
    public async Task The_review_says_why_a_hook_was_not_replayed()
    {
        var store = Store((_game, _source));
        var hook = Hook(_tick, "Bad", "int a = nothing;") with { MsilHash = MethodHasher.Hash(Method(store, "Tick")) };

        var review = Assert.Single((await Review(Project(Manifest(_game, [hook])), store)).Hooks);

        Assert.Contains("CS0103", review.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_update_review_and_the_stamper_replay_a_csharp_hook()
    {
        var store = Store((_game, _source));
        var hash = MethodHasher.Hash(Method(store, "Tick"));
        var count = Method(store, "Tick").Body.Instructions.Count;
        var first = Hook(_tick, "First", "Interface.CallHook(\"First\");") with { MsilHash = hash };

        // Only the code of the first hook makes the body this long.
        var second = Simple(_game, "Player", _tick, "Second", count, 1) with { MsilHash = hash };
        var project = Project(Manifest(_game, [first, second]));
        var diagnostics = new DiagnosticList();

        var stamps = FingerprintStamper.Stamp(Appliers(), project, store, diagnostics, TestContext.Current.CancellationToken);
        var review = await new GameUpdateReview(Appliers(), new Reanchorer(), new CandidateFinder()).ReviewAsync(project, store, new ReviewOptions(), null, TestContext.Current.CancellationToken);

        Assert.Equal([first.Id, second.Id], stamps.Select(stamp => stamp.Id));
        Assert.Empty(diagnostics.Items);
        Assert.Equal([ReviewStatus.Unchanged, ReviewStatus.Unchanged], review.Hooks.Select(hook => hook.Status));
    }
}
