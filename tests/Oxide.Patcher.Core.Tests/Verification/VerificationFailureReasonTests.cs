using System.Collections.Immutable;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Verification.Il;
using Oxide.Patcher.Verification.Models;
using Xunit;
using static Oxide.Patcher.Patching.PatchEngineFixture;

namespace Oxide.Patcher.Verification;

/// <summary>
/// What a hook author reads when verification rolls a method back: the hook that made it invalid gets the instruction and the types, the other hooks
/// of the method are told which hook it was.
/// </summary>
public sealed class VerificationFailureReasonTests
{
    private const string _gameDll = "Game.dll";

    private const string _game = """
        public class Entity
        {
            public class Slot { public int Id; }
            public Slot[] Inputs = new Slot[1];
            public static Entity Find() { return null; }
        }
        public class Tool
        {
            public void Clear(Entity entity) { }
            public void Other() { }
            public int Same(int x) { return x; }
        }
        """;

    private const string _keeps = "so the method keeps its original code.";

    private static readonly PatchOptions _verify = new(Verify: true);

    private static PatchEngine Engine(params IHookApplier[] extra) =>
        new([new SimpleHookApplier(), new ModifyHookApplier(), .. extra], new ModifierApplier(), new FieldInjector(), new IlVerifierFactory(), new CapturingLogger<PatchEngine>());

    private static InstructionData Op(string opCode, OpType type = OpType.None, object? operand = null) => new(opCode, type, operand, false);

    /// <summary>
    /// Takes a slot of the entity into local 0: <paramref name="element"/> is the operand of the <c>ldelem_any</c> (instruction 3).
    /// </summary>
    private static InstructionData[] TakeSlot(string element) =>
    [
        Op("ldarg_1"),
        Op("ldfld", OpType.Field, "Game|Entity|Inputs"),
        Op("ldc_i4_0"),
        Op("ldelem_any", OpType.Type, "Game|" + element),
        Op("stloc_0"),
    ];

    private static ModifyHook Patch(IEnumerable<InstructionData> instructions, int order = 0, string name = "OnClear [patch]") =>
        Modify(_gameDll, "Tool", Signature("Clear", MethodExposure.Public, "System.Void", "Entity"), name, 0, instructions, order);

    private static SimpleHook Call(int order = 1, string name = "OnClear", int index = 0, string? arguments = null) =>
        Simple(_gameDll, "Tool", Signature("Clear", MethodExposure.Public, "System.Void", "Entity"), name, index, order) with
        {
            ArgumentBehavior = arguments is null ? ArgumentBehavior.JustThis : ArgumentBehavior.UseArgumentString,
            ArgumentString = arguments,
        };

    private static async Task<PatchReport> Patched(IEnumerable<HookDefinition> hooks, params IHookApplier[] extra) =>
        await Run(Engine(extra), Project(Manifest(_gameDll, hooks)), Store((_gameDll, _game)), _verify);

    private static string Reason(PatchReport report, string hook) => Assert.Single(report.Hooks, h => h.Name == hook).Reason!;

    [Fact]
    public async Task The_hook_that_breaks_a_method_gets_the_instruction_and_both_types_with_the_raw_error_last()
    {
        var report = await Patched([Patch(TakeSlot("Entity")), Call()]);

        var reason = Reason(report, "OnClear [patch]");
        Assert.StartsWith("This hook makes Tool::Clear invalid, " + _keeps, reason, StringComparison.Ordinal);
        Assert.Contains(" At `ldelem_any Entity` (instruction 3 of this hook): the array holds Entity/Slot elements, not Entity.", reason, StringComparison.Ordinal);
        Assert.Matches(@" \(ILVerify: StackUnexpected: .*Offset=\d+.*\)$", reason);
        Assert.DoesNotContain('\n', reason);
        Assert.Equal(reason, Assert.Single(report.Diagnostics, d => d.Code == DiagnosticCodes.VerifierRejectedMethod && d.Hook == report.Hooks[0].Id).Message);
    }

    [Fact]
    public async Task Another_hook_of_the_method_is_told_which_hook_failed_and_does_not_repeat_the_error()
    {
        var report = await Patched([Patch(TakeSlot("Entity")), Call()]);

        Assert.Equal("Not applied because hook 'OnClear [patch]' on the same method failed verification, so Tool::Clear keeps its original code.", Reason(report, "OnClear"));
        Assert.Equal([HookOutcome.Failed, HookOutcome.Failed], Outcomes(report));
    }

