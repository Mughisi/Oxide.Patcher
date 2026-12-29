using Oxide.Patcher.App.ViewModels.Patching;

namespace Oxide.Patcher.App.Models.Patching;

/// <summary>
/// Where a patch run is.
/// </summary>
public enum PatchRunState
{
    /// <summary>
    /// No run yet.
    /// </summary>
    None,

    /// <summary>
    /// A run is in progress.
    /// </summary>
    Running,

    /// <summary>
    /// The last run finished and its results are current.
    /// </summary>
    Completed,

    /// <summary>
    /// The last run was cancelled, or the user chose not to replace a file; its rows are not shown. When it had written files before it stopped, <see cref="PatchRunViewModel.WrittenFiles"/> says which.
    /// </summary>
    Cancelled,

    /// <summary>
    /// The last run failed; <see cref="PatchRunViewModel.ErrorMessage"/> says why.
    /// </summary>
    Failed,

    /// <summary>
    /// The last run finished but the project has changed since; the results are still shown and are out of date.
    /// </summary>
    Stale
}
