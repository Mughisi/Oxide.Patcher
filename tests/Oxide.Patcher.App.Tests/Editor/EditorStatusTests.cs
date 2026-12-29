using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

public sealed class EditorStatusTests
{
    [Theory]
    [InlineData(PatchRunState.Running, true, 0, 0, 0, 0, "Verify running…", StatusTone.Neutral)]
    [InlineData(PatchRunState.Running, false, 0, 0, 0, 4, "Patch running…", StatusTone.Neutral)]
    [InlineData(PatchRunState.None, false, 0, 0, 0, 0, "Not checked yet", StatusTone.Neutral)]
    [InlineData(PatchRunState.None, false, 0, 0, 0, 4, "4 hooks need review", StatusTone.Warning)]
    [InlineData(PatchRunState.None, false, 0, 0, 0, 1, "1 hook needs review", StatusTone.Warning)]
    [InlineData(PatchRunState.Completed, true, 2, 0, 2, 4, "2 failed · 4 hooks need review", StatusTone.Danger)]
    [InlineData(PatchRunState.Completed, true, 3, 5, 8, 0, "3 failed", StatusTone.Danger)]
    [InlineData(PatchRunState.Completed, true, 0, 0, 0, 1, "1 hook needs review", StatusTone.Warning)]
    [InlineData(PatchRunState.Completed, true, 0, 7, 7, 0, "7 skipped", StatusTone.Warning)]
    [InlineData(PatchRunState.Completed, true, 0, 0, 0, 0, "All hooks match", StatusTone.Success)]
    [InlineData(PatchRunState.Completed, false, 0, 0, 0, 0, "All hooks match", StatusTone.Success)]
    [InlineData(PatchRunState.Stale, true, 0, 0, 0, 0, "All hooks match (before your last edit)", StatusTone.Success)]
    [InlineData(PatchRunState.Stale, true, 2, 0, 2, 0, "2 failed (before your last edit)", StatusTone.Danger)]
    [InlineData(PatchRunState.Failed, false, 0, 0, 0, 4, "Patch failed", StatusTone.Danger)]
    [InlineData(PatchRunState.Failed, true, 0, 0, 0, 0, "Verify failed", StatusTone.Danger)]
    [InlineData(PatchRunState.Cancelled, true, 0, 0, 0, 4, "Cancelled", StatusTone.Neutral)]
    [InlineData(PatchRunState.Completed, true, 0, 0, 1, 0, "1 problem", StatusTone.Warning)]
    [InlineData(PatchRunState.Completed, true, 0, 0, 3, 0, "3 problems", StatusTone.Warning)]
    public void The_status_says_what_the_last_run_and_the_flags_amount_to(PatchRunState state, bool isVerify, int failed, int skipped, int problems, int flagged, string text, StatusTone tone)
    {
        var rows = Rows(HookOutcome.Failed, failed).Concat(Rows(HookOutcome.Skipped, skipped)).ToArray();

        var status = EditorStatus.Of(state, isVerify, rows, problems, flagged);

        Assert.Equal((text, tone), (status.Text, status.Tone));
    }

    [Theory]
    [InlineData(PatchRunState.None, 0, 3, true)]
    [InlineData(PatchRunState.None, 0, 0, false)]
    [InlineData(PatchRunState.Completed, 0, 2, true)]
    [InlineData(PatchRunState.Stale, 0, 2, true)]
    [InlineData(PatchRunState.Completed, 1, 2, false)]
    [InlineData(PatchRunState.Completed, 0, 0, false)]
    [InlineData(PatchRunState.Running, 0, 2, false)]
    [InlineData(PatchRunState.Failed, 0, 2, false)]
    [InlineData(PatchRunState.Cancelled, 0, 2, false)]
    public void A_status_that_only_counts_hooks_to_review_opens_the_review(PatchRunState state, int failed, int flagged, bool opens)
    {
        var rows = Rows(HookOutcome.Failed, failed).ToArray();

        Assert.Equal(opens, EditorStatus.Of(state, isVerify: true, rows, failed, flagged).OpensReview);
    }

    private static IEnumerable<PatchRunHookRow> Rows(HookOutcome outcome, int count) =>
        Enumerable.Range(0, count).Select(i => new PatchRunHookRow(new HookId($"{outcome}{i}"), $"{outcome}{i}", string.Empty, "why", outcome, null));

    [Fact]
    public Task The_shell_publishes_the_status_the_counts_and_Oxide_Core_as_the_project_and_the_run_change() =>
        UiThread.RunAsync(async () =>
        {
            using var rig = await NavigationRig.CreateAsync();
            var editor = rig.Editor;
            var changes = new List<string?>();
            editor.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
            Assert.Equal(new EditorStatus("Not checked yet", StatusTone.Neutral), editor.Status);
            Assert.Equal("Code · 2 hooks · 0 modifiers · 0 fields", editor.ProjectCounts);
            Assert.Equal("Oxide.Core found", editor.OxideCoreText);

            Assert.True(editor.ApplyEdit("flag", project => Oxide.Patcher.App.Editing.HookEdits.UpdateSimple(project, NavigationRig.HealHook.Id, hook => hook with { Flagged = true })));
            Assert.Equal(new EditorStatus("1 hook needs review", StatusTone.Warning, OpensReview: true), editor.Status);
            Assert.Contains(nameof(EditorViewModel.Status), changes);

            changes.Clear();
            Assert.True(editor.ApplyEdit(
                "name and folder",
                project => project with { Name = "Renamed", TargetDirectory = rig.Temp.Combine("no-such-folder") }));
            Assert.Equal("Renamed · 2 hooks · 0 modifiers · 0 fields", editor.ProjectCounts);
            Assert.Equal("Oxide.Core not found", editor.OxideCoreText);
            Assert.Contains(nameof(EditorViewModel.ProjectCounts), changes);
            Assert.Contains(nameof(EditorViewModel.OxideCoreText), changes);

            rig.Session.Undo();
            rig.Session.Undo();
            Assert.Equal(new EditorStatus("Not checked yet", StatusTone.Neutral), editor.Status);

            // A run: what it is doing while it goes, what came of it when it ends, and that the results are old after an edit.
            var held = new TaskCompletionSource<PatchRunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Runner.OnRun = (_, _, _) => held.Task;
            changes.Clear();
            var run = editor.PatchRun.VerifyCommand.ExecuteAsync(null);
            Assert.Equal(new EditorStatus("Verify running…", StatusTone.Neutral), editor.Status);
            Assert.Contains(nameof(EditorViewModel.Status), changes);

            held.SetResult(new PatchRunResult(new PatchReport([], []), TimeSpan.FromSeconds(1)));
            await run;
            Assert.Equal(new EditorStatus("All hooks match", StatusTone.Success), editor.Status);

            Assert.True(editor.ApplyEdit("index", Oxide.Patcher.App.Support.EditorCorpus.SetIndex(NavigationRig.HealHook.Id, 2)));
            Assert.Equal(new EditorStatus("All hooks match (before your last edit)", StatusTone.Success), editor.Status);
        });
}
