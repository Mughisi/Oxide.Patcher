using System.Globalization;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Preview;
using Xunit;
using static Oxide.Patcher.Patching.PatchEngineFixture;

namespace Oxide.Patcher.Patching;

/// <summary>
/// One method with its earlier hooks applied by the engine, on small compiled assemblies in memory.
/// </summary>
public sealed class MethodPreviewerTests
{
    private const string _game = """
        public class Holder
        {
            public int Counter;
            public int Run(int x) { Counter = x; if (x > 3) { Counter = Counter + 1; } return Counter; }
            public int Guarded(int x) { try { Counter = x; } finally { Counter = 0; } return x; }
            public void Other() { Counter = 5; }
        }
        public abstract class Shape { public abstract void Draw(); }
        """;

    private const string _second = "public class Other { public int Value; public void Go() { Value = 3; } }";
    private const string _gameDll = "Game.dll";
    private const string _secondDll = "Second.dll";

    private static readonly MethodSignature _run = Signature("Run", returnType: "System.Int32", parameters: "System.Int32");
    private static readonly MethodSignature _guarded = Signature("Guarded", returnType: "System.Int32", parameters: "System.Int32");
    private static readonly MethodSignature _other = Signature("Other");

    private static EngineStore Store() => PatchEngineFixture.Store((_gameDll, _game), (_secondDll, _second));

    private static InstructionData Ins(string opCode, OpType type = OpType.None, object? operand = null) => new(opCode, type, operand, false);

    private static SimpleHook OnRun(string name, int index = 0, int order = 0, string? baseHook = null, bool flagged = false) =>
        Simple(_gameDll, "Holder", _run, name, index, order, baseHook, flagged);

    private static ModifyHook ModifyRun(string name, int index, int order, params InstructionData[] instructions) => Modify(_gameDll, "Holder", _run, name, index, instructions, order);

    private static MethodPreviewer Previewer(params IHookApplier[] extra) =>
        new([new SimpleHookApplier(), new ModifyHookApplier(), new InitOxideHookApplier(), .. extra], new FieldInjector(), new CapturingLogger<PatchEngine>());

    private static Task<(MethodPreview? Preview, string? Problem)> Ask(EngineStore store, ResolvedProject project, MethodSignature? method = null, HookId? before = null, bool withImage = false) =>
        Previewer().PreviewAsync(new PreviewRequest(project, _gameDll, "Holder", method ?? _run, before, withImage), store, TestContext.Current.CancellationToken);

    private static async Task<MethodPreview> Preview(EngineStore store, ResolvedProject project, MethodSignature? method = null, HookId? before = null, bool withImage = false)
    {
        var (preview, problem) = await Ask(store, project, method, before, withImage);
        Assert.Null(problem);
        Assert.NotNull(preview);

        return preview;
    }

    private static MethodDefinition Method(AssemblyDefinition assembly, string name) => assembly.MainModule.GetType("Holder").Methods.Single(m => m.Name == name);

    private static MethodDefinition Method(byte[] image, string name) => Method(AssemblyDefinition.ReadAssembly(new MemoryStream(image)), name);

    private static string Text(ListedInstruction instruction) => instruction.OpCode + " " + instruction.Operand;

    // Two earlier hooks on Run: a Simple hook at 3, then a Modify hook that replaces two instructions of the game behind it.
    private static (SimpleHook First, ModifyHook Second) TwoHooks(int firstLength) =>
        (OnRun("First", 3), ModifyRun("Second", 3 + firstLength + 1, 1, Ins("nop"), Ins("nop"), Ins("nop")) with { RemoveCount = 2 });

    private static async Task<(EngineStore Store, SimpleHook First, ModifyHook Second, int FirstLength)> TwoHooksOnRun()
    {
        var store = Store();
        var alone = await Preview(store, Project(Manifest(_gameDll, [OnRun("First", 3)])));
        var length = alone.Rows.Length - alone.OriginalCount;
        Assert.True(length > 0);
        var (first, second) = TwoHooks(length);

        return (store, first, second, length);
    }

    // ---- rows ----

