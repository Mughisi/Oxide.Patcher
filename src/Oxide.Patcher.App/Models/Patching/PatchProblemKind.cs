namespace Oxide.Patcher.App.Models.Patching;

/// <summary>
/// What a row of the Problems tab is about; the rows come in the order of these values.
/// </summary>
public enum PatchProblemKind
{
    /// <summary>
    /// A hook that failed, and that is at fault as far as the run can tell.
    /// </summary>
    AtFault,

    /// <summary>
    /// A hook that was not applied because another one failed.
    /// </summary>
    BecauseOfAnother,

    /// <summary>
    /// A hook the run skipped.
    /// </summary>
    Skipped,

    /// <summary>
    /// A warning or an error that no row of a hook says already.
    /// </summary>
    Other,
}
