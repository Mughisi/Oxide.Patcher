using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Models.Editing;

/// <summary>
/// Where a hook goes: its injection index and what that index counts.
/// </summary>
/// <param name="Index">The injection index.</param>
/// <param name="Base">What <paramref name="Index"/> counts.</param>
public readonly record struct NewHookPlace(int Index, IndexBase Base);
