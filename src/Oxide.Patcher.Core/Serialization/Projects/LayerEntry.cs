using Oxide.Patcher.Models;

namespace Oxide.Patcher.Serialization.Projects;

/// <summary>
/// One layer entry of a <c>.opproj</c> file, exactly as written there.
/// </summary>
/// <param name="Path">The layer file path as written, relative to the project file (or absolute).</param>
/// <param name="Role">The role an older file stored in the entry; null when it has none. It is ignored and only written back with an entry that could not be loaded.</param>
/// <param name="ReadOnly">The read-only flag stored in the entry; null when the entry has none.</param>
/// <param name="Index">Position of the entry in the file's <c>layers</c> array; -1 when unknown.</param>
public sealed record LayerEntry(string Path, LayerRole? Role, bool? ReadOnly, int Index = -1);
