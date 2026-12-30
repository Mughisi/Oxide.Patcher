using Mono.Cecil.Cil;

namespace Oxide.Patcher.Authoring.Importing;

/// <summary>
/// The outcome of putting the compiled code of a hook into a method.
/// </summary>
/// <param name="First">The first inserted instruction; null when there is a problem or the code does nothing.</param>
/// <param name="Problem">Why the code cannot go into the method, or null when it is in. With a problem the method is as it was.</param>
public sealed record ImportResult(Instruction? First, string? Problem);
