using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.Projects;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// What an edit does beside what it was asked for: a change of the layer files or a moved hook shifts what the injection index of a later hook counts, which is said, and a
/// change of the layer files leaves what is typed in the open hook tabs alone, or asks first.
/// </summary>
public sealed class LayerEditEffectTests : IDisposable
{
    private const string _oneB = "The injection index of B counts what earlier hooks add, and they changed: check where it lands.";
    private const string _lost = "The open tab of 'A' holds a value that can't be applied yet. It will be lost.";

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

    private static SimpleHook Original(string name, int index = 1) =>
        EditorCorpus.Simple(name, EditorCorpus.Main, "BasePlayer", EditorCorpus.Hurt) with { InjectionIndex = index, IndexBase = IndexBase.Original };

    private static SimpleHook Modified(string name, int index = 2) => Original(name, index) with { IndexBase = IndexBase.Modified };

    private static ModifyHook Il(string name) => EditorCorpus.Modify(name, EditorCorpus.Main, "BasePlayer", EditorCorpus.Hurt) with { IndexBase = IndexBase.Original };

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

    private static LayerRow Row(LayerListViewModel list, string file) => Assert.Single(list.Rows, row => row.FileName == file);

    private static string[] Files(LayerListViewModel list) => [.. list.Rows.Select(static row => row.FileName)];

    private static HookEditorViewModel Open(EditorViewModel shell, HookDefinition hook)
    {
        shell.OpenHookCommand.Execute(hook.Id);

        return Editor(shell);
    }

    private static HookEditorViewModel Editor(EditorViewModel shell) => Assert.IsAssignableFrom<HookEditorViewModel>(shell.SelectedTab!.Content);

    // ------------------------------------------------------------------------------------------------------------------------ the indexes of later hooks

    [Fact]
    public async Task Removing_a_file_a_later_hook_counts_asks_and_names_that_hook()
    {
        var session = await OpenAsync(Layer("rust", Original("A")), Layer("custom", Modified("B")));
        var list = ListOf(Shell(session));
        _dialogs.DetailsAnswer = false;

        await list.RemoveCommand.ExecuteAsync(Row(list, "rust.opj"));

        var question = Assert.Single(_dialogs.DetailQuestions);
        Assert.Equal("Remove rust.opj from the project? The file itself stays on disk.", question.Message);
        Assert.Equal([_oneB], question.Details);
        Assert.False(session.CanUndo);
    }

    [Fact]
    public async Task Moving_a_file_says_which_later_hooks_count_another_body()
    {
        var session = await OpenAsync(Layer("rust", Original("A")), Layer("custom", Modified("B")));
        var shell = Shell(session);
        var list = ListOf(shell);

        list.MoveDownCommand.Execute(Row(list, "rust.opj"));

        Assert.Equal("rust.opj is now applied after custom.opj · " + _oneB, shell.Notice);
        Assert.Empty(_dialogs.DetailQuestions);
    }

