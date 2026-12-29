using Oxide.Patcher.App.Editing;

namespace Oxide.Patcher.App.Models.Hooks;

/// <summary>
/// One layer file of the "Layer files" card.
/// </summary>
/// <param name="Number">Its place in the order the files are applied, from 1.</param>
/// <param name="FileName">The file name (<see cref="ProjectSession.LayerFileNames"/>).</param>
/// <param name="Summary">How many hooks the file has, and how many of them override an earlier file or are overridden by a later one.</param>
/// <param name="Path">The full path of the file; empty while the file has none.</param>
public sealed record LayerRow(int Number, string FileName, string Summary, string Path);
