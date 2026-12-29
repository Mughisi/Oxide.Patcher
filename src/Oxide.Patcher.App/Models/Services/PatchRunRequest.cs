using System.Collections.Immutable;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.Models.Services;

/// <summary>
/// What <see cref="IPatchRunner"/> patches.
/// </summary>
/// <param name="Project">The merged project to apply.</param>
/// <param name="GameFolder">The folder of the game's managed assemblies; read, and written only when <paramref name="WriteMode"/> is <see cref="PatchWriteMode.InPlace"/>.</param>
/// <param name="OxideCorePath">
/// Where Oxide.Core is: the path of <c>Oxide.Core.dll</c> or of a folder that holds it. Null uses the game folder's own Oxide.Core
/// (at the path the project names, or <c>Oxide.Core.dll</c>). It is only ever read.
/// </param>
/// <param name="Verify">True verifies every hooked method with ILVerify and rolls back the ones that break.</param>
/// <param name="WriteMode">Whether the patched assemblies are written to the game folder. The default, <see cref="PatchWriteMode.DryRun"/>, writes nothing.</param>
public sealed record PatchRunRequest(ResolvedProject Project, string GameFolder, string? OxideCorePath, bool Verify, PatchWriteMode WriteMode = PatchWriteMode.DryRun)
{
    /// <summary>
    /// The files that may be a newer game build and that the user agreed to lose: the <see cref="PatchReport.StaleOriginals"/> of a refused run, as they were shown. An in-place run that finds
    /// any other one writes nothing (<see cref="PatchReport.WriteRefused"/>).
    /// </summary>
    public ImmutableArray<StaleOriginal> AllowedStaleOriginals { get; init; } = [];
}
