using System.Collections.Immutable;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Verification.Review;

namespace Oxide.Patcher.Verification.Models;

/// <summary>
/// The result of <see cref="GameUpdateReview.ReviewAsync"/>.
/// </summary>
/// <param name="Hooks">One review per hook of the project, in manifest order and resolved hook order.</param>
/// <param name="StaleOriginals">
/// The assemblies whose <c>X_Original.dll</c> differs from an <c>X.dll</c> without Oxide calls, sorted: the caller replaces each pristine copy with the new
/// <c>X.dll</c> (or deletes it) before patching, otherwise the patch engine keeps starting from the old build.
/// </param>
/// <param name="Diagnostics">What the review reported, in report order.</param>
public sealed record ReviewReport(ImmutableArray<HookReview> Hooks, ImmutableArray<string> StaleOriginals, ImmutableArray<Diagnostic> Diagnostics);
