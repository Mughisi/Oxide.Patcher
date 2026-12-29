using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// The category of a clone (a hook with a base hook) is that of the first hook of its chain: it is read-only, it follows the first hook, and a project whose clones differ is aligned as it
/// is opened, as one unsaved change.
/// </summary>
public sealed class CloneCategoryTests : IDisposable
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

    private static SimpleHook On(string name, string? baseName = null, string? category = null, int order = 0) =>
        HookChains.On(name, baseName, order) with { Category = category };

    private static HookId IdOf(string name) => On(name).Id;

    private static IEnumerable<HookDefinition> Stored(ProjectSession session) =>
        session.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks);

    // Every stored version of the hook, the lowest layer first.
    private static string?[] CategoriesOf(ProjectSession session, string name) =>
        [.. Stored(session).Where(hook => hook.Name == name).Select(static hook => hook.Category)];

    private EditorViewModel Shell(ProjectSession session)
    {
        var shell = new EditorViewModel(session, _dialogs, new FakeFilePickerService(), new FakeWindowService(), new FakeGameAssemblyService(), new FakePatchRunner());
        _disposables.Add(shell);

        return shell;
    }

    private static SimpleHookEditorViewModel Open(EditorViewModel shell, string name)
    {
        shell.OpenHookCommand.Execute(IdOf(name));

        return Assert.IsType<SimpleHookEditorViewModel>(shell.SelectedTab!.Content);
    }

    /// <summary>
    /// A, then B on A, then C on B (in the custom layer), with an override of A and of B there, and a hook of its own.
    /// </summary>
    private Task<ProjectSession> OpenChainAsync() =>
        EditorCorpus.OpenAsync(
            _temp,
            HookChains.Project(
                [On("A", category: "Player"), On("B", "A", "Player", 1), On("Alone", category: "Player", order: 2)],
                [On("A", category: "Player"), On("B", "A", "Player", 1), On("C", "B", "Player", 3)]),
            ct: Token);

    // ------------------------------------------------------------------------------------------------------------------------ the editor

    [Fact]
    public async Task A_clone_shows_the_category_of_its_first_hook_and_cannot_change_it()
    {
        var session = await OpenChainAsync();
        var editor = Open(Shell(session), "C");

        Assert.Equal("Player", editor.Category);
        Assert.True(editor.IsCategoryReadOnly);
        Assert.Equal("Set on A", editor.CategorySetOn);

        editor.Category = "Server";

        Assert.Equal("Player", editor.Category);
        Assert.False(editor.HasPendingEdits);
        Assert.False(editor.Commit());
        Assert.False(session.IsDirty);
    }

    [Theory]
    [InlineData("A")]
    [InlineData("Alone")]
    public async Task A_hook_that_builds_on_nothing_sets_its_own_category(string name)
    {
        var session = await OpenChainAsync();
        var editor = Open(Shell(session), name);

        Assert.Equal("Player", editor.Category);
        Assert.False(editor.IsCategoryReadOnly);
        Assert.Null(editor.CategorySetOn);
    }

    [Fact]
    public async Task Changing_the_first_hooks_category_changes_the_whole_chain_in_every_layer_as_one_undo_step_and_no_overridden_version()
    {
        var session = await OpenChainAsync();
        var editor = Open(Shell(session), "A");

        editor.Category = "Server";
        editor.Description = "the first";
        Assert.True(editor.Commit());

        // Of A and of B the version in rust is overridden: it stays as it is.
        Assert.Equal(["Player", "Server"], CategoriesOf(session, "A"));
        Assert.Equal(["Player", "Server"], CategoriesOf(session, "B"));
        Assert.Equal(["Server"], CategoriesOf(session, "C"));
        Assert.Equal(["Player"], CategoriesOf(session, "Alone"));
        Assert.False(editor.HasPendingEdits);

        Assert.True(session.Undo());
        Assert.False(session.CanUndo);
        Assert.False(session.IsDirty);
        Assert.Equal(["Player", "Player"], CategoriesOf(session, "B"));
    }

    [Fact]
    public async Task Another_change_of_the_first_hook_touches_no_clone()
    {
        var session = await EditorCorpus.OpenAsync(_temp, HookChains.Project([On("A", category: "Player"), On("B", "A", "Player", 1)]), ct: Token);
        var clone = Stored(session).Single(static hook => hook.Name == "B");
        var editor = Open(Shell(session), "A");

        editor.Description = "the first";
        Assert.True(editor.Commit());

        Assert.Same(clone, Stored(session).Single(static hook => hook.Name == "B"));
    }

    [Fact]
    public async Task An_open_clone_follows_the_category_and_keeps_what_is_typed()
    {
        var session = await OpenChainAsync();
        var shell = Shell(session);
        var clone = Open(shell, "C");
        var first = Open(shell, "A");
        clone.Description = "typed, not applied";

        first.Category = "Server";
        Assert.True(first.Commit());

        Assert.Equal("Server", clone.Category);
        Assert.Equal("typed, not applied", clone.Description);
        Assert.True(clone.Commit());
        Assert.Equal(["Server"], CategoriesOf(session, "C"));
        Assert.Equal("typed, not applied", Stored(session).Single(static hook => hook.Name == "C").Description);
    }

    [Fact]
    public async Task A_clone_whose_base_is_deleted_sets_its_own_category_again()
    {
        var session = await EditorCorpus.OpenAsync(_temp, HookChains.Project([On("A", category: "Player"), On("B", "A", "Player", 1)]), ct: Token);
        var editor = Open(Shell(session), "B");
        Assert.True(editor.IsCategoryReadOnly);

        session.Apply("delete", project => HookEdits.RemoveHook(project, IdOf("A")));

        Assert.False(editor.IsCategoryReadOnly);
        Assert.Null(editor.CategorySetOn);
        Assert.Equal("Player", editor.Category);
        editor.Category = "Server";
        Assert.True(editor.Commit());
        Assert.Equal(["Server"], CategoriesOf(session, "B"));
    }

    [Fact]
    public async Task A_broken_chain_is_two_separate_hooks()
    {
        // B builds on a hook that is not there; L and M build on each other; S on itself.
        var session = await EditorCorpus.OpenAsync(
            _temp,
            HookChains.Project([On("B", "Gone", "One"), On("L", "M", "Two", 1), On("M", "L", "Three", 2), On("S", "S", "Four", 3), On("Under", "B", "Five", 4)]),
            ct: Token);
        var shell = Shell(session);

        foreach (var (name, category) in new[] { ("B", "One"), ("L", "Two"), ("M", "Three"), ("S", "Four") })
        {
            var editor = Open(shell, name);
            Assert.False(editor.IsCategoryReadOnly);
            Assert.Null(editor.CategorySetOn);
            Assert.Equal(category, editor.Category);
        }

        var broken = Open(shell, "L");
        broken.Category = "Changed";
        Assert.True(broken.Commit());
        Assert.Equal(["Changed"], CategoriesOf(session, "L"));
        Assert.Equal(["Three"], CategoriesOf(session, "M"));

        // The hook on the one with the missing base still follows that one.
        Assert.Equal("Set on B", Open(shell, "Under").CategorySetOn);
        Assert.Equal(["One"], CategoriesOf(session, "Under"));
    }

    [Fact]
    public async Task A_clone_in_a_read_only_layer_is_shown_under_its_first_hook_but_left_as_it_is()
    {
        var project = HookChains.Project([On("A", category: "Player")], [On("B", "A", "Other", 1)]);
        project = project with { Layers = project.Layers.SetItem(1, project.Layers[1] with { ReadOnly = true }) };
        var session = await EditorCorpus.OpenAsync(_temp, project, ct: Token);

        Assert.False(session.IsDirty);
        Assert.Equal(0, session.CloneCategoriesAligned);
        var shell = Shell(session);
        var clone = Open(shell, "B");
        Assert.Equal("Player", clone.Category);
        Assert.Equal("Set on A", clone.CategorySetOn);
        Assert.Equal("Player", shell.HookList.Find(IdOf("B"))!.Category);

        var first = Open(shell, "A");
        first.Category = "Server";
        Assert.True(first.Commit());

        Assert.Equal(["Other"], CategoriesOf(session, "B"));
        Assert.Equal("Server", clone.Category);
        Assert.Equal("Server", shell.HookList.Find(IdOf("B"))!.Category);
    }

    // ------------------------------------------------------------------------------------------------------------------------ opening

    /// <summary>
    /// A in "Player"; B on it with another category, C on B (in the custom layer) with none.
    /// </summary>
    private static Project Differing() =>
        HookChains.Project([On("A", category: "Player"), On("B", "A", "Other", 1)], [On("C", "B", null, 2)]);

    [Fact]
    public async Task Opening_aligns_every_clone_with_its_first_hook_as_one_unsaved_change()
    {
        _ = await EditorCorpus.OpenAsync(_temp, Differing(), ct: Token);
        var written = _temp.Snapshot();

        var session = await ProjectSession.OpenAsync(_temp.Combine("project", "game.opproj"), Token);

        Assert.Equal(2, session.CloneCategoriesAligned);
        Assert.True(session.IsDirty);
        Assert.True(session.CanUndo);
        Assert.Equal(["Player"], CategoriesOf(session, "B"));
        Assert.Equal(["Player"], CategoriesOf(session, "C"));
        Assert.False(session.IsSaved(IdOf("B")));
        Assert.True(session.IsSaved(IdOf("A")));
        Assert.Equal(written, _temp.Snapshot());

        Assert.True(session.Undo());
        Assert.False(session.CanUndo);
        Assert.False(session.IsDirty);
        Assert.Equal(["Other"], CategoriesOf(session, "B"));
        Assert.Equal([null], CategoriesOf(session, "C"));
    }

    [Theory]
    [InlineData(2, "2 clone categories now match their first hook")]
    [InlineData(1, "1 clone category now matches its first hook")]
    public async Task The_editor_says_how_many_clone_categories_were_aligned(int clones, string expected)
    {
        var project = clones == 2 ? Differing() : HookChains.Project([On("A", category: "Player"), On("B", "A", "Other", 1)]);
        var session = await EditorCorpus.OpenAsync(_temp, project, ct: Token);

        var shell = Shell(session);

        Assert.Equal(expected, shell.Notice);
        Assert.True(shell.IsDirty);
        Assert.EndsWith("*", shell.Title, StringComparison.Ordinal);
        Assert.True(shell.UndoCommand.CanExecute(null));
    }

    [Fact]
    public async Task A_project_with_nothing_to_align_opens_clean()
    {
        // No category and an empty one are the same; a broken chain is not aligned.
        var session = await EditorCorpus.OpenAsync(
            _temp,
            HookChains.Project([On("A", category: null), On("B", "A", string.Empty, 1), On("X", "Gone", "One", 2), On("L", "M", "Two", 3), On("M", "L", "Three", 4), On("S", "S", "Four", 5)]),
            ct: Token);

        Assert.False(session.IsDirty);
        Assert.False(session.CanUndo);
        Assert.Equal(0, session.CloneCategoriesAligned);
        Assert.Null(Shell(session).Notice);
    }

    [Fact]
    public async Task The_list_shows_a_chain_under_the_category_of_its_first_hook()
    {
        var session = await EditorCorpus.OpenAsync(_temp, Differing(), ct: Token);
        var shell = Shell(session);

        // Undone, the files' own categories are back; the list still groups the chain together, and the editor shows it without asking to change anything.
        shell.UndoCommand.Execute(null);

        Assert.All(["A", "B", "C"], name => Assert.Equal("Player", shell.HookList.Find(IdOf(name))!.Category));
        var clone = Open(shell, "B");
        Assert.Equal("Player", clone.Category);
        Assert.False(clone.HasPendingEdits);
        clone.Description = "a clone";
        Assert.True(clone.Commit());
        Assert.Equal(["Other"], CategoriesOf(session, "B"));

        var first = Open(shell, "A");
        first.Category = "Server";
        Assert.True(first.Commit());
        Assert.All(["A", "B", "C"], name => Assert.Equal("Server", shell.HookList.Find(IdOf(name))!.Category));
        Assert.True(shell.HookList.Find(IdOf("B"))!.IsNested);
    }

    // ------------------------------------------------------------------------------------------------------------------------ versions in several layers

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_version_that_does_not_apply_is_left_alone_so_the_project_opens_clean(bool effectiveIsReadOnly)
    {
        // The version of B that applies, in the custom layer, matches A (or cannot be written); the one under it does not.
        var project = HookChains.Project([On("A", category: "Player"), On("B", "A", "Other", 1)], [On("B", "A", effectiveIsReadOnly ? "Third" : "Player", 1)]);
        if (effectiveIsReadOnly)
        {
            project = project with { Layers = project.Layers.SetItem(1, project.Layers[1] with { ReadOnly = true }) };
        }

        var session = await EditorCorpus.OpenAsync(_temp, project, ct: Token);

        Assert.False(session.IsDirty);
        Assert.Equal(0, session.CloneCategoriesAligned);
        Assert.Equal(["Other", effectiveIsReadOnly ? "Third" : "Player"], CategoriesOf(session, "B"));
    }

    [Fact]
    public async Task A_hook_the_merge_dropped_for_its_name_is_not_rewritten()
    {
        // The custom layer renames Other to the name of a clone of the base layer: the merge keeps the higher one of the two.
        var other = On("Other", "A", "Alpha", 2);
        var project = HookChains.Project([On("A", category: "Player"), On("Twin", "A", "Beta", 1), other], [other with { Name = "Twin" }]);

        var session = await EditorCorpus.OpenAsync(_temp, project, ct: Token);

        Assert.Equal(["Beta", "Player"], CategoriesOf(session, "Twin"));

        var first = Open(Shell(session), "A");
        first.Category = "Server";
        Assert.True(first.Commit());

        Assert.Equal(["Beta", "Server"], CategoriesOf(session, "Twin"));
    }

    [Fact]
    public async Task A_version_the_override_was_matched_to_by_name_is_not_written_and_takes_the_category_once_it_applies_again()
    {
        var project = HookChains.Project(
            [On("A", category: "Player"), On("B", "A", "Player", 1)],
            [On("B", "A", "Player", 1) with { Id = new HookId("00000000deadbeef") }]);
        var session = await EditorCorpus.OpenAsync(_temp, project, ct: Token);
        var first = Open(Shell(session), "A");

        first.Category = "Server";
        Assert.True(first.Commit());

        Assert.Equal(["Player", "Server"], CategoriesOf(session, "B"));

        session.Apply("delete", project => HookEdits.RemoveHook(project, new HookId("00000000deadbeef")));

        Assert.Equal(["Server"], CategoriesOf(session, "B"));
    }

    [Fact]
    public async Task Removing_the_override_of_a_first_hook_gives_the_chain_the_category_of_the_version_that_applies_again()
    {
        var session = await EditorCorpus.OpenAsync(
            _temp,
            HookChains.Project([On("A", category: "Player"), On("B", "A", "Player", 1), On("C", "B", "Player", 2)], [On("A", category: "Server")]),
            ct: Token);
        Assert.Equal(["Server"], CategoriesOf(session, "B"));
        Assert.Equal(["Server"], CategoriesOf(session, "C"));

        session.Apply("delete", project => HookEdits.RemoveHook(project, IdOf("A")));

        Assert.Equal(["Player"], CategoriesOf(session, "A"));
        Assert.Equal(["Player"], CategoriesOf(session, "B"));
        Assert.Equal(["Player"], CategoriesOf(session, "C"));
    }

    [Fact]
    public async Task Removing_the_override_of_a_clone_gives_the_version_under_it_the_category_of_the_first_hook()
    {
        var session = await EditorCorpus.OpenAsync(
            _temp,
            HookChains.Project([On("A", category: "Player"), On("B", "A", "Other", 1)], [On("B", "A", "Player", 1)]),
            ct: Token);

        session.Apply("delete", project => HookEdits.RemoveHook(project, IdOf("B")));

        Assert.Equal(["Player"], CategoriesOf(session, "B"));
    }

    [Fact]
    public async Task The_clones_of_a_real_Rust_opj_are_aligned_as_it_opens_and_nothing_is_written()
    {
        var source = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_OPJ");
        Assert.SkipWhen(string.IsNullOrEmpty(source) || !File.Exists(source), "OXIDE_TEST_RUST_OPJ is not set.");
        Directory.CreateDirectory(_temp.Combine("rust"));
        var copy = _temp.Combine("rust", "Rust.opj");
        File.Copy(source!, copy);
        var bytes = await File.ReadAllBytesAsync(copy, Token);

        var session = await ProjectSession.OpenAsync(copy, Token);

        Assert.Equal(20, session.CloneCategoriesAligned);
        Assert.True(session.IsDirty);
        Assert.Equal("_Patches", Assert.Single(Stored(session), static hook => hook.Name == "OnWireClear").Category);
        var shell = Shell(session);
        Assert.Equal("20 clone categories now match their first hook", shell.Notice);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(copy, Token));
        Assert.Equal([copy], Directory.EnumerateFileSystemEntries(_temp.Combine("rust")));

        shell.UndoCommand.Execute(null);
        Assert.False(session.IsDirty);
    }
}
