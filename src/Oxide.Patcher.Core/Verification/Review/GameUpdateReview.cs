using System.Collections.Immutable;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Verification.Il;
using Oxide.Patcher.Verification.Models;

namespace Oxide.Patcher.Verification.Review;

/// <summary>
/// The game update review: for every hook of a project, says whether its injection point is still where it was, where it moved, or why that cannot be told,
/// with ranked proposals (<see cref="IReanchorer"/>) and, for a removed method, candidates (<see cref="ICandidateFinder"/>).
/// It never changes the project or the files; a caller records each decision.
/// </summary>
/// <remarks>
/// <para>
/// <b>Index space.</b> The hooks of a method are reviewed in resolved order on one weaver of the new body: each is re-anchored against the body as the
/// hooks before it changed it (an <see cref="IndexBase.Original"/> index counts the new body as read), then applied at its outcome.
/// The weaver is never written into the method, so the hash taken first stays valid.
/// </para>
/// <para>
/// <b>Stale pristine copy (OXP2202).</b> An assembly whose <c>X_Original.dll</c> may be stale is refused by default. With
/// <see cref="StaleOriginalPolicy.CompareWithCurrentAssembly"/> hooks are reviewed against <c>X.dll</c> and <c>X_Original.dll</c> is read as the old build.
/// The caller refreshes the pristine copy before the next patch.
/// </para>
/// <para>
/// <b>Clones.</b> A clone is reviewed after its base, and is <see cref="ReviewStatus.BaseUnresolved"/> when the base has no confident position. Other hooks
/// counted after an unresolved hook of their method are at best <see cref="ReviewStatus.LowConfidence"/>.
/// </para>
/// <para>
/// <b>Whole methods.</b> C# code that replaces a whole method has no place in it to look for. When the method changed it is <see cref="ReviewStatus.LowConfidence"/> without
/// proposals: a person decides whether the code has to follow the change.
/// </para>
/// <para>
/// <b>Locals.</b> C# code that uses locals of a method that changed is at best <see cref="ReviewStatus.LowConfidence"/>, with its proposals: the context finds the place of the
/// code, but not whether the number of a local still stands for the same variable.
/// </para>
/// <para>A hook kind without an injection index is <see cref="ReviewStatus.NotApplicable"/>.</para>
/// </remarks>
public sealed class GameUpdateReview
{
    /// <summary>
    /// The <see cref="PatchProgress.Stage"/> of the progress the review reports; one step per manifest.
    /// </summary>
    public const string ReviewStage = "Review";

    private readonly IReadOnlyList<IHookApplier> _appliers;
    private readonly IReanchorer _reanchorer;
    private readonly ICandidateFinder _candidates;

    /// <summary>
    /// Creates a review that does not replay C# hooks, with the other appliers, a <see cref="Reanchorer"/> and a <see cref="CandidateFinder"/>.
    /// </summary>
    public GameUpdateReview()
        : this(ReplayServices.DefaultAppliers(), new Reanchorer(), new CandidateFinder())
    {
    }

    /// <summary>
    /// Creates a review.
    /// </summary>
    /// <param name="appliers">The appliers used to replay hooks (one per hook kind, as the engine has).</param>
    /// <param name="reanchorer">Proposes positions from a stored context.</param>
    /// <param name="candidates">Proposes methods for a hook whose method is gone.</param>
    public GameUpdateReview(IReadOnlyList<IHookApplier> appliers, IReanchorer reanchorer, ICandidateFinder candidates)
    {
        ArgumentNullException.ThrowIfNull(appliers);
        ArgumentNullException.ThrowIfNull(reanchorer);
        ArgumentNullException.ThrowIfNull(candidates);

        _appliers = appliers;
        _reanchorer = reanchorer;
        _candidates = candidates;
    }

