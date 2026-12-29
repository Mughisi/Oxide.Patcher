namespace Oxide.Patcher.App.Models.Services;

/// <summary>
/// Where a patch run puts its result.
/// </summary>
public enum PatchWriteMode
{
    /// <summary>
    /// Patches and reports, but writes nothing: not the patched assemblies, not the <c>_Original</c> copies. The default.
    /// </summary>
    DryRun = 0,

    /// <summary>
    /// Writes the patched assemblies over the originals in the game folder, after saving a pristine <c>_Original</c> copy of each (the engine
    /// writes every file atomically and takes back a partly written run).
    /// </summary>
    InPlace = 1,
}
