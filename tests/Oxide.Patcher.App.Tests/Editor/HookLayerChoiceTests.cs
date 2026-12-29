using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.Projects;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// "Save to" of a hook that is not saved yet, and overriding a saved one in a later layer file, as the editor of the hook offers them.
/// </summary>
public sealed class HookLayerChoiceTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeDialogService _dialogs = new();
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

    private static HookId Id(string name) => HookChains.On(name).Id;

    private static Layer Layer(string name, params HookDefinition[] hooks) =>
        new(name, LayerRole.Base, false, "build-1", hooks.Length == 0 ? [] : [new Manifest(EditorCorpus.Main, [.. hooks], [], [])]);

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
        var shell = new EditorViewModel(session, _dialogs, new FakeFilePickerService(), new FakeWindowService(), new FakeGameAssemblyService(), new FakePatchRunner());
        _disposables.Add(shell);

        return shell;
    }

    private static SimpleHookEditorViewModel Open(EditorViewModel shell, HookId id)
    {
        shell.OpenHookCommand.Execute(id);

        return Editor(shell);
    }

    private static SimpleHookEditorViewModel Editor(EditorViewModel shell) => Assert.IsType<SimpleHookEditorViewModel>(shell.SelectedTab!.Content);

    // A hook added the way "Add hook" does it, which no file has yet.
    private static HookId Add(ProjectSession session, int layer, HookDefinition? after = null)
    {
        var added = default(HookId);
        session.Apply("add", project =>
        {
            var (next, id) = HookEdits.AddToMethod(project, new MethodKey(EditorCorpus.Main, "BasePlayer", EditorCorpus.Hurt), new NewHookPlace(0, IndexBase.Original), "hash=", after, layer);
            added = id;

            return next;
        });

        return added;
    }

    private static HookDefinition[] In(ProjectSession session, int layer) => [.. session.Project.Layers[layer].Manifests.SelectMany(static manifest => manifest.Hooks)];

    private static string[] Texts(IReadOnlyList<LayerChoice> choices) => [.. choices.Select(static choice => choice.Text)];

    private static HookDefinition Saved(ProjectSession session, string name) =>
        Assert.Single(session.Project.Layers[0].Manifests.SelectMany(static manifest => manifest.Hooks), hook => hook.Name == name);

    // --------------------------------------------------------------------------------------------------------------------------- Save to

    [Fact]
    public async Task A_new_hook_moves_between_the_files_until_it_is_saved()
    {
        var session = await OpenAsync(Layer("rust", HookChains.On("A")), Layer("custom"));
        var shell = Shell(session);
        var id = Add(session, 0, Saved(session, "A"));
        var editor = Open(shell, id);

        Assert.True(editor.IsNew);
        Assert.Equal(["rust.opj", "custom.opj"], Texts(editor.SaveToChoices));
        Assert.Equal("rust.opj", editor.SaveTo!.Text);
        Assert.Empty(editor.OverrideChoices);
        Assert.False(editor.CreateOverrideCommand.CanExecute(null));
        editor.Description = "typed, not applied";

        editor.SaveTo = editor.SaveToChoices[1];

        Assert.Same(editor, Editor(shell));
        Assert.False(editor.IsDetached);
        Assert.Equal(id, Assert.Single(In(session, 1)).Id);
        Assert.Equal(["A"], In(session, 0).Select(static hook => hook.Name));
        Assert.Equal((1, "custom.opj", "custom"), (editor.LayerIndex, editor.LayerFileName, editor.LayerName));
        Assert.Equal("custom.opj", editor.SaveTo!.Text);
        Assert.Equal("typed, not applied", editor.Description);
        Assert.True(editor.HasPendingEdits);

        // The move is one edit of its own; what was typed is not in it.
        session.Undo();
        Assert.Empty(In(session, 1));
        Assert.Equal(["rust.opj"], [Editor(shell).SaveTo!.Text]);
        session.Redo();

        editor = Editor(shell);
        editor.SaveTo = editor.SaveToChoices[0];
        Assert.Equal(2, In(session, 0).Length);
        Assert.Empty(In(session, 1));

        await session.SaveAsync(Token);

        Assert.False(editor.IsNew);
        Assert.Empty(editor.SaveToChoices);
        Assert.Null(editor.SaveTo);
    }

    [Fact]
    public async Task A_saved_hook_has_no_Save_to()
    {
        var session = await OpenAsync(Layer("rust", HookChains.On("A")), Layer("custom"));
        var shell = Shell(session);
        var editor = Open(shell, Id("A"));

        Assert.False(editor.IsNew);
        Assert.Empty(editor.SaveToChoices);
        Assert.Null(editor.SaveTo);

        // Changed and not saved is still not new.
        editor.Description = "changed";
        Assert.True(editor.Commit());
        Assert.False(session.IsSaved(Id("A")));
        Assert.False(editor.IsNew);
        Assert.Empty(editor.SaveToChoices);
    }

    [Fact]
    public async Task A_hook_of_an_added_layer_file_is_not_new()
    {
        var session = await OpenAsync(Layer("rust"), Layer("custom"));
        var shell = Shell(session);
        await new OpjLayerStore(_temp.Combine("p", "team.opj")).SaveAsync(Layer("team", HookChains.On("A")), Token);
        var check = await session.ReadLayerFileAsync(_temp.Combine("p", "team.opj"), Token);
        _ = session.ApplyLayers("add", stack => stack.Add(check.Layer!, check.StoredPath));

        var editor = Open(shell, Id("A"));

        Assert.False(editor.IsNew);
        Assert.Empty(editor.SaveToChoices);
    }

    [Fact]
    public async Task A_file_before_the_hook_it_builds_on_is_not_offered()
    {
        var session = await OpenAsync(Layer("rust"), Layer("team", HookChains.On("A")), Layer("custom"));
        var shell = Shell(session);
        var after = Assert.Single(session.Project.Layers[1].Manifests.SelectMany(static manifest => manifest.Hooks));
        var id = Add(session, 1, after);

        var editor = Open(shell, id);

        Assert.Equal(["team.opj", "custom.opj"], Texts(editor.SaveToChoices));

        // One that another new hook builds on does not go past that one.
        var second = Add(session, 1, Assert.Single(In(session, 1), hook => hook.Id == id));
        Assert.Empty(editor.SaveToChoices);
        Assert.Equal(["team.opj", "custom.opj"], Texts(Open(shell, second).SaveToChoices));
    }

    // --------------------------------------------------------------------------------------------------------------------------- overrides

    [Fact]
    public async Task A_saved_hook_is_offered_the_later_files_the_last_one_first()
    {
        var session = await OpenAsync(Layer("rust", HookChains.On("A")), Layer("team"), Layer("custom"));
        var shell = Shell(session);

        var editor = Open(shell, Id("A"));

        Assert.Equal("In rust.opj.", editor.OverrideTitle);
        Assert.Equal(["team.opj", "custom.opj"], Texts(editor.OverrideChoices));
        Assert.Equal("custom.opj", editor.OverrideTarget!.Text);
        Assert.True(editor.PicksOverrideTarget);
        Assert.Equal("Create override", editor.OverrideLabel);
        Assert.True(editor.CreateOverrideCommand.CanExecute(null));

        // The choice stays through an edit; a list view may hand over null while its items change.
        editor.OverrideTarget = editor.OverrideChoices[0];
        editor.OverrideTarget = null;
        editor.Description = "changed";
        Assert.True(editor.Commit());
        Assert.Equal("team.opj", editor.OverrideTarget!.Text);

        editor.CreateOverrideCommand.Execute(null);

        Assert.Equal(Id("A"), Assert.Single(In(session, 1)).Id);
        Assert.Empty(In(session, 2));
    }

    [Fact]
    public async Task With_one_later_file_the_button_names_it()
    {
        var session = await OpenAsync(Layer("rust", HookChains.On("A")), Layer("custom"));

        var editor = Open(Shell(session), Id("A"));

        Assert.Equal(["custom.opj"], Texts(editor.OverrideChoices));
        Assert.False(editor.PicksOverrideTarget);
        Assert.Equal("Override in custom.opj", editor.OverrideLabel);
    }

    [Fact]
    public async Task Pending_text_goes_into_the_override_not_into_the_earlier_file()
    {
        var session = await OpenAsync(Layer("rust", HookChains.On("A")), Layer("custom"));
        var shell = Shell(session);
        var editor = Open(shell, Id("A"));
        var rust = session.Project.Layers[0];
        editor.Description = "only for custom";
        editor.ArgumentBehavior = ArgumentBehavior.JustThis;

        editor.CreateOverrideCommand.Execute(null);

        Assert.Same(editor, Editor(shell));
        Assert.Equal(rust, session.Project.Layers[0]);
        var copy = Assert.IsType<SimpleHook>(Assert.Single(In(session, 1)));
        Assert.Equal(("only for custom", ArgumentBehavior.JustThis), (copy.Description, copy.ArgumentBehavior));
        Assert.False(editor.HasPendingEdits);
        Assert.Equal((1, "custom.opj", "Overrides rust.opj"), (editor.LayerIndex, editor.LayerFileName, editor.OverrideText));
        Assert.Equal("Override of A created in custom.opj", shell.Notice);

        // One edit: undoing it takes the override and the text away together.
        session.Undo();
        Assert.False(session.CanUndo);
        Assert.Empty(In(session, 1));
        Assert.Equal(rust, session.Project.Layers[0]);
    }

    // Clones follow the category of the first hook of their chain; the version that is overridden stays as it is, whatever is done to the override.
    [Fact]
    public async Task A_category_typed_for_the_first_hook_of_a_chain_goes_to_the_override_and_the_clones_not_to_the_overridden_version()
    {
        var session = await OpenAsync(Layer("rust", HookChains.On("A") with { Category = "Player" }, HookChains.On("B", "A", 1) with { Category = "Player" }), Layer("custom"));
        var shell = Shell(session);
        var editor = Open(shell, Id("A"));
        var overridden = Saved(session, "A");
        editor.Category = "Server";

        editor.CreateOverrideCommand.Execute(null);

        Assert.Equal(overridden, Saved(session, "A"));
        Assert.Equal("Server", Assert.Single(In(session, 1)).Category);
        Assert.Equal("Server", Saved(session, "B").Category);

        editor.Category = "Other";
        Assert.True(editor.Commit());

        Assert.Equal(overridden, Saved(session, "A"));
        Assert.Equal("Other", Assert.Single(In(session, 1)).Category);
        Assert.Equal("Other", Saved(session, "B").Category);

        // Once the override is gone the earlier version applies again, and the chain with it.
        session.Apply("delete", project => HookEdits.RemoveHook(project, Id("A")));
        Assert.Equal(overridden, Saved(session, "A"));
        Assert.Equal("Player", Saved(session, "B").Category);
    }

    [Fact]
    public async Task Pending_instructions_go_into_the_override()
    {
        var hook = EditorCorpus.Modify("M", EditorCorpus.Main, "BasePlayer", EditorCorpus.Hurt) with { IndexBase = IndexBase.Original };
        var session = await OpenAsync(Layer("rust", hook), Layer("custom"));
        var shell = Shell(session);
        shell.OpenHookCommand.Execute(hook.Id);
        var editor = Assert.IsType<ModifyHookEditorViewModel>(shell.SelectedTab!.Content);
        var rust = session.Project.Layers[0];
        editor.Instructions[0].OpCode = "ret";
        Assert.True(editor.HasPendingEdits);

        editor.CreateOverrideCommand.Execute(null);

        Assert.Equal(rust, session.Project.Layers[0]);
        Assert.Equal("ret", Assert.Single(Assert.IsType<ModifyHook>(Assert.Single(In(session, 1))).Instructions).OpCode);
        Assert.False(editor.HasPendingEdits);
        Assert.Equal("ret", Assert.Single(editor.Instructions).OpCode);
    }

    // Text that is no number is no pending value, so making the override would drop it from its box without a word.
    [Theory]
    [InlineData("abc")]
    [InlineData("")]
    public async Task Index_text_that_is_no_number_makes_no_override(string text)
    {
        var session = await OpenAsync(Layer("rust", HookChains.On("A")), Layer("custom"));
        var editor = Open(Shell(session), Id("A"));
        var asked = 0;
        editor.CreateOverrideCommand.CanExecuteChanged += (_, _) => asked++;
        editor.Description = "typed";

        editor.InjectionIndexText = text;

        Assert.False(editor.CreateOverrideCommand.CanExecute(null));
        Assert.NotEqual(0, asked);
        editor.CreateOverrideCommand.Execute(null);
        Assert.False(session.CanUndo);
        Assert.Equal(text, editor.InjectionIndexText);
        Assert.NotNull(editor.InjectionIndexError);

        asked = 0;
        editor.InjectionIndexText = "0";
        Assert.True(editor.CreateOverrideCommand.CanExecute(null));
        Assert.NotEqual(0, asked);
    }

    [Fact]
    public async Task A_value_that_cannot_be_applied_makes_no_override()
    {
        var session = await OpenAsync(Layer("rust", HookChains.On("A")), Layer("custom"));
        var editor = Open(Shell(session), Id("A"));
        editor.HookName = string.Empty;

        Assert.False(editor.CreateOverrideCommand.CanExecute(null));
        editor.CreateOverrideCommand.Execute(null);

        Assert.False(session.CanUndo);
        Assert.True(editor.HasPendingEdits);

        editor.HookName = "Named";
        Assert.True(editor.CreateOverrideCommand.CanExecute(null));
    }

    [Fact]
    public async Task Edits_after_it_go_to_the_override()
    {
        var session = await OpenAsync(Layer("rust", HookChains.On("A")), Layer("custom"));
        var shell = Shell(session);
        var editor = Open(shell, Id("A"));
        var rust = session.Project.Layers[0];
        editor.CreateOverrideCommand.Execute(null);

        editor.Description = "later";
        Assert.True(editor.Commit());

        Assert.Equal(rust, session.Project.Layers[0]);
        Assert.Equal("later", Assert.Single(In(session, 1)).Description);
    }

    [Fact]
    public async Task A_hook_that_is_an_override_already_offers_no_other()
    {
        var session = await OpenAsync(Layer("rust", HookChains.On("A")), Layer("team", HookChains.On("A") with { InjectionIndex = 3 }), Layer("custom"));

        var editor = Open(Shell(session), Id("A"));

        Assert.True(editor.IsOverride);
        Assert.Empty(editor.OverrideChoices);
        Assert.Null(editor.OverrideTarget);
        Assert.False(editor.CreateOverrideCommand.CanExecute(null));
    }

    [Fact]
    public async Task Deleting_the_override_brings_the_earlier_version_back()
    {
        var session = await OpenAsync(Layer("rust", HookChains.On("A")), Layer("custom"));
        var shell = Shell(session);
        var editor = Open(shell, Id("A"));
        var rust = session.Project.Layers[0];
        editor.CreateOverrideCommand.Execute(null);
        editor.Description = "gone again";
        Assert.True(editor.Commit());

        editor.AskToDeleteCommand.Execute(null);
        Assert.Equal("Only the version in custom.opj is removed. The one in rust.opj applies again.", editor.DeleteNote);
        editor.DeleteCommand.Execute(null);

        var again = Editor(shell);
        Assert.NotSame(editor, again);
        Assert.Equal((0, null, false), (again.LayerIndex, again.Description, again.IsOverride));
        Assert.Equal(["custom.opj"], Texts(again.OverrideChoices));
        Assert.Equal(rust, session.Project.Layers[0]);
    }

    [Fact]
    public async Task With_one_layer_file_neither_shows()
    {
        var session = await OpenAsync(Layer("rust", HookChains.On("A")));
        var shell = Shell(session);

        var editor = Open(shell, Id("A"));
        Assert.Empty(editor.OverrideChoices);
        Assert.Empty(editor.SaveToChoices);

        var added = Open(shell, Add(session, 0, Saved(session, "A")));
        Assert.True(added.IsNew);
        Assert.Empty(added.SaveToChoices);
        Assert.Empty(added.OverrideChoices);
    }

    [Fact]
    public async Task The_choices_follow_the_list_of_layer_files()
    {
        var session = await OpenAsync(Layer("rust", HookChains.On("A")));
        var editor = Open(Shell(session), Id("A"));
        var changed = new List<string?>();
        editor.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        Assert.Empty(editor.OverrideChoices);

        _ = session.ApplyLayers("add", static stack => stack.Add(new Layer("custom", LayerRole.Custom, false, "build-1", []), "custom.opj"));

        Assert.Equal(["custom.opj"], Texts(editor.OverrideChoices));
        Assert.Contains(nameof(HookEditorViewModel.OverrideChoices), changed);
    }
}
