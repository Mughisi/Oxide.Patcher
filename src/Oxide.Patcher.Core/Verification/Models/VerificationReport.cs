using System.Collections.Immutable;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Verification.Review;

namespace Oxide.Patcher.Verification.Models;

/// <summary>
/// The outcome of <see cref="ProjectVerifier.VerifyAsync"/>.
/// </summary>
/// <param name="Flagged">Every hook, modifier and new field that no longer matches the input, manifest by manifest: hooks in resolved order, then modifiers, then fields.</param>
/// <param name="Diagnostics">
/// Everything else worth telling: informational changes that do not flag (a hook whose return type changed), hooks that will be skipped because
/// their base hook is flagged, assemblies that could not be verified and bodies that could not be read, plus the loader's own diagnostics.
/// </param>
public sealed record VerificationReport(ImmutableArray<FlaggedItem> Flagged, ImmutableArray<Diagnostic> Diagnostics)
{
    /// <summary>
    /// True when nothing was flagged.
    /// </summary>
    public bool IsClean => Flagged.IsDefaultOrEmpty;
}
