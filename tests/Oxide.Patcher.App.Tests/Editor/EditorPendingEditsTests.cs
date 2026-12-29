using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// Every command of the shell that writes, exports, closes or runs the project takes along text that is typed but not committed yet, or says that it cannot.
/// </summary>
public sealed class EditorPendingEditsTests : IDisposable
{
    private const string _refusal = "Some fields hold a value that can't be applied yet. Fix or clear them first.";
    private const string _argumentString = "this, p0 => ret";

    private readonly TempDirectory _temp = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeFilePickerService _picker = new();
    private readonly FakeWindowService _windows = new();
    private readonly FakeGameAssemblyService _assemblies = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private async Task<(ProjectSession Session, EditorViewModel Shell)> CreateAsync(string folder = "project")
    {
        var session = await EditorCorpus.OpenAsync(_temp, null, folder, Token);

        return (session, new EditorViewModel(session, _dialogs, _picker, _windows, _assemblies, new FakePatchRunner()));
    }

    private static SimpleHookEditorViewModel OpenHurt(EditorViewModel shell)
    {
        shell.OpenHookCommand.Execute(shell.HookList.Items.Single(static item => item.Name == "OnPlayerHurt").Id);

        return Assert.IsType<SimpleHookEditorViewModel>(shell.SelectedTab!.Content);
    }

    /// <summary>
    /// Types a valid argument string into the Simple editor of OnPlayerHurt without committing it.
    /// </summary>
    private static SimpleHookEditorViewModel TypeArgumentString(EditorViewModel shell)
    {
        var editor = OpenHurt(shell);
        editor.ArgumentBehavior = ArgumentBehavior.UseArgumentString;
        editor.ArgumentString = _argumentString;
        Assert.True(editor.HasPendingEdits);
        Assert.False(editor.HasErrors);

        return editor;
    }

    /// <summary>
    /// Types an argument string the parser rejects: it can never be applied until it is fixed.
    /// </summary>
    private static SimpleHookEditorViewModel TypeInvalidArgumentString(EditorViewModel shell)
    {
        var editor = OpenHurt(shell);
        editor.ArgumentBehavior = ArgumentBehavior.UseArgumentString;
        editor.ArgumentString = "banana";
        Assert.True(editor.HasErrors);
        Assert.True(editor.HasPendingEdits);

        return editor;
    }

