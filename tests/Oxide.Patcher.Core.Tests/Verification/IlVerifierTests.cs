using System.Collections.Immutable;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Verification.Il;
using Oxide.Patcher.Verification.Models;
using Oxide.Patcher.Verification.Review;
using Xunit;
using static Oxide.Patcher.Patching.PatchEngineFixture;

namespace Oxide.Patcher.Verification;

/// <summary>
/// ILVerify inside the patch engine (<see cref="PatchOptions.Verify"/>): every hooked method is verified after patching, errors the unpatched
/// method already has are ignored, and a method with new errors gets its original body back while its hooks fail and the run goes on.
/// </summary>
public sealed class IlVerifierTests
{
    private const string _gameDll = "Game.dll";

    private const string _game = """
        public class C
        {
            public int Field;
            public void Iv() { }
            public void Other() { Field = 1; }
            public void Third() { Field = 3; }
            public unsafe int Ptr(int* p) { return *p; }
            public unsafe void PtrStore(int* p) { *p = Field; }
        }
        """;

    private static readonly PatchOptions _verify = new(Verify: true);

    private static EngineStore Store(string source = _game) => PatchEngineFixture.Store((_gameDll, source));

    private static PatchEngine VerifyingEngine(IMethodVerifierFactory? verifiers = null, params IHookApplier[] extra) =>
        new([new SimpleHookApplier(), new ModifyHookApplier(), new InitOxideHookApplier(), .. extra], new ModifierApplier(), new FieldInjector(),
            verifiers ?? new IlVerifierFactory(), new CapturingLogger<PatchEngine>());

    /// <summary>
    /// An applier whose hook pops from the empty stack at the start of the method, which ILVerify rejects (stack underflow) before it looks at
    /// anything else in the method.
    /// </summary>
    private static FakeApplier Unbalanced() => new((hook, context) =>
    {
        context.Weaver.Pointer = 0;
        context.Weaver.Add(Instruction.Create(OpCodes.Pop));

        return new HookResult(hook.Id, hook.Name, HookOutcome.Applied, null);
    });

    private static string Dump(byte[] image, string type, string method)
    {
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(image));