    [Fact]
    public async Task Rows_say_which_hook_inserted_them_and_where_the_others_were()
    {
        var (store, first, second, length) = await TwoHooksOnRun();

        var preview = await Preview(store, Project(Manifest(_gameDll, [first, second])));

        var count = Method(store.Assembly(_gameDll), "Run").Body.Instructions.Count;
        Assert.Equal(count, preview.OriginalCount);
        Assert.True(preview.ChangesBody);
        Assert.Null(preview.Own);
        Assert.Null(preview.Image);
        Assert.Equal([new PreviewedHook(first.Id, HookOutcome.Applied, null), new PreviewedHook(second.Id, HookOutcome.Applied, null)], preview.Earlier);
        List<(int?, HookId?)> expected =
        [
            (0, null), (1, null), (2, null),
            .. Enumerable.Repeat<(int?, HookId?)>((null, first.Id), length),
            (3, null),
            .. Enumerable.Repeat<(int?, HookId?)>((null, second.Id), 3),
            .. Enumerable.Range(6, count - 6).Select(i => ((int?)i, (HookId?)null)),
        ];
        Assert.Equal(expected, preview.Rows.Select(r => (r.OriginalIndex, r.Hook)));
        Assert.Equal(Enumerable.Range(0, preview.Rows.Length), preview.Rows.Select(r => r.Instruction.Index));
    }

    [Fact]
    public async Task Through_the_hook_to_stop_at_it_is_in_the_rows_and_the_image_and_later_hooks_are_not()
    {
        var (store, first, second, _) = await TwoHooksOnRun();
        var third = OnRun("Third", 0, 2) with { IndexBase = IndexBase.Original };
        var project = Project(Manifest(_gameDll, [first, second, third]));
        var (preview, problem) = await Previewer().PreviewAsync(
            new PreviewRequest(project, _gameDll, "Holder", _run, second.Id, true) { IncludesBefore = true }, store, TestContext.Current.CancellationToken);

        Assert.Null(problem);
        Assert.NotNull(preview);
        Assert.Null(preview.Own);
        Assert.Equal([first.Id, second.Id], preview.Earlier.Select(static hook => hook.Id));
        Assert.All(preview.Earlier, static hook => Assert.Equal(HookOutcome.Applied, hook.Outcome));
        Assert.Equal(3, preview.Rows.Count(row => row.Hook == second.Id));
        Assert.DoesNotContain(preview.Rows, row => row.Hook == third.Id);
        Assert.Equal(preview.Rows.Length, Method(preview.Image!, "Run").Body.Instructions.Count);
    }

    [Fact]
    public async Task A_removed_instruction_has_no_row()
    {
        var (store, first, second, _) = await TwoHooksOnRun();

        var preview = await Preview(store, Project(Manifest(_gameDll, [first, second])));

        var shown = preview.Rows.Where(r => r.OriginalIndex is not null).Select(r => r.OriginalIndex!.Value).ToList();
        Assert.Equal([4, 5], Enumerable.Range(0, preview.OriginalCount).Except(shown));
    }

    [Fact]
    public async Task Without_hooks_the_rows_are_the_game_method_also_when_the_project_has_nothing_for_the_assembly()
    {
        var store = Store();

        var preview = await Preview(store, Project(), withImage: true);

        var original = Method(store.Assembly(_gameDll), "Run");
        Assert.Equal(original.Body.Instructions.Count, preview.OriginalCount);
        Assert.Equal(Enumerable.Range(0, preview.OriginalCount).Select(i => (int?)i), preview.Rows.Select(r => r.OriginalIndex));
        Assert.All(preview.Rows, r => Assert.Null(r.Hook));
        Assert.False(preview.ChangesBody);
        Assert.Empty(preview.Earlier);
        Assert.Equal(original.Body.Instructions.Select(i => i.OpCode), Method(preview.Image!, "Run").Body.Instructions.Select(i => i.OpCode));
    }

    [Fact]
    public async Task An_applied_hook_that_inserts_and_removes_nothing_does_not_change_the_body()
    {
        var preview = await Preview(Store(), Project(Manifest(_gameDll, [ModifyRun("Empty", 2, 0)])));

        Assert.Equal(HookOutcome.Applied, Assert.Single(preview.Earlier).Outcome);
        Assert.False(preview.ChangesBody);
    }