    private static SimpleHook Hurt(Project project) =>
        project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks).OfType<SimpleHook>().First(static hook => hook.Name == "OnPlayerHurt");

    private static async Task<Project> ReadAsync(string path) => (await ProjectSession.OpenAsync(path, Token)).Project;

    // ------------------------------------------------------------------------------------------------------------------------ CommitPendingEdits

    [Fact]
    public async Task CommitPendingEdits_applies_the_text_of_the_settings_and_of_every_open_editor()
    {
        var (session, shell) = await CreateAsync();
        var hurt = TypeArgumentString(shell);
        shell.OpenHookCommand.Execute(shell.HookList.Items.Single(static item => item.Name == "OnEntitySpawned").Id);
        var spawn = Assert.IsType<SimpleHookEditorViewModel>(shell.SelectedTab!.Content);
        spawn.Category = "Entities";
        shell.Settings.Name = "Renamed";
        Assert.False(session.IsDirty);

        Assert.Equal(PendingEditsOutcome.Committed, shell.CommitPendingEdits());

        Assert.Equal(_argumentString, Hurt(session.Project).ArgumentString);
        Assert.Equal("Renamed", session.Project.Name);
        Assert.Equal("Entities", session.Project.Layers.SelectMany(static l => l.Manifests).SelectMany(static m => m.Hooks).First(h => h.Name == "OnEntitySpawned").Category);
        Assert.False(hurt.HasPendingEdits);
        Assert.False(spawn.HasPendingEdits);
        Assert.False(shell.Settings.HasPendingEdits);
        Assert.True(session.IsDirty);
    }

    [Fact]
    public async Task CommitPendingEdits_without_anything_pending_changes_nothing_and_says_so()
    {
        var (session, shell) = await CreateAsync();
        _ = OpenHurt(shell);
        var before = session.Project;

        Assert.Equal(PendingEditsOutcome.Committed, shell.CommitPendingEdits());

        Assert.Same(before, session.Project);
        Assert.False(session.IsDirty);
    }

    [Fact]
    public async Task CommitPendingEdits_returns_false_while_an_invalid_value_stays_pending_and_still_applies_the_rest()
    {
        var (session, shell) = await CreateAsync();
        var hurt = TypeInvalidArgumentString(shell);
        shell.Settings.Name = "Renamed";

        Assert.Equal(PendingEditsOutcome.Pending, shell.CommitPendingEdits());

        Assert.True(hurt.HasPendingEdits);
        Assert.Equal("Renamed", session.Project.Name);
        Assert.Null(Hurt(session.Project).ArgumentString);

        shell.Settings.Name = string.Empty;
        Assert.True(shell.Settings.HasPendingEdits);
        Assert.Equal(PendingEditsOutcome.Pending, shell.CommitPendingEdits());
        Assert.True(shell.Settings.HasPendingEdits);
        Assert.Equal("Renamed", session.Project.Name);
    }

    // ------------------------------------------------------------------------------------------------------------------------ save

    [Fact]
    public async Task Save_writes_the_text_that_is_pending_in_a_hook_editor()
    {
        var (session, shell) = await CreateAsync();
        var editor = TypeArgumentString(shell);

        await shell.SaveCommand.ExecuteAsync(null);

        Assert.Null(shell.Error);
        Assert.Equal(_argumentString, Hurt(await ReadAsync(session.FilePath!)).ArgumentString);
        Assert.False(session.IsDirty);
        Assert.False(editor.HasPendingEdits);
        Assert.Equal(_argumentString, Hurt(session.Project).ArgumentString);
    }

    [Fact]
    public async Task Save_writes_the_text_that_is_pending_in_the_settings()
    {
        var (session, shell) = await CreateAsync();
        var game = _temp.Combine("game");
        Directory.CreateDirectory(game);
        shell.Settings.Name = "Renamed";
        shell.Settings.GameFolder = game;
        Assert.True(shell.Settings.HasPendingEdits);

        await shell.SaveCommand.ExecuteAsync(null);

        var reloaded = await ReadAsync(session.FilePath!);
        Assert.Equal("Renamed", reloaded.Name);
        Assert.Equal(game, reloaded.TargetDirectory);
        Assert.False(session.IsDirty);
        Assert.False(shell.Settings.HasPendingEdits);
    }

    [Fact]
    public async Task SaveAs_writes_the_text_that_is_pending_in_an_editor_and_in_the_settings()
    {
        var (session, shell) = await CreateAsync("a");
        _ = TypeArgumentString(shell);
        shell.Settings.Name = "Renamed";
        var target = _temp.Combine("b", "copy.opproj");
        _picker.Answer(target);

        await shell.SaveAsCommand.ExecuteAsync(null);

        Assert.Null(shell.Error);
        var reloaded = await ReadAsync(target);
        Assert.Equal(_argumentString, Hurt(reloaded).ArgumentString);
        Assert.Equal("Renamed", reloaded.Name);
        Assert.False(session.IsDirty);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Save_and_SaveAs_with_a_value_that_cannot_be_applied_refuse_and_write_nothing(bool saveAs)
    {
        var (session, shell) = await CreateAsync();
        _ = TypeInvalidArgumentString(shell);
        _picker.Answer(_temp.Combine("out", "copy.opproj"));
        var snapshot = _temp.Snapshot();

        if (saveAs)
        {
            await shell.SaveAsCommand.ExecuteAsync(null);
        }
        else
        {
            await shell.SaveCommand.ExecuteAsync(null);
        }

        var shown = Assert.Single(_dialogs.Errors);
        Assert.Equal(_refusal, shown.Message);
        Assert.Equal(snapshot, _temp.Snapshot());
        Assert.Empty(_picker.Calls);
        Assert.False(session.IsDirty);
        Assert.False(shell.IsBusy);
    }

    // ------------------------------------------------------------------------------------------------------------------------ export

    [Fact]
    public async Task Export_writes_the_text_that_is_pending_in_a_hook_editor_and_in_the_settings()
    {
        var (session, shell) = await CreateAsync();
        _ = TypeArgumentString(shell);
        shell.Settings.Name = "Renamed";
        var target = _temp.Combine("out", "Corpus.opj");
        _picker.Answer(target);

        await shell.ExportLegacyCommand.ExecuteAsync(null);

        Assert.Null(shell.Error);
        var exported = await ReadAsync(target);
        Assert.Equal(_argumentString, Hurt(exported).ArgumentString);
        Assert.Equal("Renamed", exported.Name);

        // The export does not save the project, but the committed text is in the session, not lost with the editor.
        Assert.True(session.IsDirty);
        Assert.Equal(_argumentString, Hurt(session.Project).ArgumentString);
    }

    [Fact]
    public async Task Export_with_a_value_that_cannot_be_applied_refuses_and_writes_nothing()
    {
        var (_, shell) = await CreateAsync();
        _ = TypeInvalidArgumentString(shell);
        _picker.Answer(_temp.Combine("out", "Corpus.opj"));
        var snapshot = _temp.Snapshot();

        await shell.ExportLegacyCommand.ExecuteAsync(null);

        Assert.Equal(_refusal, Assert.Single(_dialogs.Errors).Message);
        Assert.Equal(snapshot, _temp.Snapshot());
        Assert.Empty(_picker.Calls);
        Assert.False(shell.IsBusy);
    }

    [Fact]
    public async Task Save_with_an_empty_project_name_pending_refuses()
    {
        var (_, shell) = await CreateAsync();
        shell.Settings.Name = string.Empty;
        var snapshot = _temp.Snapshot();

        await shell.SaveCommand.ExecuteAsync(null);

        Assert.Equal(_refusal, Assert.Single(_dialogs.Errors).Message);
        Assert.Equal(snapshot, _temp.Snapshot());
    }

    // ------------------------------------------------------------------------------------------------------------------------ close

    [Fact]
    public async Task Close_with_text_pending_commits_it_and_asks_whether_to_save()
    {
        var (session, shell) = await CreateAsync();
        _ = TypeArgumentString(shell);
        _dialogs.SaveAnswer = SaveChoice.Cancel;

        await shell.CloseCommand.ExecuteAsync(null);

        Assert.Equal(["Corpus"], _dialogs.SaveQuestions);
        Assert.Empty(_windows.Closed);
        Assert.True(session.IsDirty);
        Assert.Equal(_argumentString, Hurt(session.Project).ArgumentString);
    }

    [Fact]
    public async Task Close_Save_with_text_pending_saves_it_and_closes()
    {
        var (session, shell) = await CreateAsync();
        _ = TypeArgumentString(shell);
        shell.Settings.Name = "Renamed";
        _dialogs.SaveAnswer = SaveChoice.Save;

        await shell.CloseCommand.ExecuteAsync(null);

        Assert.Equal([session], _windows.Closed);
        var reloaded = await ReadAsync(session.FilePath!);
        Assert.Equal(_argumentString, Hurt(reloaded).ArgumentString);
        Assert.Equal("Renamed", reloaded.Name);
    }

    [Fact]
    public async Task Close_Discard_with_text_pending_closes_and_writes_nothing()
    {
        var (session, shell) = await CreateAsync();
        _ = TypeArgumentString(shell);
        _dialogs.SaveAnswer = SaveChoice.Discard;
        var snapshot = _temp.Snapshot();

        await shell.CloseCommand.ExecuteAsync(null);

        Assert.Equal([session], _windows.Closed);
        Assert.Equal(snapshot, _temp.Snapshot());
    }

    [Theory]
    [InlineData(SaveChoice.Cancel, false)]
    [InlineData(SaveChoice.Discard, true)]
    public async Task Close_with_a_value_that_cannot_be_applied_asks_although_the_project_is_clean(SaveChoice answer, bool closes)
    {
        var (session, shell) = await CreateAsync();
        _ = TypeInvalidArgumentString(shell);
        _dialogs.SaveAnswer = answer;
        Assert.False(session.IsDirty);

        await shell.CloseCommand.ExecuteAsync(null);

        Assert.Equal(["Corpus"], _dialogs.SaveQuestions);
        Assert.Equal(closes ? [session] : [], _windows.Closed);
    }

    [Fact]
    public async Task Close_Save_with_a_value_that_cannot_be_applied_says_so_and_keeps_the_editor_open()
    {
        var (session, shell) = await CreateAsync();
        _ = TypeInvalidArgumentString(shell);
        _dialogs.SaveAnswer = SaveChoice.Save;
        var snapshot = _temp.Snapshot();

        await shell.CloseCommand.ExecuteAsync(null);

        Assert.Equal(["Corpus"], _dialogs.SaveQuestions);
        Assert.Equal(_refusal, Assert.Single(_dialogs.Errors).Message);
        Assert.Empty(_windows.Closed);
        Assert.Equal(snapshot, _temp.Snapshot());
        Assert.False(session.IsDirty);
    }

    [Fact]
    public async Task Close_with_an_invalid_pending_project_name_asks()
    {
        var (_, shell) = await CreateAsync();
        shell.Settings.Name = string.Empty;
        _dialogs.SaveAnswer = SaveChoice.Cancel;

        await shell.CloseCommand.ExecuteAsync(null);

        Assert.Single(_dialogs.SaveQuestions);
        Assert.Empty(_windows.Closed);
    }

    // ------------------------------------------------------------------------------------------------------------------------ close a tab

    [Fact]
    public async Task Closing_a_tab_with_text_pending_commits_it_first_and_closes_without_asking()
    {
        var (session, shell) = await CreateAsync();
        _ = TypeArgumentString(shell);
        var tab = shell.SelectedTab!;

        shell.CloseTabCommand.Execute(tab);

        Assert.Empty(shell.Tabs);
        Assert.Empty(_dialogs.Confirmations);
        Assert.Equal(_argumentString, Hurt(session.Project).ArgumentString);
        Assert.True(session.IsDirty);
    }

    [Fact]
    public async Task Closing_a_tab_with_a_value_that_cannot_be_applied_asks_and_keeps_the_tab_when_declined()
    {
        var (session, shell) = await CreateAsync();
        var editor = TypeInvalidArgumentString(shell);
        var tab = shell.SelectedTab!;
        _dialogs.ConfirmAnswer = false;

        shell.CloseTabCommand.Execute(tab);

        var question = Assert.Single(_dialogs.Confirmations);
        Assert.Contains("OnPlayerHurt", question.Message, StringComparison.Ordinal);
        Assert.Equal("Discard", question.Accept);
        Assert.Equal("Keep editing", question.Cancel);
        Assert.Same(tab, Assert.Single(shell.Tabs));
        Assert.Equal("banana", editor.ArgumentString);
        Assert.False(session.IsDirty);

        _dialogs.ConfirmAnswer = true;
        shell.CloseTabCommand.Execute(tab);

        Assert.Empty(shell.Tabs);
        Assert.Null(Hurt(session.Project).ArgumentString);
        Assert.False(session.IsDirty);
    }

    [Fact]
    public async Task Closing_a_tab_whose_pending_edit_renames_the_hook_still_closes_it()
    {
        var (session, shell) = await CreateAsync();
        var editor = OpenHurt(shell);
        var tab = shell.SelectedTab!;
        editor.HookName = "OnPlayerHurtRenamed";

        shell.CloseTabCommand.Execute(tab);

        Assert.Empty(shell.Tabs);
        Assert.Equal("OnPlayerHurtRenamed", Hurt(session.Project).HookName);
    }

    // ------------------------------------------------------------------------------------------------------------------------ busy

    /// <summary>
    /// Starts a Save As that waits in its picker, so the shell is busy; the returned action lets it finish.
    /// </summary>
    private (Task Saving, Func<Task> Finish) StartBusySave(EditorViewModel shell)
    {
        var gate = new TaskCompletionSource();
        _picker.SaveGate = gate.Task;
        _picker.Answer(_temp.Combine("busy", "busy.opproj"));
        var saving = shell.SaveAsCommand.ExecuteAsync(null);
        Assert.True(shell.IsBusy);

        async Task Finish()
        {
            gate.SetResult();
            await saving;
            Assert.False(shell.IsBusy);
        }

        return (saving, Finish);
    }

    // The Save As of the busy tests asks its own confirmation; only the question of a tab close is of interest.
    private IEnumerable<(string Title, string Message, string Accept, string Cancel)> CloseTabQuestions() => _dialogs.Confirmations.Where(static question => question.Title == "Close hook editor");

    [Fact]
    public async Task CommitPendingEdits_while_the_shell_is_busy_reports_busy_for_a_valid_value_and_attempts_nothing()
    {
        var (session, shell) = await CreateAsync();
        var (_, finish) = StartBusySave(shell);
        var hurt = TypeArgumentString(shell);

        Assert.Equal(PendingEditsOutcome.Busy, shell.CommitPendingEdits());

        Assert.Equal("A save is in progress.", shell.Error);
        Assert.True(hurt.HasPendingEdits);
        Assert.Equal(_argumentString, hurt.ArgumentString);
        Assert.Null(Hurt(session.Project).ArgumentString);

        // When the save has finished the same call applies the text.
        await finish();
        Assert.Equal(PendingEditsOutcome.Committed, shell.CommitPendingEdits());
        Assert.False(hurt.HasPendingEdits);
        Assert.Equal(_argumentString, Hurt(session.Project).ArgumentString);
    }

    [Fact]
    public async Task CommitPendingEdits_while_the_shell_is_busy_with_nothing_pending_is_committed_and_says_nothing()
    {
        var (_, shell) = await CreateAsync();
        _ = OpenHurt(shell);
        var (_, finish) = StartBusySave(shell);

        Assert.Equal(PendingEditsOutcome.Committed, shell.CommitPendingEdits());
        Assert.Null(shell.Error);

        await finish();
    }

    [Fact]
    public async Task Closing_a_tab_with_valid_text_pending_while_a_save_runs_neither_asks_nor_discards_nor_closes_and_shows_the_busy_message()
    {
        var (session, shell) = await CreateAsync();
        var hurt = OpenHurt(shell);
        var tab = shell.SelectedTab!;

        // The save is started first (it would commit the text), the text is typed while it writes.
        var (_, finish) = StartBusySave(shell);
        hurt.ArgumentBehavior = ArgumentBehavior.UseArgumentString;
        hurt.ArgumentString = _argumentString;
        Assert.True(hurt.HasPendingEdits);

        await shell.CloseTabCommand.ExecuteAsync(tab);

        Assert.Empty(CloseTabQuestions());
        Assert.Same(tab, Assert.Single(shell.Tabs));
        Assert.Equal("A save is in progress.", shell.Error);
        Assert.True(hurt.HasPendingEdits);
        Assert.Equal(_argumentString, hurt.ArgumentString);
        Assert.Null(Hurt(session.Project).ArgumentString);

        // The save has finished: the same action applies the text and closes the tab without a question.
        await finish();
        await shell.CloseTabCommand.ExecuteAsync(tab);

        Assert.Empty(shell.Tabs);
        Assert.Empty(CloseTabQuestions());
        Assert.Equal(_argumentString, Hurt(session.Project).ArgumentString);
    }

    [Fact]
    public async Task Closing_a_tab_with_an_invalid_value_pending_while_a_save_runs_does_not_ask_either()
    {
        var (_, shell) = await CreateAsync();
        var editor = OpenHurt(shell);
        var tab = shell.SelectedTab!;
        var (_, finish) = StartBusySave(shell);
        editor.ArgumentBehavior = ArgumentBehavior.UseArgumentString;
        editor.ArgumentString = "banana";
        Assert.True(editor.HasErrors);

        await shell.CloseTabCommand.ExecuteAsync(tab);

        Assert.Empty(CloseTabQuestions());
        Assert.Same(tab, Assert.Single(shell.Tabs));
        Assert.Equal("banana", editor.ArgumentString);

        // Not busy any more, the question is the one of an invalid value.
        await finish();
        _dialogs.ConfirmAnswer = false;
        await shell.CloseTabCommand.ExecuteAsync(tab);
        _ = Assert.Single(CloseTabQuestions());
        Assert.Same(tab, Assert.Single(shell.Tabs));
    }

    [Fact]
    public async Task Closing_a_tab_with_nothing_pending_while_a_save_runs_still_closes_it()
    {
        var (_, shell) = await CreateAsync();
        _ = OpenHurt(shell);
        var tab = shell.SelectedTab!;
        var (_, finish) = StartBusySave(shell);

        await shell.CloseTabCommand.ExecuteAsync(tab);

        Assert.Empty(shell.Tabs);
        Assert.Empty(CloseTabQuestions());
        await finish();
    }

    // ------------------------------------------------------------------------------------------------------------------------ editor state

    [Fact]
    public async Task The_settings_have_a_pending_flag_like_the_hook_editors()
    {
        var (_, shell) = await CreateAsync();
        var settings = shell.Settings;
        var changes = new List<string?>();
        settings.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        Assert.False(settings.HasPendingEdits);

        settings.Name = "Renamed";
        Assert.True(settings.HasPendingEdits);
        Assert.Contains(nameof(ProjectSettingsViewModel.HasPendingEdits), changes);

        settings.Name = "Corpus";
        Assert.False(settings.HasPendingEdits);

        // A folder that does not exist cannot be applied: the error shows after the commit and the text stays pending.
        settings.GameFolder = _temp.Combine("missing");
        Assert.True(settings.HasPendingEdits);
        Assert.False(settings.Commit());
        Assert.True(settings.HasErrors);
        Assert.True(settings.HasPendingEdits);
    }
}
