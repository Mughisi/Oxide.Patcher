using System.Collections.Immutable;
using Oxide.Patcher.Assemblies.Models;

namespace Oxide.Patcher.Patching.Models;

/// <summary>
/// How a patch run behaves.
/// </summary>
/// <param name="DryRun">True runs everything, including serialising the patched assemblies, and reports, but writes nothing (no output, no <c>_Original</c> copies).</param>
/// <param name="ApplyModifiers">False leaves the access modifiers of the project unapplied; no modifier results are reported then.</param>
/// <param name="Verify">
/// True verifies every hooked method with ILVerify against the unpatched method: one with new errors gets its original body back and its hooks fail
/// (<see cref="Oxide.Patcher.Diagnostics.DiagnosticCodes.VerifierRejectedMethod"/>); one that cannot be verified keeps its hooks with a warning. False is the default.
/// </param>
/// <param name="OutputSubdirectory">
/// A relative folder inside the output location that the patched assemblies are written to instead of over the originals; no <c>_Original</c>
/// copies are made then. Null writes in place.
/// </param>
/// <param name="RefuseStaleOriginals">
/// True writes nothing while the run has a <see cref="StaleOriginal"/> that is not in <see cref="AllowedStaleOriginals"/>
/// (<see cref="PatchReport.StaleOriginals"/>, <see cref="PatchReport.WriteRefused"/>). False (the default) only warns
/// (<see cref="Oxide.Patcher.Diagnostics.DiagnosticCodes.OriginalMayBeStale"/>) and writes. A dry run is never refused.
/// </param>
public sealed record PatchOptions(bool DryRun = false, bool ApplyModifiers = true, bool Verify = false, string? OutputSubdirectory = null, bool RefuseStaleOriginals = false)
{
    /// <summary>
    /// The files <see cref="RefuseStaleOriginals"/> lets the run replace: exactly these, compared by name and content. Normally the
    /// <see cref="PatchReport.StaleOriginals"/> of a refused run, after the user agreed to lose them.
    /// </summary>
    public ImmutableArray<StaleOriginal> AllowedStaleOriginals { get; init; } = [];
}