    [Fact]
    public async Task The_row_numbers_are_what_a_Modified_index_counts()
    {
        var (store, first, second, _) = await TwoHooksOnRun();
        var preview = await Preview(store, Project(Manifest(_gameDll, [first, second])));

        for (var n = 0; n < preview.Rows.Length; n++)
        {
            var marker = ModifyRun("Marker", n, 2, Ins("ldstr", OpType.String, "marker"), Ins("pop"));
            var project = Project(Manifest(_gameDll, [first, second, marker]));
            var target = Store();
            var report = await Run(Engine(), project, target);
            Assert.All(report.Hooks, h => Assert.Equal(HookOutcome.Applied, h.Outcome));
            var patched = MethodListing.Read(Method(target.Assembly(_gameDll), "Run"));

            Assert.Equal("ldstr \"marker\"", Text(patched[n]));

            // Without the marker the patched body is the preview, row by row, so what follows the marker is row n. A jump to row n goes to the marker.
            var without = patched.RemoveRange(n, 2).Select(i => i.OpCode + " " + Shifted(i.Operand, n));
            Assert.Equal(preview.Rows.Select(r => Text(r.Instruction)), without);

            var before = await Preview(store, project, before: marker.Id);
            Assert.Equal(preview.Rows, before.Rows);
            Assert.Equal([n, n + 1], before.Own!.Inserted.Select(i => i.Index));
        }

        static string Shifted(string operand, int marker)
        {
            if (!operand.StartsWith("-> ", StringComparison.Ordinal))
            {
                return operand;
            }

            var to = int.Parse(operand[3..], CultureInfo.InvariantCulture);

            return string.Create(CultureInfo.InvariantCulture, $"-> {(to > marker ? to - 2 : to)}");
        }
    }

    // ---- earlier hooks ----

    [Fact]
    public async Task Flagged_and_failed_hooks_are_not_in_the_body_and_say_why()
    {
        var flagged = OnRun("Flagged", order: 0, flagged: true);
        var failed = ModifyRun("Failed", 999, 1, Ins("nop"));
        var applied = ModifyRun("Applied", 0, 2, Ins("nop"));

        var preview = await Preview(Store(), Project(Manifest(_gameDll, [flagged, failed, applied])));

        Assert.Equal([(flagged.Id, HookOutcome.Skipped), (failed.Id, HookOutcome.Failed), (applied.Id, HookOutcome.Applied)], preview.Earlier.Select(h => (h.Id, h.Outcome)));
        Assert.Contains("flagged", preview.Earlier[0].Reason, StringComparison.Ordinal);
        Assert.Contains("999", preview.Earlier[1].Reason, StringComparison.Ordinal);
        Assert.Null(preview.Earlier[2].Reason);
        Assert.Equal(applied.Id, Assert.Single(preview.Rows, r => r.Hook is not null).Hook);
        Assert.False(preview.IsIncomplete);
    }

    [Fact]
    public async Task A_clone_of_a_flagged_hook_is_skipped()
    {
        var parent = OnRun("Parent", flagged: true);
        var clone = OnRun("Clone", order: 1, baseHook: "Parent");
        var project = Project(Manifest(_gameDll, [parent, clone]));

        var all = await Preview(Store(), project);
        var own = await Preview(Store(), project, before: clone.Id);

        Assert.Equal([HookOutcome.Skipped, HookOutcome.Skipped], all.Earlier.Select(h => h.Outcome));
        Assert.Contains("'Parent' is flagged", all.Earlier[1].Reason, StringComparison.Ordinal);
        Assert.False(all.ChangesBody);
        Assert.Equal(parent.Id, Assert.Single(own.Earlier).Id);
        Assert.Equal(HookOutcome.Skipped, own.Own!.Outcome);
        Assert.Equal(all.Earlier[1].Reason, own.Own.Reason);
        Assert.Empty(own.Own.Inserted);
    }

    [Fact]
    public async Task A_clone_whose_base_is_on_another_method_has_the_outcome_of_the_run()
    {
        // The other method is woven first because of its own first hook, so the base is applied when the clone is reached.
        HookDefinition[] hooks =
        [
            Simple(_gameDll, "Holder", _other, "OtherFirst", order: 0),
            OnRun("RunFirst", order: 1),
            Simple(_gameDll, "Holder", _other, "Parent", order: 2),
            OnRun("Clone", order: 3, baseHook: "Parent"),
        ];
        var project = Project(Manifest(_gameDll, hooks));

        var preview = await Preview(Store(), project);
        var own = await Preview(Store(), project, before: hooks[3].Id);
        var report = await Run(Engine(), project, Store());

        Assert.Equal(HookOutcome.Applied, report.Hooks.Single(h => h.Id == hooks[3].Id).Outcome);
        Assert.Equal([(hooks[1].Id, HookOutcome.Applied), (hooks[3].Id, HookOutcome.Applied)], preview.Earlier.Select(h => (h.Id, h.Outcome)));
        Assert.Equal(hooks[1].Id, Assert.Single(own.Earlier).Id);
        Assert.Equal(HookOutcome.Applied, own.Own!.Outcome);
    }

