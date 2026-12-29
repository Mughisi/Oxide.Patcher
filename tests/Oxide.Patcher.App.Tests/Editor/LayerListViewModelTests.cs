using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.Projects;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// The "Layer files" card of the project settings: the files in their order, and moving, adding, creating and removing them.
/// </summary>
public sealed class LayerListViewModelTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeFilePickerService _picker = new();
    private readonly List<IDisposable> _disposables = [];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            disposable.Dispose();
        }

        _temp.Dispose();
    }

    private static SimpleHook Hook(string name, int index = 1, string? baseName = null, string? category = null) =>
        EditorCorpus.Simple(name, EditorCorpus.Main, "BasePlayer", EditorCorpus.Hurt) with
        {
            InjectionIndex = index,
            BaseHookName = baseName,
            Category = category,
            IndexBase = IndexBase.Original,
        };

    private static Layer Layer(string name, params HookDefinition[] hooks) =>
        new(name, LayerRole.Custom, false, "build-1", hooks.Length == 0 ? [] : [new Manifest(EditorCorpus.Main, [.. hooks], [], [])]);

    // Each layer is written to <name>.opj next to the project file.
    private async Task<ProjectSession> OpenAsync(params Layer[] layers)
    {
        Directory.CreateDirectory(_temp.Combine("p"));
        var path = _temp.Combine("p", "game.opproj");
        var project = new Project("Sample", @"C:\Game\Managed", null, [.. layers]);
        await ProjectFile.SaveAsync(path, new ProjectDocument(project, [.. layers.Select(static layer => (string?)(layer.Name + ".opj"))], [], []), Token);

        return await ProjectSession.OpenAsync(path, Token);
    }

    private EditorViewModel Shell(ProjectSession session)
    {
        var shell = new EditorViewModel(session, _dialogs, _picker, new FakeWindowService(), new FakeGameAssemblyService(), new FakePatchRunner());
        _disposables.Add(shell);

        return shell;
    }

    private static LayerListViewModel ListOf(EditorViewModel shell) => Assert.IsType<LayerListViewModel>(shell.Settings.Layers);

    private static string[] Files(LayerListViewModel list) => [.. list.Rows.Select(static row => row.FileName)];

    private static LayerRow Row(LayerListViewModel list, string file) => Assert.Single(list.Rows, row => row.FileName == file);

    private static int IndexOf(ProjectSession session, string hook) =>
        session.Resolved.Manifests.SelectMany(static manifest => manifest.Hooks).Select(static resolved => resolved.Hook).OfType<SimpleHook>().Single(found => found.Name == hook).InjectionIndex;

    private async Task<string> WriteFileAsync(string relative, Layer layer)
    {
        var path = _temp.Combine(relative);
        await new OpjLayerStore(path).SaveAsync(layer, Token);

        return path;
    }

    // ------------------------------------------------------------------------------------------------------------------------ the rows

    [Fact]
    public async Task The_rows_number_the_files_and_count_their_hooks_and_overrides()
    {
        var eleven = Enumerable.Range(0, 11).Select(static i => (HookDefinition)Hook($"H{i}")).ToArray();
        var session = await OpenAsync(Layer("rust", eleven), Layer("custom", Hook("H0", 4), Hook("Own")), Layer("empty"), Layer("one", Hook("Alone")));

        var list = ListOf(Shell(session));

        Assert.Equal([1, 2, 3, 4], list.Rows.Select(static row => row.Number));
        Assert.Equal(["rust.opj", "custom.opj", "empty.opj", "one.opj"], Files(list));
        Assert.Equal(
            ["11 hooks, 1 overridden by a later file", "2 hooks, 1 overriding an earlier file", "0 hooks", "1 hook"],
            list.Rows.Select(static row => row.Summary));
        Assert.Equal(_temp.Combine("p", "rust.opj"), list.Rows[0].Path);
        Assert.Null(list.LockedReason);
    }

    // Only the version that applies overrides: what a file between two others has of a hook is overridden, not overriding.
    [Fact]
    public async Task A_file_can_both_override_and_be_overridden()
    {
        var session = await OpenAsync(Layer("a", Hook("A"), Hook("B")), Layer("b", Hook("A", 2), Hook("B", 2)), Layer("c", Hook("B", 3)));

        var list = ListOf(Shell(session));

        Assert.Equal(
            ["2 hooks, 2 overridden by a later file", "2 hooks, 1 overriding an earlier file, 1 overridden by a later file", "1 hook, 1 overriding an earlier file"],
            list.Rows.Select(static row => row.Summary));
    }

    // ------------------------------------------------------------------------------------------------------------------------ moving

    [Fact]
    public async Task Moving_changes_the_merge_order_and_is_one_undoable_edit()
    {
        var session = await OpenAsync(Layer("rust", Hook("A"), Hook("B")), Layer("custom", Hook("A", 4)));
        var shell = Shell(session);
        var list = ListOf(shell);
        var changed = new List<string?>();
        list.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        Assert.Equal(4, IndexOf(session, "A"));

        list.MoveUpCommand.Execute(Row(list, "custom.opj"));

        Assert.Equal(["custom.opj", "rust.opj"], Files(list));
        Assert.Equal(1, IndexOf(session, "A"));
        Assert.Equal("1 hook, 1 overridden by a later file", list.Rows[0].Summary);
        Assert.Contains(nameof(LayerListViewModel.Rows), changed);
        Assert.Equal("custom.opj is now applied before rust.opj", shell.Notice);
        Assert.True(session.IsDirty);

        Assert.True(session.Undo());
        Assert.False(session.CanUndo);
        Assert.False(session.IsDirty);
        Assert.Equal(["rust.opj", "custom.opj"], Files(list));
        Assert.Equal(4, IndexOf(session, "A"));

        list.MoveDownCommand.Execute(Row(list, "rust.opj"));
        Assert.Equal(["custom.opj", "rust.opj"], Files(list));
        Assert.Equal("rust.opj is now applied after custom.opj", shell.Notice);
    }

    [Fact]
    public async Task The_first_cannot_go_up_nor_the_last_down()
    {
        var list = ListOf(Shell(await OpenAsync(Layer("a"), Layer("b"), Layer("c"))));

        Assert.Equal([false, true, true], list.Rows.Select(row => list.MoveUpCommand.CanExecute(row)));
        Assert.Equal([true, true, false], list.Rows.Select(row => list.MoveDownCommand.CanExecute(row)));
        Assert.All(list.Rows, row => Assert.True(list.RemoveCommand.CanExecute(row)));
        Assert.False(list.MoveUpCommand.CanExecute(null));
    }

    // ------------------------------------------------------------------------------------------------------------------------ removing

    [Fact]
    public async Task Removing_takes_the_file_out_of_the_project_and_leaves_it_on_disk()
    {
        var session = await OpenAsync(Layer("rust", Hook("A")), Layer("custom", Hook("B")));
        var shell = Shell(session);
        var list = ListOf(shell);
        var file = _temp.Combine("p", "custom.opj");
        var bytes = await File.ReadAllBytesAsync(file, Token);

        await list.RemoveCommand.ExecuteAsync(Row(list, "custom.opj"));

        Assert.Empty(_dialogs.DetailQuestions);
        Assert.Empty(_dialogs.Confirmations);
        Assert.Equal(["rust.opj"], Files(list));
        Assert.Equal("custom.opj was removed from the project. The file stays on disk.", shell.Notice);
        Assert.True(session.Undo());
        Assert.False(session.CanUndo);
        Assert.Equal(["rust.opj", "custom.opj"], Files(list));
        Assert.True(session.Redo());

        await session.SaveAsync(Token);

        Assert.Equal(bytes, await File.ReadAllBytesAsync(file, Token));
        Assert.Equal(["rust.opj"], (await ProjectFile.LoadDocumentAsync(session.FilePath!, Token)).LayerPaths);
    }

    [Fact]
    public async Task The_last_layer_file_cannot_be_removed()
    {
        var session = await OpenAsync(Layer("rust", Hook("A")));
        var list = ListOf(Shell(session));

        Assert.False(list.RemoveCommand.CanExecute(list.Rows[0]));
        await list.RemoveCommand.ExecuteAsync(list.Rows[0]);

        Assert.Single(list.Rows);
        Assert.False(session.CanUndo);
    }

    [Fact]
    public async Task Removing_a_file_whose_hooks_others_clone_asks_first()
    {
        var session = await OpenAsync(Layer("rust", Hook("A")), Layer("custom", Hook("B", 2, "A")));
        var list = ListOf(Shell(session));
        _dialogs.DetailsAnswer = false;

        await list.RemoveCommand.ExecuteAsync(Row(list, "rust.opj"));

        var question = Assert.Single(_dialogs.DetailQuestions);
        Assert.Equal("Remove layer file", question.Title);
        Assert.Equal("Remove rust.opj from the project? The file itself stays on disk.", question.Message);
        Assert.Equal(["B in custom.opj builds on A, which only rust.opj has. It is then applied on its own."], question.Details);
        Assert.Equal(("Remove", "Cancel"), (question.Accept, question.Cancel));
        Assert.False(session.CanUndo);

        _dialogs.DetailsAnswer = true;
        await list.RemoveCommand.ExecuteAsync(Row(list, "rust.opj"));

        Assert.Equal(["custom.opj"], Files(list));
    }

    [Fact]
    public async Task Removing_a_file_with_changes_that_are_not_saved_says_they_will_be_lost()
    {
        var session = await OpenAsync(Layer("rust", Hook("A")), Layer("custom", Hook("B")));
        var list = ListOf(Shell(session));
        var file = _temp.Combine("p", "custom.opj");
        var bytes = await File.ReadAllBytesAsync(file, Token);
        session.Apply("edit", static project => HookEdits.UpdateSimple(project, Hook("B").Id, static hook => hook with { InjectionIndex = 9 }));
        _dialogs.DetailsAnswer = false;

        await list.RemoveCommand.ExecuteAsync(Row(list, "custom.opj"));

        var question = Assert.Single(_dialogs.DetailQuestions);
        Assert.Equal(["custom.opj has changes that are not saved. They will be lost: the file stays as it was last saved."], question.Details);
        Assert.Equal(("Remove", "Cancel"), (question.Accept, question.Cancel));
        Assert.Equal(["rust.opj", "custom.opj"], Files(list));
        Assert.Equal(9, IndexOf(session, "B"));

        // The other file has none.
        await list.RemoveCommand.ExecuteAsync(Row(list, "rust.opj"));
        Assert.Single(_dialogs.DetailQuestions);
        session.Undo();

        _dialogs.DetailsAnswer = true;
        await list.RemoveCommand.ExecuteAsync(Row(list, "custom.opj"));
        await session.SaveAsync(Token);

        Assert.Equal(["rust.opj"], Files(list));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(file, Token));
    }

    // A deleted hook is no longer in the layer to be asked about.
    [Fact]
    public async Task Removing_a_file_a_hook_was_deleted_from_asks_until_the_project_is_saved()
    {
        var session = await OpenAsync(Layer("rust", Hook("A")), Layer("custom", Hook("B"), Hook("C")));
        var list = ListOf(Shell(session));
        session.Apply("delete", static project => HookEdits.RemoveHook(project, Hook("C").Id));
        _dialogs.DetailsAnswer = false;

        await list.RemoveCommand.ExecuteAsync(Row(list, "custom.opj"));

        Assert.Single(_dialogs.DetailQuestions);
        Assert.Equal(["rust.opj", "custom.opj"], Files(list));

        await session.SaveAsync(Token);
        await list.RemoveCommand.ExecuteAsync(Row(list, "custom.opj"));

        Assert.Single(_dialogs.DetailQuestions);
        Assert.Equal(["rust.opj"], Files(list));
    }

    // A file that joined is compared with what was read from it, a new one with nothing.
    [Fact]
    public async Task Removing_a_file_that_joined_asks_only_once_it_holds_something_the_disk_does_not()
    {
        var session = await OpenAsync(Layer("rust", Hook("A")));
        var list = ListOf(Shell(session));
        _picker.Answer(await WriteFileAsync("team.opj", Layer("team", Hook("T"))));
        await list.AddCommand.ExecuteAsync(null);
        _picker.Answer(_temp.Combine("p", "custom.opj"));
        await list.CreateCommand.ExecuteAsync(null);
        _dialogs.DetailsAnswer = false;

        // Neither holds anything that is only in memory.
        await list.RemoveCommand.ExecuteAsync(Row(list, "custom.opj"));
        await list.RemoveCommand.ExecuteAsync(Row(list, "team.opj"));
        Assert.Empty(_dialogs.DetailQuestions);
        Assert.Equal(["rust.opj"], Files(list));
        session.Undo();
        session.Undo();

        session.Apply("edit", static project => HookEdits.UpdateSimple(project, Hook("T").Id, static hook => hook with { InjectionIndex = 9 }));
        session.Apply("add", static project => project with { Layers = project.Layers.SetItem(2, project.Layers[2] with { Manifests = Layer("custom", Hook("N")).Manifests }) });
        await list.RemoveCommand.ExecuteAsync(Row(list, "team.opj"));
        await list.RemoveCommand.ExecuteAsync(Row(list, "custom.opj"));

        Assert.Equal(
            [
                "team.opj has changes that are not saved. They will be lost: the file stays as it was last saved.",
                "custom.opj has changes that are not saved. They will be lost.",
            ],
            _dialogs.DetailQuestions.SelectMany(static question => question.Details));
        Assert.Equal(["rust.opj", "team.opj", "custom.opj"], Files(list));
    }

    // ------------------------------------------------------------------------------------------------------------------------ adding

    [Fact]
    public async Task Add_puts_the_file_at_the_end()
    {
        var session = await OpenAsync(Layer("rust", Hook("A")));
        var list = ListOf(Shell(session));
        _picker.Answer(await WriteFileAsync("team.opj", Layer("team", Hook("T"))));

        await list.AddCommand.ExecuteAsync(null);

        var call = Assert.Single(_picker.Calls);
        Assert.Equal(("open", "Add layer file"), (call.Kind, call.Title));
        Assert.Equal("*.opj", Assert.Single(call.Filters!).Pattern);
        Assert.Equal(["rust.opj", "team.opj"], Files(list));
        Assert.Equal("1 hook", list.Rows[1].Summary);
        Assert.Equal("../team.opj", session.Layers.Paths[1]);
        Assert.Empty(_dialogs.Confirmations);
        Assert.Empty(_dialogs.Errors);
    }

    [Fact]
    public async Task Add_asks_before_an_old_format_file_joins()
    {
        var session = await OpenAsync(Layer("rust", Hook("A")));
        var list = ListOf(Shell(session));
        var file = _temp.Combine("custom.opj");
        await ProjectFile.ExportLegacyAsync(file, new LayerMerger().Merge(new Project("Old", @"C:\Game\Managed", null, [Layer("old", Hook("T"))])), Token);
        _dialogs.ConfirmAnswer = false;
        _picker.Answer(file);

        await list.AddCommand.ExecuteAsync(null);

        Assert.Equal(
            "custom.opj is in the old format. Saving the project rewrites it in the new format, which the old patcher cannot read; the previous file is kept once as .bak. Add it?",
            Assert.Single(_dialogs.Confirmations).Message);

        // Saying yes rewrites the file, so a stray Enter says no.
        Assert.Equal(ConfirmDefault.Cancel, Assert.Single(_dialogs.ConfirmDefaults));
        Assert.False(session.CanUndo);

        _dialogs.ConfirmAnswer = true;
        _picker.Answer(file);
        await list.AddCommand.ExecuteAsync(null);

        Assert.Equal(["rust.opj", "custom.opj"], Files(list));
    }

    [Fact]
    public async Task Add_says_what_of_a_file_could_not_be_read()
    {
        var session = await OpenAsync(Layer("rust", Hook("A")));
        var list = ListOf(Shell(session));
        var file = await WriteFileAsync("partly.opj", Layer("partly", Hook("T")));
        var text = await File.ReadAllTextAsync(file, Token);
        var at = text.IndexOf("\"hooks\": [", StringComparison.Ordinal);
        Assert.True(at >= 0);
        await File.WriteAllTextAsync(file, text.Insert(at + "\"hooks\": [".Length, "{ \"type\": \"NoSuchKind\", \"name\": \"Lost\" },"), Token);
        _dialogs.DetailsAnswer = false;
        _picker.Answer(file);

        await list.AddCommand.ExecuteAsync(null);

        var question = Assert.Single(_dialogs.DetailQuestions);
        Assert.Equal("Part of partly.opj could not be read, and saving the project takes it out of the file. Add it anyway?", question.Message);
        Assert.StartsWith("partly.opj: ", Assert.Single(question.Details), StringComparison.Ordinal);
        Assert.False(session.CanUndo);

        _dialogs.DetailsAnswer = true;
        _picker.Answer(file);
        await list.AddCommand.ExecuteAsync(null);

        Assert.Equal(["rust.opj", "partly.opj"], Files(list));
    }

    [Fact]
    public async Task Add_says_why_a_file_cannot_be_used()
    {
        var session = await OpenAsync(Layer("rust", Hook("A")));
        var list = ListOf(Shell(session));
        _picker.Answer(_temp.Combine("p", "rust.opj"));
        _picker.Answer(_temp.Combine("nothing.opj"));

        await list.AddCommand.ExecuteAsync(null);
        await list.AddCommand.ExecuteAsync(null);

        Assert.Equal(
            [("Add layer file", "rust.opj is in the list already."), ("Add layer file", "nothing.opj does not exist. Use New layer file to create it.")],
            _dialogs.Errors);
        Assert.False(session.CanUndo);
    }

    // ------------------------------------------------------------------------------------------------------------------------ creating

    [Fact]
    public async Task Create_adds_an_empty_file_that_the_save_writes()
    {
        var session = await OpenAsync(Layer("rust", Hook("A")));
        var shell = Shell(session);
        var list = ListOf(shell);
        var file = _temp.Combine("p", "custom.opj");
        _picker.Answer(_temp.Combine("p", "custom"));

        await list.CreateCommand.ExecuteAsync(null);

        var call = Assert.Single(_picker.Calls);
        Assert.Equal(("save", "New layer file", "custom.opj"), (call.Kind, call.Title, call.SuggestedName));
        Assert.Equal(["rust.opj", "custom.opj"], Files(list));
        Assert.Equal("0 hooks", list.Rows[1].Summary);
        Assert.Equal("custom.opj is written when the project is saved", shell.Notice);
        Assert.False(File.Exists(file));

        await session.SaveAsync(Token);

        Assert.True(File.Exists(file));
        var document = await ProjectFile.LoadDocumentAsync(session.FilePath!, Token);
        Assert.Equal(["rust.opj", "custom.opj"], document.LayerPaths);
        Assert.Equal("custom", document.Project!.Layers[1].Name);
    }

    [Fact]
    public async Task Create_refuses_a_file_that_exists()
    {
        var session = await OpenAsync(Layer("rust", Hook("A")));
        var list = ListOf(Shell(session));
        _picker.Answer(await WriteFileAsync("custom.opj", Layer("custom", Hook("T"))));

        await list.CreateCommand.ExecuteAsync(null);

        Assert.Equal(("New layer file", "custom.opj already exists. Use Add layer file to use it."), Assert.Single(_dialogs.Errors));
        Assert.False(session.CanUndo);
    }

    [Fact]
    public async Task Cancelling_a_picker_changes_nothing()
    {
        var session = await OpenAsync(Layer("rust", Hook("A")));
        var list = ListOf(Shell(session));

        await list.AddCommand.ExecuteAsync(null);
        await list.CreateCommand.ExecuteAsync(null);

        Assert.Equal(2, _picker.Calls.Count);
        Assert.Empty(_dialogs.Errors);
        Assert.Empty(_dialogs.Confirmations);
        Assert.False(session.CanUndo);
        Assert.True(list.AddCommand.CanExecute(null));
    }

    [Fact]
    public async Task While_a_picker_is_open_no_other_one_opens()
    {
        var list = ListOf(Shell(await OpenAsync(Layer("rust", Hook("A")))));
        var gate = new TaskCompletionSource();
        _picker.Gate = gate.Task;

        var adding = list.AddCommand.ExecuteAsync(null);

        Assert.False(list.AddCommand.CanExecute(null));
        Assert.False(list.CreateCommand.CanExecute(null));
        gate.SetResult();
        await adding;
        Assert.True(list.CreateCommand.CanExecute(null));
    }

    // ------------------------------------------------------------------------------------------------------------------------ refusing

    [Fact]
    public async Task A_locked_list_says_why()
    {
        var (session, _) = await EditorCorpus.OpenBareOpjAsync(_temp, ct: Token);
        var list = ListOf(Shell(session));

        Assert.Equal("Save the project first, then add layer files.", list.LockedReason);
        Assert.False(list.AddCommand.CanExecute(null));
        Assert.False(list.CreateCommand.CanExecute(null));
        Assert.All(list.Rows, row =>
        {
            Assert.False(list.MoveUpCommand.CanExecute(row));
            Assert.False(list.MoveDownCommand.CanExecute(row));
            Assert.False(list.RemoveCommand.CanExecute(row));
        });

        var changed = new List<string?>();
        list.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        await session.SaveAsAsync(_temp.Combine("saved", "game.opproj"), cancellationToken: Token);

        Assert.Null(list.LockedReason);
        Assert.Contains(nameof(LayerListViewModel.LockedReason), changed);
        Assert.True(list.AddCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_change_of_the_list_is_refused_while_a_save_runs()
    {
        var session = await OpenAsync(Layer("rust", Hook("A")), Layer("custom", Hook("B")));
        var shell = Shell(session);
        var list = ListOf(shell);
        var gate = new TaskCompletionSource();
        _picker.SaveGate = gate.Task;
        var saving = shell.SaveAsCommand.ExecuteAsync(null);
        Assert.True(shell.IsBusy);

        list.MoveUpCommand.Execute(Row(list, "custom.opj"));

        Assert.Equal("A save is in progress.", shell.Error);
        Assert.False(session.CanUndo);
        gate.SetResult();
        await saving;
    }

    [Fact]
    public async Task A_disposed_editor_stops_following_the_project()
    {
        var session = await OpenAsync(Layer("rust", Hook("A")), Layer("custom", Hook("B")));
        var shell = Shell(session);
        var list = ListOf(shell);

        shell.Dispose();
        session.ApplyLayers("Move layer file", static stack => stack.Move(0, 1));

        Assert.Equal(["rust.opj", "custom.opj"], Files(list));
    }

    // ------------------------------------------------------------------------------------------------------------------------ what follows the list

    [Fact]
    public async Task A_clone_of_an_added_file_takes_the_category_of_its_first_hook_in_the_same_edit()
    {
        var session = await OpenAsync(Layer("rust", Hook("A", category: "Player")));
        var shell = Shell(session);
        var list = ListOf(shell);
        _picker.Answer(await WriteFileAsync("team.opj", Layer("team", Hook("B", 2, "A", "Server"))));

        await list.AddCommand.ExecuteAsync(null);

        Assert.Equal("Player", session.Project.Layers[1].Manifests[0].Hooks[0].Category);
        Assert.Equal("1 clone category now matches its first hook", shell.Notice);
        Assert.True(session.Undo());
        Assert.False(session.CanUndo);
        Assert.Single(session.Project.Layers);
    }

    [Fact]
    public async Task A_reorder_keeps_the_clone_categories_matched()
    {
        // The override in custom puts A in another category, which the clone follows; applied first, custom is overridden and A is in Player again.
        var session = await OpenAsync(Layer("rust", Hook("A", category: "Player")), Layer("custom", Hook("A", category: "Server"), Hook("B", 2, "A", "Server")));
        var list = ListOf(Shell(session));

        list.MoveUpCommand.Execute(Row(list, "custom.opj"));

        Assert.Equal("Player", session.Project.Layers[0].Manifests[0].Hooks.Single(static hook => hook.Name == "B").Category);
        Assert.True(session.Undo());
        Assert.False(session.CanUndo);
        Assert.False(session.IsDirty);
    }

    [Fact]
    public async Task The_layer_filter_of_the_hook_list_follows_its_file()
    {
        var session = await OpenAsync(Layer("rust", Hook("A")), Layer("custom", Hook("B")), Layer("team", Hook("C")));
        var shell = Shell(session);
        var list = ListOf(shell);
        var hooks = shell.HookList;
        hooks.SelectedLayer = hooks.LayerChoices[2];
        // The hooks the filter matches, without the rows that are shown only for their chain.
        string[] Shown() => [.. hooks.Items.Where(static row => !row.IsFilteredOut).Select(static row => row.Name)];
        Assert.Equal(["B"], Shown());

        list.MoveUpCommand.Execute(Row(list, "custom.opj"));

        Assert.Equal(new LayerChoice(0, "custom.opj"), hooks.SelectedLayer);
        Assert.Equal(["B"], Shown());

        session.Undo();
        Assert.Equal(new LayerChoice(1, "custom.opj"), hooks.SelectedLayer);
        Assert.Equal(["B"], Shown());

        await list.RemoveCommand.ExecuteAsync(Row(list, "custom.opj"));

        Assert.Equal(new LayerChoice(null, "All layer files"), hooks.SelectedLayer);
        Assert.Equal(["A", "C"], Shown());

        // It comes back with everything shown: the choice is not kept for a file that left.
        session.Undo();
        Assert.Equal(new LayerChoice(null, "All layer files"), hooks.SelectedLayer);
        Assert.Equal(["A", "B", "C"], Shown());
    }
}
