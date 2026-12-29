using Microsoft.Extensions.Logging;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Xunit;
using static Oxide.Patcher.Patching.PatchEngineFixture;

namespace Oxide.Patcher.Patching;

/// <summary>
/// The patch engine orchestrator against the legacy flow of <c>legacy/src/Patching/Patcher.cs</c>, on small compiled assemblies in memory.
/// </summary>
public sealed class PatchEngineTests
{
    private const string _game = """
        public class Holder
        {
            private int Secret;
            public int Counter;
            public void Run() { Counter = 1; }
            private void Hidden() { Counter = 2; }
            public int Guarded(int x) { try { Counter = x; } finally { Counter = 0; } return x; }
        }
        public abstract class Shape { public abstract void Draw(); }
        public interface IThing { void Do(); }
        public static class Native
        {
            [System.Runtime.InteropServices.DllImport("native")] public static extern void Call();
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.InternalCall)] public static extern void Intrinsic();
        }
        """;

    private const string _second = "public class Other { public int Value; public void Go() { Value = 3; } }";

    private const string _gameDll = "Game.dll";
    private const string _secondDll = "Second.dll";

    private static readonly MethodSignature _run = Signature("Run");
    private static readonly MethodSignature _go = Signature("Go");

    private static EngineStore Store() => PatchEngineFixture.Store((_gameDll, _game), (_secondDll, _second));

    private static InstructionData Ins(string opCode, OpType type = OpType.None, object? operand = null) => new(opCode, type, operand, false);

    private static Diagnostic DiagnosticOf(PatchReport report, string code) => Assert.Single(report.Diagnostics, d => d.Code == code);

    // ---- order of the passes ----

    [Fact]
    public async Task Applies_fields_first_then_hooks_and_modifiers()
    {
        var store = Store();
        var hidden = Signature("Hidden", MethodExposure.Private);
        var project = Project(Manifest(
            _gameDll,
            hooks:
            [
                // Reads a field that only exists once the new fields are in: fields come first.
                Modify(_gameDll, "Holder", _run, "ReadExtra", 0, [Ins("ldarg_0"), Ins("ldfld", OpType.Field, "Game|Holder|Extra"), Ins("pop")], order: 0),
                // Found by its vanilla (private) exposure, which the modifier below changes: hooks come before modifiers.
                Simple(_gameDll, "Holder", hidden, "OnHidden", order: 1),
            ],
            modifiers:
            [
                Modifier(_gameDll, ModifierType.Field, "Holder", "Secret", Exposure.Private, Exposure.Public),
                Modifier(_gameDll, ModifierType.Method, "Holder", "Hidden", Exposure.Private, Exposure.Public),
            ],
            fields: [Field(_gameDll, "Holder", "Extra", "System.Runtime|System.Int32")]));

        var report = await Run(Engine(), project, store);

        Assert.Equal([HookOutcome.Applied, HookOutcome.Applied], Outcomes(report));
        Assert.All(report.Modifiers, m => Assert.Equal(HookOutcome.Applied, m.Outcome));
        Assert.Equal(HookOutcome.Applied, Assert.Single(report.Fields).Outcome);
        Assert.Equal(0, report.Problems);
        var holder = store.Assembly(_gameDll).MainModule.GetType("Holder");
        Assert.True(holder.Fields.Single(f => f.Name == "Extra").IsPublic);
        Assert.True(holder.Fields.Single(f => f.Name == "Secret").IsPublic);
        Assert.True(holder.Methods.Single(m => m.Name == "Hidden").IsPublic);
        Assert.Equal("ldfld System.Int32 Holder::Extra", Lines(store, _gameDll, "Holder", "Run")[1]);
        Assert.Equal("ldstr \"OnHidden\"", Lines(store, _gameDll, "Holder", "Hidden")[0]);
    }

