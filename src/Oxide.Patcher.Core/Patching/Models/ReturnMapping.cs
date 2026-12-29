namespace Oxide.Patcher.Patching.Models;

/// <summary>
/// The mapping after <c>=&gt;</c>.
/// </summary>
/// <param name="Kind">The kind of target.</param>
/// <param name="Index">The variable or parameter index; 0 for <see cref="ReturnTargetKind.Return"/>.</param>
public sealed record ReturnMapping(ReturnTargetKind Kind, int Index);
