using Oxide.Patcher.Models;

namespace Oxide.Patcher.Patching.Models;

/// <summary>
/// An earlier hook of the method and whether the code shown has it.
/// </summary>
/// <param name="Id">The hook.</param>
/// <param name="Outcome">Only an applied hook is in the rows and the image.</param>
/// <param name="Reason">Why it was skipped or failed; null when it was applied.</param>
public sealed record PreviewedHook(HookId Id, HookOutcome Outcome, string? Reason);
