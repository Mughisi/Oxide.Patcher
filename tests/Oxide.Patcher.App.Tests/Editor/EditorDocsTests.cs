using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// How the editor shell generates the hook documentation: the file picker, the run, what it shows and how it keeps out of the way of save and patch.
/// </summary>
public sealed class EditorDocsTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeFilePickerService _picker = new();
    private readonly FakeWindowService _windows = new();
    private readonly FakeGameAssemblyService _assemblies = new();
    private readonly FakePatchRunner _patches = new();
    private readonly FakeDocsRunner _docs = new();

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

        return (session, new EditorViewModel(session, _dialogs, _picker, _windows, _assemblies, _patches, docsRunner: _docs));
    }

    private string DocsPath(string name = "docs.json") => _temp.Combine("docs", name);

    [Fact]
    public async Task Generate_docs_asks_for_a_path_runs_and_shows_the_notice()
    {
        var (session, editor) = await CreateAsync();
        var path = DocsPath();
        _picker.Answer(path);
        _docs.Result = new DocsRunResult(path, 867, 3, 3, TimeSpan.FromSeconds(2));
        Assert.True(editor.GenerateDocsCommand.CanExecute(null));

        await editor.GenerateDocsCommand.ExecuteAsync(null);

        var call = Assert.Single(_picker.Calls);
        Assert.Equal("save", call.Kind);
        Assert.Equal("Generate docs", call.Title);
        Assert.Equal("docs.json", call.SuggestedName);
        Assert.Equal(new FileTypeFilter("Docs file", "*.json"), Assert.Single(call.Filters!));
        var request = Assert.Single(_docs.Requests);
        Assert.Equal(path, request.OutputPath);
        Assert.Equal(_temp.Combine("game"), request.GameFolder);
        Assert.Null(request.OxideCorePath);
        Assert.Same(session.Resolved.Project, request.Project.Project);
        Assert.Equal("Wrote docs.json: 867 hooks, 3 with errors (see the file)", editor.Notice);
        Assert.Null(editor.Error);
        Assert.False(editor.IsGeneratingDocs);
        Assert.Equal(string.Empty, editor.DocsStage);
        Assert.False(editor.CancelDocsCommand.CanExecute(null));
        Assert.True(editor.GenerateDocsCommand.CanExecute(null));
        Assert.False(session.IsDirty);
    }

    [Fact]
    public async Task The_notice_says_1_hook_and_does_not_report_zero_errors_as_a_problem()
    {
        var (_, editor) = await CreateAsync();
        _picker.Answer(DocsPath("one.json"));
        _docs.Result = new DocsRunResult(DocsPath("one.json"), 1, 1, 1, TimeSpan.Zero);
        await editor.GenerateDocsCommand.ExecuteAsync(null);
        Assert.Equal("Wrote one.json: 1 hook, 1 with errors (see the file)", editor.Notice);

        _picker.Answer(DocsPath("clean.json"));
        _docs.Result = new DocsRunResult(DocsPath("clean.json"), 12, 0, 0, TimeSpan.Zero);
        await editor.GenerateDocsCommand.ExecuteAsync(null);
        Assert.Equal("Wrote clean.json: 12 hooks, none with errors", editor.Notice);
    }

    [Fact]
    public async Task Cancelling_the_picker_does_nothing()
    {
        var (_, editor) = await CreateAsync();
        _picker.Answer(null);

        await editor.GenerateDocsCommand.ExecuteAsync(null);

        _ = Assert.Single(_picker.Calls);
        Assert.Empty(_docs.Requests);
        Assert.Null(editor.Error);
        Assert.Null(editor.Notice);
        Assert.False(editor.IsGeneratingDocs);
        Assert.True(editor.GenerateDocsCommand.CanExecute(null));
    }

    [Fact]
    public async Task Pending_edits_are_committed_first_and_Busy_refuses()
    {
        var (session, editor) = await CreateAsync();
        editor.Settings.Name = "Renamed";
        Assert.False(session.IsDirty);
        _picker.Answer(DocsPath());

        await editor.GenerateDocsCommand.ExecuteAsync(null);

        var request = Assert.Single(_docs.Requests);
        Assert.Equal("Renamed", request.Project.Project.Name);
        Assert.True(session.IsDirty);

        // A save runs and text is pending: the text cannot be applied, so no docs of a project the user does not see.
        _docs.Requests.Clear();
        _picker.Calls.Clear();
        var gate = new TaskCompletionSource();
        _picker.SaveGate = gate.Task;
        _picker.Answer(_temp.Combine("busy", "busy.opproj"));
        var saving = editor.SaveAsCommand.ExecuteAsync(null);
        Assert.True(editor.IsBusy);
        Assert.False(editor.GenerateDocsCommand.CanExecute(null));
        editor.Settings.Name = "Typed during the save";

        await editor.GenerateDocsCommand.ExecuteAsync(null);

        Assert.Empty(_docs.Requests);
        Assert.Equal("A save is in progress.", editor.Error);
        Assert.DoesNotContain(_picker.Calls, static call => call.Title == "Generate docs");
        Assert.True(editor.Settings.HasPendingEdits);
        gate.SetResult();
        await saving;
        Assert.True(editor.GenerateDocsCommand.CanExecute(null));
    }

    [Fact]
    public async Task An_accepted_patch_run_or_dry_run_drops_the_messages_of_the_command_before_it()
    {
        var (_, editor) = await CreateAsync();
        _dialogs.ConfirmAnswer = true;
        var path = DocsPath();
        _picker.Answer(path);
        _docs.Result = new DocsRunResult(path, 3, 0, 0, TimeSpan.Zero);
        await editor.GenerateDocsCommand.ExecuteAsync(null);
        Assert.NotNull(editor.Notice);

        await editor.PatchRun.VerifyCommand.ExecuteAsync(null);

        Assert.Null(editor.Notice);

        _picker.Answer(DocsPath("docs.txt"));
        await editor.GenerateDocsCommand.ExecuteAsync(null);
        Assert.NotNull(editor.Error);

        await editor.PatchRun.RunCommand.ExecuteAsync(null);

        Assert.Null(editor.Error);
        Assert.Equal(2, _patches.Requests.Count);
    }

    [Fact]
    public async Task A_docs_run_and_a_patch_run_do_not_overlap()
    {
        var (_, editor) = await CreateAsync();

        // A docs run is going: a patch, a dry run and a second docs run are refused with a message.
        var release = new TaskCompletionSource();
        CancellationToken seen = default;
        _docs.OnRun = async (request, _, ct) =>
        {
            seen = ct;
            await release.Task;

            return new DocsRunResult(request.OutputPath, 2, 0, 0, TimeSpan.Zero);
        };
        _picker.Answer(DocsPath());
        var generating = editor.GenerateDocsCommand.ExecuteAsync(null);
        await WaitAsync(() => editor.IsGeneratingDocs && _docs.Requests.Count == 1);
        Assert.False(editor.GenerateDocsCommand.CanExecute(null));
        Assert.True(editor.CancelDocsCommand.CanExecute(null));

        await editor.PatchRun.RunCommand.ExecuteAsync(null);
        Assert.Equal("Docs are being generated.", editor.Error);
        Assert.Empty(_patches.Requests);
        Assert.Equal(PatchRunState.None, editor.PatchRun.State);
        Assert.Empty(_dialogs.Confirmations);

        await editor.PatchRun.VerifyCommand.ExecuteAsync(null);
        Assert.Equal("Docs are being generated.", editor.Error);
        Assert.Empty(_patches.Requests);

        await editor.GenerateDocsCommand.ExecuteAsync(null);
        Assert.Equal("Docs are already being generated.", editor.Error);
        Assert.Single(_docs.Requests);
        Assert.False(seen.IsCancellationRequested);

        release.SetResult();
        await generating;
        Assert.Null(editor.Error);
        Assert.False(editor.IsGeneratingDocs);
        Assert.StartsWith("Wrote docs.json", editor.Notice, StringComparison.Ordinal);

        // A patch run is going: docs are refused before the picker is asked.
        var patchGate = new TaskCompletionSource<PatchRunResult>();
        _patches.OnRun = (_, _, _) => patchGate.Task;
        _picker.Calls.Clear();
        var patching = editor.PatchRun.VerifyCommand.ExecuteAsync(null);
        Assert.True(editor.PatchRun.IsRunning);
        Assert.False(editor.GenerateDocsCommand.CanExecute(null));

        await editor.GenerateDocsCommand.ExecuteAsync(null);

        Assert.Equal("A patch run is in progress.", editor.Error);
        Assert.Empty(_picker.Calls);
        Assert.Single(_docs.Requests);
        patchGate.SetResult(new PatchRunResult(new PatchReport([], []), TimeSpan.Zero));
        await patching;
        Assert.True(editor.GenerateDocsCommand.CanExecute(null));
    }

    [Fact]
    public async Task Closing_a_clean_project_while_docs_are_generated_asks_first()
    {
        var (session, editor) = await CreateAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var seen = CancellationToken.None;
        _docs.OnRun = async (request, _, ct) =>
        {
            seen = ct;
            await release.Task;
            throw new OperationCanceledException(ct);
        };
        _picker.Answer(DocsPath());
        var generating = editor.GenerateDocsCommand.ExecuteAsync(null);
        Assert.True(editor.IsGeneratingDocs);
        _dialogs.ConfirmAnswer = false;

        await editor.CloseCommand.ExecuteAsync(null);

        Assert.Empty(_windows.Closed);
        Assert.False(seen.IsCancellationRequested);
        Assert.Equal(("Close project", "Docs are being generated. Closing the project cancels it.", "Close project", "Keep open"), Assert.Single(_dialogs.Confirmations));

        _dialogs.ConfirmAnswer = true;
        await editor.CloseCommand.ExecuteAsync(null);
        Assert.Equal([session], _windows.Closed);

        editor.Dispose();
        release.SetResult();
        await generating;
    }

    [Fact]
    public async Task The_last_path_is_suggested_next_time()
    {
        var (_, editor) = await CreateAsync();
        _picker.Answer(DocsPath("rust-hooks.json"));
        await editor.GenerateDocsCommand.ExecuteAsync(null);
        _picker.Answer(null);
        await editor.GenerateDocsCommand.ExecuteAsync(null);

        Assert.Equal(["docs.json", "rust-hooks.json"], _picker.Calls.Select(static call => call.SuggestedName));

        // A cancelled picker keeps the remembered path.
        await editor.GenerateDocsCommand.ExecuteAsync(null);
        Assert.Equal("rust-hooks.json", _picker.Calls[^1].SuggestedName);
    }

    [Fact]
    public async Task Failure_shows_the_error_and_leaves_the_state_usable()
    {
        var (_, editor) = await CreateAsync();
        _docs.OnRun = (_, _, _) => throw new IOException("The folder is gone.\r\nTry another one.");
        _picker.Answer(DocsPath());

        await editor.GenerateDocsCommand.ExecuteAsync(null);

        Assert.Equal("The folder is gone. Try another one.", editor.Error);
        Assert.Null(editor.Notice);
        Assert.False(editor.IsGeneratingDocs);
        Assert.Equal(string.Empty, editor.DocsStage);
        Assert.True(editor.GenerateDocsCommand.CanExecute(null));
        Assert.True(editor.PatchRun.RunCommand.CanExecute(null));

        // The next run starts clean and its notice replaces the error.
        _docs.OnRun = null;
        _picker.Answer(DocsPath());
        await editor.GenerateDocsCommand.ExecuteAsync(null);
        Assert.Null(editor.Error);
        Assert.NotNull(editor.Notice);
    }

    [Fact]
    public async Task Cancel_stops_the_run_without_an_error_and_Dispose_cancels_it_too()
    {
        var (_, editor) = await CreateAsync();
        CancellationToken seen = default;
        _docs.OnRun = async (_, _, ct) =>
        {
            seen = ct;
            await Task.Delay(Timeout.Infinite, ct);

            return null!;
        };
        _picker.Answer(DocsPath());
        var generating = editor.GenerateDocsCommand.ExecuteAsync(null);
        await WaitAsync(() => editor.IsGeneratingDocs && _docs.Requests.Count == 1);

        await editor.GenerateDocsCommand.ExecuteAsync(null);
        Assert.NotNull(editor.Error);
        editor.CancelDocsCommand.Execute(null);
        await generating;

        Assert.True(seen.IsCancellationRequested);
        Assert.Null(editor.Error);
        Assert.Equal("Docs generation was cancelled.", editor.Notice);
        Assert.False(editor.IsGeneratingDocs);
        Assert.False(editor.CancelDocsCommand.CanExecute(null));

        _picker.Answer(DocsPath());
        generating = editor.GenerateDocsCommand.ExecuteAsync(null);
        await WaitAsync(() => editor.IsGeneratingDocs && _docs.Requests.Count == 2);
        editor.Dispose();
        await generating;

        Assert.True(seen.IsCancellationRequested);
        Assert.False(editor.IsGeneratingDocs);
    }

    [Fact]
    public async Task Disposing_while_the_picker_is_open_starts_no_run()
    {
        var (_, editor) = await CreateAsync();
        var gate = new TaskCompletionSource();
        _picker.SaveGate = gate.Task;
        _picker.Answer(DocsPath());
        var generating = editor.GenerateDocsCommand.ExecuteAsync(null);

        editor.Dispose();
        gate.SetResult();
        await generating;

        Assert.Empty(_docs.Requests);
    }

    [Fact]
    public async Task The_stage_shows_what_the_runner_reports_and_is_cleared_at_the_end()
    {
        var (_, editor) = await CreateAsync();
        var release = new TaskCompletionSource();
        IProgress<PatchProgress>? reporter = null;
        _docs.OnRun = async (request, progress, _) =>
        {
            reporter = progress;
            progress!.Report(new PatchProgress("Applying hooks", 3, 10));
            await release.Task;

            return new DocsRunResult(request.OutputPath, 1, 0, 0, TimeSpan.Zero);
        };
        _picker.Answer(DocsPath());
        var generating = editor.GenerateDocsCommand.ExecuteAsync(null);

        await WaitAsync(() => editor.DocsStage == "Generating docs... (3/10)");

        // Another run has the game folder: said as it is.
        reporter!.Report(new PatchProgress(GameFolderLock.WaitingStage, 0, 0));
        await WaitAsync(() => editor.DocsStage == "Waiting for another run on this game folder to finish...");
        release.SetResult();
        await generating;

        Assert.Equal(string.Empty, editor.DocsStage);
    }

    [Fact]
    public async Task Generate_docs_is_disabled_while_the_patch_run_is_and_says_why()
    {
        var (_, editor) = await CreateAsync(runnable: false);
        var changes = 0;
        editor.GenerateDocsCommand.CanExecuteChanged += (_, _) => changes++;

        Assert.NotNull(editor.PatchRun.DisabledReason);
        Assert.False(editor.GenerateDocsCommand.CanExecute(null));
        File.WriteAllBytes(Path.Combine(_temp.Combine("game"), "Oxide.Core.dll"), [0]);
        editor.Refresh();
        Assert.True(editor.GenerateDocsCommand.CanExecute(null));
        Assert.True(changes > 0);
    }

    [Fact]
    public async Task The_shell_works_without_a_docs_runner_of_its_own()
    {
        var game = _temp.Combine("game");
        Directory.CreateDirectory(game);
        File.WriteAllBytes(Path.Combine(game, "Oxide.Core.dll"), [0]);
        var session = await EditorCorpus.OpenAsync(_temp, EditorCorpus.Project() with { TargetDirectory = game, OxideCorePath = null }, ct: Token);

        using var editor = new EditorViewModel(session, _dialogs, _picker, _windows, _assemblies, _patches);

        Assert.True(editor.GenerateDocsCommand.CanExecute(null));
    }

    [Fact]
    public async Task An_existing_file_is_replaced_only_after_the_user_accepts()
    {
        var (_, editor) = await CreateAsync();
        var path = DocsPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "previous docs");
        _picker.Answer(path);

        await editor.GenerateDocsCommand.ExecuteAsync(null);

        var question = Assert.Single(_dialogs.Confirmations);
        Assert.Equal(("Generate docs", "docs.json already exists. Replace it?", "Replace", "Cancel"), question);
        Assert.Equal(path, Assert.Single(_docs.Requests).OutputPath);
        Assert.NotNull(editor.Notice);
    }

    [Fact]
    public async Task Declining_to_replace_leaves_the_file_and_starts_nothing()
    {
        var (_, editor) = await CreateAsync();
        var path = DocsPath("kept.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "previous docs");
        var previous = File.ReadAllBytes(path);
        _dialogs.ConfirmAnswer = false;
        _picker.Answer(path);

        await editor.GenerateDocsCommand.ExecuteAsync(null);

        _ = Assert.Single(_dialogs.Confirmations);
        Assert.Empty(_docs.Requests);
        Assert.Equal(previous, File.ReadAllBytes(path));
        Assert.Null(editor.Error);
        Assert.Null(editor.Notice);
        Assert.False(editor.IsGeneratingDocs);
        Assert.True(editor.GenerateDocsCommand.CanExecute(null));

        // The declined path is not remembered.
        await editor.GenerateDocsCommand.ExecuteAsync(null);
        Assert.Equal("docs.json", _picker.Calls[^1].SuggestedName);
    }

    [Fact]
    public async Task A_new_file_is_written_without_a_question()
    {
        var (_, editor) = await CreateAsync();
        _picker.Answer(DocsPath("new.json"));

        await editor.GenerateDocsCommand.ExecuteAsync(null);

        Assert.Empty(_dialogs.Confirmations);
        _ = Assert.Single(_docs.Requests);
    }

    [Theory]
    [InlineData("Assembly-CSharp.dll")]
    [InlineData("base.opj")]
    [InlineData("game.opproj")]
    public async Task A_file_that_is_not_a_json_file_is_refused_and_left_alone(string name)
    {
        var (_, editor) = await CreateAsync();
        var path = DocsPath(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "precious");
        _picker.Answer(path);

        await editor.GenerateDocsCommand.ExecuteAsync(null);

        Assert.Equal("The docs file must be a .json file.", editor.Error);
        Assert.Empty(_docs.Requests);
        Assert.Empty(_dialogs.Confirmations);
        Assert.Equal("precious", File.ReadAllText(path));
        Assert.False(editor.IsGeneratingDocs);
    }

    [Fact]
    public async Task A_path_without_an_extension_gets_json_and_is_checked_under_that_name()
    {
        var (_, editor) = await CreateAsync();
        var path = DocsPath("hooks");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".json", "previous docs");
        _picker.Answer(path);

        await editor.GenerateDocsCommand.ExecuteAsync(null);

        Assert.Equal("hooks.json already exists. Replace it?", Assert.Single(_dialogs.Confirmations).Message);
        Assert.Equal(path + ".json", Assert.Single(_docs.Requests).OutputPath);
    }

    [Fact]
    public async Task A_settings_edit_that_makes_the_run_impossible_refuses_after_the_commit()
    {
        var (_, editor) = await CreateAsync();
        File.Delete(Path.Combine(_temp.Combine("game"), "Oxide.Core.dll"));
        _picker.Answer(DocsPath());

        await editor.GenerateDocsCommand.ExecuteAsync(null);

        Assert.Equal(editor.PatchRun.DisabledReason, editor.Error);
        Assert.NotNull(editor.Error);
        Assert.Empty(_picker.Calls);
        Assert.Empty(_docs.Requests);
    }

    [Fact]
    public async Task A_picker_that_throws_shows_the_error_and_releases_the_run()
    {
        var (_, editor) = await CreateAsync();
        _picker.SaveGate = Task.FromException(new InvalidOperationException("The dialog broke."));

        await editor.GenerateDocsCommand.ExecuteAsync(null);

        Assert.Equal("The dialog broke.", editor.Error);
        Assert.Empty(_docs.Requests);
        Assert.False(editor.IsGeneratingDocs);
        Assert.True(editor.GenerateDocsCommand.CanExecute(null));
    }

    [Fact]
    public async Task Cancel_shows_that_it_is_cancelling_until_the_run_ends()
    {
        var (_, editor) = await CreateAsync();
        var release = new TaskCompletionSource();
        _docs.OnRun = async (_, _, ct) =>
        {
            await release.Task;
            ct.ThrowIfCancellationRequested();

            return null!;
        };
        _picker.Answer(DocsPath());
        var generating = editor.GenerateDocsCommand.ExecuteAsync(null);
        await WaitAsync(() => _docs.Requests.Count == 1);
        Assert.Equal("Generating docs...", editor.DocsStage);

        editor.CancelDocsCommand.Execute(null);

        Assert.Equal("Cancelling...", editor.DocsStage);
        release.SetResult();
        await generating;
        Assert.Equal(string.Empty, editor.DocsStage);
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The condition did not come true.");
            await Task.Delay(10, Token);
        }
    }
}