        return IlAssert.DumpFull(assembly.MainModule.GetType(type).Methods.Single(m => m.Name == method));
    }

    private static ImmutableArray<VerifierError> VerifyOutput(EngineStore store, string type, params string[] methods)
    {
        using var assembly = store.Assembly(_gameDll);
        var targets = assembly.MainModule.GetType(type).Methods.Where(m => methods.Contains(m.Name)).ToList();

        return new IlVerifier(store).Verify(assembly, targets);
    }

    // ---- baseline ----

    [Fact]
    public async Task Baseline_errors_in_the_original_are_ignored_and_only_new_errors_fail_the_hook()
    {
        var store = Store();
        var ptr = Signature("Ptr", MethodExposure.Public, "System.Int32", "System.Int32*");
        var ptrStore = Signature("PtrStore", MethodExposure.Public, "System.Void", "System.Int32*");
        var project = Project(Manifest(_gameDll,
        [
            Simple(_gameDll, "C", ptr, "OnPtr", order: 0),
            Fake(_gameDll, "C", ptrStore, "Broken", order: 1),
        ]));

        // Both methods dereference an unmanaged pointer: ILVerify reports that in the unpatched assembly already.
        var original = store.Read(_gameDll);
        using (var vanilla = AssemblyDefinition.ReadAssembly(new MemoryStream(original)))
        {
            var errors = new IlVerifier(store).Verify(vanilla, vanilla.MainModule.GetType("C").Methods.Where(m => m.Name is "Ptr" or "PtrStore"), TestContext.Current.CancellationToken);
            Assert.Contains(errors, e => e.Method.EndsWith("::Ptr(System.Int32*)", StringComparison.Ordinal));
            Assert.Contains(errors, e => e.Method.EndsWith("::PtrStore(System.Int32*)", StringComparison.Ordinal));
        }

        var report = await Run(VerifyingEngine(null, Unbalanced()), project, store, _verify);

        // The valid hook on Ptr stays, although the patched Ptr still has the baseline errors; PtrStore gains a new error and is restored.
        Assert.Equal([HookOutcome.Applied, HookOutcome.Failed], Outcomes(report));
        Assert.NotEmpty(VerifyOutput(store, "C", "Ptr"));
        Assert.Contains("CallHook", Dump(store.Read(_gameDll), "C", "Ptr"), StringComparison.Ordinal);
        Assert.Equal(Dump(original, "C", "PtrStore"), Dump(store.Read(_gameDll), "C", "PtrStore"));
        var rejected = Assert.Single(report.Diagnostics, d => d.Code == DiagnosticCodes.VerifierRejectedMethod);
        Assert.Equal(Severity.Error, rejected.Severity);
        Assert.Equal(report.Hooks[1].Id, rejected.Hook);
        Assert.Equal(1, report.Problems);
    }

    // ---- rollback ----

    [Fact]
    public async Task A_hook_that_produces_invalid_IL_is_rolled_back_and_the_method_equals_the_original_afterwards()
    {
        var store = Store();
        var original = store.Read(_gameDll);
        var project = Project(Manifest(_gameDll, [Fake(_gameDll, "C", Signature("Iv"), "Broken")]));

        var report = await Run(VerifyingEngine(null, Unbalanced()), project, store, _verify);

        var result = Assert.Single(report.Hooks);
        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.StartsWith("This hook makes C::Iv invalid, so the method keeps its original code. At `pop` (instruction 0 of this hook): ", result.Reason, StringComparison.Ordinal);
        Assert.Equal(Dump(original, "C", "Iv"), Dump(store.Read(_gameDll), "C", "Iv"));
        using var patched = store.Assembly(_gameDll);
        using var vanilla = AssemblyDefinition.ReadAssembly(new MemoryStream(original));
        Assert.Equal(
            MethodHasher.Hash(vanilla.MainModule.GetType("C").Methods.Single(m => m.Name == "Iv")),
            MethodHasher.Hash(patched.MainModule.GetType("C").Methods.Single(m => m.Name == "Iv")));
        Assert.Empty(VerifyOutput(store, "C", "Iv"));
        Assert.Equal(1, report.Problems);
        Assert.Contains(_gameDll, report.WrittenFiles);
    }

    [Fact]
    public async Task Other_hooks_on_other_methods_still_apply_after_a_rollback()
    {
        var store = Store();
        var project = Project(Manifest(_gameDll,
        [
            Fake(_gameDll, "C", Signature("Iv"), "Broken", order: 0),
            Simple(_gameDll, "C", Signature("Other"), "OnOther", order: 1),
            Simple(_gameDll, "C", Signature("Third"), "OnThird", order: 2),
        ]));

        var report = await Run(VerifyingEngine(null, Unbalanced()), project, store, _verify);

        Assert.Equal([HookOutcome.Failed, HookOutcome.Applied, HookOutcome.Applied], Outcomes(report));
        Assert.Equal("ldstr \"OnOther\"", Lines(store, _gameDll, "C", "Other")[0]);
        Assert.Equal("ldstr \"OnThird\"", Lines(store, _gameDll, "C", "Third")[0]);
        Assert.Empty(VerifyOutput(store, "C", "Iv", "Other", "Third"));
        Assert.Equal(1, report.Problems);
    }

    [Fact]
    public async Task Every_hook_of_a_rolled_back_method_fails_and_a_clone_on_another_method_fails_with_its_base()
    {
        var store = Store();
        var project = Project(Manifest(_gameDll,
        [
            Simple(_gameDll, "C", Signature("Iv"), "OnIv", order: 0),
            Fake(_gameDll, "C", Signature("Iv"), "Broken", order: 1),
            Simple(_gameDll, "C", Signature("Other"), "OnOther", order: 2, baseHook: "OnIv"),
            Simple(_gameDll, "C", Signature("Third"), "OnThird", order: 3),
        ]));
        var original = store.Read(_gameDll);

        var report = await Run(VerifyingEngine(null, Unbalanced()), project, store, _verify);

        Assert.Equal([HookOutcome.Failed, HookOutcome.Failed, HookOutcome.Failed, HookOutcome.Applied], Outcomes(report));
        Assert.Equal(2, report.Diagnostics.Count(d => d.Code == DiagnosticCodes.VerifierRejectedMethod));
        var clone = Assert.Single(report.Diagnostics, d => d.Code == DiagnosticCodes.BaseHookNotApplied);
        Assert.Equal(report.Hooks[2].Id, clone.Hook);
        Assert.Equal("Not applied because 'OnIv', the base hook of 'OnOther', failed verification, so C::Other keeps its original code.", Assert.Single(report.Hooks, h => h.Name == "OnOther").Reason);
        Assert.Equal("Not applied because hook 'Broken' on the same method failed verification, so C::Iv keeps its original code.", Assert.Single(report.Hooks, h => h.Name == "OnIv").Reason);
        Assert.Equal(Dump(original, "C", "Iv"), Dump(store.Read(_gameDll), "C", "Iv"));
        Assert.Equal(Dump(original, "C", "Other"), Dump(store.Read(_gameDll), "C", "Other"));
        Assert.Equal(3, report.Problems);
    }

    [Fact]
    public async Task With_verification_off_the_invalid_method_is_written_as_woven()
    {
        var store = Store();
        var project = Project(Manifest(_gameDll, [Fake(_gameDll, "C", Signature("Iv"), "Broken")]));

        var report = await Run(VerifyingEngine(null, Unbalanced()), project, store);

        Assert.Equal(HookOutcome.Applied, Assert.Single(report.Hooks).Outcome);
        Assert.Equal("pop", Lines(store, _gameDll, "C", "Iv")[0]);
        Assert.NotEmpty(VerifyOutput(store, "C", "Iv"));
    }

    [Fact]
    public async Task With_verification_off_the_engine_never_asks_for_a_verifier()
    {
        var store = Store();
        var factory = new ThrowingFactory();
        var project = Project(Manifest(_gameDll, [Simple(_gameDll, "C", Signature("Other"), "OnOther")]));

        var report = await Run(VerifyingEngine(factory), project, store);

        Assert.Equal(0, factory.Created);
        Assert.Equal(0, report.Problems);
    }

    [Fact]
    public async Task Progress_reports_one_verifying_step_per_assembly_with_hooks_only_when_verifying()
    {
        var store = PatchEngineFixture.Store((_gameDll, _game), ("Second.dll", "public class Other { public int Value; public void Go() { Value = 3; } }"));
        var project = Project(
            Manifest(_gameDll, [Simple(_gameDll, "C", Signature("Other"), "OnOther")]),
            Manifest("Second.dll", [Simple("Second.dll", "Other", Signature("Go"), "OnGo")]));
        var on = new List<PatchProgress>();
        var off = new List<PatchProgress>();

        await Run(VerifyingEngine(), project, store, _verify, new Progress(on));
        await Run(VerifyingEngine(), project, PatchEngineFixture.Store((_gameDll, _game), ("Second.dll", "public class Other { public int Value; public void Go() { Value = 3; } }")), progress: new Progress(off));

        Assert.Equal([(1, 2), (2, 2)], on.Where(p => p.Stage == PatchEngine.VerifyingStage).Select(p => (p.Done, p.Total)));
        Assert.DoesNotContain(off, p => p.Stage == PatchEngine.VerifyingStage);
    }

    /// <summary>
    /// Records progress synchronously.
    /// </summary>
    private sealed class Progress(List<PatchProgress> items) : IProgress<PatchProgress>
    {
        public void Report(PatchProgress value) => items.Add(value);
    }

    // ---- the verifier itself failing ----

    [Fact]
    public async Task A_verifier_that_throws_leaves_the_hooks_applied_with_a_not_verified_warning()
    {
        var store = Store();
        var project = Project(Manifest(_gameDll, [Simple(_gameDll, "C", Signature("Other"), "OnOther")]));

        var report = await Run(VerifyingEngine(new ThrowingFactory()), project, store, _verify);

        Assert.Equal(HookOutcome.Applied, Assert.Single(report.Hooks).Outcome);
        var warning = Assert.Single(report.Diagnostics, d => d.Code == DiagnosticCodes.MethodNotVerified);
        Assert.Equal(Severity.Warning, warning.Severity);
        Assert.Contains("C::Other()", warning.Message, StringComparison.Ordinal);
        Assert.Equal(report.Hooks[0].Id, warning.Hook);
        Assert.Equal(0, report.Problems);
        Assert.Equal("ldstr \"OnOther\"", Lines(store, _gameDll, "C", "Other")[0]);
    }

    [Fact]
    public void A_reference_the_verifier_cannot_load_gives_a_not_verified_error_and_never_throws()
    {
        // The hooked method calls into Oxide.Core, which the reference folder below does not have.
        var run = HookHarness.Run(_game, "C", "Other", [HookHarness.Simple(hookName: "OnOther")]);
        Assert.Equal(HookOutcome.Applied, run.Results[0].Outcome);
        var references = new InMemoryAssemblyStore();
        references.Write("System.Runtime.dll", run.Store.OpenRead("System.Runtime.dll").ReadAllBytes());

        var errors = new IlVerifier(references).Verify(run.Assembly, [run.Method], TestContext.Current.CancellationToken);

        var error = Assert.Single(errors);
        Assert.Equal(VerifierError.NotVerifiedCode, error.Code);
        Assert.Contains("Oxide.Core", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_assembly_without_its_system_library_gives_a_not_verified_error_per_method()
    {
        var run = HookHarness.Run(_game, "C", "Other", [HookHarness.Simple(hookName: "OnOther")]);

        var errors = new IlVerifier(new InMemoryAssemblyStore()).Verify(run.Assembly, [run.Method, run.Method.DeclaringType.Methods.Single(m => m.Name == "Iv")], TestContext.Current.CancellationToken);

        Assert.Equal(2, errors.Length);
        Assert.All(errors, e => Assert.Equal(VerifierError.NotVerifiedCode, e.Code));
    }

    // ---- instance and static ----

    [Fact]
    public async Task A_Modify_hook_that_calls_an_instance_method_without_an_instance_is_rolled_back()
    {
        var store = Store("public class Other { public void Inst() { } }\n" + _game);
        var project = Project(Manifest(_gameDll,
            [Modify(_gameDll, "C", Signature("Iv"), "CallsInstance", 0, [new InstructionData("call", OpType.Method, "Game|Other|Inst()", false)])]));

        var report = await Run(VerifyingEngine(), project, store, _verify);

        var result = Assert.Single(report.Hooks);
        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.Contains("StackUnderflow", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_modifier_that_makes_a_hooked_instance_method_static_clears_HasThis_so_ILVerify_sees_the_hook_use_this()
    {
        // The modifier clears HasThis, so the hook's "this" argument is a load of a parameter the static method does not have, which ILVerify rejects.
        var store = Store();
        var project = Project(Manifest(_gameDll,
            [Simple(_gameDll, "C", Signature("Other"), "OnOther")],
            modifiers: [new ModifierDefinition("C::Other", _gameDll, "C", ModifierType.Method, [Exposure.Public, Exposure.Static], new ModifierSignature([Exposure.Public], "Other", "System.Void", []), "hash", false, null)]));

        var report = await Run(VerifyingEngine(), project, store, _verify);

        var result = Assert.Single(report.Hooks);
        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.StartsWith("C::Other is invalid even without its hooks, so it keeps its original code.", result.Reason, StringComparison.Ordinal);
        Assert.Contains(report.Diagnostics, d => d.Code == DiagnosticCodes.VerifierRejectedMethod);
        using var patched = store.Assembly(_gameDll);
        var other = patched.MainModule.GetType("C").Methods.Single(m => m.Name == "Other");
        Assert.True(other.IsStatic);
        Assert.False(other.HasThis);
    }

    [Fact]
    public async Task A_method_that_still_has_new_errors_after_its_rollback_is_reported_as_a_problem()
    {
        // A verifier that always finds an error in Other, which its unpatched version does not have: rolling back the hook does not help.
        var store = Store();
        var project = Project(Manifest(_gameDll, [Simple(_gameDll, "C", Signature("Other"), "OnOther")]));
        var verifiers = new ScriptedFactory(patched: m => m.Name == "Other" ? [new VerifierError(m.FullName, "StackUnexpected", "StackUnexpected: scripted")] : []);

        var report = await Run(VerifyingEngine(verifiers), project, store, _verify);

        Assert.Equal(HookOutcome.Failed, Assert.Single(report.Hooks).Outcome);
        var remaining = Assert.Single(report.Diagnostics, d => d.Code == DiagnosticCodes.VerifierErrorsRemainAfterRollback);
        Assert.Equal(Severity.Error, remaining.Severity);
        Assert.Equal(report.Hooks[0].Id, remaining.Hook);
        Assert.Equal(2, report.Problems);
        Assert.Equal(2, verifiers.PatchedCalls);
    }

    [Fact]
    public async Task An_error_the_unpatched_method_has_once_counts_as_new_the_second_time()
    {
        var store = Store();
        var project = Project(Manifest(_gameDll, [Simple(_gameDll, "C", Signature("Other"), "OnOther")]));
        VerifierError Error(MethodDefinition m) => new(m.FullName, "StackUnexpected", "StackUnexpected: scripted") { Arguments = "Found=int32" };
        var verifiers = new ScriptedFactory(patched: m => [Error(m), Error(m)], baseline: m => [Error(m)]);

        var report = await Run(VerifyingEngine(verifiers), project, store, _verify);

        var result = Assert.Single(report.Hooks);
        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.EndsWith("(ILVerify: StackUnexpected: scripted)", result.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Errors_that_differ_only_in_offsets_and_tokens_are_the_same_error()
    {
        var store = Store();
        var project = Project(Manifest(_gameDll, [Simple(_gameDll, "C", Signature("Other"), "OnOther")]));
        var verifiers = new ScriptedFactory(
            patched: m => [new VerifierError(m.FullName, "StackUnexpected", "StackUnexpected: at 9 (Offset=9, Token=0x0A000012)") { Arguments = "Found=int32" }],
            baseline: m => [new VerifierError(m.FullName, "StackUnexpected", "StackUnexpected: at 1 (Offset=1, Token=0x0A000003)") { Arguments = "Found=int32" }]);

        var report = await Run(VerifyingEngine(verifiers), project, store, _verify);

        Assert.Equal(HookOutcome.Applied, Assert.Single(report.Hooks).Outcome);
        Assert.Equal(0, report.Problems);
    }

    [Fact]
    public async Task A_method_whose_unpatched_version_cannot_be_verified_keeps_its_hooks_with_a_warning()
    {
        var store = Store();
        var project = Project(Manifest(_gameDll, [Simple(_gameDll, "C", Signature("Other"), "OnOther")]));
        var verifiers = new ScriptedFactory(
            patched: m => [new VerifierError(m.FullName, "StackUnexpected", "StackUnexpected: scripted")],
            baseline: m => [new VerifierError(m.FullName, VerifierError.NotVerifiedCode, "cannot load UnityEngine")]);

        var report = await Run(VerifyingEngine(verifiers), project, store, _verify);

        Assert.Equal(HookOutcome.Applied, Assert.Single(report.Hooks).Outcome);
        Assert.Contains("cannot load UnityEngine", Assert.Single(report.Diagnostics, d => d.Code == DiagnosticCodes.MethodNotVerified).Message, StringComparison.Ordinal);
        Assert.Equal(0, report.Problems);
    }

    // ---- InitLocals ----

    [Fact]
    public async Task A_hook_that_adds_a_local_to_a_method_without_locals_is_not_rolled_back_for_the_missing_init_locals_flag()
    {
        // Iv has no locals (a tiny header without the init-locals flag); this hook adds one and stores into it.
        var store = Store();
        var addsLocal = new FakeApplier((hook, context) =>
        {
            var weaver = context.Weaver;
            var local = weaver.AddVariable(weaver.Module.TypeSystem.Int32);
            weaver.Pointer = 0;
            weaver.Add(Instruction.Create(OpCodes.Ldc_I4_1));
            weaver.Stloc(local);
            weaver.Ldloc(local);
            weaver.Add(Instruction.Create(OpCodes.Pop));

            return new HookResult(hook.Id, hook.Name, HookOutcome.Applied, null);
        });
        var project = Project(Manifest(_gameDll, [Fake(_gameDll, "C", Signature("Iv"), "AddsLocal")]));

        var report = await Run(VerifyingEngine(null, addsLocal), project, store, _verify);

        Assert.Equal(HookOutcome.Applied, Assert.Single(report.Hooks).Outcome);
        Assert.DoesNotContain(report.Diagnostics, d => d.Code is DiagnosticCodes.VerifierRejectedMethod or DiagnosticCodes.MethodNotVerified);
        // The verifier checks the method as if the flag were set (ILVerify would stop at the first load of the local otherwise): no error.
        Assert.Empty(VerifyOutput(store, "C", "Iv"));
        using var patched = store.Assembly(_gameDll);
        var iv = patched.MainModule.GetType("C").Methods.Single(m => m.Name == "Iv");
        Assert.Single(iv.Body.Variables);
        _ = new IlVerifier(store).Verify(patched, [iv], TestContext.Current.CancellationToken);
        Assert.False(iv.Body.InitLocals); // the verifier puts the flag back
        // The engine does not set the flag (legacy did not either, and the output must stay identical to legacy's).
        Assert.False(iv.Body.InitLocals);
    }

    [Fact]
    public async Task Code_after_a_hook_added_local_in_a_method_without_the_init_locals_flag_is_verified_too()
    {
        // ILVerify stops passing stack state on from a block with any error, and a load of a local without the init-locals flag is one.
        // The underflow after the branch is reached only through that block: it must still be found.
        var store = Store();
        var hidden = new FakeApplier((hook, context) =>
        {
            var weaver = context.Weaver;
            var target = weaver.Instructions[0];
            var local = weaver.AddVariable(weaver.Module.TypeSystem.Int32);
            weaver.Pointer = 0;
            weaver.Ldloc(local);
            weaver.Add(Instruction.Create(OpCodes.Pop));
            weaver.Add(Instruction.Create(OpCodes.Ldc_I4_0));
            weaver.Add(Instruction.Create(OpCodes.Brfalse, target));
            weaver.Add(Instruction.Create(OpCodes.Pop));

            return new HookResult(hook.Id, hook.Name, HookOutcome.Applied, null);
        });
        var project = Project(Manifest(_gameDll, [Fake(_gameDll, "C", Signature("Iv"), "HiddenUnderflow")]));

        var report = await Run(VerifyingEngine(null, hidden), project, store, _verify);

        var result = Assert.Single(report.Hooks);
        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.Contains("StackUnderflow", result.Reason, StringComparison.Ordinal);
    }

    // ---- partly verified ----

    [Fact]
    public async Task A_method_whose_unpatched_version_has_errors_is_reported_as_only_partly_verified()
    {
        // Ptr dereferences an unmanaged pointer: ILVerify stops there, in the original and in the patched method alike.
        var store = Store();
        var project = Project(Manifest(_gameDll, [Simple(_gameDll, "C", Signature("Ptr", MethodExposure.Public, "System.Int32", "System.Int32*"), "OnPtr")]));

        var report = await Run(VerifyingEngine(), project, store, _verify);

        Assert.Equal(HookOutcome.Applied, Assert.Single(report.Hooks).Outcome);
        var warning = Assert.Single(report.Diagnostics, d => d.Code == DiagnosticCodes.MethodNotVerified);
        Assert.Equal(Severity.Warning, warning.Severity);
        Assert.Contains("partially verified", warning.Message, StringComparison.Ordinal);
        Assert.Contains("already has 2 error(s)", warning.Message, StringComparison.Ordinal);
        Assert.Equal(report.Hooks[0].Id, warning.Hook);
        Assert.Equal(0, report.Problems);
    }

    // ---- what the report says was checked ----

    [Fact]
    public async Task The_report_counts_the_hooked_methods_that_were_checked_and_those_that_were_not_fully()
    {
        // Other is checked, Ptr only partly (its unpatched version has errors), Iv is rolled back and checked again.
        var store = Store();
        var project = Project(Manifest(_gameDll,
        [
            Simple(_gameDll, "C", Signature("Other"), "OnOther", order: 0),
            Simple(_gameDll, "C", Signature("Ptr", MethodExposure.Public, "System.Int32", "System.Int32*"), "OnPtr", order: 1),
            Fake(_gameDll, "C", Signature("Iv"), "Broken", order: 2),
        ]));

        var report = await Run(VerifyingEngine(null, Unbalanced()), project, store, _verify);

        Assert.Equal(new VerificationSummary(Checked: 1, NotFullyChecked: 1, RolledBackMethodsAreClean: true), report.Verification);
    }

    [Fact]
    public async Task A_verifier_that_throws_has_checked_no_method()
    {
        var store = Store();
        var project = Project(Manifest(_gameDll, [Simple(_gameDll, "C", Signature("Other"), "OnOther")]));

        var report = await Run(VerifyingEngine(new ThrowingFactory()), project, store, _verify);

        Assert.Equal(new VerificationSummary(Checked: 0, NotFullyChecked: 1, RolledBackMethodsAreClean: true), report.Verification);
    }

    [Fact]
    public async Task With_verification_off_the_report_has_no_verification()
    {
        var store = Store();
        var project = Project(Manifest(_gameDll, [Simple(_gameDll, "C", Signature("Other"), "OnOther")]));

        var report = await Run(VerifyingEngine(), project, store);

        Assert.Null(report.Verification);
    }

    [Fact]
    public async Task A_method_that_keeps_new_errors_after_its_rollback_is_not_called_clean()
    {
        var store = Store();
        var project = Project(Manifest(_gameDll, [Simple(_gameDll, "C", Signature("Other"), "OnOther")]));
        var verifiers = new ScriptedFactory(patched: m => [new VerifierError(m.FullName, "StackUnexpected", "StackUnexpected: scripted")]);

        var report = await Run(VerifyingEngine(verifiers), project, store, _verify);

        Assert.False(report.Verification!.RolledBackMethodsAreClean);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_rolled_back_method_that_cannot_be_checked_again_is_not_called_clean(bool throws)
    {
        // An error with the hook; then nothing can be said about the method, neither while the culprit is looked for nor after the rollback.
        var store = Store();
        var project = Project(Manifest(_gameDll, [Simple(_gameDll, "C", Signature("Other"), "OnOther")]));
        var calls = 0;
        var verifiers = new ScriptedFactory(patched: m => ++calls switch
        {
            1 => [new VerifierError(m.FullName, "StackUnexpected", "StackUnexpected: scripted")],
            3 when throws => throw new InvalidOperationException("the verifier broke"),
            _ => [new VerifierError(m.FullName, VerifierError.NotVerifiedCode, "cannot load UnityEngine")],
        });

        var report = await Run(VerifyingEngine(verifiers), project, store, _verify);

        Assert.Equal(3, verifiers.PatchedCalls);
        Assert.False(report.Verification!.RolledBackMethodsAreClean);
        var warning = Assert.Single(report.Diagnostics, d => d.Code == DiagnosticCodes.MethodNotVerified).Message;
        Assert.StartsWith("System.Void C::Other() could not be verified after its hooks were rolled back: ", warning, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ILVerify_does_not_run_when_a_patched_assembly_cannot_be_serialised_and_the_report_says_so()
    {
        // A call to a method of another module that was not imported: Cecil cannot write the assembly.
        var store = Store();
        using var other = AssemblyDefinition.ReadAssembly(new MemoryStream(store.Read(_gameDll)));
        var foreign = other.MainModule.GetType("C").Methods.Single(m => m.Name == "Third");
        var unwritable = new FakeApplier((hook, context) =>
        {
            context.Weaver.Pointer = 0;
            context.Weaver.Add(Instruction.Create(OpCodes.Call, foreign));

            return new HookResult(hook.Id, hook.Name, HookOutcome.Applied, null);
        });
        var project = Project(Manifest(_gameDll, [Fake(_gameDll, "C", Signature("Iv"), "Unwritable")]));

        var report = await Run(VerifyingEngine(null, unwritable), project, store, _verify);

        Assert.Contains(report.Diagnostics, d => d.Code == DiagnosticCodes.OutputWriteFailed);
        Assert.Null(report.Verification);
        var warning = Assert.Single(report.Diagnostics, d => d.Code == DiagnosticCodes.MethodNotVerified);
        Assert.Equal(Severity.Warning, warning.Severity);
        Assert.Equal("ILVerify did not run, so no method was checked: a patched assembly could not be serialised.", warning.Message);
    }

    // ---- cancellation ----

    [Fact]
    public async Task Verification_can_be_cancelled_between_two_methods_of_one_assembly()
    {
        var store = Store();
        var project = Project(Manifest(_gameDll,
        [
            Simple(_gameDll, "C", Signature("Iv"), "OnIv", order: 0),
            Simple(_gameDll, "C", Signature("Other"), "OnOther", order: 1),
        ]));
        using var cts = new CancellationTokenSource();
        var factory = new CancellingFactory(cts);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(VerifyingEngine(factory), project, store, _verify, ct: cts.Token));

        Assert.Equal(1, factory.Reads);
        Assert.Empty(store.Writes);
    }

    [Fact]
    public void The_verifier_checks_the_token_before_each_method()
    {
        using var cts = new CancellationTokenSource();
        var run = HookHarness.Run(_game, "C", "Other", [HookHarness.Simple(hookName: "OnOther")]);
        var references = new CancellingSource(run.Store, cts);
        var methods = run.Method.DeclaringType.Methods.Where(m => m.Name is "Other" or "Iv" or "Third").ToList();

        Assert.ThrowsAny<OperationCanceledException>(() => new IlVerifier(references).Verify(run.Assembly, methods, cts.Token));

        Assert.Equal(1, references.Reads);
    }

    /// <summary>
    /// A source that cancels the token on its first read: the verifier reads references while it verifies the first method.
    /// </summary>
    private sealed class CancellingSource(IAssemblySource inner, CancellationTokenSource cts) : IAssemblySource
    {
        public int Reads { get; private set; }

        public bool Exists(string relativePath) => inner.Exists(relativePath);

        public Stream OpenRead(string relativePath)
        {
            if (Reads++ == 0)
            {
                cts.Cancel();
            }

            return inner.OpenRead(relativePath);
        }

        public IEnumerable<string> EnumerateFiles(string searchPattern) => inner.EnumerateFiles(searchPattern);
    }

    /// <summary>
    /// ILVerify whose reference folder cancels the run on its first read.
    /// </summary>
    private sealed class CancellingFactory(CancellationTokenSource cts) : IMethodVerifierFactory
    {
        private CancellingSource? _source;

        public int Reads => _source?.Reads ?? 0;

        public IMethodVerifier Create(IAssemblySource references) => new IlVerifier(_source = new CancellingSource(references, cts));
    }

    // ---- every hook kind (14.2) ----

    private const string _corpus = """
        public struct S { public int X; }
        public class Base { public int BaseField; public string Name { get; set; } }
        public class Other { public static int S; public static void Hit(int x) { } public static string Cat(string a, string b) { return a + b; } }
        public class C : Base
        {
            public int Field;
            private int Secret;
            public static void V() { }
            public void Iv() { }
            public bool B(int x) { return x > 0; }
            public string R(string s) { return s; }
            public int I(int x) { return x; }
            public static int Si(int x) { return x; }
            public void WithLocals(int x) { int a = x; string b = "q"; Field = a; }
            public void Struct(S s, ref int r, out int o, string t) { o = 1; }
            public void Try() { try { Field = 1; } finally { Field = 2; } Field = 3; }
            public int TryReturn(int x) { try { if (x == 0) return 1; Field = x; } catch (System.Exception) { Field = 0; } return 2; }
            public T Gen<T>(T value) { return value; }
            public int Loop(int n) { int s = 0; while (s < n) { s++; } return s; }
            public int Call(int x) { var s = x.ToString(); return s.Length; }
            public void Early(int x) { if (x == 0) return; Field = x; }
            public void Many(object a, object b, object c, object d, object e, object f, object g, object h, object i) { }
            public int Sw(int x) { switch (x) { case 0: return 10; case 1: return 20; case 2: return 30; default: return 0; } }
            public void Seq() { Field = 1; Field = 2; }
            public void Boot() { Field = 9; }
            private int Hidden() { return Secret; }
        }
        """;

    private static IEnumerable<HookDefinition> EveryHookKind()
    {
        static MethodSignature Sig(string name, string returns = "System.Void", params string[] parameters) => Signature(name, MethodExposure.Public, returns, parameters);
        SimpleHook S(MethodSignature sig, string name, ArgumentBehavior arguments = ArgumentBehavior.None, ReturnBehavior returns = ReturnBehavior.Continue, int index = 0, string? argumentString = null, Deprecation? deprecation = null) =>
            Simple(_gameDll, "C", sig, name, index) with { ArgumentBehavior = arguments, ReturnBehavior = returns, ArgumentString = argumentString, Deprecation = deprecation };

        var b = Sig("B", "System.Boolean", "System.Int32");
        var r = Sig("R", "System.String", "System.String");
        var i = Sig("I", "System.Int32", "System.Int32");
        yield return S(Sig("V"), "OnV", ArgumentBehavior.JustThis);
        yield return S(Sig("Iv"), "OnIv", ArgumentBehavior.JustThis, ReturnBehavior.ExitWhenValidType);
        yield return S(b, "OnB", ArgumentBehavior.All, ReturnBehavior.ExitWhenValidType);
        yield return S(b, "OnB2", ArgumentBehavior.JustParams, ReturnBehavior.ExitWhenNonNull);
        yield return S(r, "OnR", ArgumentBehavior.All, ReturnBehavior.ExitWhenValidType);
        yield return S(i, "OnI", ArgumentBehavior.JustParams, ReturnBehavior.ExitWhenNonNull);
        yield return S(Sig("Si", "System.Int32", "System.Int32"), "OnSi", ArgumentBehavior.All, ReturnBehavior.ExitWhenValidType);
        yield return S(Sig("WithLocals", "System.Void", "System.Int32"), "OnWithLocals", ArgumentBehavior.UseArgumentString, ReturnBehavior.Continue, 0, "this, a0, l1, this.Field, this.Name, null, true, false, this.BaseField");
        yield return S(Sig("Struct", "System.Void", "S", "System.Int32&", "System.Int32&", "System.String"), "OnStruct", ArgumentBehavior.All);
        yield return S(Sig("Try"), "OnTry", ArgumentBehavior.JustThis, ReturnBehavior.ExitWhenValidType, 3);
        yield return S(Sig("TryReturn", "System.Int32", "System.Int32"), "OnTryReturn", ArgumentBehavior.All, ReturnBehavior.ExitWhenValidType, 2);
        yield return S(Sig("Gen", "T", "T"), "OnGen", ArgumentBehavior.All);
        yield return S(Sig("Loop", "System.Int32", "System.Int32"), "OnLoop", ArgumentBehavior.UseArgumentString, ReturnBehavior.UseArgumentString, 0, "this => l0");
        yield return S(Sig("Call", "System.Int32", "System.Int32"), "OnCall", ArgumentBehavior.UseArgumentString, ReturnBehavior.Continue, 6, "this, r3");
        yield return S(Sig("Early", "System.Void", "System.Int32"), "OnEarly", ArgumentBehavior.All, ReturnBehavior.Continue, 4);
        yield return S(Sig("Many", "System.Void", [.. Enumerable.Repeat("System.Object", 9)]), "OnMany", ArgumentBehavior.All);
        yield return S(Sig("Sw", "System.Int32", "System.Int32"), "OnSw", ArgumentBehavior.JustParams, ReturnBehavior.ExitWhenValidType);
        yield return S(i, "OnDeprecated", ArgumentBehavior.All, deprecation: new Deprecation("OnI", new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc))) with { Order = 1 };
        yield return Modify(_gameDll, "C", Sig("Seq"), "ModifySeq", 1,
        [
            new InstructionData("ldarg_0", OpType.None, null, false),
            new InstructionData("ldc_i4_7", OpType.None, null, false),
            new InstructionData("stfld", OpType.Field, "Game|C|Field", false),
            new InstructionData("ldc_i4_3", OpType.None, null, false),
            new InstructionData("call", OpType.Method, "Game|Other|Hit(System.Runtime|System.Int32)", false),
            new InstructionData("ldstr", OpType.String, "a", false),
            new InstructionData("ldstr", OpType.String, "b", false),
            new InstructionData("call", OpType.Method, "Game|Other|Cat(System.Runtime|System.String, System.Runtime|System.String)", false),
            new InstructionData("pop", OpType.None, null, false),
        ]);
        yield return new InitOxideHook(HookId.From(_gameDll, "C", Sig("Boot"), "InitOxide"), "InitOxide", "InitOxide", null, null, _gameDll, "C", Sig("Boot"), "hash", false, null, null, 0, null)
        {
            InjectionIndex = 0,
        };
    }

    [Fact]
    public async Task Patched_corpus_assemblies_have_no_new_ILVerify_errors_for_every_hook_kind()
    {
        var store = Store(_corpus);
        var original = store.Read(_gameDll);
        var hooks = EveryHookKind().ToList();
        var project = Project(Manifest(_gameDll, hooks,
            modifiers:
            [
                Modifier(_gameDll, ModifierType.Field, "C", "Secret", Exposure.Private, Exposure.Public),
                Modifier(_gameDll, ModifierType.Method, "C", "Hidden", Exposure.Private, Exposure.Public),
            ],
            fields: [Field(_gameDll, "C", "Extra", "System.Runtime|System.Int32")]));

        var report = await Run(VerifyingEngine(), project, store, _verify);

        Assert.Empty(report.Hooks.Where(h => h.Outcome != HookOutcome.Applied).Select(h => $"{h.Name}: {h.Reason}"));
        Assert.All(report.Modifiers, m => Assert.Equal(HookOutcome.Applied, m.Outcome));
        Assert.Equal(0, report.Problems);
        Assert.DoesNotContain(report.Diagnostics, d => d.Code is DiagnosticCodes.VerifierRejectedMethod or DiagnosticCodes.MethodNotVerified);

        // Independently of the engine: every hooked method of the output, against the same method of the input.
        var names = hooks.Select(h => h.Signature.Name).Distinct().ToArray();
        var after = VerifyOutput(store, "C", names);
        using var vanilla = AssemblyDefinition.ReadAssembly(new MemoryStream(original));
        var before = new IlVerifier(store).Verify(vanilla, vanilla.MainModule.GetType("C").Methods.Where(m => names.Contains(m.Name)), TestContext.Current.CancellationToken);
        Assert.Empty(after.Where(e => !before.Any(b => b.Method == e.Method && b.Key == e.Key)).Select(e => $"{e.Method}: {e.Message}"));
        Assert.DoesNotContain(after, e => e.Code == VerifierError.NotVerifiedCode);
    }

    /// <summary>
    /// A factory whose first verifier (the patched methods) and later ones (the baseline) return scripted errors per method; counts the calls
    /// of the first.
    /// </summary>
    private sealed class ScriptedFactory(Func<MethodDefinition, VerifierError[]> patched, Func<MethodDefinition, VerifierError[]>? baseline = null) : IMethodVerifierFactory
    {
        private int _created;

        public int PatchedCalls { get; private set; }

        public IMethodVerifier Create(IAssemblySource references) => new Scripted(this, _created++ == 0);

        private sealed class Scripted(ScriptedFactory owner, bool isPatched) : IMethodVerifier
        {
            public ImmutableArray<VerifierError> Verify(AssemblyDefinition assembly, IEnumerable<MethodDefinition> methods, CancellationToken ct = default)
            {
                if (isPatched)
                {
                    owner.PatchedCalls++;
                }

                var script = isPatched ? owner._patched : owner._baseline ?? (_ => []);

                return [.. methods.SelectMany(script)];
            }
        }

        private readonly Func<MethodDefinition, VerifierError[]> _patched = patched;
        private readonly Func<MethodDefinition, VerifierError[]>? _baseline = baseline;
    }

    /// <summary>
    /// A factory whose verifier throws on every call; counts the verifiers it made.
    /// </summary>
    private sealed class ThrowingFactory : IMethodVerifierFactory, IMethodVerifier
    {
        public int Created { get; private set; }

        public IMethodVerifier Create(IAssemblySource references)
        {
            Created++;

            return this;
        }

        public ImmutableArray<VerifierError> Verify(AssemblyDefinition assembly, IEnumerable<MethodDefinition> methods, CancellationToken ct = default) =>
            throw new InvalidOperationException("the verifier broke");
    }
}

/// <summary>
/// Reads a whole stream.
/// </summary>
internal static class StreamBytes
{
    public static byte[] ReadAllBytes(this Stream stream)
    {
        using (stream)
        using (var copy = new MemoryStream())
        {
            stream.CopyTo(copy);

            return copy.ToArray();
        }
    }
}
