using System.Collections.Immutable;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.Models;
using Oxide.Patcher.Verification.Models;

namespace Oxide.Patcher.App.Models.Services;

/// <summary>
/// What <see cref="IUpdateCheckService"/> found.
/// </summary>
/// <param name="Review">
/// The review of every hook. <see cref="ReviewReport.StaleOriginals"/> lists every assembly of the project, with or without hooks, whose <c>_Original</c> copy may
/// be of an old game build; none of them was checked, and none has a current file that references Oxide.Core. An assembly whose file is missing, unreadable, or
/// patched and of another build than its copy was not checked either: its hooks are <see cref="ReviewStatus.NotReviewed"/>.
/// <see cref="ReviewReport.Diagnostics"/> says why, and also has the errors found while verifying modifiers and new fields.
/// </param>
/// <param name="OtherItems">The modifiers and new fields that no longer match, without those of the assemblies that were not checked.</param>
/// <param name="Stamps">
/// The context fingerprint of every hook whose method still has the hook's stored hash, in the pristine copy where there is one (also a stale one).
/// </param>
public sealed record UpdateCheckResult(ReviewReport Review, ImmutableArray<FlaggedItem> OtherItems, ImmutableArray<(HookId Id, string Fingerprint)> Stamps);