    [Fact]
    public async Task Several_hooks_are_named_and_many_are_counted()
    {
        var session = await OpenAsync(Layer("rust", Original("A")), Layer("custom", Modified("B"), Modified("C") with { Order = 1 }));
        var shell = Shell(session);
        var list = ListOf(shell);

        list.MoveDownCommand.Execute(Row(list, "rust.opj"));

        Assert.EndsWith(
            " · The injection indexes of B and C count what earlier hooks add, and they changed: check where they land.", shell.Notice, StringComparison.Ordinal);

        session = await OpenAsync(Layer("rust", Original("A")), Layer("custom", Modified("B"), Modified("C"), Modified("D"), Modified("E")));
        shell = Shell(session);
        list = ListOf(shell);

        list.MoveDownCommand.Execute(Row(list, "rust.opj"));

        Assert.EndsWith(
            " · The injection indexes of 4 hooks count what earlier hooks add, and they changed: check where they land.", shell.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_index_that_counts_the_original_body_is_not_warned_about()
    {
        var session = await OpenAsync(Layer("rust", Original("A")), Layer("custom", Original("B", 2)));
        var shell = Shell(session);
        var list = ListOf(shell);

        list.MoveDownCommand.Execute(Row(list, "rust.opj"));
        Assert.Equal("rust.opj is now applied after custom.opj", shell.Notice);
        await list.RemoveCommand.ExecuteAsync(Row(list, "custom.opj"));

        Assert.Empty(_dialogs.DetailQuestions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Moving_an_earlier_hook_says_which_later_ones_count_it(bool typed)
    {
        var first = Original("A");
        var session = await OpenAsync(Layer("rust", first, Modified("B")));
        var shell = Shell(session);
        var editor = Open(shell, first);

        if (typed)
        {
            editor.InjectionIndexText = "3";
            Assert.True(editor.Commit());
        }
        else
        {
            // What "Move hook here" and the arrows do.
            Assert.True(editor.MoveTo(new NewHookPlace(3, IndexBase.Original)));
        }

        Assert.Equal(_oneB, shell.Notice);
    }

    [Fact]
    public async Task A_typed_number_that_the_save_applies_is_warned_about_too()
    {
        var first = Original("A");
        var session = await OpenAsync(Layer("rust", first, Modified("B")));
        var shell = Shell(session);
        var editor = Open(shell, first);
        editor.InjectionIndexText = "3";

        await shell.SaveCommand.ExecuteAsync(null);

        Assert.False(session.IsDirty);
        Assert.Contains(_oneB, shell.Notice, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Moving_the_later_hook_or_editing_a_field_warns_about_nothing()
    {
        var later = Modified("B");
        var first = Original("A");
        var session = await OpenAsync(Layer("rust", first, later));
        var shell = Shell(session);

        Assert.True(Open(shell, later).MoveTo(new NewHookPlace(3, IndexBase.Modified)));
        Assert.Null(shell.Notice);

        var editor = Open(shell, first);
        editor.Description = "changed";
        Assert.True(editor.Commit());
        Assert.Null(shell.Notice);
    }

    // ------------------------------------------------------------------------------------------------------------------------ what is typed in open tabs

    // The name emptied holds back the description typed after it: neither is in the project.
    private static void TypeWhatCannotBeApplied(HookEditorViewModel editor)
    {
        if (editor is ModifyHookEditorViewModel il)
        {
            il.Instructions[0].OpCode = "bogus";
        }
        else
        {
            editor.HookName = string.Empty;
        }

        editor.Description = "typed";
    }

    private static void AssertStillTyped(HookEditorViewModel editor)
    {
        if (editor is ModifyHookEditorViewModel il)
        {
            Assert.Equal("bogus", il.Instructions[0].OpCode);
        }
        else
        {
            Assert.Equal(string.Empty, editor.HookName);
        }

        Assert.Equal("typed", editor.Description);
        Assert.True(editor.HasPendingEdits);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Moving_a_file_keeps_what_is_typed_in_the_tabs_of_its_hooks(bool il)
    {
        HookDefinition hook = il ? Il("A") : Original("A");
        var session = await OpenAsync(Layer("rust", hook), Layer("custom"));
        var shell = Shell(session);
        var list = ListOf(shell);
        var editor = Open(shell, hook);
        TypeWhatCannotBeApplied(editor);

        list.MoveDownCommand.Execute(Row(list, "rust.opj"));

        Assert.Equal(["custom.opj", "rust.opj"], Files(list));
        Assert.Same(editor, Editor(shell));
        Assert.False(editor.IsDetached);
        Assert.Equal((1, "rust.opj"), (editor.LayerIndex, editor.LayerFileName));
        AssertStillTyped(editor);
        Assert.Empty(_dialogs.DetailQuestions);

        session.Undo();

        Assert.Same(editor, Editor(shell));
        Assert.Equal(0, editor.LayerIndex);
        AssertStillTyped(editor);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Removing_an_earlier_file_keeps_what_is_typed(bool il)
    {
        HookDefinition hook = il ? Il("A") : Original("A");
        var session = await OpenAsync(Layer("rust"), Layer("custom", hook));
        var shell = Shell(session);
        var list = ListOf(shell);
        var editor = Open(shell, hook);
        TypeWhatCannotBeApplied(editor);

        await list.RemoveCommand.ExecuteAsync(Row(list, "rust.opj"));

        Assert.Equal(["custom.opj"], Files(list));
        Assert.Same(editor, Editor(shell));
        Assert.Equal((0, "custom.opj"), (editor.LayerIndex, editor.LayerFileName));
        AssertStillTyped(editor);
        Assert.Empty(_dialogs.DetailQuestions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Removing_the_file_of_a_tab_with_text_that_cannot_be_applied_asks_first(bool il)
    {
        HookDefinition hook = il ? Il("A") : Original("A");
        var session = await OpenAsync(Layer("rust", hook), Layer("custom"));
        var shell = Shell(session);
        var list = ListOf(shell);
        var editor = Open(shell, hook);
        TypeWhatCannotBeApplied(editor);
        _dialogs.DetailsAnswer = false;

        await list.RemoveCommand.ExecuteAsync(Row(list, "rust.opj"));

        Assert.Equal([_lost], Assert.Single(_dialogs.DetailQuestions).Details);
        Assert.False(session.CanUndo);
        Assert.Same(editor, Editor(shell));
        AssertStillTyped(editor);

        _dialogs.DetailsAnswer = true;
        await list.RemoveCommand.ExecuteAsync(Row(list, "rust.opj"));

        Assert.Equal(["custom.opj"], Files(list));
        Assert.Empty(shell.Tabs);
    }

    [Fact]
    public async Task Index_text_that_is_no_number_is_asked_about_too()
    {
        var hook = Original("A");
        var session = await OpenAsync(Layer("rust", hook), Layer("custom"));
        var shell = Shell(session);
        var list = ListOf(shell);
        Open(shell, hook).InjectionIndexText = "abc";
        _dialogs.DetailsAnswer = false;

        await list.RemoveCommand.ExecuteAsync(Row(list, "rust.opj"));

        Assert.Equal([_lost], Assert.Single(_dialogs.DetailQuestions).Details);
        Assert.Equal("abc", Editor(shell).InjectionIndexText);
    }

    // Both files have the hook: after the swap the tab is about the other version.
    [Fact]
    public async Task A_move_that_brings_up_another_version_asks_before_it_drops_what_is_typed()
    {
        var hook = Original("A");
        var session = await OpenAsync(Layer("rust", hook), Layer("custom", hook with { InjectionIndex = 4 }));
        var shell = Shell(session);
        var list = ListOf(shell);
        var editor = Open(shell, hook);
        TypeWhatCannotBeApplied(editor);
        _dialogs.DetailsAnswer = false;

        list.MoveUpCommand.Execute(Row(list, "custom.opj"));

        var question = Assert.Single(_dialogs.DetailQuestions);
        Assert.Equal(("Move layer file", "Move custom.opj before rust.opj?", "Move", "Cancel"), (question.Title, question.Message, question.Accept, question.Cancel));
        Assert.Equal([_lost], question.Details);
        Assert.False(session.CanUndo);
        AssertStillTyped(editor);

        _dialogs.DetailsAnswer = true;
        list.MoveUpCommand.Execute(Row(list, "custom.opj"));

        Assert.Equal(["custom.opj", "rust.opj"], Files(list));
        Assert.NotSame(editor, Editor(shell));
    }

    [Fact]
    public async Task Text_that_can_be_applied_goes_into_the_project_before_the_list_changes()
    {
        var hook = Original("A");
        var session = await OpenAsync(Layer("rust", hook), Layer("custom"));
        var shell = Shell(session);
        var list = ListOf(shell);
        var editor = Open(shell, hook);
        editor.Description = "typed";

        list.MoveDownCommand.Execute(Row(list, "rust.opj"));

        Assert.Equal("typed", session.Project.Layers[1].Manifests[0].Hooks[0].Description);
        Assert.Same(editor, Editor(shell));
        Assert.False(editor.HasPendingEdits);

        // The text and the move are one step each.
        session.Undo();
        session.Undo();
        Assert.False(session.CanUndo);
    }

    // Removed with what was typed still waiting, the file would lose it without a word: it is applied first, and then it is an unsaved change.
    [Fact]
    public async Task Removing_a_file_counts_text_not_yet_applied_as_a_change_that_is_not_saved()
    {
        var hook = Original("A");
        var session = await OpenAsync(Layer("rust", hook), Layer("custom"));
        var shell = Shell(session);
        var list = ListOf(shell);
        Open(shell, hook).Description = "typed";
        _dialogs.DetailsAnswer = false;

        await list.RemoveCommand.ExecuteAsync(Row(list, "rust.opj"));

        Assert.Equal(
            ["rust.opj has changes that are not saved. They will be lost: the file stays as it was last saved."],
            Assert.Single(_dialogs.DetailQuestions).Details);
    }
}
