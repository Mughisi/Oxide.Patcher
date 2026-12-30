using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;

namespace Oxide.Patcher.Patching.Appliers;

/// <summary>
/// Applies one kind of hook to a method through the method's <see cref="ILWeaver"/>.
/// </summary>
/// <remarks>
/// An applier changes nothing but the weaver (and imports references into the module). When it returns
/// <see cref="HookOutcome.Failed"/> the weaver may hold part of the hook's instructions already; the caller restores a snapshot of
/// the weaver it took before the call. Appliers never call <see cref="ILWeaver.Apply"/> and never read the instructions of the method body.
/// </remarks>
public interface IHookApplier
{
    /// <summary>
    /// The hook record type this applier handles.
    /// </summary>
    Type HookType { get; }

    /// <summary>
    /// Applies a hook.
    /// </summary>
    /// <param name="hook">A hook of <see cref="HookType"/>.</param>
    /// <param name="context">The method, its weaver and what the hook needs from the assemblies.</param>
    /// <returns>The result; expected failures are returned, never thrown.</returns>
    HookResult Apply(HookDefinition hook, HookApplyContext context);
}
