using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Appliers;
using Xunit;
using static Oxide.Patcher.Patching.PatchEngineFixture;

namespace Oxide.Patcher.Patching;

public sealed class HookApplierRegistryTests
{
    [Fact]
    public void Finds_the_applier_of_a_hook_by_its_record_type()
    {
        var simple = new SimpleHookApplier();
        var registry = HookApplierRegistry.Create([simple, new ModifyHookApplier()]);

        Assert.True(registry.TryGet(Simple("A.dll", "T", Signature("M"), "OnM"), out var found));
        Assert.Same(simple, found);
        Assert.False(registry.TryGet(Fake("A.dll", "T", Signature("M"), "Other"), out _));
        Assert.Equal([typeof(SimpleHook), typeof(ModifyHook)], registry.HookTypes.OrderBy(t => t.Name, StringComparer.Ordinal).Reverse());
    }

    [Fact]
    public void Two_appliers_for_one_hook_kind_are_refused()
    {
        var error = Assert.Throws<ArgumentException>(() => HookApplierRegistry.Create([new SimpleHookApplier(), new SimpleHookApplier()]));

        Assert.Contains(nameof(SimpleHook), error.Message, StringComparison.Ordinal);
    }
}