    [Fact]
    public async Task The_failing_hook_is_found_when_it_is_not_the_first_of_its_method()
    {
        var report = await Patched([Call(order: 0), Patch(TakeSlot("Entity"), order: 1), Call(order: 2, name: "OnCleared")]);

        Assert.StartsWith("This hook makes Tool::Clear invalid", Reason(report, "OnClear [patch]"), StringComparison.Ordinal);
        Assert.Contains("(instruction 3 of this hook)", Reason(report, "OnClear [patch]"), StringComparison.Ordinal);
        Assert.All(["OnClear", "OnCleared"], name => Assert.StartsWith("Not applied because hook 'OnClear [patch]' on the same method", Reason(report, name), StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_wrongly_typed_local_names_the_instruction_that_gave_it_its_type()
    {
        // Local 0 gets its type from the first store (an Entity/Slot); the second store puts an Entity into it.
        InstructionData[] instructions = [.. TakeSlot("Entity/Slot"), Op("call", OpType.Method, "Game|Entity|Find()"), Op("stloc_0")];

        var report = await Patched([Patch(instructions)]);

        var reason = Reason(report, "OnClear [patch]");
        Assert.Contains("At `stloc_0` (instruction 6 of this hook): found Entity where Entity/Slot is expected.", reason, StringComparison.Ordinal);
        Assert.Contains(" Local 0 has the type Entity/Slot, taken from `ldelem_any Entity/Slot` (instruction 3 of this hook).", reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_error_earliest_in_the_method_is_the_one_put_into_words()
    {
        // ILVerify reports errors in the order it walks the blocks, not in that of the instructions; the earliest is the likely cause of the others.
        var verifiers = new EarliestLast();
        var engine = new PatchEngine([new SimpleHookApplier()], new ModifierApplier(), new FieldInjector(), verifiers, new CapturingLogger<PatchEngine>());

        var report = await Run(engine, Project(Manifest(_gameDll, [Call(order: 0)])), Store((_gameDll, _game)), _verify);

        var reason = Reason(report, "OnClear");
        Assert.Contains("At `ldstr \"OnClear\"` (instruction 0 of this hook): found Entity where object is expected.", reason, StringComparison.Ordinal);
        Assert.EndsWith(" (ILVerify: first; second)", reason, StringComparison.Ordinal);
    }

    /// <summary>
    /// A verifier whose first use reports two errors, the later one in the method first; later uses report none.
    /// </summary>
    private sealed class EarliestLast : IMethodVerifierFactory, IMethodVerifier
    {
        private int _calls;

        public IMethodVerifier Create(IAssemblySource references) => this;

        public ImmutableArray<VerifierError> Verify(AssemblyDefinition assembly, IEnumerable<MethodDefinition> methods, CancellationToken ct = default) =>
            _calls++ == 0
                ? [.. methods.SelectMany(m => new[]
                {
                    new VerifierError(m.FullName, "StackUnexpected", "second") { ILOffset = 5, Arguments = "b" },
                    new VerifierError(m.FullName, "StackUnexpected", "first") { ILOffset = 0, Arguments = "a", Found = "ref '[Game]Entity'", Expected = "ref 'object'" },
                })]
                : [];
    }

    [Fact]
    public async Task An_error_in_the_code_of_the_method_itself_says_so()
    {
        // The hook only removes the load in front of the store: the store of the method's own code then has nothing to store.
        var same = Signature("Same", MethodExposure.Public, "System.Int32", "System.Int32");
        var hook = Modify(_gameDll, "Tool", same, "Removes", 1, []) with { RemoveCount = 1 };

        var report = await Patched([hook]);

        var reason = Reason(report, "Removes");
        Assert.StartsWith("This hook makes Tool::Same invalid, " + _keeps, reason, StringComparison.Ordinal);
        Assert.Contains("At `stloc_0` (in the method's own code): an instruction takes more values from the evaluation stack than there are", reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task When_the_failing_hook_cannot_be_told_every_hook_says_so_and_lists_the_hooks_of_the_method()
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
        var broken = Fake(_gameDll, "Tool", Signature("Other"), "Broken");
        var fine = Simple(_gameDll, "Tool", Signature("Other"), "Fine", order: 1);

        var report = await Patched([broken, fine], once);

        Assert.All(report.Hooks, h =>
        {
            Assert.Equal(HookOutcome.Failed, h.Outcome);
            Assert.StartsWith("Tool::Other is invalid with its hooks, " + _keeps + " Which of them causes it could not be determined: 'Broken', 'Fine'.", h.Reason, StringComparison.Ordinal);
            Assert.Contains("At `pop`", h.Reason, StringComparison.Ordinal);
            Assert.Matches(@" \(ILVerify: StackUnderflow: .*\)$", h.Reason);
        });
    }
}
