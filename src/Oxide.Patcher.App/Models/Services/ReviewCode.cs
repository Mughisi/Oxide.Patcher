using System.Collections.Immutable;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Services;

namespace Oxide.Patcher.App.Models.Services;

/// <summary>
/// The code of a hooked method as <see cref="IReviewCodeService"/> read it from the old and the new build.
/// </summary>
/// <param name="Lines">
/// The two versions compared. When the new build has no such method, the old code with every line removed; empty when there is no code to show.
/// </param>
/// <param name="ProposedLine">The line of the new code the proposed index is on, counted from 1; null without an index or when it has no line.</param>
/// <param name="Note">
/// What the lines do not say: that the new or the old code is missing, or that the proposed index is inside its statement; null when there is
/// nothing to say.
/// </param>
public sealed record ReviewCode(ImmutableArray<DiffLine> Lines, int? ProposedLine, string? Note);
