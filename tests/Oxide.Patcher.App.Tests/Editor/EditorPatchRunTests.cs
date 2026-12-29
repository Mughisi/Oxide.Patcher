using Oxide.Patcher.App.Editing;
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
/// How the editor shell wires in the patch run and the project settings.
/// </summary>
public sealed class EditorPatchRunTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeFilePickerService _picker = new();
    private readonly FakeWindowService _windows = new();
    private readonly FakeGameAssemblyService _assemblies = new();
    private readonly FakePatchRunner _runner = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private async Task<(ProjectSession Session, EditorViewModel Editor)> CreateAsync(bool runnable = true)
    {
        var game = _temp.Combine("game");
        Directory.CreateDirectory(game);
        if (runnable)
        {
            File.WriteAllBytes(Path.Combine(game, "Oxide.Core.dll"), [0]);
        }

        var project = EditorCorpus.Project() with { TargetDirectory = game, OxideCorePath = null };
        var session = await EditorCorpus.OpenAsync(_temp, project, ct: Token);

        return (session, new EditorViewModel(session, _dialogs, _picker, _windows, _assemblies, _runner));
    }

    [Fact]
    public async Task The_shell_has_a_patch_run_and_settings_of_the_session()
    {
        var (session, editor) = await CreateAsync();

        Assert.NotNull(editor.PatchRun);
        Assert.NotNull(editor.Settings);
        Assert.Equal(session.Project.Name, editor.Settings.Name);
        Assert.True(editor.Session.Project.VerifyWhenPatching);
        Assert.Null(editor.PatchRun.DisabledReason);
    }

    [Fact]
    public async Task Refresh_asks_the_disk_again_for_the_settings_and_the_run()
    {
        var (_, editor) = await CreateAsync(runnable: false);
        var core = Path.Combine(_temp.Combine("game"), "Oxide.Core.dll");
        Assert.Equal("Set the Oxide.Core.dll path in Project settings.", editor.PatchRun.DisabledReason);
        Assert.False(editor.PatchRun.RunCommand.CanExecute(null));
        editor.Settings.OxideCorePath = Path.Combine("lib", "Oxide.Core.dll");
        editor.Refresh();
        Assert.Equal("Oxide.Core.dll was not found there.", editor.Settings.OxideCorePathError);

        // The window is activated after the user copied the file: no project change in between.
        File.WriteAllBytes(core, [0]);
        Directory.CreateDirectory(Path.Combine(_temp.Combine("game"), "lib"));
        File.WriteAllBytes(Path.Combine(_temp.Combine("game"), "lib", "Oxide.Core.dll"), [0]);
        editor.Refresh();

        Assert.Null(editor.PatchRun.DisabledReason);
        Assert.True(editor.PatchRun.RunCommand.CanExecute(null));
        Assert.Null(editor.Settings.OxideCorePathError);

        File.Delete(core);
        editor.Refresh();
        Assert.Equal("Set the Oxide.Core.dll path in Project settings.", editor.PatchRun.DisabledReason);
        Assert.False(editor.PatchRun.RunCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_failed_hook_of_the_patch_run_opens_its_tab()
    {
        var (_, editor) = await CreateAsync();
        var hurt = editor.HookList.Items.Single(item => item.Name == "OnPlayerHurt");
        Assert.Empty(editor.Tabs);

        editor.PatchRun.GoToHookCommand.Execute(hurt.Id);

        var tab = Assert.Single(editor.Tabs);
        Assert.Equal(hurt.Id, tab.HookId);
        Assert.Same(tab, editor.SelectedTab);
    }

    [Fact]
    public async Task A_hook_id_the_project_does_not_have_opens_nothing()
    {
        var (_, editor) = await CreateAsync();

        editor.PatchRun.GoToHookCommand.Execute(new Oxide.Patcher.Models.HookId("0000000000000000"));

        Assert.Empty(editor.Tabs);
    }

    [Fact]
    public async Task A_settings_edit_goes_through_the_shell_and_is_undone_by_it()
    {
        var (session, editor) = await CreateAsync();

        editor.Settings.Name = "Renamed";
        Assert.True(editor.Settings.Commit());

        Assert.Equal("Renamed*", editor.Title);
        Assert.True(editor.UndoCommand.CanExecute(null));
        editor.UndoCommand.Execute(null);
        Assert.Equal("Corpus", session.Project.Name);
        Assert.Equal("Corpus", editor.Settings.Name);
        Assert.False(editor.IsDirty);
    }

    [Fact]
    public async Task A_patch_run_commits_the_text_that_is_pending_first_so_it_runs_the_visible_project()
    {
        var (session, editor) = await CreateAsync();
        _runner.Result = new PatchRunResult(new PatchReport([], []), TimeSpan.FromSeconds(1));
        editor.OpenHookCommand.Execute(editor.HookList.Items.Single(static item => item.Name == "OnPlayerHurt").Id);
        var hurt = Assert.IsType<SimpleHookEditorViewModel>(editor.SelectedTab!.Content);
        hurt.Category = "Players";
        editor.Settings.Name = "Renamed";
        Assert.False(session.IsDirty);

        await editor.PatchRun.RunCommand.ExecuteAsync(null);

        var request = Assert.Single(_runner.Requests);
        Assert.Equal("Renamed", request.Project.Project.Name);
        var hook = request.Project.Manifests.SelectMany(static manifest => manifest.Hooks).Single(static resolved => resolved.Hook.Name == "OnPlayerHurt").Hook;
        Assert.Equal("Players", hook.Category);
        Assert.True(session.IsDirty);
        Assert.False(hurt.HasPendingEdits);
        Assert.Equal(PatchRunState.Completed, editor.PatchRun.State);
    }

    [Fact]
    public async Task A_patch_run_while_a_save_runs_refuses_to_start_and_keeps_the_pending_text_which_the_next_run_applies()
    {
        var (session, editor) = await CreateAsync();
        _runner.Result = new PatchRunResult(new PatchReport([], []), TimeSpan.FromSeconds(1));
        editor.OpenHookCommand.Execute(editor.HookList.Items.Single(static item => item.Name == "OnPlayerHurt").Id);
        var hurt = Assert.IsType<SimpleHookEditorViewModel>(editor.SelectedTab!.Content);
        var gate = new TaskCompletionSource();
        _picker.SaveGate = gate.Task;
        _picker.Answer(_temp.Combine("busy", "busy.opproj"));
        var saving = editor.SaveAsCommand.ExecuteAsync(null);
        Assert.True(editor.IsBusy);
        hurt.Category = "Players";

        await editor.PatchRun.RunCommand.ExecuteAsync(null);

        // No run without the text the user sees; the message says why and what to do.
        Assert.Empty(_runner.Requests);
        Assert.Equal(PatchRunState.None, editor.PatchRun.State);
        Assert.Equal("A save is in progress. Run the patch again when it has finished.", editor.Error);
        Assert.True(hurt.HasPendingEdits);
        Assert.Equal("Players", hurt.Category);

        gate.SetResult();
        await saving;
        await editor.PatchRun.RunCommand.ExecuteAsync(null);

        var request = Assert.Single(_runner.Requests);
        var hook = request.Project.Manifests.SelectMany(static manifest => manifest.Hooks).Single(static resolved => resolved.Hook.Name == "OnPlayerHurt").Hook;
        Assert.Equal("Players", hook.Category);
        Assert.False(hurt.HasPendingEdits);
        Assert.True(session.IsDirty);
        Assert.Equal(PatchRunState.Completed, editor.PatchRun.State);
    }

    [Fact]
    public async Task A_patch_run_while_a_save_runs_with_nothing_pending_still_runs()
    {
        var (_, editor) = await CreateAsync();
        _runner.Result = new PatchRunResult(new PatchReport([], []), TimeSpan.FromSeconds(1));
        var gate = new TaskCompletionSource();
        _picker.SaveGate = gate.Task;
        _picker.Answer(_temp.Combine("busy", "busy.opproj"));
        var saving = editor.SaveAsCommand.ExecuteAsync(null);
        Assert.True(editor.IsBusy);

        await editor.PatchRun.RunCommand.ExecuteAsync(null);

        _ = Assert.Single(_runner.Requests);
        Assert.Null(editor.Error);
        gate.SetResult();
        await saving;
    }

    [Fact]
    public async Task A_settings_edit_marks_a_finished_run_stale()
    {
        var (_, editor) = await CreateAsync();
        _runner.Result = new PatchRunResult(new PatchReport([], []), TimeSpan.FromSeconds(1));
        await editor.PatchRun.RunCommand.ExecuteAsync(null);
        Assert.Equal(PatchRunState.Completed, editor.PatchRun.State);

        editor.Settings.Name = "Renamed";
        editor.Settings.Commit();

        Assert.Equal(PatchRunState.Stale, editor.PatchRun.State);
    }

    [Fact]
    public async Task Disposing_the_shell_cancels_a_run_and_stops_the_settings()
    {
        var (session, editor) = await CreateAsync();
        var gate = new TaskCompletionSource();
        CancellationToken seen = default;
        _runner.OnRun = async (_, _, ct) =>
        {
            seen = ct;
            await gate.Task;

            return new PatchRunResult(new PatchReport([], []), TimeSpan.Zero);
        };
        var run = editor.PatchRun.RunCommand.ExecuteAsync(null);

        editor.Dispose();
        Assert.True(seen.IsCancellationRequested);
        gate.SetResult();
        await run;
        Assert.NotEqual(PatchRunState.Completed, editor.PatchRun.State);

        session.Apply("rename", project => project with { Name = "Elsewhere" });
        Assert.Equal("Corpus", editor.Settings.Name);
    }
}