    [Fact]
    public async Task Results_name_their_assembly_and_overloaded_modifiers_are_told_apart_by_signature()
    {
        const string overDll = "Over.dll";
        var store = PatchEngineFixture.Store((_gameDll, _game), (overDll, "public class O { private void M(int x) { } private void M(string s) { } public void Run() { } }"));
        ModifierDefinition Overload(string parameter) =>
            new("O::M", overDll, "O", ModifierType.Method, [Exposure.Public], new ModifierSignature([Exposure.Private], "M", "System.Void", [parameter]), "hash", false, null);
        var project = Project(
            Manifest(_gameDll, [Simple(_gameDll, "Holder", _run, "OnRun")], fields: [Field(_gameDll, "Holder", "Extra", "System.Runtime|System.Int32")]),
            Manifest(
                overDll,
                [Simple(overDll, "O", _run, "OnRun")],
                [Overload("System.Int32"), Overload("System.String")],
                [Field(overDll, "O", "Extra", "System.Runtime|System.Int32")]));

        var report = await Run(Engine(), project, store);

        Assert.Equal(0, report.Problems);
        Assert.Equal([_gameDll, overDll], report.Hooks.Select(static h => h.AssemblyName).Order(StringComparer.Ordinal));
        Assert.Equal([_gameDll, overDll], report.Fields.Select(static f => f.AssemblyName).Order(StringComparer.Ordinal));
        Assert.All(report.Modifiers, static m => Assert.Equal("O::M", m.Name));
        Assert.All(report.Modifiers, static m => Assert.Equal(overDll, m.AssemblyName));
        Assert.Equal(
            ["System.Int32", "System.String"],
            report.Modifiers.Select(static m => Assert.Single(m.Signature!.Parameters)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Failed_and_skipped_results_also_name_their_assembly()
    {
        var store = Store();
        var project = Project(
            Manifest(_gameDll, [Simple(_gameDll, "Holder", Signature("NoSuchMethod"), "OnMissing"), Simple(_gameDll, "Holder", _run, "OnFlagged", flagged: true)]),
            Manifest("Missing.dll", [Simple("Missing.dll", "T", _run, "OnGone")], [Modifier("Missing.dll", ModifierType.Field, "T", "F", Exposure.Private, Exposure.Public)]));

        var report = await Run(Engine(), project, store);

        Assert.All(report.Hooks, static h => Assert.NotEqual(HookOutcome.Applied, h.Outcome));
        Assert.Equal(["Game.dll", "Game.dll", "Missing.dll"], report.Hooks.Select(static h => h.AssemblyName!).Order(StringComparer.Ordinal));
        var modifier = Assert.Single(report.Modifiers);
        Assert.Equal("Missing.dll", modifier.AssemblyName);
        Assert.NotNull(modifier.Signature);
    }

    [Fact]
    public async Task A_Modify_hook_can_use_a_new_field_of_an_assembly_that_is_patched_after_it()
    {
        var store = Store();
        var project = Project(
            Manifest(_gameDll, [Modify(_gameDll, "Holder", _run, "ReadOther", 0, [Ins("ldnull"), Ins("ldfld", OpType.Field, "Second|Other|Extra"), Ins("pop")])]),
            Manifest(_secondDll, fields: [Field(_secondDll, "Other", "Extra", "System.Runtime|System.Int32")]));
        Assert.Equal([_gameDll, _secondDll], project.Manifests.Select(m => m.AssemblyName));

        var report = await Run(Engine(), project, store);

        Assert.Equal(HookOutcome.Applied, Assert.Single(report.Hooks).Outcome);
        Assert.Equal(0, report.Problems);
        Assert.Equal("ldfld System.Int32 Other::Extra", Lines(store, _gameDll, "Holder", "Run")[1]);
        Assert.Contains(store.Assembly(_secondDll).MainModule.GetType("Other").Fields, f => f.Name == "Extra");
    }

    [Fact]
    public async Task A_method_whose_body_cannot_be_read_fails_its_hooks_and_the_run_continues()
    {
        var store = Store();
        store.Seed(_secondDll, CorruptFirstOpcode(store.Read(_secondDll), "Other", "Go"));
        var project = Project(Manifest(_gameDll, [Simple(_gameDll, "Holder", _run, "OnRun")]), Manifest(_secondDll, [Simple(_secondDll, "Other", _go, "OnGo")]));

        // These tests are about options and output, not verification, so Verify is off explicitly.
        var report = await Run(Engine(), project, store, new PatchOptions(DryRun: true, Verify: false));

        Assert.Equal([HookOutcome.Applied, HookOutcome.Failed], Outcomes(report));
        Assert.Contains(nameof(IndexOutOfRangeException), report.Hooks[1].Reason, StringComparison.Ordinal);
        Assert.Equal(report.Hooks[1].Id, DiagnosticOf(report, DiagnosticCodes.HookMethodHasNoBody).Hook);
    }

    [Fact]
    public async Task Re_patching_the_same_input_twice_gives_identical_output_bytes()
    {
        var store = Store();
        var vanilla = store.Read(_gameDll);
        var project = Project(Manifest(_gameDll, [Simple(_gameDll, "Holder", _run, "OnRun")], [Modifier(_gameDll, ModifierType.Field, "Holder", "Secret", Exposure.Private, Exposure.Public)]));

        await Run(Engine(), project, store);
        var first = store.Read(_gameDll);
        var second = await Run(Engine(), project, store);

        Assert.Equal(0, second.Problems);
        Assert.NotEqual(vanilla, first);
        Assert.Equal(first, store.Read(_gameDll));
        Assert.Equal(vanilla, store.Read("Game_Original.dll"));

        // Another folder with the same input gives the same bytes too.
        var fresh = Store();
        await Run(Engine(), project, fresh);
        Assert.Equal(first, fresh.Read(_gameDll));
    }

    [Fact]
    public async Task Several_hooks_on_one_method_apply_in_order_and_legacy_index_semantics_are_kept()
    {
        var store = Store();
        var project = Project(Manifest(
            _gameDll,
            [
                Simple(_gameDll, "Holder", _run, "OnFirst", index: 0, order: 0),
                Simple(_gameDll, "Holder", Signature("Hidden", MethodExposure.Private), "OnOther", order: 1),

                // IndexBase.Modified: index 3 counts the three instructions OnFirst added, so it lands right after them.
                Simple(_gameDll, "Holder", _run, "OnSecond", index: 3, order: 2),
            ]));

        var report = await Run(Engine(), project, store);

        Assert.Equal(["OnFirst", "OnOther", "OnSecond"], report.Hooks.Select(h => h.Name));
        Assert.All(report.Hooks, h => Assert.Equal(HookOutcome.Applied, h.Outcome));
        var lines = Lines(store, _gameDll, "Holder", "Run");
        Assert.Equal("ldstr \"OnFirst\"", lines[0]);
        Assert.Equal("pop", lines[2]);
        Assert.Equal("ldstr \"OnSecond\"", lines[3]);
        Assert.Equal("pop", lines[5]);
        Assert.Equal(["nop", "ldarg.0", "ldc.i4.1", "stfld System.Int32 Holder::Counter", "ret"], lines[6..]);
    }

    // ---- failure boundaries and rollback ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_hook_that_fails_part_way_leaves_nothing_in_the_method_and_the_run_continues(bool throws)
    {
        var store = Store();
        var reference = Store();
        var applier = new FakeApplier((hook, context) =>
        {
            context.Weaver.Pointer = 0;
            context.Weaver.Add(Instruction.Create(OpCodes.Nop));
            context.Weaver.AddVariable(context.Assembly.MainModule.TypeSystem.Int32);
            context.Weaver.Add(Instruction.Create(OpCodes.Ldc_I4_7));

            return throws
                ? throw new InvalidOperationException("applier bug")
                : new HookResult(hook.Id, hook.Name, HookOutcome.Failed, "gave up");
        });
        var boom = Fake(_gameDll, "Holder", _run, "Boom", order: 1);
        var first = Simple(_gameDll, "Holder", _run, "OnFirst", index: 0, order: 0);
        var second = Simple(_gameDll, "Holder", _run, "OnSecond", index: 3, order: 2);

        var report = await Run(Engine(null, applier), Project(Manifest(_gameDll, [first, boom, second], fields: [])), store);
        await Run(Engine(), Project(Manifest(_gameDll, [first, second])), reference);

        Assert.Equal([HookOutcome.Applied, HookOutcome.Failed, HookOutcome.Applied], Outcomes(report));
        Assert.Equal(IlAssert.DumpFull(reference.Assembly(_gameDll).MainModule.GetType("Holder").Methods.Single(m => m.Name == "Run")),
            IlAssert.DumpFull(store.Assembly(_gameDll).MainModule.GetType("Holder").Methods.Single(m => m.Name == "Run")));
        Assert.Equal(1, report.Problems);
        if (throws)
        {
            Assert.Contains("applier bug", report.Hooks[1].Reason, StringComparison.Ordinal);
            var diagnostic = DiagnosticOf(report, DiagnosticCodes.InternalError);
            Assert.Equal(boom.Id, diagnostic.Hook);
            Assert.Equal(Severity.Error, diagnostic.Severity);
        }
        else
        {
            Assert.Equal("gave up", report.Hooks[1].Reason);
        }
    }

    [Fact]
    public async Task Flagged_hooks_and_clones_of_flagged_bases_are_skipped_and_counted()
    {
        var store = Store();
        var project = Project(Manifest(
            _gameDll,
            [
                Simple(_gameDll, "Holder", _run, "OnBase", order: 0, flagged: true),
                Simple(_gameDll, "Holder", _run, "OnClone", order: 1, baseHook: "OnBase"),
                Simple(_gameDll, "Holder", _run, "OnCloneOfClone", order: 2, baseHook: "OnClone"),
            ]),
            Manifest(_secondDll, [Simple(_secondDll, "Other", _go, "OnGo")]));

        var report = await Run(Engine(), project, store);

        Assert.Equal([HookOutcome.Skipped, HookOutcome.Skipped, HookOutcome.Skipped, HookOutcome.Applied], Outcomes(report));
        Assert.Equal(3, report.Problems);
        Assert.Contains("flagged", report.Hooks[0].Reason, StringComparison.Ordinal);
        Assert.Contains("OnBase", report.Hooks[1].Reason, StringComparison.Ordinal);
        Assert.Contains("OnBase", report.Hooks[2].Reason, StringComparison.Ordinal);
        Assert.Equal(3, report.Diagnostics.Count(d => d.Code == DiagnosticCodes.FlaggedItemIgnored));
        Assert.Equal("nop", Lines(store, _gameDll, "Holder", "Run")[0]);
    }

    [Fact]
    public async Task A_clone_whose_base_failed_fails_too()
    {
        var store = Store();
        var project = Project(Manifest(
            _gameDll,
            [
                Simple(_gameDll, "Holder", _run, "OnBase", index: 999, order: 0),
                Simple(_gameDll, "Holder", _run, "OnClone", order: 1, baseHook: "OnBase"),
            ]));

        var report = await Run(Engine(), project, store);

        Assert.Equal([HookOutcome.Failed, HookOutcome.Failed], Outcomes(report));
        Assert.Contains("OnBase", report.Hooks[1].Reason, StringComparison.Ordinal);
        Assert.Equal(report.Hooks[1].Id, DiagnosticOf(report, DiagnosticCodes.BaseHookNotApplied).Hook);
        Assert.Equal(2, report.Problems);
    }

    [Fact]
    public async Task A_clone_that_fails_after_its_base_applied_leaves_the_base_applied()
    {
        var store = Store();
        var project = Project(Manifest(
            _gameDll,
            [
                Simple(_gameDll, "Holder", _run, "OnBase", index: 0, order: 0),
                Simple(_gameDll, "Holder", _run, "OnClone", index: 999, order: 1, baseHook: "OnBase"),
            ]));

        var report = await Run(Engine(), project, store);

        // A hook that is valid on its own stays applied; the failed clone still makes the run fail under --strict.
        Assert.Equal([HookOutcome.Applied, HookOutcome.Failed], Outcomes(report));
        Assert.Equal(1, report.Problems);
        Assert.Equal("ldstr \"OnBase\"", Lines(store, _gameDll, "Holder", "Run")[0]);
        Assert.DoesNotContain(Lines(store, _gameDll, "Holder", "Run"), l => l.Contains("OnClone", StringComparison.Ordinal));
    }

    // ---- the hook at fault ----

    [Fact]
    public async Task The_hook_that_breaks_a_method_is_named_on_every_result_of_the_method()
    {
        var store = Store();
        var project = Project(Manifest(
            _gameDll,
            [
                Simple(_gameDll, "Holder", _run, "OnFirst", order: 0),
                Modify(_gameDll, "Holder", _run, "Broken", 0, [Ins("pop")], order: 1),
                Simple(_gameDll, "Holder", _run, "OnThird", order: 2),
                Simple(_gameDll, "Holder", Signature("Hidden", MethodExposure.Private), "OnFine", order: 3),
            ]));

        var report = await Run(Engine(), project, store, new PatchOptions(Verify: true));

        var culprit = report.Hooks.Single(h => h.Name == "Broken");
        Assert.Equal([HookOutcome.Failed, HookOutcome.Failed, HookOutcome.Failed, HookOutcome.Applied], Outcomes(report));
        Assert.Equal([culprit.Id, culprit.Id, culprit.Id, null], report.Hooks.Select(h => h.CausedBy));
        Assert.StartsWith("This hook makes Holder::Run invalid, so the method keeps its original code. ", culprit.Reason, StringComparison.Ordinal);
        Assert.Equal("Not applied because hook 'Broken' on the same method failed verification, so Holder::Run keeps its original code.", report.Hooks[0].Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_clone_whose_base_failed_names_the_base(bool failedByVerification)
    {
        // The base fails while it is applied (no such instruction), or verification rejects it and the clone on another method goes with it.
        var store = Store();
        HookDefinition baseHook = failedByVerification
            ? Modify(_gameDll, "Holder", _run, "OnBase", 0, [Ins("pop")], order: 0)
            : Simple(_gameDll, "Holder", _run, "OnBase", index: 999, order: 0);
        var cloneOn = failedByVerification ? Signature("Hidden", MethodExposure.Private) : _run;
        var project = Project(Manifest(_gameDll, [baseHook, Simple(_gameDll, "Holder", cloneOn, "OnClone", order: 1, baseHook: "OnBase")]));

        var report = await Run(Engine(), project, store, new PatchOptions(Verify: failedByVerification));

        Assert.Equal([HookOutcome.Failed, HookOutcome.Failed], Outcomes(report));
        Assert.Equal(baseHook.Id, report.Hooks[1].CausedBy);
        Assert.Equal(failedByVerification ? (HookId?)baseHook.Id : null, report.Hooks[0].CausedBy);
    }

    [Fact]
    public async Task When_the_culprit_is_unknown_nobody_is_named()
    {
        // This applier breaks the method the first time only, so weaving the hooks again does not show which of them did it.
        var applications = 0;
        var once = new FakeApplier((hook, context) =>
        {
            if (applications++ > 0)
            {
                return new HookResult(hook.Id, hook.Name, HookOutcome.Failed, "not again");
            }

            context.Weaver.Pointer = 0;
            context.Weaver.Add(Instruction.Create(OpCodes.Pop));

            return new HookResult(hook.Id, hook.Name, HookOutcome.Applied, null);
        });
        var store = Store();
        var project = Project(Manifest(_gameDll, [Fake(_gameDll, "Holder", _run, "Broken"), Simple(_gameDll, "Holder", _run, "Fine", order: 1)]));

        var report = await Run(Engine(null, once), project, store, new PatchOptions(Verify: true));

        Assert.Equal([HookOutcome.Failed, HookOutcome.Failed], Outcomes(report));
        Assert.All(report.Hooks, h => Assert.Null(h.CausedBy));
        Assert.All(report.Hooks, h => Assert.Contains("could not be determined", h.Reason, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Hooks_naming_each_other_as_base_fail_without_hanging()
    {
        var store = Store();
        var project = Project(Manifest(
            _gameDll,
            [
                Simple(_gameDll, "Holder", _run, "OnA", order: 0, baseHook: "OnB"),
                Simple(_gameDll, "Holder", _run, "OnB", order: 1, baseHook: "OnA"),
                Simple(_gameDll, "Holder", Signature("Hidden", MethodExposure.Private), "OnFine", order: 2),
            ]));
        Assert.Contains(project.Diagnostics, d => d.Code == DiagnosticCodes.BaseHookCycle);

        var report = await Run(Engine(), project, store);

        Assert.Equal(2, report.Hooks.Count(h => h.Outcome == HookOutcome.Failed));
        Assert.Equal(HookOutcome.Applied, report.Hooks.Single(h => h.Name == "OnFine").Outcome);
    }

    [Fact]
    public async Task Hook_for_an_unregistered_kind_is_Skipped_with_a_reason()
    {
        var store = Store();
        var project = Project(Manifest(_gameDll, [Fake(_gameDll, "Holder", _run, "Mystery", order: 0), Simple(_gameDll, "Holder", _run, "OnRun", order: 1)]));

        var report = await Run(Engine(), project, store);

        Assert.Equal([HookOutcome.Skipped, HookOutcome.Applied], Outcomes(report));
        Assert.Contains(nameof(FakeHook), report.Hooks[0].Reason, StringComparison.Ordinal);
        Assert.Equal(report.Hooks[0].Id, DiagnosticOf(report, DiagnosticCodes.NoApplierForHookKind).Hook);
        Assert.Equal(1, report.Problems);
    }

    [Fact]
    public async Task Hook_on_an_abstract_extern_or_missing_method_returns_Failed_and_other_hooks_still_apply()
    {
        var store = Store();
        var project = Project(Manifest(
            _gameDll,
            [
                Simple(_gameDll, "Shape", Signature("Draw"), "OnDraw", order: 0),
                Simple(_gameDll, "IThing", Signature("Do"), "OnDo", order: 1),
                Simple(_gameDll, "Native", Signature("Call"), "OnCall", order: 2),
                Simple(_gameDll, "Native", Signature("Intrinsic"), "OnIntrinsic", order: 3),
                Simple(_gameDll, "Holder", Signature("Nope"), "OnNope", order: 4),
                Simple(_gameDll, "Ghost", _run, "OnGhost", order: 5),
                Simple(_gameDll, "Holder", _run, "OnRun", order: 6),
            ]));

        var report = await Run(Engine(), project, store);

        Assert.Equal([.. Enumerable.Repeat(HookOutcome.Failed, 6), HookOutcome.Applied], Outcomes(report));
        Assert.Contains("abstract", report.Hooks[0].Reason, StringComparison.Ordinal);
        Assert.Contains("abstract", report.Hooks[1].Reason, StringComparison.Ordinal);
        Assert.Contains("P/Invoke", report.Hooks[2].Reason, StringComparison.Ordinal);
        Assert.Contains("runtime", report.Hooks[3].Reason, StringComparison.Ordinal);
        Assert.Contains("Nope", report.Hooks[4].Reason, StringComparison.Ordinal);
        Assert.Contains("Ghost", report.Hooks[5].Reason, StringComparison.Ordinal);
        Assert.Equal(4, report.Diagnostics.Count(d => d.Code == DiagnosticCodes.HookMethodHasNoBody));
        Assert.Equal(2, report.Diagnostics.Count(d => d.Code == DiagnosticCodes.HookMethodMissing));
        Assert.Equal("ldstr \"OnRun\"", Lines(store, _gameDll, "Holder", "Run")[0]);
    }

    [Fact]
    public async Task Missing_assembly_flags_all_its_hooks_and_the_other_assemblies_still_patch()
    {
        var store = Store();
        var project = Project(
            Manifest(
                "Missing.dll",
                [Simple("Missing.dll", "T", _run, "OnA", order: 0), Simple("Missing.dll", "T", _run, "OnB", order: 1)],
                [Modifier("Missing.dll", ModifierType.Field, "T", "F", Exposure.Private, Exposure.Public)],
                [Field("Missing.dll", "T", "X", "System.Runtime|System.Int32")]),
            Manifest(_gameDll, [Simple(_gameDll, "Holder", _run, "OnRun")]));

        var report = await Run(Engine(), project, store);

        // The merged project lists its manifests by assembly name.
        Assert.Equal(["OnRun", "OnA", "OnB"], report.Hooks.Select(h => h.Name));
        Assert.Equal([HookOutcome.Applied, HookOutcome.Failed, HookOutcome.Failed], Outcomes(report));
        Assert.All(report.Hooks.Skip(1), h => Assert.Contains("Missing.dll", h.Reason, StringComparison.Ordinal));
        Assert.Equal(HookOutcome.Failed, Assert.Single(report.Modifiers).Outcome);
        Assert.Equal(HookOutcome.Failed, Assert.Single(report.Fields).Outcome);
        Assert.Equal(4, report.Problems);
        Assert.Single(report.Diagnostics, d => d.Code == DiagnosticCodes.AssemblyMissing);
        Assert.Equal("ldstr \"OnRun\"", Lines(store, _gameDll, "Holder", "Run")[0]);
        Assert.False(store.Exists("Missing.dll"));
    }

    [Fact]
    public async Task An_already_patched_assembly_fails_its_hooks_is_not_changed_and_is_not_reported_missing()
    {
        var store = Store();
        store.Seed("Patched.dll", CorpusCompiler.Compile("public class P { public void Run() { Oxide.Core.Interface.CallHook(\"OnRun\"); } }", "Patched", store.Read("Oxide.Core.dll")));
        var before = store.Read("Patched.dll");
        var project = Project(
            Manifest(
                "Patched.dll",
                [Simple("Patched.dll", "P", _run, "OnRun")],
                [Modifier("Patched.dll", ModifierType.Method, "P", "Run", Exposure.Public, Exposure.Private)],
                [Field("Patched.dll", "P", "X", "System.Runtime|System.Int32")]),
            Manifest(_gameDll, [Simple(_gameDll, "Holder", _run, "OnRun")]));

        var report = await Run(Engine(), project, store);

        Assert.Equal(HookOutcome.Applied, report.Hooks.Single(h => h.Id == project.Manifests.Single(m => m.AssemblyName == _gameDll).Hooks[0].Hook.Id).Outcome);
        var patched = report.Hooks.Single(h => h.Id == project.Manifests.Single(m => m.AssemblyName == "Patched.dll").Hooks[0].Hook.Id);
        Assert.Equal(HookOutcome.Failed, patched.Outcome);
        Assert.Contains("already", patched.Reason, StringComparison.Ordinal);
        Assert.Equal(HookOutcome.Failed, Assert.Single(report.Modifiers).Outcome);
        Assert.Equal(HookOutcome.Failed, Assert.Single(report.Fields).Outcome);
        Assert.Equal(3, report.Problems);
        Assert.Single(report.Diagnostics, d => d.Code == DiagnosticCodes.AssemblyAlreadyPatched);
        Assert.DoesNotContain(report.Diagnostics, d => d.Code == DiagnosticCodes.AssemblyMissing);
        Assert.Equal(before, store.Read("Patched.dll"));
        Assert.DoesNotContain(store.Writes, w => w.Path.StartsWith("Patched", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Without_Oxide_Core_Simple_hooks_fail_and_Modify_hooks_still_apply()
    {
        var store = Store();
        var project = Project(Manifest(
            _gameDll,
            [
                Simple(_gameDll, "Holder", _run, "OnRun", order: 0),
                Modify(_gameDll, "Holder", Signature("Hidden", MethodExposure.Private), "Touch", 0, [Ins("nop")], order: 1),
            ]));
        project = project with { Project = project.Project with { OxideCorePath = "Elsewhere/Oxide.Core.dll" } };

        var report = await Run(Engine(), project, store);

        Assert.Equal([HookOutcome.Failed, HookOutcome.Applied], Outcomes(report));
        Assert.Equal(1, report.Problems);
        Assert.Equal(1, report.Warnings);
        Assert.Equal(0, report.OtherProblems);
        Assert.Equal(2, report.Diagnostics.Count(d => d.Code == DiagnosticCodes.OxideCoreUnavailable));
        Assert.Contains(report.Diagnostics, d => d.Code == DiagnosticCodes.OxideCoreUnavailable && d.Hook == report.Hooks[0].Id);
        Assert.Contains(report.Diagnostics, d => d.Code == DiagnosticCodes.OxideCoreUnavailable && d.Hook is null && d.Severity == Severity.Warning);
    }

    [Fact]
    public async Task Returns_a_hook_left_inside_a_protected_block_are_moved_out_when_the_assembly_references_System_Runtime()
    {
        var store = Store();
        var guarded = Signature("Guarded", returnType: "System.Int32", parameters: "System.Int32");
        var hook = Simple(_gameDll, "Holder", guarded, "OnGuarded", index: 2, returnBehavior: ReturnBehavior.ExitWhenValidType);
        var moved = HookHarness.Run(_game, "Holder", "Guarded", [hook], leaveProtectedRegions: true);
        var notMoved = HookHarness.Run(_game, "Holder", "Guarded", [hook], leaveProtectedRegions: false);
        Assert.NotEqual(IlAssert.Dump(moved.Method), IlAssert.Dump(notMoved.Method));

        var report = await Run(Engine(), Project(Manifest(_gameDll, [hook])), store);

        Assert.Equal(HookOutcome.Applied, Assert.Single(report.Hooks).Outcome);
        Assert.Equal(IlAssert.Dump(moved.Method), IlAssert.Dump(store.Assembly(_gameDll).MainModule.GetType("Holder").Methods.Single(m => m.Name == "Guarded")));
    }

    [Fact]
    public async Task Modifiers_are_left_alone_when_the_options_say_so()
    {
        var store = Store();
        var project = Project(Manifest(_gameDll, [Simple(_gameDll, "Holder", _run, "OnRun")], [Modifier(_gameDll, ModifierType.Field, "Holder", "Secret", Exposure.Private, Exposure.Public)]));

        var report = await Run(Engine(), project, store, new PatchOptions(ApplyModifiers: false, Verify: false));

        Assert.Empty(report.Modifiers);
        Assert.Equal(0, report.Problems);
        Assert.True(store.Assembly(_gameDll).MainModule.GetType("Holder").Fields.Single(f => f.Name == "Secret").IsPrivate);
    }

    // ---- output ----

    [Fact]
    public async Task Dry_run_writes_nothing_and_still_reports()
    {
        var store = Store();
        var before = store.Files();
        var project = Project(Manifest(_gameDll, [Simple(_gameDll, "Holder", _run, "OnRun"), Simple(_gameDll, "Holder", _run, "OnBad", index: 999, order: 1)]));

        var report = await Run(Engine(), project, store, new PatchOptions(DryRun: true, Verify: false));

        Assert.Empty(store.Writes);
        Assert.Equal(before.Keys, store.Files().Keys);
        Assert.Equal([HookOutcome.Applied, HookOutcome.Failed], Outcomes(report));
        Assert.Equal(1, report.Problems);
        Assert.Empty(report.WrittenFiles);
    }

    [Fact]
    public async Task Output_subdirectory_leaves_the_target_untouched()
    {
        var store = Store();
        var before = store.Files();
        var project = Project(Manifest(_gameDll, [Simple(_gameDll, "Holder", _run, "OnRun")]), Manifest(_secondDll, [Simple(_secondDll, "Other", _go, "OnGo")]));

        var report = await Run(Engine(), project, store, new PatchOptions(OutputSubdirectory: "patched", Verify: false));

        Assert.Equal(0, report.Problems);
        Assert.Equal(["patched/Game.dll", "patched/Second.dll"], store.Writes.Select(w => w.Path));
        Assert.Equal(["patched/Game.dll", "patched/Second.dll"], report.WrittenFiles);
        foreach (var (path, bytes) in before)
        {
            Assert.Equal(bytes, store.Read(path));
        }

        Assert.Equal("ldstr \"OnRun\"", Lines(store, "patched/Game.dll", "Holder", "Run")[0]);
    }

    [Fact]
    public async Task An_output_subdirectory_outside_the_folder_is_refused_and_nothing_is_written()
    {
        var store = Store();

        var report = await Run(Engine(), Project(Manifest(_gameDll, [Simple(_gameDll, "Holder", _run, "OnRun")])), store, new PatchOptions(OutputSubdirectory: "../elsewhere"));

        Assert.Empty(store.Writes);
        Assert.Equal(Severity.Error, DiagnosticOf(report, DiagnosticCodes.InvalidOutputSubdirectory).Severity);
        Assert.True(report.Problems > 0);
    }

    [Fact]
    public async Task Cancelling_mid_run_writes_no_partial_files_and_leaves_originals_untouched()
    {
        var store = Store();
        store.Seed("Second_Original.dll", store.Read(_secondDll));
        var before = store.Files();
        using var cancellation = new CancellationTokenSource();
        var applier = new FakeApplier((hook, _) =>
        {
            cancellation.Cancel();

            return new HookResult(hook.Id, hook.Name, HookOutcome.Applied, null);
        });
        var project = Project(Manifest(_gameDll, [Simple(_gameDll, "Holder", _run, "OnRun")]), Manifest(_secondDll, [Fake(_secondDll, "Other", _go, "Cancel"), Simple(_secondDll, "Other", _go, "OnGo", order: 1)]));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(Engine(null, applier), project, store, ct: cancellation.Token));

        Assert.Empty(store.Writes);
        var after = store.Files();
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        foreach (var (path, bytes) in before)
        {
            Assert.Equal(bytes, after[path]);
        }
    }

    [Fact]
    public async Task A_failing_sink_write_leaves_no_mixed_output()
    {
        var store = Store();
        var vanillaGame = store.Read(_gameDll);
        var vanillaSecond = store.Read(_secondDll);
        var project = Project(Manifest(_gameDll, [Simple(_gameDll, "Holder", _run, "OnRun")]), Manifest(_secondDll, [Simple(_secondDll, "Other", _go, "OnGo")]));

        // First run: the second assembly cannot be written, so the first is put back.
        store.FailWritesTo = _secondDll;
        var failed = await Run(Engine(), project, store);

        Assert.Equal(Severity.Error, DiagnosticOf(failed, DiagnosticCodes.OutputWriteFailed).Severity);
        Assert.True(failed.Problems > 0);
        Assert.Equal(["Game_Original.dll", "Second_Original.dll"], failed.WrittenFiles);
        Assert.Equal(vanillaGame, store.Read(_gameDll));
        Assert.Equal(vanillaSecond, store.Read(_secondDll));
        Assert.All(store.Writes, w => Assert.NotNull(AssemblyDefinition.ReadAssembly(new MemoryStream(w.Content))));

        // A good run, then a failing one with a changed project: the output of the good run stays as it was, originals untouched.
        store.FailWritesTo = null;
        await Run(Engine(), project, store);
        var good = store.Files();
        store.FailWritesTo = _secondDll;
        var changed = Project(Manifest(_gameDll, [Simple(_gameDll, "Holder", _run, "OnRunChanged")]), Manifest(_secondDll, [Simple(_secondDll, "Other", _go, "OnGo")]));
        var writesBefore = store.Writes.Count;

        await Run(Engine(), changed, store);

        Assert.Equal(good.Keys.Order(), store.Files().Keys.Order());
        foreach (var (path, bytes) in good)
        {
            Assert.Equal(bytes, store.Read(path));
        }

        Assert.DoesNotContain(store.Writes.Skip(writesBefore), w => w.Path.Contains("_Original", StringComparison.Ordinal));
        Assert.Equal(vanillaGame, store.Read("Game_Original.dll"));
    }

    [Fact]
    public async Task A_failing_write_into_a_new_output_subdirectory_takes_back_what_was_written()
    {
        var store = Store();
        var before = store.Files();
        store.FailWritesTo = "patched/Second.dll";
        var project = Project(Manifest(_gameDll, [Simple(_gameDll, "Holder", _run, "OnRun")]), Manifest(_secondDll, [Simple(_secondDll, "Other", _go, "OnGo")]));

        var report = await Run(Engine(), project, store, new PatchOptions(OutputSubdirectory: "patched", Verify: false));

        Assert.Equal(Severity.Error, DiagnosticOf(report, DiagnosticCodes.OutputWriteFailed).Severity);
        Assert.Empty(report.WrittenFiles);
        Assert.Equal(["patched/Game.dll"], store.Deletes);
        Assert.Equal(before.Keys.Order(), store.Files().Keys.Order());
        foreach (var (path, bytes) in before)
        {
            Assert.Equal(bytes, store.Read(path));
        }
    }

    [Fact]
    public async Task A_sink_that_cannot_be_read_back_is_never_deleted_from_and_the_files_left_are_named()
    {
        var store = Store();
        var sink = new WriteOnlySink(store, "patched/Second.dll");
        var project = Project(Manifest(_gameDll, [Simple(_gameDll, "Holder", _run, "OnRun")]), Manifest(_secondDll, [Simple(_secondDll, "Other", _go, "OnGo")]));

        var report = await Engine().PatchAsync(project, new PatchOptions(OutputSubdirectory: "patched", Verify: false), store, sink, null, TestContext.Current.CancellationToken);

        Assert.Equal(["patched/Game.dll"], sink.Writes);
        Assert.Empty(sink.Deletes);
        Assert.Equal(["patched/Game.dll"], report.WrittenFiles);
        Assert.Contains("patched/Game.dll", DiagnosticOf(report, DiagnosticCodes.OutputWriteFailed).Message, StringComparison.Ordinal);
    }

    // ---- report and logging ----

    [Fact]
    public async Task Report_Problems_counts_skipped_and_failed()
    {
        var store = Store();
        var project = Project(Manifest(
            _gameDll,
            [
                Simple(_gameDll, "Holder", _run, "OnRun", order: 0),
                Simple(_gameDll, "Holder", _run, "OnFlagged", order: 1, flagged: true),
                Simple(_gameDll, "Holder", _run, "OnBad", index: 999, order: 2),
            ],
            [
                Modifier(_gameDll, ModifierType.Field, "Holder", "Secret", Exposure.Private, Exposure.Public),
                Modifier(_gameDll, ModifierType.Field, "Holder", "Counter", Exposure.Public, Exposure.Private, flagged: true),
                Modifier(_gameDll, ModifierType.Field, "Holder", "Nope", Exposure.Private, Exposure.Public),
            ],
            [
                Field(_gameDll, "Holder", "Good", "System.Runtime|System.Int32"),
                Field(_gameDll, "Holder", "Flagged", "System.Runtime|System.Int32", flagged: true),
                Field(_gameDll, "Ghost", "Bad", "System.Runtime|System.Int32"),
            ]));

        var report = await Run(Engine(), project, store);

        Assert.Equal([HookOutcome.Applied, HookOutcome.Skipped, HookOutcome.Failed], Outcomes(report));
        Assert.Equal(
            [("Holder::Counter", HookOutcome.Skipped), ("Holder::Nope", HookOutcome.Failed), ("Holder::Secret", HookOutcome.Applied)],
            report.Modifiers.Select(m => (m.Name, m.Outcome)).OrderBy(m => m.Name, StringComparer.Ordinal));
        Assert.Equal(
            [("Ghost::Bad", HookOutcome.Failed), ("Holder::Flagged", HookOutcome.Skipped), ("Holder::Good", HookOutcome.Applied)],
            report.Fields.Select(f => (f.Name, f.Outcome)).OrderBy(f => f.Name, StringComparer.Ordinal));
        Assert.Equal(6, report.Problems);
    }

    [Fact]
    public async Task Re_patching_a_modifier_only_project_warns_neutrally_only_after_the_project_changed_and_the_warning_is_not_a_problem()
    {
        var store = Store();
        var project = Project(Manifest(_gameDll, modifiers: [Modifier(_gameDll, ModifierType.Field, "Holder", "Secret", Exposure.Private, Exposure.Public)]));

        var first = await Run(Engine(), project, store);
        var output = store.Read(_gameDll);
        var again = await Run(Engine(), project, store);

        // The file in the folder is what the run produces: its own output, no newer game build.
        Assert.Equal(0, first.Warnings);
        Assert.Equal(0, again.Warnings);
        Assert.Equal(output, store.Read(_gameDll));

        // With another project the file is not this run's output, so it cannot be told from a newer build.
        var changed = Project(Manifest(_gameDll, modifiers: [Modifier(_gameDll, ModifierType.Field, "Holder", "Counter", Exposure.Public, Exposure.Private)]));
        var second = await Run(Engine(), changed, store);
        var warning = DiagnosticOf(second, DiagnosticCodes.OriginalMayBeStale);
        Assert.Equal(Severity.Warning, warning.Severity);
        Assert.Contains("If this is a newer game build", warning.Message, StringComparison.Ordinal);
        Assert.Contains("if it is your patched output", warning.Message, StringComparison.Ordinal);
        Assert.Equal(1, second.Warnings);
        Assert.Equal(0, second.Problems);
        Assert.NotEqual(output, store.Read(_gameDll));
    }

    [Fact]
    public async Task Log_lines_are_emitted_per_hook_through_ILogger()
    {
        var store = Store();
        var logger = new CapturingLogger<PatchEngine>();
        var project = Project(Manifest(
            _gameDll,
            [
                Simple(_gameDll, "Holder", _run, "OnRun", order: 0),
                Simple(_gameDll, "Holder", _run, "OnFlagged", order: 1, flagged: true),
                Simple(_gameDll, "Holder", _run, "OnBad", index: 999, order: 2),
            ]));

        await Run(Engine(logger), project, store);

        var applied = Assert.Single(logger.Lines, l => l.Message.Contains("OnRun", StringComparison.Ordinal));
        var skipped = Assert.Single(logger.Lines, l => l.Message.Contains("OnFlagged", StringComparison.Ordinal));
        var failed = Assert.Single(logger.Lines, l => l.Message.Contains("OnBad", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, applied.Level);
        Assert.Contains("Holder::Run", applied.Message, StringComparison.Ordinal);
        Assert.Equal(LogLevel.Warning, skipped.Level);
        Assert.Equal(LogLevel.Error, failed.Level);
    }

    [Fact]
    public async Task Progress_is_reported_for_every_stage_and_every_hook()
    {
        var store = Store();
        var progress = new RecordingProgress();
        var project = Project(Manifest(_gameDll, [Simple(_gameDll, "Holder", _run, "OnRun"), Simple(_gameDll, "Holder", _run, "OnAgain", order: 1)]), Manifest(_secondDll, [Simple(_secondDll, "Other", _go, "OnGo")]));

        await Run(Engine(), project, store, progress: progress);

        Assert.Equal([PatchEngine.LoadingStage, PatchEngine.FieldsStage, PatchEngine.HooksStage, PatchEngine.ModifiersStage, PatchEngine.WritingStage], progress.Items.Select(p => p.Stage).Distinct());
        var hooks = progress.Items.Where(p => p.Stage == PatchEngine.HooksStage).ToList();
        Assert.Equal([1, 2, 3], hooks.Select(p => p.Done));
        Assert.All(hooks, p => Assert.Equal(3, p.Total));
    }

    [Fact]
    public async Task Each_hooks_outcome_is_reported_as_soon_as_it_is_known()
    {
        var store = Store();
        var progress = new RecordingProgress();
        var reportedBefore = new List<int>();
        var applier = new FakeApplier((hook, _) =>
        {
            reportedBefore.Add(progress.Items.Count(p => p.Hook is not null));

            return new HookResult(hook.Id, hook.Name, HookOutcome.Applied, null);
        });
        var project = Project(
            Manifest(
                _gameDll,
                [
                    Fake(_gameDll, "Holder", _run, "OnRun", order: 0),
                    Simple(_gameDll, "Holder", _run, "OnBad", index: 999, order: 1),
                    Simple(_gameDll, "Holder", _run, "OnFlagged", order: 2, flagged: true),
                    Fake(_gameDll, "Holder", _run, "OnLast", order: 3),
                ]),
            Manifest(_secondDll, [Simple(_secondDll, "Other", _go, "OnGo")]));

        var report = await Run(Engine(null, applier), project, store, progress: progress);

        // The flagged hook is settled before any method is woven; the others as they are woven, and each before the next one is applied.
        var outcomes = progress.Items.Where(p => p.Hook is not null).ToList();
        Assert.Equal(["OnFlagged", "OnRun", "OnBad", "OnLast", "OnGo"], outcomes.Select(p => p.Hook!.Name));
        Assert.Equal([1, 3], reportedBefore);
        Assert.All(outcomes, p => Assert.Equal(PatchEngine.HooksStage, p.Stage));
        Assert.Equal([1, 2, 3, 4, 5], outcomes.Select(p => p.Done));
        Assert.Equal(report.Hooks.OrderBy(h => h.Name, StringComparer.Ordinal), outcomes.Select(p => p.Hook!).OrderBy(h => h.Name, StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_hook_verification_rolls_back_is_reported_again_with_its_new_outcome()
    {
        var store = Store();
        var progress = new RecordingProgress();
        var project = Project(Manifest(
            _gameDll,
            [
                Simple(_gameDll, "Holder", _run, "OnFirst", order: 0),
                Modify(_gameDll, "Holder", _run, "Broken", 0, [Ins("pop")], order: 1),
                Simple(_gameDll, "Holder", _run, "OnThird", order: 2),
                Simple(_gameDll, "Holder", Signature("Hidden", MethodExposure.Private), "OnFine", order: 3),
            ]));

        var report = await Run(Engine(), project, store, new PatchOptions(Verify: true), progress);

        var outcomes = progress.Items.Where(p => p.Hook is not null).ToList();
        Assert.Equal(
            [
                ("OnFirst", HookOutcome.Applied), ("Broken", HookOutcome.Applied), ("OnThird", HookOutcome.Applied), ("OnFine", HookOutcome.Applied),
                ("OnFirst", HookOutcome.Failed), ("Broken", HookOutcome.Failed), ("OnThird", HookOutcome.Failed),
            ],
            outcomes.Select(p => (p.Hook!.Name, p.Hook.Outcome)));
        Assert.All(outcomes.Skip(4), p => Assert.Equal(PatchEngine.VerifyingStage, p.Stage));
        Assert.Equal(report.Hooks, outcomes.Select(p => p.Hook!).GroupBy(h => h.Id).Select(g => g.Last()));
    }

    [Fact]
    public async Task Asking_for_progress_changes_neither_the_output_nor_the_report()
    {
        var project = Project(
            Manifest(
                _gameDll,
                [
                    Simple(_gameDll, "Holder", _run, "OnFirst", order: 0),
                    Modify(_gameDll, "Holder", _run, "Broken", 0, [Ins("pop")], order: 1),
                    Simple(_gameDll, "Holder", _run, "OnFlagged", order: 2, flagged: true),
                    Simple(_gameDll, "Holder", Signature("Hidden", MethodExposure.Private), "OnFine", order: 3),
                ]),
            Manifest(_secondDll, [Simple(_secondDll, "Other", _go, "OnGo")]));
        var silent = Store();
        var watched = Store();

        var without = await Run(Engine(), project, silent, new PatchOptions(Verify: true));
        var with = await Run(Engine(), project, watched, new PatchOptions(Verify: true), new RecordingProgress());

        Assert.Equal(without.Hooks, with.Hooks);
        Assert.Equal(without.Diagnostics, with.Diagnostics);
        Assert.Equal(without.WrittenFiles, with.WrittenFiles);
        Assert.Equal(silent.Writes.Select(w => w.Path), watched.Writes.Select(w => w.Path));
        foreach (var (path, content) in silent.Files())
        {
            Assert.Equal(content, watched.Read(path));
        }
    }

    private sealed class RecordingProgress : IProgress<PatchProgress>
    {
        public List<PatchProgress> Items { get; } = [];

        public void Report(PatchProgress value) => Items.Add(value);
    }
}
