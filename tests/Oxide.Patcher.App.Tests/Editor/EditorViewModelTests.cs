using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

public sealed class EditorViewModelTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeFilePickerService _picker = new();
    private readonly FakeWindowService _windows = new();
    private readonly FakeGameAssemblyService _assemblies = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private EditorViewModel Create(ProjectSession session) => new(session, _dialogs, _picker, _windows, _assemblies, new FakePatchRunner());

    private async Task<(ProjectSession Session, EditorViewModel Editor)> CreateAsync(Project? project = null, string folder = "project")
    {
        var session = await EditorCorpus.OpenAsync(_temp, project, folder, Token);

        return (session, Create(session));
    }

    private static HookListItemViewModel Row(EditorViewModel editor, string name) => editor.HookList.Items.Single(item => item.Name == name);

    private static bool Edit(EditorViewModel editor, string name, int index) => editor.ApplyEdit("index", EditorCorpus.SetIndex(Row(editor, name).Id, index));

    // ------------------------------------------------------------------------------------------------------------------------ shell

    [Fact]
    public async Task Title_shows_a_star_when_dirty()
    {
        var (session, editor) = await CreateAsync();
        var changes = new List<string?>();
        editor.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        Assert.Equal("Corpus", editor.Title);
        Assert.False(editor.IsDirty);

        Assert.True(Edit(editor, "OnPlayerHurt", 9));
        Assert.Equal("Corpus*", editor.Title);
        Assert.True(editor.IsDirty);
        Assert.Contains(nameof(EditorViewModel.Title), changes);

        session.Undo();
        Assert.Equal("Corpus", editor.Title);

        session.Redo();
        Assert.Equal("Corpus*", editor.Title);
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Equal("Corpus", editor.Title);
    }

    [Fact]
    public async Task Selecting_opens_or_focuses_a_tab()
    {
        var (_, editor) = await CreateAsync();
        var hurt = Row(editor, "OnPlayerHurt");
        var init = Row(editor, "OnPlayerInit");
        Assert.Empty(editor.Tabs);
        Assert.Null(editor.SelectedTab);

        editor.HookList.SelectedItem = hurt;
        var first = Assert.Single(editor.Tabs);
        Assert.Equal(hurt.Id, first.HookId);
        Assert.Equal("OnPlayerHurt", first.Title);
        Assert.IsType<SimpleHookEditorViewModel>(first.Content);
        Assert.Same(first, editor.SelectedTab);

        editor.HookList.SelectedItem = init;
        Assert.Equal(2, editor.Tabs.Count);
        Assert.Equal(init.Id, editor.SelectedTab!.HookId);

        editor.HookList.SelectedItem = hurt;
        Assert.Equal(2, editor.Tabs.Count);
        Assert.Same(first, editor.SelectedTab);

        editor.HookList.SelectedItem = null;
        Assert.Equal(2, editor.Tabs.Count);
        Assert.Same(first, editor.SelectedTab);
    }

    [Fact]
    public async Task OpenHookCommand_focuses_an_existing_tab_opens_a_new_one_and_ignores_an_unknown_id()
    {
        var (_, editor) = await CreateAsync();
        var hurt = Row(editor, "OnPlayerHurt").Id;
        var spawned = Row(editor, "OnEntitySpawned").Id;

        editor.OpenHookCommand.Execute(hurt);
        editor.OpenHookCommand.Execute(spawned);
        editor.OpenHookCommand.Execute(hurt);
        editor.OpenHookCommand.Execute(new HookId("0000000000000000"));

        Assert.Equal([hurt, spawned], editor.Tabs.Select(static t => t.HookId));
        Assert.Equal(hurt, editor.SelectedTab!.HookId);
        Assert.Null(editor.HookList.SelectedItem);
    }

    [Fact]
    public async Task Closing_a_tab_does_not_change_the_project()
    {
        var (session, editor) = await CreateAsync();
        var before = session.Project;
        foreach (var name in new[] { "OnPlayerHurt", "OnPlayerInit", "OnEntitySpawned" })
        {
            editor.OpenHookCommand.Execute(Row(editor, name).Id);
        }

        var changed = 0;
        session.Changed += (_, _) => changed++;
        var middle = editor.Tabs[1];
        var last = editor.Tabs[2];
        editor.SelectedTab = middle;

        editor.CloseTabCommand.Execute(middle);

        Assert.Equal(2, editor.Tabs.Count);
        Assert.DoesNotContain(middle, editor.Tabs);
        Assert.Same(last, editor.SelectedTab);

        editor.CloseTabCommand.Execute(last);
        Assert.Equal("OnPlayerHurt", editor.SelectedTab!.Title);

        editor.CloseTabCommand.Execute(editor.Tabs[0]);
        Assert.Empty(editor.Tabs);
        Assert.Null(editor.SelectedTab);

        // A tab that is not open is ignored.
        editor.CloseTabCommand.Execute(middle);

        Assert.Same(before, session.Project);
        Assert.False(session.IsDirty);
        Assert.False(session.CanUndo);
        Assert.Equal(0, changed);
        editor.CloseTabCommand.Execute(null);
        Assert.Equal(0, changed);
    }

    [Fact]
    public async Task Closing_the_tab_of_the_selected_row_clears_the_row_so_it_can_be_selected_again()
    {
        var (_, editor) = await CreateAsync();
        var hurt = Row(editor, "OnPlayerHurt");
        editor.HookList.SelectedItem = hurt;

        editor.CloseTabCommand.Execute(editor.SelectedTab);
        Assert.Empty(editor.Tabs);
        Assert.Null(editor.HookList.SelectedItem);

        editor.HookList.SelectedItem = hurt;
        Assert.Single(editor.Tabs);
    }

    [Fact]
    public async Task A_tab_whose_hook_disappears_is_closed_and_a_rename_updates_the_title()
    {
        var (session, editor) = await CreateAsync();
        var hurt = Row(editor, "OnPlayerHurt");
        var init = Row(editor, "OnPlayerInit");
        editor.OpenHookCommand.Execute(hurt.Id);
        editor.OpenHookCommand.Execute(init.Id);
        var content = new object();
        editor.Tabs[0] = editor.Tabs[0] with { Content = content };

        Assert.True(editor.ApplyEdit("rename", EditorCorpus.Rename(hurt.Id, "Renamed")));
        Assert.Equal(["Renamed", "OnPlayerInit"], editor.Tabs.Select(static t => t.Title));
        Assert.Same(content, editor.Tabs[0].Content);
        Assert.Equal(init.Id, editor.SelectedTab!.HookId);

        editor.SelectedTab = editor.Tabs[0];
        Assert.True(editor.ApplyEdit("remove", EditorCorpus.Remove(hurt.Id)));
        Assert.Equal([init.Id], editor.Tabs.Select(static t => t.HookId));
        Assert.Equal(init.Id, editor.SelectedTab!.HookId);

        session.Undo();
        session.Undo();
        Assert.Equal([init.Id], editor.Tabs.Select(static t => t.HookId));
    }

    [Fact]
    public async Task HookCount_is_the_number_of_hooks_in_the_resolved_project()
    {
        var (session, editor) = await CreateAsync();
        var changes = new List<string?>();
        editor.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        Assert.Equal(5, editor.HookCount);

        editor.ApplyEdit("remove", EditorCorpus.Remove(Row(editor, "OnPlayerInit").Id));
        Assert.Equal(4, editor.HookCount);
        Assert.Contains(nameof(EditorViewModel.HookCount), changes);

        session.Undo();
        Assert.Equal(5, editor.HookCount);
    }

    [Fact]
    public async Task Undo_and_redo_commands_follow_CanUndo_CanRedo()
    {
        var (session, editor) = await CreateAsync();
        var undoChanges = 0;
        var redoChanges = 0;
        editor.UndoCommand.CanExecuteChanged += (_, _) => undoChanges++;
        editor.RedoCommand.CanExecuteChanged += (_, _) => redoChanges++;
        Assert.False(editor.UndoCommand.CanExecute(null));
        Assert.False(editor.RedoCommand.CanExecute(null));

        Edit(editor, "OnPlayerHurt", 9);
        Assert.True(editor.UndoCommand.CanExecute(null));
        Assert.False(editor.RedoCommand.CanExecute(null));
        Assert.True(undoChanges > 0);

        editor.UndoCommand.Execute(null);
        Assert.False(session.CanUndo);
        Assert.False(editor.UndoCommand.CanExecute(null));
        Assert.True(editor.RedoCommand.CanExecute(null));
        Assert.False(editor.IsDirty);
        Assert.True(redoChanges > 0);

        editor.RedoCommand.Execute(null);
        Assert.True(session.IsDirty);
        Assert.Equal(9, Assert.IsType<SimpleHook>(session.Resolved.Manifests.SelectMany(static m => m.Hooks).Single(static h => h.Hook.Name == "OnPlayerHurt").Hook).InjectionIndex);
        Assert.False(editor.RedoCommand.CanExecute(null));
    }

    // ------------------------------------------------------------------------------------------------------------------------ ApplyEdit

    [Fact]
    public async Task ApplyEdit_applies_a_change_and_reports_it()
    {
        var (session, editor) = await CreateAsync();
        var changed = new List<SessionChange>();
        session.Changed += (_, e) => changed.Add(e);

        Assert.True(Edit(editor, "OnPlayerHurt", 9));

        Assert.Equal([new SessionChange("index", SessionChangeKind.Edit)], changed);
        Assert.True(session.CanUndo);
        Assert.Null(editor.Error);
    }

    [Fact]
    public async Task ApplyEdit_returns_false_for_a_no_op_without_calling_the_session()
    {
        var (session, editor) = await CreateAsync();
        var changed = 0;
        session.Changed += (_, _) => changed++;
        var hurt = Row(editor, "OnPlayerHurt").Id;

        // Same instance (HookEdits' no-op) and an equal copy are both no-ops.
        Assert.False(editor.ApplyEdit("same", EditorCorpus.SetIndex(hurt, 1)));
        Assert.False(editor.ApplyEdit("copy", project => project with { Name = project.Name }));

        Assert.Equal(0, changed);
        Assert.False(session.CanUndo);
        Assert.False(session.IsDirty);
        Assert.Null(editor.Error);
    }

    [Fact]
    public async Task ApplyEdit_shows_an_InvalidOperationException_of_the_edit_in_Error()
    {
        var (session, editor) = await CreateAsync();
        var before = session.Project;

        var applied = editor.ApplyEdit("locked", _ => throw new InvalidOperationException("Layer 'base' is read-only.\r\nEdit a custom layer."));

        Assert.False(applied);
        Assert.Equal("Layer 'base' is read-only. Edit a custom layer.", editor.Error);
        Assert.Same(before, session.Project);
        Assert.False(session.CanUndo);

        // The next edit starts with a clean slate.
        Assert.True(Edit(editor, "OnPlayerHurt", 9));
        Assert.Null(editor.Error);
    }

    [Fact]
    public async Task ApplyEdit_lets_programming_errors_through()
    {
        var (session, editor) = await CreateAsync();

        Assert.Throws<ArgumentException>(() => editor.ApplyEdit("bad", _ => throw new ArgumentException("no such hook")));
        Assert.Throws<ArgumentNullException>(() => editor.ApplyEdit("bad", _ => throw new ArgumentNullException("x")));
        Assert.Throws<ArgumentNullException>(() => editor.ApplyEdit(null!, static p => p));
        Assert.Throws<ArgumentNullException>(() => editor.ApplyEdit("bad", null!));
        Assert.Throws<InvalidOperationException>(() => editor.ApplyEdit("null", static _ => null!));
        Assert.False(session.CanUndo);
    }

    [Fact]
    public async Task ApplyEdit_during_a_save_is_refused_with_a_message()
    {
        var (session, editor) = await CreateAsync();
        var gate = new TaskCompletionSource();
        _picker.SaveGate = gate.Task;
        _picker.Answer(_temp.Combine("copy", "copy.opproj"));
        var saving = editor.SaveAsCommand.ExecuteAsync(null);
        Assert.True(editor.IsBusy);

        var applied = Edit(editor, "OnPlayerHurt", 9);

        Assert.False(applied);
        Assert.Equal("A save is in progress.", editor.Error);
        Assert.False(session.CanUndo);

        gate.SetResult();
        await saving;
        Assert.False(editor.IsBusy);
        Assert.True(Edit(editor, "OnPlayerHurt", 9));
    }

    // ------------------------------------------------------------------------------------------------------------------------ close

    [Fact]
    public async Task Close_without_changes_closes_the_window_without_asking()
    {
        var (session, editor) = await CreateAsync();

        await editor.CloseCommand.ExecuteAsync(null);

        Assert.Equal([session], _windows.Closed);
        Assert.Empty(_dialogs.SaveQuestions);
    }

    [Fact]
    public async Task Close_with_unsaved_changes_asks_and_Cancel_keeps_the_editor_open()
    {
        var (session, editor) = await CreateAsync();
        Edit(editor, "OnPlayerHurt", 9);
        _dialogs.SaveAnswer = SaveChoice.Cancel;

        await editor.CloseCommand.ExecuteAsync(null);

        Assert.Equal(["Corpus"], _dialogs.SaveQuestions);
        Assert.Empty(_windows.Closed);
        Assert.True(session.IsDirty);
        Assert.False(editor.IsBusy);
        Assert.Empty(_picker.Calls);
    }

    [Fact]
    public async Task Close_Discard_closes_without_saving()
    {
        var (session, editor) = await CreateAsync();
        Edit(editor, "OnPlayerHurt", 9);
        _dialogs.SaveAnswer = SaveChoice.Discard;
        var path = session.FilePath!;
        var layerFile = _temp.Combine("project", "base.opj");
        var before = await File.ReadAllBytesAsync(layerFile, Token);

        await editor.CloseCommand.ExecuteAsync(null);

        Assert.Equal([session], _windows.Closed);
        Assert.True(session.IsDirty);
        Assert.Equal(before, await File.ReadAllBytesAsync(layerFile, Token));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task Close_Save_saves_then_closes()
    {
        var (session, editor) = await CreateAsync();
        Edit(editor, "OnPlayerHurt", 9);
        _dialogs.SaveAnswer = SaveChoice.Save;

        await editor.CloseCommand.ExecuteAsync(null);

        Assert.Equal([session], _windows.Closed);
        Assert.False(session.IsDirty);
        var reloaded = await ProjectSession.OpenAsync(session.FilePath!, Token);
        Assert.Equal(session.Project, reloaded.Project);
    }

    [Fact]
    public async Task Close_Save_of_a_bare_opj_goes_through_Save_As_and_closes_when_it_completed()
    {
        var (session, _) = await EditorCorpus.OpenBareOpjAsync(_temp, ct: Token);
        var editor = Create(session);
        Edit(editor, "OnPlayerHurt", 9);
        _dialogs.SaveAnswer = SaveChoice.Save;
        var target = _temp.Combine("saved", "game.opproj");
        _picker.Answer(target);

        await editor.CloseCommand.ExecuteAsync(null);

        Assert.Equal([session], _windows.Closed);
        Assert.True(File.Exists(target));
        Assert.False(session.IsDirty);
    }

    [Fact]
    public async Task Close_Save_keeps_the_editor_open_when_the_save_did_not_complete()
    {
        var (session, original) = await EditorCorpus.OpenBareOpjAsync(_temp, ct: Token);
        var editor = Create(session);
        Edit(editor, "OnPlayerHurt", 9);
        _dialogs.SaveAnswer = SaveChoice.Save;

        // The Save As picker is cancelled.
        _picker.Answer(null);
        await editor.CloseCommand.ExecuteAsync(null);
        Assert.Empty(_windows.Closed);

        // A layer file is in the way and the user declines to replace it.
        Directory.CreateDirectory(_temp.Combine("target"));
        await File.WriteAllTextAsync(_temp.Combine("target", "Rust.opj"), "SOMEONE ELSE'S LAYER", Token);
        _picker.Answer(_temp.Combine("target", "game.opproj"));
        _dialogs.ConfirmAnswer = false;
        await editor.CloseCommand.ExecuteAsync(null);
        Assert.Empty(_windows.Closed);

        // The save fails.
        var blocker = _temp.Combine("blocker");
        await File.WriteAllTextAsync(blocker, "a file, not a folder", Token);
        _picker.Answer(Path.Combine(blocker, "game.opproj"));
        await editor.CloseCommand.ExecuteAsync(null);
        Assert.Empty(_windows.Closed);
        Assert.StartsWith("Could not save: ", editor.Error, StringComparison.Ordinal);

        Assert.True(session.IsDirty);
        Assert.False(editor.IsBusy);
        Assert.True(File.Exists(original));
    }

    [Fact]
    public async Task Close_is_blocked_while_a_save_runs()
    {
        var (session, editor) = await CreateAsync();
        Edit(editor, "OnPlayerHurt", 9);
        var gate = new TaskCompletionSource();
        _picker.SaveGate = gate.Task;
        _picker.Answer(_temp.Combine("copy", "copy.opproj"));
        var saving = editor.SaveAsCommand.ExecuteAsync(null);

        Assert.True(editor.IsBusy);
        Assert.False(editor.CloseCommand.CanExecute(null));
        Assert.False(editor.SaveCommand.CanExecute(null));
        Assert.False(editor.SaveAsCommand.CanExecute(null));
        Assert.False(editor.ExportLegacyCommand.CanExecute(null));
        Assert.False(editor.UndoCommand.CanExecute(null));
        Assert.False(editor.RedoCommand.CanExecute(null));

        // Commands started anyway do nothing.
        await editor.CloseCommand.ExecuteAsync(null);
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Empty(_windows.Closed);
        Assert.Single(_picker.Calls);

        gate.SetResult();
        await saving;

        Assert.False(editor.IsBusy);
        Assert.True(editor.CloseCommand.CanExecute(null));
        Assert.True(editor.UndoCommand.CanExecute(null));
        Assert.False(session.IsDirty);
    }

    // ------------------------------------------------------------------------------------------------------------------------ save

    [Fact]
    public async Task Save_writes_the_project_in_place()
    {
        var (session, editor) = await CreateAsync();
        Edit(editor, "OnPlayerHurt", 9);
        var path = session.FilePath;

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.False(session.IsDirty);
        Assert.Equal(path, session.FilePath);
        Assert.Empty(_picker.Calls);
        Assert.Null(editor.Error);
        var reloaded = await ProjectSession.OpenAsync(path!, Token);
        Assert.Equal(session.Project, reloaded.Project);
    }

    [Fact]
    public async Task Save_of_a_bare_opj_behaves_as_Save_As_and_never_writes_into_the_opj()
    {
        var (session, original) = await EditorCorpus.OpenBareOpjAsync(_temp, ct: Token);
        var editor = Create(session);
        Edit(editor, "OnPlayerHurt", 9);
        var bytes = await File.ReadAllBytesAsync(original, Token);
        var target = _temp.Combine("saved", "game.opproj");
        _picker.Answer(target);

        await editor.SaveCommand.ExecuteAsync(null);

        var call = Assert.Single(_picker.Calls);
        Assert.Equal("save", call.Kind);
        Assert.Equal("Corpus.opproj", call.SuggestedName);
        Assert.Contains(".opproj", Assert.Single(call.Filters!).Pattern, StringComparison.Ordinal);
        Assert.True(File.Exists(target));
        Assert.False(session.OpenedAsLayerOnly);
        Assert.False(session.IsDirty);
        Assert.Equal(Path.GetFullPath(target), session.FilePath);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(original, Token));

        // From now on Save is in place.
        Edit(editor, "OnPlayerHurt", 10);
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Single(_picker.Calls);
        Assert.False(session.IsDirty);
    }

    [Fact]
    public async Task SaveAs_cancelled_picker_does_nothing()
    {
        var (session, editor) = await CreateAsync();
        Edit(editor, "OnPlayerHurt", 9);
        var snapshot = _temp.Snapshot();
        _picker.Answer(null);

        await editor.SaveAsCommand.ExecuteAsync(null);

        Assert.Equal(snapshot, _temp.Snapshot());
        Assert.True(session.IsDirty);
        Assert.Empty(_dialogs.Confirmations);
        Assert.Null(editor.Error);
        Assert.False(editor.IsBusy);
    }

    [Fact]
    public async Task SaveAs_to_another_folder_confirms_that_it_rewrites_the_layer_files_the_original_uses()
    {
        var (session, editor) = await CreateAsync(folder: "a");
        Edit(editor, "OnPlayerHurt", 9);
        var target = _temp.Combine("b", "copy.opproj");
        _picker.Answer(target);
        _dialogs.ConfirmAnswer = false;

        await editor.SaveAsCommand.ExecuteAsync(null);

        var question = Assert.Single(_dialogs.Confirmations);
        Assert.Contains("2 layer file(s)", question.Message, StringComparison.Ordinal);
        Assert.Contains("base.opj", question.Message, StringComparison.Ordinal);
        Assert.Contains("custom.opj", question.Message, StringComparison.Ordinal);
        Assert.Contains(_temp.Combine("b"), question.Message, StringComparison.Ordinal);
        Assert.EndsWith("Continue?", question.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_temp.Combine("b")));
        Assert.True(session.IsDirty);

        _picker.Answer(target);
        _dialogs.ConfirmAnswer = true;
        await editor.SaveAsCommand.ExecuteAsync(null);

        Assert.True(File.Exists(target));
        Assert.False(session.IsDirty);
        Assert.Equal(Path.GetFullPath(target), session.FilePath);
    }

    [Fact]
    public async Task SaveAs_asks_before_replacing_a_layer_file_it_did_not_create_and_retries_on_yes()
    {
        var (session, _) = await EditorCorpus.OpenBareOpjAsync(_temp, ct: Token);
        var editor = Create(session);
        Edit(editor, "OnPlayerHurt", 9);
        var layerFile = _temp.Combine("target", "Rust.opj");
        Directory.CreateDirectory(_temp.Combine("target"));
        await File.WriteAllTextAsync(layerFile, "SOMEONE ELSE'S LAYER", Token);
        var project = _temp.Combine("target", "game.opproj");
        _picker.Answer(project);
        _dialogs.ConfirmAnswer = false;

        await editor.SaveAsCommand.ExecuteAsync(null);

        var question = Assert.Single(_dialogs.Confirmations);
        Assert.Contains(layerFile, question.Message, StringComparison.Ordinal);
        Assert.Contains(".bak", question.Message, StringComparison.Ordinal);
        Assert.Equal("SOMEONE ELSE'S LAYER", await File.ReadAllTextAsync(layerFile, Token));
        Assert.False(File.Exists(project));
        Assert.True(session.IsDirty);
        Assert.True(session.OpenedAsLayerOnly);

        _picker.Answer(project);
        _dialogs.ConfirmAnswer = true;
        await editor.SaveAsCommand.ExecuteAsync(null);

        Assert.True(File.Exists(project));
        Assert.True(File.Exists(layerFile + ".bak"));
        Assert.NotEqual("SOMEONE ELSE'S LAYER", await File.ReadAllTextAsync(layerFile, Token));
        Assert.False(session.IsDirty);
        Assert.Null(editor.Error);
    }

    [Theory]
    [InlineData("game")]
    [InlineData("game.opproj")]
    public async Task SaveAs_asks_before_replacing_an_existing_project_file_whether_or_not_the_extension_was_typed(string typedName)
    {
        var (session, editor) = await CreateAsync(folder: "a");
        Edit(editor, "OnPlayerHurt", 9);
        var existing = _temp.Combine("b", "game.opproj");
        Directory.CreateDirectory(_temp.Combine("b"));
        await File.WriteAllTextAsync(existing, "SOMEONE ELSE'S PROJECT", Token);
        var originalPath = session.FilePath;
        var snapshot = _temp.Snapshot();
        _picker.Answer(_temp.Combine("b", typedName));
        _dialogs.ConfirmAnswer = false;

        await editor.SaveAsCommand.ExecuteAsync(null);

        var question = Assert.Single(_dialogs.Confirmations);
        Assert.Equal("game.opproj already exists in " + _temp.Combine("b") + ". Replace it? (the previous file is kept once as .bak)", question.Message);
        Assert.Equal("Replace", question.Accept);
        Assert.Equal("Cancel", question.Cancel);
        Assert.Equal(snapshot, _temp.Snapshot());
        Assert.True(session.IsDirty);
        Assert.Equal(originalPath, session.FilePath);
        Assert.False(editor.IsBusy);
        Assert.Null(editor.Error);

        // The command can run again, and Yes goes on (the layer files of the original project are asked about next).
        _picker.Answer(_temp.Combine("b", typedName));
        _dialogs.ConfirmAnswer = true;
        await editor.SaveAsCommand.ExecuteAsync(null);

        Assert.Equal(3, _dialogs.Confirmations.Count);
        Assert.Contains("already exists", _dialogs.Confirmations[1].Message, StringComparison.Ordinal);
        Assert.Contains("also rewrites 2 layer file(s)", _dialogs.Confirmations[2].Message, StringComparison.Ordinal);
        Assert.False(session.IsDirty);
        Assert.Equal(existing, session.FilePath);
        Assert.NotEqual("SOMEONE ELSE'S PROJECT", await File.ReadAllTextAsync(existing, Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveAs_to_the_projects_own_file_does_not_ask(bool typeExtension)
    {
        var (session, editor) = await CreateAsync();
        Edit(editor, "OnPlayerHurt", 9);
        var own = session.FilePath!;
        var typed = typeExtension ? own.ToUpperInvariant().Replace(".OPPROJ", ".opproj", StringComparison.Ordinal) : Path.ChangeExtension(own, null);
        _picker.Answer(OperatingSystem.IsWindows() ? typed : own);

        await editor.SaveAsCommand.ExecuteAsync(null);

        Assert.Empty(_dialogs.Confirmations);
        Assert.False(session.IsDirty);
        Assert.Null(editor.Error);
    }

    [Fact]
    public async Task SaveAs_asks_about_the_project_file_first_and_then_about_the_layer_files_it_would_replace()
    {
        var (session, _) = await EditorCorpus.OpenBareOpjAsync(_temp, ct: Token);
        var editor = Create(session);
        Edit(editor, "OnPlayerHurt", 9);
        Directory.CreateDirectory(_temp.Combine("target"));
        var layerFile = _temp.Combine("target", "Rust.opj");
        await File.WriteAllTextAsync(layerFile, "SOMEONE ELSE'S LAYER", Token);
        await File.WriteAllTextAsync(_temp.Combine("target", "game.opproj"), "SOMEONE ELSE'S PROJECT", Token);
        _picker.Answer(_temp.Combine("target", "game"));
        _dialogs.ConfirmAnswer = true;

        await editor.SaveAsCommand.ExecuteAsync(null);

        Assert.Equal(2, _dialogs.Confirmations.Count);
        Assert.Contains("game.opproj already exists", _dialogs.Confirmations[0].Message, StringComparison.Ordinal);
        Assert.Contains("layer files already exist", _dialogs.Confirmations[1].Message, StringComparison.Ordinal);
        Assert.Contains(layerFile, _dialogs.Confirmations[1].Message, StringComparison.Ordinal);
        Assert.False(session.IsDirty);
        Assert.NotEqual("SOMEONE ELSE'S PROJECT", await File.ReadAllTextAsync(_temp.Combine("target", "game.opproj"), Token));
        Assert.NotEqual("SOMEONE ELSE'S LAYER", await File.ReadAllTextAsync(layerFile, Token));
    }

    [Fact]
    public async Task SaveAs_next_to_the_opened_opj_shows_the_refusal_instead_of_crashing()
    {
        var (session, original) = await EditorCorpus.OpenBareOpjAsync(_temp, ct: Token);
        var editor = Create(session);
        Edit(editor, "OnPlayerHurt", 9);
        var bytes = await File.ReadAllBytesAsync(original, Token);
        _picker.Answer(_temp.Combine("original", "game.opproj"));

        await editor.SaveAsCommand.ExecuteAsync(null);

        Assert.StartsWith("Could not save: ", editor.Error, StringComparison.Ordinal);
        Assert.Contains("legacy .opj", editor.Error, StringComparison.Ordinal);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(original, Token));
        Assert.True(session.IsDirty);
        Assert.False(editor.IsBusy);
    }

    [Fact]
    public async Task SaveAs_adds_the_extension_and_refuses_another_one_without_asking_the_session()
    {
        var (session, editor) = await CreateAsync();
        _picker.Answer(_temp.Combine("named", "game"));

        await editor.SaveAsCommand.ExecuteAsync(null);

        Assert.True(File.Exists(_temp.Combine("named", "game.opproj")));
        Assert.Null(editor.Error);

        _picker.Answer(_temp.Combine("other", "game.txt"));
        await editor.SaveAsCommand.ExecuteAsync(null);

        Assert.Contains(".opproj", editor.Error, StringComparison.Ordinal);
        Assert.False(Directory.Exists(_temp.Combine("other")));
        Assert.NotNull(session.FilePath);
    }

    [Fact]
    public async Task Save_errors_are_shown_and_do_not_escape()
    {
        var (session, editor) = await CreateAsync();
        Edit(editor, "OnPlayerHurt", 9);
        var blocker = _temp.Combine("blocker");
        await File.WriteAllTextAsync(blocker, "a file, not a folder", Token);
        _picker.Answer(Path.Combine(blocker, "game.opproj"));

        await editor.SaveAsCommand.ExecuteAsync(null);

        Assert.StartsWith("Could not save: ", editor.Error, StringComparison.Ordinal);
        Assert.DoesNotContain('\n', editor.Error!);
        Assert.True(session.IsDirty);
        Assert.False(editor.IsBusy);

        // The next command clears the message.
        _picker.Answer(null);
        await editor.SaveAsCommand.ExecuteAsync(null);
        Assert.Null(editor.Error);
    }

    // ------------------------------------------------------------------------------------------------------------------------ export

    [Fact]
    public async Task Export_writes_a_legacy_opj_and_leaves_the_session_alone()
    {
        var (session, editor) = await CreateAsync();
        Edit(editor, "OnPlayerHurt", 9);
        var project = session.Project;
        var target = _temp.Combine("out", "Corpus.opj");
        _picker.Answer(target);

        await editor.ExportLegacyCommand.ExecuteAsync(null);

        var call = Assert.Single(_picker.Calls);
        Assert.Equal("Corpus.opj", call.SuggestedName);
        Assert.Contains("*.opj", Assert.Single(call.Filters!).Pattern, StringComparison.Ordinal);
        Assert.True(File.Exists(target));
        Assert.Null(editor.Error);
        Assert.Equal("Exported Corpus.opj", editor.Notice);
        Assert.Empty(_dialogs.Confirmations);
        Assert.Same(project, session.Project);
        Assert.True(session.IsDirty);
        Assert.False(editor.IsBusy);
        var exported = await ProjectSession.OpenAsync(target, Token);
        Assert.Equal(5, exported.Resolved.Manifests.Sum(static m => m.Hooks.Length));
    }

    [Fact]
    public async Task Export_cancelled_picker_does_nothing()
    {
        var (_, editor) = await CreateAsync();
        var snapshot = _temp.Snapshot();
        _picker.Answer(null);

        await editor.ExportLegacyCommand.ExecuteAsync(null);

        Assert.Equal(snapshot, _temp.Snapshot());
        Assert.Null(editor.Error);
    }

    [Fact]
    public async Task Export_over_an_existing_file_asks_and_says_the_backup_is_kept_once()
    {
        var (_, editor) = await CreateAsync();
        var target = _temp.Combine("out", "Corpus.opj");
        Directory.CreateDirectory(_temp.Combine("out"));
        await File.WriteAllTextAsync(target, "PRECIOUS", Token);
        _picker.Answer(target);
        _dialogs.ConfirmAnswer = false;

        await editor.ExportLegacyCommand.ExecuteAsync(null);

        var question = Assert.Single(_dialogs.Confirmations);
        Assert.Contains("kept once as .bak", question.Message, StringComparison.Ordinal);
        Assert.Contains("Corpus.opj", question.Message, StringComparison.Ordinal);
        Assert.Equal("PRECIOUS", await File.ReadAllTextAsync(target, Token));
        Assert.False(File.Exists(target + ".bak"));

        _picker.Answer(target);
        _dialogs.ConfirmAnswer = true;
        await editor.ExportLegacyCommand.ExecuteAsync(null);

        Assert.Equal("PRECIOUS", await File.ReadAllTextAsync(target + ".bak", Token));
        Assert.NotEqual("PRECIOUS", await File.ReadAllTextAsync(target, Token));
    }

    [Fact]
    public async Task Export_tells_which_hooks_the_old_format_cannot_hold()
    {
        var skipped = EditorCorpus.PlayerKilled with { IndexBase = IndexBase.Original };
        var project = EditorCorpus.Project();
        project = project with { Layers = project.Layers.SetItem(1, project.Layers[1] with { Manifests = [new Manifest(EditorCorpus.Main, [skipped], [], [])] }) };
        var (_, editor) = await CreateAsync(project);
        _picker.Answer(_temp.Combine("out", "Corpus.opj"));

        await editor.ExportLegacyCommand.ExecuteAsync(null);

        Assert.Null(editor.Error);
        Assert.Equal("1 hook could not be written in the old format: OnPlayerKilled", editor.Notice);
        Assert.True(File.Exists(_temp.Combine("out", "Corpus.opj")));

        // More than three: the first three are named.
        var many = project.Layers[1] with
        {
            Manifests = [new Manifest(EditorCorpus.Main, [.. Enumerable.Range(1, 5).Select(i => EditorCorpus.Simple($"Skipped{i}", EditorCorpus.Main, "BasePlayer", EditorCorpus.Hurt) with { IndexBase = IndexBase.Original })], [], [])],
        };
        var (_, bigEditor) = await CreateAsync(project with { Layers = project.Layers.SetItem(1, many) }, "many");
        _picker.Answer(_temp.Combine("out2", "Corpus.opj"));

        await bigEditor.ExportLegacyCommand.ExecuteAsync(null);

        Assert.StartsWith("5 hooks could not be written in the old format: ", bigEditor.Notice, StringComparison.Ordinal);
        var names = bigEditor.Notice!["5 hooks could not be written in the old format: ".Length..].TrimEnd('.').Split(", ");
        Assert.Equal(3, names.Length);
        Assert.EndsWith("...", bigEditor.Notice, StringComparison.Ordinal);

        // The notice is cleared by the next command.
        _picker.Answer(null);
        await bigEditor.ExportLegacyCommand.ExecuteAsync(null);
        Assert.Null(bigEditor.Notice);
    }

    [Fact]
    public async Task Export_over_a_layer_file_of_the_project_shows_the_refusal()
    {
        var (session, editor) = await CreateAsync();
        var layerFile = _temp.Combine("project", "base.opj");
        var bytes = await File.ReadAllBytesAsync(layerFile, Token);
        _picker.Answer(layerFile);
        _dialogs.ConfirmAnswer = true;

        await editor.ExportLegacyCommand.ExecuteAsync(null);

        Assert.NotNull(editor.Error);
        Assert.Contains("layer file", editor.Error, StringComparison.Ordinal);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(layerFile, Token));
        Assert.False(editor.IsBusy);
        Assert.NotNull(session.FilePath);
    }

    [Fact]
    public async Task Export_io_errors_are_shown_and_do_not_escape()
    {
        var (_, editor) = await CreateAsync();
        var blocker = _temp.Combine("blocker");
        await File.WriteAllTextAsync(blocker, "a file, not a folder", Token);
        _picker.Answer(Path.Combine(blocker, "x.opj"));

        await editor.ExportLegacyCommand.ExecuteAsync(null);

        Assert.StartsWith("Could not save: ", editor.Error, StringComparison.Ordinal);
        Assert.False(editor.IsBusy);
    }

    [Fact]
    public async Task Export_adds_the_extension_and_refuses_another_one()
    {
        var (_, editor) = await CreateAsync();
        _picker.Answer(_temp.Combine("out", "plain"));

        await editor.ExportLegacyCommand.ExecuteAsync(null);

        Assert.True(File.Exists(_temp.Combine("out", "plain.opj")));

        _picker.Answer(_temp.Combine("out", "plain.json"));
        await editor.ExportLegacyCommand.ExecuteAsync(null);

        Assert.Contains(".opj", editor.Error, StringComparison.Ordinal);
        Assert.False(File.Exists(_temp.Combine("out", "plain.json")));
    }

    // ------------------------------------------------------------------------------------------------------------------------ lifetime

    [Fact]
    public async Task Dispose_stops_following_the_session()
    {
        var (session, editor) = await CreateAsync();
        editor.OpenHookCommand.Execute(Row(editor, "OnPlayerHurt").Id);
        var changes = new List<string?>();
        editor.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        var row = Row(editor, "OnPlayerHurt");

        editor.Dispose();
        session.Apply("rename", EditorCorpus.Rename(row.Id, "Changed"));
        editor.Dispose();

        Assert.Empty(changes);
        Assert.Equal("OnPlayerHurt", editor.Tabs[0].Title);
        Assert.Equal("OnPlayerHurt", row.HookName);
        Assert.Throws<ArgumentNullException>(() => new EditorViewModel(null!, _dialogs, _picker, _windows, _assemblies, new FakePatchRunner()));
        Assert.Throws<ArgumentNullException>(() => new EditorViewModel(session, null!, _picker, _windows, _assemblies, new FakePatchRunner()));
        Assert.Throws<ArgumentNullException>(() => new EditorViewModel(session, _dialogs, null!, _windows, _assemblies, new FakePatchRunner()));
        Assert.Throws<ArgumentNullException>(() => new EditorViewModel(session, _dialogs, _picker, null!, _assemblies, new FakePatchRunner()));
        Assert.Throws<ArgumentNullException>(() => new EditorViewModel(session, _dialogs, _picker, _windows, _assemblies, null!));
    }
}
