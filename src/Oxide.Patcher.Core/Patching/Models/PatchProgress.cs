namespace Oxide.Patcher.Patching.Models;

/// <summary>
/// Progress of a patch run.
/// </summary>
/// <param name="Stage">The stage, one of the <c>*Stage</c> constants of <see cref="PatchEngine"/>.</param>
/// <param name="Done">How many items of the stage are done.</param>
/// <param name="Total">How many items the stage has.</param>
public sealed record PatchProgress(string Stage, int Done, int Total)
{
    /// <summary>
    /// The outcome of one hook, in the report made when it is known: once for every hook as the hooks are applied (in the order they are settled, which is not the
    /// order of <see cref="PatchReport.Hooks"/>), and once more, with the new result, for each hook that verification rolls back. The last one of a hook is its
    /// result in the report of the run. Null in every other report.
    /// </summary>
    public HookResult? Hook { get; init; }
}
