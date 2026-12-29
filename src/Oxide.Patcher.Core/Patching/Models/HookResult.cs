using Oxide.Patcher.Models;

namespace Oxide.Patcher.Patching.Models;

/// <summary>
/// The result of applying one hook.
/// </summary>
/// <param name="Id">The hook's identity.</param>
/// <param name="Name">The hook's unique name.</param>
/// <param name="Outcome">What happened.</param>
/// <param name="Reason">Why the hook was skipped or failed; null when it was applied.</param>
/// <param name="AssemblyName">
/// The assembly the hook targets; set by the patch engine (an applier may leave it null). A hook id is only unique within one assembly's manifest,
/// so (assembly, id) finds the hook again.
/// </param>
public sealed record HookResult(HookId Id, string Name, HookOutcome Outcome, string? Reason, string? AssemblyName = null)
{
    /// <summary>
    /// The hook at fault for this result: this hook, or another one (a hook of the same method that failed verification, or the base hook that was not applied).
    /// Null when it is not known or does not apply, as for an applied or skipped hook.
    /// </summary>
    public HookId? CausedBy { get; init; }
}
