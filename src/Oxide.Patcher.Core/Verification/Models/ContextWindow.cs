using System.Collections.Immutable;

namespace Oxide.Patcher.Verification.Models;

/// <summary>
/// A parsed context fingerprint.
/// </summary>
/// <param name="Before">The tokens before the anchor, nearest first.</param>
/// <param name="Anchor">The anchor tokens, in body order.</param>
/// <param name="After">The tokens after the anchor, nearest first.</param>
internal sealed record ContextWindow(ImmutableArray<string> Before, ImmutableArray<string> Anchor, ImmutableArray<string> After);
