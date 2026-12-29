namespace Oxide.Patcher.Desktop.Commands;

/// <summary>
/// The tabs of the patch drawer.
/// </summary>
internal enum PatchDrawerTab
{
    /// <summary>
    /// The patch log of the last run, as text.
    /// </summary>
    Log,

    /// <summary>
    /// What went wrong in the last run, one row a problem.
    /// </summary>
    Problems,

    /// <summary>
    /// What ILVerify found in the last run.
    /// </summary>
    Verifier,
}
