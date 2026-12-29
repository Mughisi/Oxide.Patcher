using System.Collections.Immutable;
using Oxide.Patcher.Models;
using Oxide.Patcher.Verification.Models;

namespace Oxide.Patcher.Verification.Review;

/// <summary>
/// Finds where a hook's injection point went in a changed method body, from the hook's stored context fingerprint.
/// </summary>
public interface IReanchorer
{
    /// <summary>
    /// Proposes injection indexes for <paramref name="hook"/> in <paramref name="body"/>, best first.
    /// </summary>
    /// <param name="hook">The hook; its <see cref="HookDefinition.ContextFingerprint"/> is what is looked for.</param>
    /// <param name="body">The instructions the hook's index counts against, as they are now.</param>
    /// <param name="ct">Cancels the search between candidate positions.</param>
    /// <returns>The proposals, best first; empty when nothing matches well enough, or the hook has no usable fingerprint or no injection index.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    ImmutableArray<AnchorProposal> Propose(HookDefinition hook, AnchorBody body, CancellationToken ct = default);
}
