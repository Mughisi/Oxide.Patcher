using System.Collections.Immutable;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Diagnostics;

namespace Oxide.Patcher.Patching.Models;

/// <summary>
/// What a patch run did.
/// </summary>
/// <param name="Hooks">One result per hook of the resolved project, manifest by manifest in resolved order.</param>
/// <param name="Diagnostics">Everything reported during the run, in report order.</param>
public sealed record PatchReport(ImmutableArray<HookResult> Hooks, ImmutableArray<Diagnostic> Diagnostics)
{
    /// <summary>
    /// One result per modifier, manifest by manifest; empty when modifiers were not applied (<see cref="PatchOptions.ApplyModifiers"/>).
    /// </summary>
    public ImmutableArray<ModifierResult> Modifiers { get; init; } = [];

    /// <summary>
    /// One result per new field, manifest by manifest.
    /// </summary>
    public ImmutableArray<FieldResult> Fields { get; init; } = [];

    /// <summary>
    /// Problems that belong to no single hook, modifier or field: a return a hook left in a finally block, an output that could not be
    /// written, an invalid output folder, a refused write.
    /// </summary>
    public int OtherProblems { get; init; }

    /// <summary>
    /// The files that hold new content after the run (patched assemblies and new <c>_Original</c> copies), in write order. Empty for a dry run.
    /// </summary>
    public ImmutableArray<string> WrittenFiles { get; init; } = [];

    /// <summary>
    /// The assemblies of the project whose current file may be a newer game build than the pristine copy the run started from, in the order they were loaded
    /// (each also has an <see cref="DiagnosticCodes.OriginalMayBeStale"/> warning). Decided after serialisation: a file that equals this run's output is the
    /// tool's own and is not listed.
    /// </summary>
    public ImmutableArray<StaleOriginal> StaleOriginals { get; init; } = [];

    /// <summary>
    /// True when nothing was written because of <see cref="StaleOriginals"/> that were not allowed (<see cref="PatchOptions.RefuseStaleOriginals"/>).
    /// </summary>
    public bool WriteRefused { get; init; }

    /// <summary>
    /// What ILVerify checked; null when it did not run: verification is off (<see cref="PatchOptions.Verify"/>), or the run ended before it (an invalid output
    /// folder, a patched assembly that could not be serialised).
    /// </summary>
    public VerificationSummary? Verification { get; init; }

    /// <summary>
    /// The number of hooks, modifiers and new fields that were skipped or failed, plus <see cref="OtherProblems"/>; <c>--strict</c> turns problems
    /// into a failing exit. Warnings that do not stop anything from being applied are not problems; see <see cref="Warnings"/>.
    /// </summary>
    public int Problems =>
        Hooks.Count(static h => h.Outcome != HookOutcome.Applied)
        + Modifiers.Count(static m => m.Outcome != HookOutcome.Applied)
        + Fields.Count(static f => f.Outcome != HookOutcome.Applied)
        + OtherProblems;

    /// <summary>
    /// The number of warning diagnostics, counted apart from <see cref="Problems"/>.
    /// </summary>
    public int Warnings => Diagnostics.Count(static d => d.Severity == Severity.Warning);
}