    [Fact]
    public async Task A_hook_that_reads_a_new_field_of_the_project_applies()
    {
        var project = Project(
            Manifest(
                _gameDll,
                [
                    ModifyRun("ReadExtra", 0, 0, Ins("ldarg_0"), Ins("ldfld", OpType.Field, "Game|Holder|Extra"), Ins("pop")),
                    ModifyRun("ReadOther", 0, 1, Ins("ldnull"), Ins("ldfld", OpType.Field, "Second|Other|Extra"), Ins("pop")),
                ],
                fields: [Field(_gameDll, "Holder", "Extra", "System.Runtime|System.Int32")]),
            Manifest(_secondDll, fields: [Field(_secondDll, "Other", "Extra", "System.Runtime|System.Int32")]));

        var preview = await Preview(Store(), project);

        Assert.All(preview.Earlier, h => Assert.Equal((HookOutcome.Applied, null), (h.Outcome, h.Reason)));
        Assert.Equal(6, preview.Rows.Count(r => r.Hook is not null));
    }

    [Fact]
    public async Task The_appliers_see_the_modifiers_of_every_assembly_and_none_is_applied()
    {
        IReadOnlyList<ModifierDefinition>? seen = null;
        var applier = new FakeApplier((hook, context) =>
        {
            seen = context.Modifiers;

            return new HookResult(hook.Id, hook.Name, HookOutcome.Applied, null);
        });
        var project = Project(
            Manifest(_gameDll, [Fake(_gameDll, "Holder", _run, "Look")], [Modifier(_gameDll, ModifierType.Method, "Holder", "Other", Exposure.Public, Exposure.Private)]),
            Manifest(_secondDll, modifiers: [Modifier(_secondDll, ModifierType.Field, "Other", "Value", Exposure.Public, Exposure.Private)]));

        var (preview, problem) = await Previewer(applier).PreviewAsync(new PreviewRequest(project, _gameDll, "Holder", _run, null, true), Store(), TestContext.Current.CancellationToken);

        Assert.Null(problem);
        Assert.Equal(["Holder::Other", "Other::Value"], seen!.Select(m => m.Name));
        Assert.True(Method(preview!.Image!, "Other").IsPublic);
    }

    // ---- image ----

    [Fact]
    public async Task The_image_holds_exactly_the_rows()
    {
        var (store, first, second, _) = await TwoHooksOnRun();

        var preview = await Preview(store, Project(Manifest(_gameDll, [first, second])), withImage: true);

        Assert.Equal(preview.Rows.Select(r => Text(r.Instruction)), MethodListing.Read(Method(preview.Image!, "Run")).Select(Text));
    }

    [Fact]
    public async Task The_image_holds_exactly_the_rows_also_with_a_return_of_a_hook_inside_a_try()
    {
        var store = Store();
        var body = Method(store.Assembly(_gameDll), "Guarded").Body;
        var insideTry = body.Instructions.IndexOf(Assert.Single(body.ExceptionHandlers).TryEnd) - 1;
        var hook = Modify(_gameDll, "Holder", _guarded, "ReturnFromTry", insideTry, [Ins("ldc_i4_0"), Ins("ret")]);

        var preview = await Preview(store, Project(Manifest(_gameDll, [hook])), _guarded, withImage: true);

        // A run moves this return out of the block afterwards; the next hook's index counts the body before that.
        Assert.Equal(body.Instructions.Count + 2, preview.Rows.Length);
        Assert.Equal("ret", preview.Rows[insideTry + 1].Instruction.OpCode);
        Assert.NotNull(preview.Rows[insideTry + 1].Instruction.ProtectedRegion);
        Assert.Equal(preview.Rows.Select(r => r.Instruction.OpCode), Method(preview.Image!, "Guarded").Body.Instructions.Select(i => i.OpCode.Name));
    }

    // ---- the hook itself ----

