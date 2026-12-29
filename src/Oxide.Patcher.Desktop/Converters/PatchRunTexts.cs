using System.Globalization;
using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.ViewModels.Patching;
using Oxide.Patcher.Desktop.Commands;

namespace Oxide.Patcher.Desktop.Converters;

/// <summary>
/// The words of the patch run for the patch drawer and the status bar, as plain functions of the run's state and counts.
/// The summary of the drawer is the view-model's (<see cref="PatchRunViewModel.PanelSummary"/>).
/// </summary>
internal static class PatchRunTexts
{
    /// <summary>
    /// What the status bar says about the last run's effect on the disk: <c>Verify finished, nothing was written</c>, <c>Wrote N files</c>, <c>Cancelled after writing N files</c> or, when it took over from a patch that had written, <c>The previous patch wrote N files</c>; empty while
    /// there is no run to speak of, and when nothing was written by a patch or it failed (the drawer says what a failed one left).
    /// </summary>
    /// <param name="mode">How the run was started.</param>
    /// <param name="state">Where the run is.</param>
    /// <param name="wroteFiles">Whether it wrote the patched assemblies.</param>
    /// <param name="patchedFiles">How many patched assemblies it wrote.</param>
    /// <param name="earlierFiles">How many patched assemblies the patch this run took over from had written; said when the run itself wrote nothing.</param>
    /// <returns>The line, possibly empty.</returns>
    public static string StatusLine(PatchWriteMode mode, PatchRunState state, bool wroteFiles, int patchedFiles, int earlierFiles)
    {
        var finished = state is PatchRunState.Completed or PatchRunState.Stale;
        if (!wroteFiles && earlierFiles > 0 && (finished || state == PatchRunState.Cancelled))
        {
            return "The previous patch wrote " + Files(earlierFiles);
        }

        if (mode == PatchWriteMode.DryRun)
        {
            return finished ? "Verify finished, nothing was written" : string.Empty;
        }

        if (!wroteFiles || !(finished || state == PatchRunState.Cancelled))
        {
            return string.Empty;
        }

        return (finished ? "Wrote " : "Cancelled after writing ") + Files(patchedFiles);
    }

    private static string Files(int count) => count == 1 ? "1 file" : string.Create(CultureInfo.InvariantCulture, $"{count} files");

    /// <summary>
    /// What a tab of the drawer says while it has nothing to show.
    /// </summary>
    /// <param name="state">Where the run is.</param>
    /// <param name="tab">The tab: the log or the problems.</param>
    /// <returns>The text.</returns>
    public static string Empty(PatchRunState state, PatchDrawerTab tab) => state switch
    {
        PatchRunState.None => tab == PatchDrawerTab.Log ? "Nothing has run yet. Verify checks without writing, Patch writes the files." : "Nothing has run yet.",
        PatchRunState.Running => "Still running.",
        PatchRunState.Cancelled => "The run was cancelled: there are no results.",
        PatchRunState.Failed => "The run failed: there are no results.",
        _ => "No problems. Every hook was applied.",
    };
}