    /// <summary>
    /// Reviews every hook of <paramref name="project"/> against the assemblies of <paramref name="input"/>.
    /// </summary>
    /// <param name="project">The merged project.</param>
    /// <param name="input">The game's managed folder after the update; only read.</param>
    /// <param name="options">The options.</param>
    /// <param name="progress">Receives one <see cref="PatchProgress"/> per manifest, or null.</param>
    /// <param name="ct">Cancels the review between methods.</param>
    /// <returns>One review per hook and the diagnostics; expected problems are results, never exceptions.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="ReviewOptions.AcceptThreshold"/> is below <c>1 - </c><see cref="AnchorScoring.MinimumMargin"/> (0.9), above 1, or not a number: below 0.9 a
    /// look-alike that stamping allowed next to the anchor could be accepted as the hook's new place.
    /// </exception>
    public Task<ReviewReport> ReviewAsync(ResolvedProject project, IAssemblySource input, ReviewOptions options, IProgress<PatchProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(options);

        var lowest = 1 - AnchorScoring.MinimumMargin;
        if (!(options.AcceptThreshold >= lowest - AnchorScoring.TieTolerance && options.AcceptThreshold <= 1))
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.AcceptThreshold,
                $"ReviewOptions.AcceptThreshold must be between {lowest.ToString(System.Globalization.CultureInfo.InvariantCulture)} (1 - the look-alike margin) and 1: "
                + "a lower threshold could accept a look-alike of the anchor that the fingerprint stamping allowed.");
        }

        return Task.Run(() => new Run(this, project, input, options, ct).Execute(progress), ct);
    }

    private static bool IsResolved(ReviewStatus status) => status is ReviewStatus.Unchanged or ReviewStatus.Confirmed or ReviewStatus.Moved;

    /// <summary>
    /// One review: its loaders, diagnostics and results.
    /// </summary>
    private sealed class Run
    {
        private readonly GameUpdateReview _owner;
        private readonly ResolvedProject _project;
        private readonly ReviewOptions _options;
        private readonly CancellationToken _ct;
        private readonly DiagnosticList _diagnostics = new();
        private readonly AssemblyLoader _loader;
        private readonly Lazy<AssemblyLoader> _currentLoader;
        private readonly ReplayServices _services;
        private readonly Lazy<ReplayServices> _currentServices;
        private readonly SortedSet<string> _stale = new(StringComparer.Ordinal);
        private readonly List<HookReview> _reviews = [];

        public Run(GameUpdateReview owner, ResolvedProject project, IAssemblySource input, ReviewOptions options, CancellationToken ct)
        {
            _owner = owner;
            _project = project;
            _options = options;
            _ct = ct;
            _loader = new AssemblyLoader(input, _diagnostics);
            _currentLoader = new Lazy<AssemblyLoader>(() => new AssemblyLoader(new WithoutOriginals(input), _diagnostics));
            var appliers = HookApplierRegistry.Create(owner._appliers);
            _services = ReplayServices.Create(appliers, project, input, _loader, _diagnostics);

            // In compare mode the new build is replayed with services over the current assemblies, so an applier resolving another assembly through
            // HookApplyContext.Loader sees the new build, not the pristine copies.
            _currentServices = new Lazy<ReplayServices>(() => ReplayServices.Create(appliers, project, new WithoutOriginals(input), _currentLoader.Value, new DiagnosticList()));
        }

        public ReviewReport Execute(IProgress<PatchProgress>? progress)
        {
            for (var i = 0; i < _project.Manifests.Length; i++)
            {
                _ct.ThrowIfCancellationRequested();

                ReviewManifest(_project.Manifests[i]);
                progress?.Report(new PatchProgress(ReviewStage, i + 1, _project.Manifests.Length));
            }

            return new ReviewReport([.. _reviews], [.. _stale], [.. _diagnostics.Items]);
        }

        private void ReviewManifest(ResolvedManifest manifest)
        {
            if (manifest.Hooks.IsDefaultOrEmpty)
            {
                return;
            }

            var name = manifest.AssemblyName;
            var reported = _diagnostics.Items.Count;
            var assembly = _loader.LoadOriginal(name, null);
            if (assembly is null)
            {
                NotReviewedAll(manifest, $"'{name}' could not be loaded (see the diagnostics)");

                return;
            }

            AssemblyDefinition? old = null;
            if (_diagnostics.Items.Skip(reported).Any(d => d.Code == DiagnosticCodes.OriginalMayBeStale))
            {
                _stale.Add(name);
                if (_options.StaleOriginal == StaleOriginalPolicy.Refuse)
                {
                    Report(DiagnosticCodes.ReviewRefusedStaleOriginal, Severity.Error, name,
                        $"'{name}' was not reviewed: it differs from its pristine copy, which may be from the old game build, so every hook would be compared with the old build. Confirm '{name}' is the new build (review with CompareWithCurrentAssembly) or replace the pristine copy with it, then review again.");
                    NotReviewedAll(manifest, "its assembly's pristine copy may be stale (OXP5001)");

                    return;
                }

                old = assembly;
                assembly = _currentLoader.Value.LoadOriginal(name, null);
                if (assembly is null)
                {
                    NotReviewedAll(manifest, $"'{name}' itself could not be loaded (see the diagnostics)");

                    return;
                }

                Report(DiagnosticCodes.ReviewedAgainstCurrentAssembly, Severity.Warning, name,
                    $"'{name}' was reviewed as the new build, with its pristine copy as the old build. Replace the pristine copy with '{name}' before patching, or the engine keeps starting from the old build.");
            }

            ReviewAssembly(manifest, assembly, old);
        }

        private void ReviewAssembly(ResolvedManifest manifest, AssemblyDefinition assembly, AssemblyDefinition? old)
        {
            var hooks = manifest.Hooks;
            var results = new HookReview?[hooks.Length];
            var missing = new Dictionary<int, string>();
            List<MethodGroup> groups;
            AssemblyIndex? oldIndex;
            try
            {
                groups = MethodGroup.Of(hooks, new AssemblyIndex(assembly), missing);
                oldIndex = old is null ? null : new AssemblyIndex(old);
            }
#pragma warning disable CA1031 // An assembly whose type table cannot be read is not reviewed; the others go on.
            catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
            {
                NotReviewedAll(manifest, $"the types of '{manifest.AssemblyName}' could not be read: {ex.GetType().Name}: {ex.Message}");

                return;
            }

            (old is null ? _services : _currentServices.Value).AddFields(manifest, assembly);
            if (old is not null)
            {
                _services.AddFields(manifest, old);
            }

            var statusByName = new Dictionary<string, ReviewStatus>(StringComparer.Ordinal);
            foreach (var group in groups)
            {
                _ct.ThrowIfCancellationRequested();

                ReviewMethod(assembly, group, old, oldIndex, manifest, results, statusByName);
            }

            foreach (var (position, reason) in missing)
            {
                var hook = hooks[position].Hook;
                var candidates = Candidates(hook, assembly);
                results[position] = Review(hook, ReviewStatus.MethodMissing, $"The method is gone ({reason}); {candidates.Length} candidate(s).", [], candidates, null, null);
            }

            _reviews.AddRange(results!);
        }

        private void ReviewMethod(AssemblyDefinition assembly, MethodGroup group, AssemblyDefinition? old, AssemblyIndex? oldIndex, ResolvedManifest manifest,
            HookReview?[] results, Dictionary<string, ReviewStatus> statusByName)
        {
            var hooks = manifest.Hooks;
            var replay = MethodReplay.Begin(assembly, manifest.Fields, group.Method, old is null ? _services : _currentServices.Value, out var problem);
            if (replay is null)
            {
                foreach (var position in group.Positions)
                {
                    var hook = hooks[position].Hook;
                    Report(DiagnosticCodes.HookNotReviewable, Severity.Warning, hook.AssemblyName, $"Hook '{hook.Name}' was not reviewed: {problem}.", hook.Id);
                    results[position] = Review(hook, ReviewStatus.NotReviewed, $"Not reviewed: {problem}.", [], [], null, null);
                    statusByName[hook.Name] = ReviewStatus.NotReviewed;
                }

                return;
            }

            var oldReplay = OldReplay(old, oldIndex, group, manifest);
            var unresolved = new List<(string Name, int Index)>();
            foreach (var position in group.Positions)
            {
                var hook = hooks[position].Hook;
                results[position] = ReviewHook(hook, replay, oldReplay, unresolved, statusByName);
                statusByName[hook.Name] = results[position]!.Status;
            }
        }

        private MethodReplay? OldReplay(AssemblyDefinition? old, AssemblyIndex? oldIndex, MethodGroup group, ResolvedManifest manifest)
        {
            if (old is null || oldIndex is null)
            {
                return null;
            }

            var first = manifest.Hooks[group.Positions[0]].Hook;
            try
            {
                return oldIndex.FindMethod(first.TypeName, first.Signature) is { } method ? MethodReplay.Begin(old, manifest.Fields, method, _services, out _) : null;
            }
#pragma warning disable CA1031 // Without the old method, hooks without a fingerprint simply get none.
            catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
            {
                return null;
            }
        }

        private HookReview ReviewHook(HookDefinition hook, MethodReplay replay, MethodReplay? oldReplay, List<(string Name, int Index)> unresolved,
            Dictionary<string, ReviewStatus> statusByName)
        {
            if (!HookAnchors.TryGet(hook, out var stored, out var indexBase, out var anchorLength))
            {
                replay.Apply(hook);
                oldReplay?.Apply(hook);

                return Review(hook, ReviewStatus.NotApplicable, $"A {hook.GetType().Name} has no injection index to re-anchor.", [], [], replay.Hash, null);
            }

            var fingerprint = StoredFingerprint(hook) ?? OldFingerprint(hook, oldReplay, stored, indexBase, anchorLength);
            oldReplay?.Apply(hook);

            var body = replay.BodyFor(indexBase);
            ImmutableArray<AnchorProposal> proposals = [];
            ReviewStatus status;
            string reason;
            int? applyAt;
            if (string.Equals(hook.MsilHash, replay.Hash, StringComparison.Ordinal) && !hook.Flagged)
            {
                (status, reason, applyAt) = replay.Misfit(hook) is { } misfit
                    ? (ReviewStatus.CannotApply, $"The method body has the stored hash, but the hook is outside it at index {stored}: {misfit} A person picks the new index.", (int?)null)
                    : (ReviewStatus.Unchanged, "The method body still has the stored hash.", stored);
            }
            else if (HookAnchors.ReplacesMethod(hook))
            {
                applyAt = stored;
                if (string.Equals(hook.MsilHash, replay.Hash, StringComparison.Ordinal))
                {
                    (status, reason) = (ReviewStatus.Confirmed, "The hook is flagged, but the method this code replaces still has the stored hash.");
                    proposals = [new AnchorProposal(stored, 1, "the code replaces the whole method, which is unchanged", 1)];
                }
                else
                {
                    (status, reason) = (ReviewStatus.LowConfidence,
                        "The method this code replaces was changed, and patching drops that change. A person compares the two and then keeps the hook or changes its code.");
                }
            }
            else if (fingerprint is null)
            {
                var why = string.Equals(hook.MsilHash, replay.Hash, StringComparison.Ordinal)
                    ? "The hook is flagged and has no context fingerprint to look for, although the method body has the stored hash; a person keeps the index or picks another."
                    : "The method body changed and the hook has no context fingerprint to look for; a person picks the new index.";
                (status, reason, applyAt) = (ReviewStatus.NoFingerprint, why, null);
            }
            else
            {
                proposals = _owner._reanchorer.Propose(hook with { ContextFingerprint = fingerprint }, body, _ct);
                (status, reason) = AnchorClassifier.Classify(proposals, stored, _options.AcceptThreshold);
                applyAt = proposals.IsDefaultOrEmpty ? null : proposals[0].InjectionIndex;
            }

            // The context finds the place, not the variables: another one can have the number of a local, and its type.
            if (hook is CSharpHook csharp && HookAnchors.ReadsLocals(hook) && !string.Equals(hook.MsilHash, replay.Hash, StringComparison.Ordinal))
            {
                var isOne = csharp.Locals.Length == 1;
                status = status is ReviewStatus.Confirmed or ReviewStatus.Moved ? ReviewStatus.LowConfidence : status;
                reason = $"The code reads {HookAnchors.LocalsOf(csharp)}. The method changed; check that {(isOne ? "it is still the same variable" : "they are still the same variables")}. " + reason;
            }

            if (hook.BaseHookName is { } baseName && statusByName.TryGetValue(baseName, out var baseStatus) && !IsResolved(baseStatus))
            {
                (status, reason) = (ReviewStatus.BaseUnresolved, $"Its base hook '{baseName}' is {baseStatus}: review the base first. " + reason);
            }
            // Approximate: the index of an unresolved hook and this hook's index are compared as if they counted the same body, but each counts the woven
            // body at its own turn of the replay, so this only catches the plain cases.
            else if (status is ReviewStatus.Confirmed or ReviewStatus.Moved && indexBase == IndexBase.Modified && !HookAnchors.ReplacesMethod(hook) &&
                unresolved.Where(u => u.Index <= (applyAt ?? stored)).Select(u => u.Name).ToList() is { Count: > 0 } before)
            {
                (status, reason) = (ReviewStatus.LowConfidence, $"Counted after the unresolved earlier hook(s) {string.Join(", ", before.Select(n => $"'{n}'"))} of the method. " + reason);
            }

            string? newFingerprint = null;
            if (applyAt is { } at && status != ReviewStatus.Unchanged && !HookAnchors.ReplacesMethod(hook))
            {
                newFingerprint = ContextFingerprint.ComputeDistinct(body, at, anchorLength);
            }

            // Before the hook is applied: each index is tried in the body the hook would be applied to.
            ImmutableArray<IndexMisfit> misfits = status == ReviewStatus.Unchanged ? [] : Misfits(hook, replay, [stored, .. proposals.Select(static p => p.InjectionIndex)]);

            var notApplied = true;
            if (applyAt is { } index)
            {
                var problem = replay.Apply(HookAnchors.WithIndex(hook, index));
                notApplied = problem is not null;
                if (notApplied)
                {
                    reason += $" The hook did not apply when it was tried: {problem}";
                }
            }
            else
            {
                replay.LeaveOut();
            }

            if (notApplied || !IsResolved(status))
            {
                unresolved.Add((hook.Name, HookAnchors.ReplacesMethod(hook) ? 0 : applyAt ?? stored));
            }

            return Review(hook, status, reason, proposals, [], replay.Hash, newFingerprint) with { Misfits = misfits };
        }

        private static ImmutableArray<IndexMisfit> Misfits(HookDefinition hook, MethodReplay replay, ImmutableArray<int> indexes)
        {
            var misfits = ImmutableArray.CreateBuilder<IndexMisfit>();
            foreach (var index in indexes.Distinct())
            {
                if (replay.Misfit(HookAnchors.WithIndex(hook, index)) is { } problem)
                {
                    misfits.Add(new IndexMisfit(index, problem));
                }
            }

            return misfits.ToImmutable();
        }

        private string? StoredFingerprint(HookDefinition hook)
        {
            if (hook.ContextFingerprint is null)
            {
                return null;
            }

            if (ContextFingerprint.IsReadable(hook.ContextFingerprint))
            {
                return hook.ContextFingerprint;
            }

            Report(DiagnosticCodes.InvalidContextFingerprint, Severity.Warning, hook.AssemblyName, $"Hook '{hook.Name}' has a context fingerprint this version cannot read; it is treated as missing.", hook.Id);

            return null;
        }

        /// <summary>
        /// The fingerprint of a hook in the old build, when the old body is the one the hook was made for (its stored hash).
        /// </summary>
        private static string? OldFingerprint(HookDefinition hook, MethodReplay? oldReplay, int stored, IndexBase indexBase, int anchorLength)
        {
            if (oldReplay is null || !string.Equals(hook.MsilHash, oldReplay.Hash, StringComparison.Ordinal))
            {
                return null;
            }

            var body = oldReplay.BodyFor(indexBase);

            return stored >= 0 && stored < HookAnchors.IndexLimit(hook, body.Instructions.Count) ? ContextFingerprint.ComputeDistinct(body, stored, anchorLength) : null;
        }

        private ImmutableArray<MethodCandidate> Candidates(HookDefinition hook, AssemblyDefinition assembly)
        {
            try
            {
                return _owner._candidates.Find(hook, assembly);
            }
#pragma warning disable CA1031 // A failing search gives no candidates; the hook is still reported missing.
            catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
#pragma warning restore CA1031
            {
                Report(DiagnosticCodes.HookNotReviewable, Severity.Warning, hook.AssemblyName, $"Candidates for hook '{hook.Name}' could not be searched: {ex.GetType().Name}: {ex.Message}", hook.Id);

                return [];
            }
        }

        private void NotReviewedAll(ResolvedManifest manifest, string reason)
        {
            foreach (var hook in manifest.Hooks.Select(h => h.Hook))
            {
                _reviews.Add(Review(hook, ReviewStatus.NotReviewed, $"Not reviewed: {reason}.", [], [], null, null));
            }
        }

        private static HookReview Review(HookDefinition hook, ReviewStatus status, string reason, ImmutableArray<AnchorProposal> proposals, ImmutableArray<MethodCandidate> candidates,
            string? currentHash, string? fingerprint) =>
            new(hook.Id, hook.Name, hook.AssemblyName, status, reason, HookAnchors.TryGet(hook, out var index, out _, out _) ? index : null,
                proposals.IsDefault ? [] : proposals, candidates.IsDefault ? [] : candidates, currentHash, fingerprint);

        private void Report(string code, Severity severity, string assembly, string message, HookId? hook = null) =>
            _diagnostics.Report(new Diagnostic(code, severity, message, hook, assembly));
    }
}