    [Fact]
    public async Task The_own_hook_is_read_and_leaves_no_trace_in_the_rows_or_the_image()
    {
        // The own hook is the only one that needs Oxide.Core, a new local and a removal; without earlier hooks the method keeps its own body.
        var earlier = ModifyRun("Earlier", 1, 0, Ins("nop"));
        HookDefinition[] owns =
        [
            OnRun("Own", 2, 1) with { ReturnBehavior = ReturnBehavior.ExitWhenValidType },
            ModifyRun("Own", 2, 1, Ins("ldnull"), Ins("pop")) with { RemoveCount = 2 },
        ];
        foreach (HookDefinition[] before in new HookDefinition[][] { [], [earlier] })
        {
            var without = await Preview(Store(), Project(Manifest(_gameDll, before)), withImage: true);
            foreach (var own in owns)
            {
                var with = await Preview(Store(), Project(Manifest(_gameDll, [.. before, own, OnRun("Later", 0, 2)])), before: own.Id, withImage: true);

                Assert.Equal((HookOutcome.Applied, null), (with.Own!.Outcome, with.Own.Reason));
                Assert.Equal(2, with.Own.Inserted[0].Index);
                Assert.Equal(own is ModifyHook ? "ldnull" : "ldstr", with.Own.Inserted[0].OpCode);
                Assert.DoesNotContain(with.Own.Inserted, i => i.Operand.Contains("-1", StringComparison.Ordinal)); // a local has its number
                Assert.Equal(without.Rows, with.Rows);
                Assert.Equal(without.Earlier, with.Earlier);
                Assert.Equal(without.ChangesBody, with.ChangesBody);
                Assert.Equal(without.Image, with.Image);
            }
        }
    }

    [Fact]
    public async Task The_operands_of_what_the_own_hook_inserts_are_described_as_the_request_asks()
    {
        var own = OnRun("Own", 0, 1);
        var project = Project(Manifest(_gameDll, [own]));

        var (preview, problem) = await Previewer().PreviewAsync(
            new PreviewRequest(project, _gameDll, "Holder", _run, own.Id, false) { DescribeOperand = static operand => operand is MethodReference method ? method.Name : null },
            Store(),
            TestContext.Current.CancellationToken);

        Assert.Null(problem);
        Assert.Equal(preview!.Own!.Inserted.Select(static i => i.OpCode == "call" ? "CallHook" : null), preview.Own.ShortOperands);
        Assert.Contains("CallHook", preview.Own.ShortOperands);

        // Nothing is described when it is not asked for.
        Assert.Empty((await Preview(Store(), project, before: own.Id)).Own!.ShortOperands);
    }

    [Fact]
    public async Task An_own_hook_that_fails_says_why_and_the_rows_are_shown()
    {
        var own = ModifyRun("Own", 999, 1, Ins("nop"));

        var preview = await Preview(Store(), Project(Manifest(_gameDll, [ModifyRun("Earlier", 0, 0, Ins("nop")), own])), before: own.Id);

        Assert.Equal(HookOutcome.Failed, preview.Own!.Outcome);
        Assert.Contains("999", preview.Own.Reason, StringComparison.Ordinal);
        Assert.Empty(preview.Own.Inserted);
        Assert.Equal(preview.OriginalCount + 1, preview.Rows.Length);
    }

    // ---- problems ----

