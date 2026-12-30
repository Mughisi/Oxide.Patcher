using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.Patching;

/// <summary>
/// Behaviour every <see cref="IHookApplier"/> must have: the engine finds an applier by the hook's record type, treats a returned <see cref="HookOutcome.Failed"/>
/// as final (restoring the weaver itself) and never expects a throw. Derive once per applier and supply the two factories.
/// </summary>
public abstract class HookApplierContract
{
    /// <summary>
    /// One empty method: <c>nop; ret</c>, so index 0 and 1 are valid and 2 is one past the end.
    /// </summary>
    private const string _source = "public class C { public void Iv() { } }";

    /// <summary>
    /// Creates the applier under test.
    /// </summary>
    protected abstract IHookApplier CreateApplier();

    /// <summary>
    /// Builds a hook of the kind the applier handles for <c>C::Iv</c>, at the given instruction index.
    /// </summary>
    protected abstract HookDefinition CreateHook(int injectionIndex);

    /// <summary>
    /// Builds a hook of a different kind than the applier handles.
    /// </summary>
    protected abstract HookDefinition CreateHookOfAnotherKind();

    [Fact]
    public void The_applier_names_the_exact_record_type_of_its_hooks_and_the_registry_finds_it_by_that_type()
    {
        var applier = CreateApplier();
        var hook = CreateHook(0);

        Assert.Equal(hook.GetType(), applier.HookType);
        Assert.True(typeof(HookDefinition).IsAssignableFrom(applier.HookType));
        var registry = HookApplierRegistry.Create([applier]);
        Assert.True(registry.TryGet(hook, out var found));
        Assert.Same(applier, found);
        Assert.False(registry.TryGet(CreateHookOfAnotherKind(), out _));
    }

    [Fact]
    public void An_applied_hook_returns_its_own_id_and_name_with_no_reason()
    {
        var hook = CreateHook(0);
        var run = HookHarness.Run(_source, "C", "Iv", [hook], applier: CreateApplier());

        var result = Assert.Single(run.Results);
        Assert.Equal(HookOutcome.Applied, result.Outcome);
        Assert.Equal(hook.Id, result.Id);
        Assert.Equal(hook.Name, result.Name);
        Assert.Null(result.Reason);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(99)]
    [InlineData(-1)]
    public void An_index_outside_the_body_is_a_Failed_result_with_a_reason_and_a_diagnostic_and_changes_nothing(int index)
    {
        var hook = CreateHook(index);
        var run = HookHarness.Run(_source, "C", "Iv", [hook], applier: CreateApplier());

        var result = Assert.Single(run.Results);
        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.Equal(hook.Id, result.Id);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
        Assert.Equal(2, run.Weaver.Instructions.Count);
        Assert.Contains(run.Diagnostics, d => d.Hook == hook.Id && d.Severity != Severity.Info);
    }

    [Fact]
    public void A_hook_of_another_kind_is_refused_with_a_result_not_an_exception_and_the_weaver_is_untouched()
    {
        var applier = CreateApplier();
        var run = HookHarness.Run(_source, "C", "Iv", [CreateHook(0)], applier: applier);
        var weaver = run.Weaver;
        var before = weaver.Instructions.Count;
        var context = new HookApplyContext(run.Assembly, run.Method, weaver, null, new AssemblyLoader(run.Store, new DiagnosticList()), new Dictionary<HookId, HookDefinition>(), new DiagnosticList());
        var other = CreateHookOfAnotherKind();

        var result = applier.Apply(other, context);

        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.Equal(other.Id, result.Id);
        Assert.Equal(before, weaver.Instructions.Count);
    }
}

public sealed class SimpleHookApplierContractTests : HookApplierContract
{
    protected override IHookApplier CreateApplier() => new SimpleHookApplier();

    protected override HookDefinition CreateHook(int injectionIndex) => HookHarness.Simple(injectionIndex);

    protected override HookDefinition CreateHookOfAnotherKind() => HookHarness.InitOxide(0, name: "Other");
}

public sealed class ModifyHookApplierContractTests : HookApplierContract
{
    protected override IHookApplier CreateApplier() => new ModifyHookApplier();

    // One instruction to insert: a Modify hook with nothing to do would change nothing at any index.
    protected override HookDefinition CreateHook(int injectionIndex) =>
        HookHarness.Modify(injectionIndex, [new InstructionData("nop", OpType.None, null, false)], typeName: "C");

    protected override HookDefinition CreateHookOfAnotherKind() => HookHarness.Simple(hookName: "Other");
}

public sealed class InitOxideHookApplierContractTests : HookApplierContract
{
    protected override IHookApplier CreateApplier() => new InitOxideHookApplier();

    protected override HookDefinition CreateHook(int injectionIndex) => HookHarness.InitOxide(injectionIndex);

    protected override HookDefinition CreateHookOfAnotherKind() => HookHarness.Simple(hookName: "Other");
}
