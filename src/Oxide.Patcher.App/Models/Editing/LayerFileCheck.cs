using System.Collections.Immutable;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Models.Editing;

/// <summary>
/// What <see cref="ProjectSession.ReadLayerFileAsync"/> found. With a <paramref name="Layer"/> the file can be added. With neither a layer nor a problem there is no file yet: a
/// new layer file can be made at <paramref name="StoredPath"/>. With a problem it cannot be used.
/// </summary>
/// <param name="Layer">The layer the file holds; null when there is no file or it cannot be used.</param>
/// <param name="StoredPath">The path to give <see cref="LayerStack.Add"/>: relative to the project file when the file is on the same drive; null with a problem.</param>
/// <param name="IsOldFormat">True when the file is in the legacy format, which saving the project rewrites in the new one (the previous file is kept once as <c>.bak</c>).</param>
/// <param name="Problem">Why the file cannot be used, in one line; null when it can.</param>
public sealed record LayerFileCheck(Layer? Layer, string? StoredPath, bool IsOldFormat, string? Problem)
{
    /// <summary>
    /// What the file holds that could not be read, one line each: a save of the project takes it out of the file, and is asked about first. Empty when all was read.
    /// </summary>
    public ImmutableArray<string> Skipped { get; init; } = [];
}
