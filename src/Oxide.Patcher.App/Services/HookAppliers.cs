using Oxide.Patcher.Authoring;
using Oxide.Patcher.Patching.Appliers;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// The hook appliers of the app. Patching, previewing and the update check use the same ones, so that a hook that works in one works in all.
/// </summary>
public static class HookAppliers
{
    /// <summary>
    /// Creates the applier of every hook kind: Simple, Modify, Initialize Oxide and C#.
    /// </summary>
    /// <returns>New appliers; what one keeps for a run is not shared with those of another call.</returns>
    public static IReadOnlyList<IHookApplier> Create() =>
        [new SimpleHookApplier(), new ModifyHookApplier(), new InitOxideHookApplier(), new CSharpHookApplier()];
}
