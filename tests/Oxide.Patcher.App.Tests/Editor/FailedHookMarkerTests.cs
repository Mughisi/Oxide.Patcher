using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// The hook list shows the hooks the last patch run did not apply: the shell hands them from the patch run to the list.
/// </summary>
public sealed class FailedHookMarkerTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakePatchRunner _runner = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private async Task<EditorViewModel> CreateAsync()
    {
        var game = _temp.Combine("game");
        Directory.CreateDirectory(game);
        File.WriteAllBytes(Path.Combine(game, "Oxide.Core.dll"), [0]);
        var project = EditorCorpus.Project() with { TargetDirectory = game, OxideCorePath = null };
        var session = await EditorCorpus.OpenAsync(_temp, project, ct: Token);

        return new EditorViewModel(session, new FakeDialogService(), new FakeFilePickerService(), new FakeWindowService(), new FakeGameAssemblyService(), _runner);
    }

    private static PatchRunResult Result(params HookResult[] hooks) => new(new PatchReport([.. hooks], []), TimeSpan.FromMilliseconds(5));

    private static HookListItemViewModel Row(EditorViewModel editor, string name) => editor.HookList.Items.Single(item => item.Name == name);

    [Fact]
    public async Task The_list_marks_the_hooks_the_run_did_not_apply()
    {
        var editor = await CreateAsync();
        var hurt = Row(editor, "OnPlayerHurt");
        var other = editor.HookList.Items.First(item => item.Id != hurt.Id);
        Assert.All(editor.HookList.Items, item => Assert.False(item.Failed));

        _runner.Result = Result(new HookResult(hurt.Id, "OnPlayerHurt", HookOutcome.Failed, "boom", hurt.AssemblyName), new HookResult(other.Id, other.Name, HookOutcome.Applied, null, other.AssemblyName));
        await editor.PatchRun.RunCommand.ExecuteAsync(null);

        Assert.Equal(PatchRunState.Completed, editor.PatchRun.State);
        Assert.True(hurt.Failed);
        Assert.False(other.Failed);
        Assert.Equal(1, editor.HookList.Items.Count(item => item.Failed));
    }

    [Fact]
    public async Task The_editors_say_so_too_whether_they_were_open_before_the_run_or_opened_after_it()
    {
        var editor = await CreateAsync();
        var hurt = Row(editor, "OnPlayerHurt");
        var other = editor.HookList.Items.First(item => item.Id != hurt.Id);
        editor.OpenHookCommand.Execute(hurt.Id);
        var open = Assert.IsAssignableFrom<HookEditorViewModel>(editor.SelectedTab!.Content);
        Assert.False(open.HasFailed);

        _runner.Result = Result(new HookResult(hurt.Id, "OnPlayerHurt", HookOutcome.Failed, "boom", hurt.AssemblyName), new HookResult(other.Id, other.Name, HookOutcome.Failed, "boom", other.AssemblyName));
        await editor.PatchRun.RunCommand.ExecuteAsync(null);

        Assert.True(open.HasFailed);
        editor.OpenHookCommand.Execute(other.Id);
        var late = Assert.IsAssignableFrom<HookEditorViewModel>(editor.SelectedTab!.Content);
        Assert.True(late.HasFailed);

        _runner.Result = Result();
        await editor.PatchRun.RunCommand.ExecuteAsync(null);
        Assert.False(open.HasFailed);
        Assert.False(late.HasFailed);
    }

    [Fact]
    public async Task A_skipped_hook_is_marked_too()
    {
        var editor = await CreateAsync();
        var hurt = Row(editor, "OnPlayerHurt");

        _runner.Result = Result(new HookResult(hurt.Id, "OnPlayerHurt", HookOutcome.Skipped, "The method was not found.", hurt.AssemblyName));
        await editor.PatchRun.RunCommand.ExecuteAsync(null);

        Assert.True(hurt.Failed);
    }

    [Fact]
    public async Task The_failed_only_filter_shows_the_hooks_of_the_run()
    {
        var editor = await CreateAsync();
        var hurt = Row(editor, "OnPlayerHurt");
        editor.HookList.FailedOnly = true;
        Assert.Empty(editor.HookList.Items);

        _runner.Result = Result(new HookResult(hurt.Id, "OnPlayerHurt", HookOutcome.Failed, "boom", hurt.AssemblyName));
        await editor.PatchRun.RunCommand.ExecuteAsync(null);

        Assert.Same(hurt, Assert.Single(editor.HookList.Items, static row => !row.IsFilteredOut));
        Assert.Equal(1, editor.HookList.VisibleCount);
    }

    [Fact]
    public async Task A_new_run_clears_the_marks_as_it_starts_and_a_clean_run_leaves_none()
    {
        var editor = await CreateAsync();
        var hurt = Row(editor, "OnPlayerHurt");
        _runner.Result = Result(new HookResult(hurt.Id, "OnPlayerHurt", HookOutcome.Failed, "boom", hurt.AssemblyName));
        await editor.PatchRun.RunCommand.ExecuteAsync(null);
        Assert.True(hurt.Failed);

        // The second run is on its way: nothing is marked while it runs.
        var gate = new TaskCompletionSource();
        _runner.OnRun = async (_, _, _) =>
        {
            await gate.Task;

            return Result();
        };
        var run = editor.PatchRun.RunCommand.ExecuteAsync(null);
        Assert.Equal(PatchRunState.Running, editor.PatchRun.State);
        Assert.False(hurt.Failed);

        gate.SetResult();
        await run;
        Assert.Equal(PatchRunState.Completed, editor.PatchRun.State);
        Assert.False(hurt.Failed);
    }

    [Fact]
    public async Task A_cancelled_run_leaves_no_marks_and_a_failed_run_neither()
    {
        var editor = await CreateAsync();
        var hurt = Row(editor, "OnPlayerHurt");
        _runner.Result = Result(new HookResult(hurt.Id, "OnPlayerHurt", HookOutcome.Failed, "boom", hurt.AssemblyName));
        await editor.PatchRun.RunCommand.ExecuteAsync(null);
        Assert.True(hurt.Failed);

        // Cancelled: the results of the earlier run are gone from the patch run, so they are from the list.
        var gate = new TaskCompletionSource();
        _runner.OnRun = async (_, _, ct) =>
        {
            await gate.Task.WaitAsync(ct);

            return Result();
        };
        var run = editor.PatchRun.RunCommand.ExecuteAsync(null);
        editor.PatchRun.CancelCommand.Execute(null);
        await run;
        Assert.Equal(PatchRunState.Cancelled, editor.PatchRun.State);
        Assert.False(hurt.Failed);

        // A run that ends with an error shows no hooks either.
        _runner.OnRun = static (_, _, _) => throw new InvalidOperationException("The engine broke.");
        await editor.PatchRun.RunCommand.ExecuteAsync(null);
        Assert.Equal(PatchRunState.Failed, editor.PatchRun.State);
        Assert.All(editor.HookList.Items, item => Assert.False(item.Failed));
    }

    [Fact]
    public async Task An_edit_after_the_run_keeps_the_marks_until_the_next_run()
    {
        var editor = await CreateAsync();
        var hurt = Row(editor, "OnPlayerHurt");
        _runner.Result = Result(new HookResult(hurt.Id, "OnPlayerHurt", HookOutcome.Failed, "boom", hurt.AssemblyName));
        await editor.PatchRun.RunCommand.ExecuteAsync(null);

        Assert.True(editor.ApplyEdit("Rename", project => project with { Name = "Renamed" }));

        Assert.Equal(PatchRunState.Stale, editor.PatchRun.State);
        Assert.True(hurt.Failed);
        editor.UndoCommand.Execute(null);
        Assert.Equal(PatchRunState.Completed, editor.PatchRun.State);
        Assert.True(hurt.Failed);
    }
}