    [Fact]
    public async Task Missing_Oxide_Core_fails_the_Simple_hooks_and_the_rest_is_shown()
    {
        var store = Store();
        store.Delete("Oxide.Core.dll");

        var preview = await Preview(store, Project(Manifest(_gameDll, [OnRun("Simple"), ModifyRun("Modify", 0, 1, Ins("nop"))])));

        Assert.Equal([HookOutcome.Failed, HookOutcome.Applied], preview.Earlier.Select(h => h.Outcome));
        Assert.Contains("Oxide.Core", preview.Earlier[0].Reason, StringComparison.Ordinal);
        Assert.Equal(preview.OriginalCount + 1, preview.Rows.Length);
        Assert.True(preview.IsIncomplete);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_earlier_hook_left_out_for_want_of_Oxide_Core_makes_the_preview_incomplete(bool isThereWithoutInterface)
    {
        var store = Store();
        WithoutOxide(store, isThereWithoutInterface);
        HookDefinition[] needOxide =
        [
            OnRun("Simple"),
            new InitOxideHook(HookId.From(_gameDll, "Holder", _run, "Init"), "Init", "Init", null, null, _gameDll, "Holder", _run, "hash", false, null, null, 0, null) { InjectionIndex = 0 },
            ModifyRun("Call", 0, 0, Ins("ldstr", OpType.String, "OnX"), Ins("call", OpType.Method, "Oxide.Core|Oxide.Core.Interface|CallHook(System.Runtime|System.String)"), Ins("pop")),
        ];

        foreach (var hook in needOxide)
        {
            var preview = await Preview(store, Project(Manifest(_gameDll, [hook])));

            Assert.Equal(HookOutcome.Failed, Assert.Single(preview.Earlier).Outcome);
            Assert.True(preview.IsIncomplete, hook.Name);
        }
    }

    [Fact]
    public async Task A_clone_of_a_hook_that_lacks_Oxide_Core_on_another_method_makes_the_preview_incomplete()
    {
        var store = Store();
        WithoutOxide(store, isThereWithoutInterface: false);
        HookDefinition[] hooks =
        [
            Simple(_gameDll, "Holder", _other, "Parent", order: 0),
            ModifyRun("Clone", 0, 1, Ins("nop")) with { BaseHookName = "Parent" },
        ];

        var preview = await Preview(store, Project(Manifest(_gameDll, hooks)));

        Assert.Equal((hooks[1].Id, HookOutcome.Failed), (Assert.Single(preview.Earlier).Id, preview.Earlier[0].Outcome));
        Assert.True(preview.IsIncomplete);
    }

    [Fact]
    public async Task Without_Oxide_Core_a_preview_that_needs_none_of_it_is_complete()
    {
        var store = Store();
        WithoutOxide(store, isThereWithoutInterface: false);
        var own = OnRun("Own", order: 3);
        HookDefinition[] hooks =
        [
            ModifyRun("Applied", 0, 0, Ins("nop")),
            ModifyRun("Failed", 999, 1, Ins("nop")),
            OnRun("Flagged", order: 2, flagged: true),
            own,
        ];

        var preview = await Preview(store, Project(Manifest(_gameDll, hooks)), before: own.Id);

        Assert.Equal(HookOutcome.Failed, preview.Own!.Outcome); // the own hook is no earlier one
        Assert.False(preview.IsIncomplete);
    }

    private static void WithoutOxide(EngineStore store, bool isThereWithoutInterface)
    {
        if (isThereWithoutInterface)
        {
            store.Seed("Oxide.Core.dll", CorpusCompiler.Compile("namespace Oxide.Core { public class Plugin { } }", "Oxide.Core"));
        }
        else
        {
            store.Delete("Oxide.Core.dll");
        }
    }

    [Fact]
    public async Task A_missing_method_is_a_problem_not_an_exception()
    {
        var store = Store();
        store.Seed("Broken.dll", CorruptFirstOpcode(store.Read(_gameDll), "Holder", "Run"));
        var elsewhere = Simple(_gameDll, "Holder", _other, "Elsewhere");
        var project = Project(Manifest(_gameDll, [elsewhere]));
        var draw = Signature("Draw");
        PreviewRequest[] requests =
        [
            new(project, _gameDll, "Holder", Signature("Gone"), null, true),
            new(project, _gameDll, "Gone", _run, null, true),
            new(project, "Gone.dll", "Holder", _run, null, true),
            new(project, _gameDll, "Shape", draw, null, true),
            new(project, "Broken.dll", "Holder", _run, null, true),
            new(project, _gameDll, "Holder", _run, new HookId("0123456789abcdef"), true),
            new(project, _gameDll, "Holder", _run, elsewhere.Id, true),
        ];
        string[] words = ["Gone", "'Gone'", "Gone.dll", "abstract", "could not be read", "0123456789abcdef", "'Elsewhere'"];

        for (var i = 0; i < requests.Length; i++)
        {
            var (preview, problem) = await Previewer().PreviewAsync(requests[i], store, TestContext.Current.CancellationToken);
            Assert.Null(preview);
            Assert.Contains(words[i], problem, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Nothing_is_written()
    {
        var (store, first, second, _) = await TwoHooksOnRun();
        var before = store.Files();

        await Preview(store, Project(Manifest(_gameDll, [first, second])), before: second.Id, withImage: true);

        Assert.Empty(store.Writes);
        Assert.Empty(store.Deletes);
        var after = store.Files();
        Assert.Equal(before.Keys.Order(StringComparer.Ordinal), after.Keys.Order(StringComparer.Ordinal));
        Assert.All(before, file => Assert.Equal(file.Value, after[file.Key]));
    }

    [Fact]
    public async Task It_can_be_cancelled()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        using var midway = new CancellationTokenSource();
        var applier = new FakeApplier((hook, _) =>
        {
            midway.Cancel();

            return new HookResult(hook.Id, hook.Name, HookOutcome.Applied, null);
        });
        var request = new PreviewRequest(Project(Manifest(_gameDll, [Fake(_gameDll, "Holder", _run, "Cancel")])), _gameDll, "Holder", _run, null, true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Previewer(applier).PreviewAsync(request, Store(), cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Previewer(applier).PreviewAsync(request, Store(), midway.Token));
    }
}
