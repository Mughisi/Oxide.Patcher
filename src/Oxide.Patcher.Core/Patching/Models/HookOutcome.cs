namespace Oxide.Patcher.Patching.Models;

/// <summary>
/// What happened to one hook in a patch run.
/// </summary>
public enum HookOutcome
{
    /// <summary>
    /// The hook was applied to its method.
    /// </summary>
    Applied,

    /// <summary>
    /// The hook was deliberately not applied, for example because a clone replaces it.
    /// </summary>
    Skipped,

    /// <summary>
    /// The hook could not be applied; the result carries the reason.
    /// </summary>
    Failed
}
