using System.Collections.Immutable;
using Oxide.Patcher.Assemblies.Models;

namespace Oxide.Patcher.Patching.Models;

/// <summary>
/// What the hook the preview stops in front of would do.
/// </summary>
/// <param name="Outcome">What the engine says when it applies the hook after the earlier ones.</param>
/// <param name="Reason">Why it was skipped or failed; null when it was applied.</param>
/// <param name="Inserted">
/// The instructions it inserts, in order; empty when it was not applied. Their indexes, and those their branches name, count the body with this hook in it, not the
/// rows of the preview.
/// </param>
public sealed record PreviewedOwnHook(HookOutcome Outcome, string? Reason, ImmutableArray<ListedInstruction> Inserted)
{
    /// <summary>
    /// For each of <see cref="Inserted"/>, what <see cref="PreviewRequest.DescribeOperand"/> says of its operand; empty when it was not asked for.
    /// </summary>
    public ImmutableArray<string?> ShortOperands { get; init; } = [];
}
