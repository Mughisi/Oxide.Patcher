using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

public sealed class HookGroupStateTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    // ------------------------------------------------------------------------------------------------------------------------ the state object

    [Fact]
    public void An_unknown_key_is_expanded()
    {
        var state = new HookGroupState();

        Assert.False(state.IsCollapsed("Assembly-CSharp.dll"));
        Assert.False(state.IsCollapsed("Assembly-CSharp.dll|Player"));
        Assert.True(state.GetEntry("never-seen").IsExpanded);
    }

    [Fact]
    public void Toggle_flips_one_key_and_leaves_the_others()
    {
        var state = new HookGroupState();

        state.Toggle("a.dll");
        Assert.True(state.IsCollapsed("a.dll"));
        Assert.False(state.IsCollapsed("b.dll"));
        Assert.False(state.IsCollapsed("a.dll|Player"));

        state.Toggle("a.dll");
        Assert.False(state.IsCollapsed("a.dll"));
    }

    [Fact]
    public void Keys_are_case_sensitive_paths_and_the_same_category_in_two_files_is_independent()
    {
        var state = new HookGroupState();

        state.Toggle(HookGroupState.CategoryKey("a.dll", "Player"));

        Assert.Equal("a.dll|Player", HookGroupState.CategoryKey("a.dll", "Player"));
        Assert.Equal("a.dll", HookGroupState.FileKey("a.dll"));
        Assert.True(state.IsCollapsed("a.dll|Player"));
        Assert.False(state.IsCollapsed("b.dll|Player"));
        Assert.False(state.IsCollapsed("a.dll"));
    }

    [Fact]
    public void CollapseAll_collapses_the_given_files_and_ExpandAll_expands_everything()
    {
        var state = new HookGroupState();
        state.Toggle("a.dll|Player");

        state.CollapseAll(["a.dll", "b.dll"]);
        Assert.True(state.IsCollapsed("a.dll"));
        Assert.True(state.IsCollapsed("b.dll"));
        Assert.True(state.IsCollapsed("a.dll|Player"));
        Assert.False(state.IsCollapsed("c.dll"));

        state.ExpandAll();
        Assert.False(state.IsCollapsed("a.dll"));
        Assert.False(state.IsCollapsed("b.dll"));
        Assert.False(state.IsCollapsed("a.dll|Player"));
    }

    [Fact]
    public void While_ForceExpanded_everything_is_expanded_and_the_kept_state_returns_afterwards()
    {
        var state = new HookGroupState();
        state.Toggle("a.dll");
        state.Toggle("a.dll|Player");
        var entry = state.GetEntry("a.dll");
        Assert.False(entry.IsExpanded);
        var changes = new List<string?>();
        entry.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        state.ForceExpanded = true;
        Assert.False(state.IsCollapsed("a.dll"));
        Assert.False(state.IsCollapsed("a.dll|Player"));
        Assert.True(entry.IsExpanded);
        Assert.Contains(nameof(HookGroupEntry.IsExpanded), changes);

        // A click on a header while everything is forced open changes nothing, now or later.
        state.Toggle("a.dll");
        Assert.False(state.IsCollapsed("a.dll"));

        state.ForceExpanded = false;
        Assert.True(state.IsCollapsed("a.dll"));
        Assert.True(state.IsCollapsed("a.dll|Player"));
        Assert.False(entry.IsExpanded);
    }

    [Fact]
    public void Reveal_expands_exactly_the_given_keys()
    {
        var state = new HookGroupState();
        state.CollapseAll(["a.dll", "b.dll"]);
        state.Toggle("a.dll|Player");
        state.Toggle("a.dll|Item");

        state.Reveal("a.dll", "a.dll|Player");

        Assert.False(state.IsCollapsed("a.dll"));
        Assert.False(state.IsCollapsed("a.dll|Player"));
        Assert.True(state.IsCollapsed("a.dll|Item"));
        Assert.True(state.IsCollapsed("b.dll"));
    }

    [Fact]
    public void An_entry_follows_the_state_both_ways()
    {
        var state = new HookGroupState();
        var entry = state.GetEntry("a.dll");
        Assert.Same(entry, state.GetEntry("a.dll"));
        var changes = new List<string?>();
        entry.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        entry.IsExpanded = false;
        Assert.True(state.IsCollapsed("a.dll"));
        Assert.Equal([nameof(HookGroupEntry.IsExpanded)], changes);

        state.Toggle("a.dll");
        Assert.True(entry.IsExpanded);
        state.CollapseAll(["a.dll"]);
        Assert.False(entry.IsExpanded);
        state.ExpandAll();
        Assert.True(entry.IsExpanded);
    }

    // ------------------------------------------------------------------------------------------------------------------------ the list view-model

    private static SimpleHook Hook(string name, string assembly, string type, string? category) =>
        EditorCorpus.Simple(name, assembly, type, EditorCorpus.Hurt) with { Category = category };

    private static Project CategoryProject() =>
        new("Categories", @"C:\Game\Managed", null,
        [
            new Layer("base", LayerRole.Base, false, "build-1",
            [
                new Manifest(EditorCorpus.Main, [Hook("OnA", EditorCorpus.Main, "BasePlayer", "Player"), Hook("OnB", EditorCorpus.Main, "BasePlayer", " Player "), Hook("OnC", EditorCorpus.Main, "ServerMgr", "Server"), Hook("OnD", EditorCorpus.Main, "ServerMgr", null), Hook("OnE", EditorCorpus.Main, "ServerMgr", "  ")], [], []),
                new Manifest(EditorCorpus.Other, [Hook("OnF", EditorCorpus.Other, "BaseNetworkable", "Player")], [], []),
            ]),
        ]);

    private async Task<(ProjectSession Session, HookListViewModel List)> CreateAsync(Project? project = null)
    {
        var session = await EditorCorpus.OpenAsync(_temp, project ?? CategoryProject(), ct: Token);

        return (session, new HookListViewModel(session));
    }

    [Fact]
    public async Task Rows_carry_the_category_and_the_group_key_of_it()
    {
        var (_, list) = await CreateAsync();
        HookListItemViewModel Row(string name) => list.Items.Single(item => item.Name == name);

        Assert.Equal("Player", Row("OnA").Category);
        Assert.Equal("Player", Row("OnA").CategoryGroup);
        Assert.Equal(" Player ", Row("OnB").Category);
        Assert.Equal("Player", Row("OnB").CategoryGroup);
        Assert.Equal(string.Empty, Row("OnD").Category);
        Assert.Equal("(no category)", Row("OnD").CategoryGroup);
        Assert.Equal("(no category)", Row("OnE").CategoryGroup);
        Assert.Equal(EditorCorpus.Main + "|Player", Row("OnA").CategoryKey);
        Assert.Equal(EditorCorpus.Main, Row("OnA").FileKey);
        Assert.Equal(EditorCorpus.Other + "|Player", Row("OnF").CategoryKey);
    }

    [Fact]
    public async Task Rows_built_without_a_category_have_an_empty_one()
    {
        var row = new HookListItemViewModel(HookId.From("a.dll", "T", EditorCorpus.Init, "n"), "n", "n", HookKind.Simple, "T", "Init()", "base", false, false, false, "a.dll");

        Assert.Equal(string.Empty, row.Category);
        Assert.Equal("(no category)", row.CategoryGroup);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_changed_category_updates_the_row_in_place_and_raises_the_group_key()
    {
        var (session, list) = await CreateAsync();
        var row = list.Items.Single(static item => item.Name == "OnA");
        var changes = new List<string?>();
        row.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        session.Apply("category", project => HookEdits.UpdateSimple(project, row.Id, hook => hook with { Category = "Hooks" }));

        Assert.Same(row, list.Find(row.Id));
        Assert.Equal("Hooks", row.CategoryGroup);
        Assert.Contains(nameof(HookListItemViewModel.Category), changes);
        Assert.Contains(nameof(HookListItemViewModel.CategoryGroup), changes);
        Assert.Contains(nameof(HookListItemViewModel.CategoryKey), changes);

        session.Undo();
        Assert.Equal("Player", row.CategoryGroup);
    }

    [Fact]
    public async Task Groups_is_one_state_that_survives_search_filters_rebuilds_and_undo()
    {
        var (session, list) = await CreateAsync();
        var groups = list.Groups;
        groups.Toggle(HookGroupState.CategoryKey(EditorCorpus.Main, "Player"));

        list.SearchText = "OnA";
        list.SearchText = string.Empty;
        list.KindFilter = HookKindFilter.Modify;
        list.KindFilter = HookKindFilter.All;
        var row = list.Items.Single(static item => item.Name == "OnC");
        session.Apply("rename", EditorCorpus.Rename(row.Id, "OnCRenamed"));
        session.Undo();
        session.Apply("remove", project => HookEdits.UpdateSimple(project, row.Id, hook => hook with { Category = "Other" }));
        session.Undo();

        Assert.Same(groups, list.Groups);
        Assert.True(groups.IsCollapsed(HookGroupState.CategoryKey(EditorCorpus.Main, "Player")));
    }

    [Fact]
    public async Task A_search_text_forces_every_group_open_and_clearing_it_brings_the_kept_state_back()
    {
        var (_, list) = await CreateAsync();
        list.Groups.Toggle(EditorCorpus.Main);

        Assert.True(list.Groups.IsCollapsed(EditorCorpus.Main));
        list.SearchText = "On";
        Assert.False(list.Groups.IsCollapsed(EditorCorpus.Main));
        list.SearchText = "   ";
        Assert.True(list.Groups.IsCollapsed(EditorCorpus.Main));
        list.SearchText = "On";
        Assert.False(list.Groups.IsCollapsed(EditorCorpus.Main));
        list.SearchText = string.Empty;
        Assert.True(list.Groups.IsCollapsed(EditorCorpus.Main));
    }

    [Fact]
    public async Task Selecting_a_hook_expands_exactly_its_file_and_category_groups()
    {
        var (_, list) = await CreateAsync();
        var target = list.Items.Single(static item => item.Name == "OnC");
        list.CollapseAllCommand.Execute(null);
        list.Groups.Toggle(HookGroupState.CategoryKey(EditorCorpus.Main, "Server"));
        list.Groups.Toggle(HookGroupState.CategoryKey(EditorCorpus.Main, "Player"));
        Assert.True(list.Groups.IsCollapsed(EditorCorpus.Main));

        list.SelectedItem = target;

        Assert.False(list.Groups.IsCollapsed(EditorCorpus.Main));
        Assert.False(list.Groups.IsCollapsed(HookGroupState.CategoryKey(EditorCorpus.Main, "Server")));
        Assert.True(list.Groups.IsCollapsed(HookGroupState.CategoryKey(EditorCorpus.Main, "Player")));
        Assert.True(list.Groups.IsCollapsed(EditorCorpus.Other));
    }

    [Fact]
    public async Task Reveal_expands_the_groups_of_a_row_that_is_already_selected()
    {
        var (_, list) = await CreateAsync();
        var target = list.Items.Single(static item => item.Name == "OnC");
        list.SelectedItem = target;
        list.CollapseAllCommand.Execute(null);
        Assert.True(list.Groups.IsCollapsed(EditorCorpus.Main));

        list.Reveal(target);

        Assert.False(list.Groups.IsCollapsed(EditorCorpus.Main));
        Assert.False(list.Groups.IsCollapsed(target.CategoryKey));
    }

    [Fact]
    public async Task CollapseAll_collapses_every_file_even_one_the_filter_hides_and_ExpandAll_expands_the_categories_too()
    {
        var (_, list) = await CreateAsync();
        list.Groups.Toggle(HookGroupState.CategoryKey(EditorCorpus.Main, "Player"));
        list.SearchText = "OnF";
        Assert.Single(list.Items);

        list.CollapseAllCommand.Execute(null);
        list.SearchText = string.Empty;

        Assert.True(list.Groups.IsCollapsed(EditorCorpus.Main));
        Assert.True(list.Groups.IsCollapsed(EditorCorpus.Other));
        Assert.True(list.Groups.IsCollapsed(HookGroupState.CategoryKey(EditorCorpus.Main, "Player")));

        list.ExpandAllCommand.Execute(null);

        Assert.False(list.Groups.IsCollapsed(EditorCorpus.Main));
        Assert.False(list.Groups.IsCollapsed(EditorCorpus.Other));
        Assert.False(list.Groups.IsCollapsed(HookGroupState.CategoryKey(EditorCorpus.Main, "Player")));
    }

    [Fact]
    public async Task The_real_Rust_list_has_38_categories_over_the_files_and_none_without_one()
    {
        var path = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_OPJ");
        Assert.SkipWhen(string.IsNullOrEmpty(path) || !File.Exists(path), "OXIDE_TEST_RUST_OPJ is not set.");
        var session = await ProjectSession.OpenAsync(path!, Token);

        var list = new HookListViewModel(session);

        var groups = list.Items.GroupBy(static item => item.AssemblyName).ToDictionary(static g => g.Key, static g => g.GroupBy(static item => item.CategoryGroup).ToDictionary(static c => c.Key, static c => c.Count()));

        // 38 categories over the whole project (Player 190 hooks, ten of them clones whose own category in the file is another one); per file: Assembly-CSharp.dll has 37 of them, with 189
        // Player hooks, and the 190th is in Facepunch.Network.dll.
        var csharp = groups["Assembly-CSharp.dll"];
        Assert.Equal(37, csharp.Count);
        Assert.Equal(189, csharp["Player"]);
        Assert.Equal(38, groups.Values.SelectMany(static categories => categories.Keys).Distinct().Count());
        Assert.Equal(190, groups.Values.Sum(static categories => categories.GetValueOrDefault("Player")));
        Assert.DoesNotContain("(no category)", csharp.Keys);
        Assert.DoesNotContain(groups.Values, static categories => categories.ContainsKey("(no category)"));
        Assert.Equal(list.TotalCount, groups.Values.Sum(static categories => categories.Values.Sum()));
    }
}
