using System.Collections.Specialized;
using System.Diagnostics;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

public sealed class HookListViewModelTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private async Task<(ProjectSession Session, HookListViewModel List)> CreateAsync(Project? project = null, string folder = "project")
    {
        var session = await EditorCorpus.OpenAsync(_temp, project, folder, Token);

        return (session, new HookListViewModel(session));
    }

    private static string[] Names(HookListViewModel list) => [.. list.Items.Select(static item => item.Name)];

    // The hooks the filter matches, without the rows that are shown only for their chain.
    private static string[] Matching(HookListViewModel list) => [.. list.Items.Where(static item => !item.IsFilteredOut).Select(static item => item.Name)];

    private static List<NotifyCollectionChangedEventArgs> Watch(HookListViewModel list)
    {
        var events = new List<NotifyCollectionChangedEventArgs>();
        ((INotifyCollectionChanged)list.Items).CollectionChanged += (_, e) => events.Add(e);

        return events;
    }

    [Fact]
    public async Task The_list_contains_every_hook_with_kind_and_layer()
    {
        var (session, list) = await CreateAsync();

        Assert.Equal(5, list.TotalCount);
        Assert.Equal(5, list.VisibleCount);
        Assert.Equal(EditorCorpus.Flatten(session.Resolved).Select(static h => h.Hook.Id), list.Items.Select(static item => item.Id));
        var byName = list.Items.ToDictionary(static item => item.Name);
        Assert.Equal(HookKind.Simple, byName["OnPlayerHurt"].Kind);
        Assert.Equal(HookKind.Modify, byName["OnPlayerInit"].Kind);
        Assert.Equal(HookKind.InitializeOxide, byName["InitOxide"].Kind);
        Assert.Equal("base", byName["OnPlayerHurt"].LayerName);
        Assert.Equal("base", byName["OnEntitySpawned"].LayerName);
        Assert.Equal("custom", byName["OnPlayerKilled"].LayerName);
        Assert.All(list.Items, static item =>
        {
            Assert.False(item.Failed);
            Assert.False(item.Flagged);
            Assert.False(item.Disabled);
        });
        Assert.Null(list.SelectedItem);
    }

    private static Func<Project, Project> SetDisabled(HookId id, bool disabled) =>
        project => HookEdits.UpdateSimple(project, id, hook => hook with { Disabled = disabled });

    [Fact]
    public async Task A_disabled_hook_in_the_loaded_file_is_listed_with_Disabled_true_in_the_slot_it_has_when_enabled()
    {
        var enabledOrder = EditorCorpus.Flatten(new Oxide.Patcher.Layers.LayerMerger().Merge(EditorCorpus.Project())).Select(static h => h.Hook.Id).ToArray();
        var project = SetDisabled(EditorCorpus.PlayerHurt.Id, true)(EditorCorpus.Project());

        var (session, list) = await CreateAsync(project);

        Assert.Equal(5, list.TotalCount);
        Assert.Equal(5, list.VisibleCount);
        Assert.Equal(enabledOrder, list.Items.Select(static item => item.Id));
        var row = list.Items.Single(static item => item.Name == "OnPlayerHurt");
        Assert.True(row.Disabled);
        Assert.Same(row, list.Find(EditorCorpus.PlayerHurt.Id));
        Assert.Equal(["OnPlayerHurt"], list.Items.Where(static item => item.Disabled).Select(static item => item.Name));

        // The patch-visible project still does not have it.
        Assert.DoesNotContain(EditorCorpus.Flatten(session.Resolved), static h => h.Hook.Id == EditorCorpus.PlayerHurt.Id);
    }

    [Fact]
    public async Task Toggling_Disabled_refreshes_the_row_in_place_without_an_Items_notification()
    {
        var (session, list) = await CreateAsync();
        var row = list.Items.Single(static item => item.Name == "OnPlayerHurt");
        var order = list.Items.Select(static item => item.Id).ToArray();
        var events = Watch(list);
        var rowChanges = new List<string?>();
        row.PropertyChanged += (_, e) => rowChanges.Add(e.PropertyName);
        var listChanges = new List<string?>();
        list.PropertyChanged += (_, e) => listChanges.Add(e.PropertyName);

        session.Apply("disable", SetDisabled(row.Id, true));

        Assert.Empty(events);
        Assert.True(row.Disabled);
        Assert.Contains(nameof(HookListItemViewModel.Disabled), rowChanges);
        Assert.Equal(order, list.Items.Select(static item => item.Id));
        Assert.Same(row, list.Find(row.Id));
        Assert.Equal(5, list.TotalCount);
        Assert.DoesNotContain(nameof(HookListViewModel.VisibleCount), listChanges);

        session.Undo();
        Assert.False(row.Disabled);
        session.Redo();
        Assert.True(row.Disabled);
        Assert.Empty(events);
        Assert.Equal(order, list.Items.Select(static item => item.Id));
    }

    [Fact]
    public async Task A_hook_disabled_in_a_higher_layer_is_the_listed_hook_of_its_identity()
    {
        var project = EditorCorpus.Project();
        var disabledOverride = EditorCorpus.PlayerHurt with { Disabled = true };
        var custom = project.Layers[1] with { Manifests = project.Layers[1].Manifests.Add(new Manifest(EditorCorpus.Main, [disabledOverride], [], [])) };
        project = project with { Layers = project.Layers.SetItem(1, custom) };

        var (_, list) = await CreateAsync(project);

        Assert.Equal(5, list.TotalCount);
        var row = list.Find(EditorCorpus.PlayerHurt.Id)!;
        Assert.True(row.Disabled);
        Assert.Equal("custom", row.LayerName);
    }

    [Fact]
    public async Task Rows_carry_group_keys_and_a_short_method_text()
    {
        var (_, list) = await CreateAsync();

        var hurt = list.Items.Single(static item => item.Name == "OnPlayerHurt");
        var spawned = list.Items.Single(static item => item.Name == "OnEntitySpawned");
        var init = list.Items.Single(static item => item.Name == "InitOxide");

        Assert.Equal(EditorCorpus.Main, hurt.AssemblyName);
        Assert.Equal("BasePlayer", hurt.TypeName);
        Assert.Equal("Hurt(Single, String)", hurt.MethodText);
        Assert.Equal(EditorCorpus.Other, spawned.AssemblyName);
        Assert.Equal("Spawn(List`1<String>, BasePlayer/Inner&)", spawned.MethodText);
        Assert.Equal("Init()", init.MethodText);
        Assert.Equal("OnPlayerHurt", hurt.HookName);
    }

    [Fact]
    public async Task Search_matches_hook_name_type_and_method()
    {
        var project = EditorCorpus.Project();
        var renamed = EditorCorpus.Simple("unique-name", EditorCorpus.Main, "BasePlayer", EditorCorpus.Hurt, hookName: "OnDisplayed");
        project = project with { Layers = project.Layers.SetItem(1, project.Layers[1] with { Manifests = [new Manifest(EditorCorpus.Main, [renamed], [], [])] }) };
        var (_, list) = await CreateAsync(project);

        list.SearchText = "ondisplayed";
        Assert.Equal(["unique-name"], Matching(list));

        list.SearchText = "UNIQUE-NAME";
        Assert.Equal(["unique-name"], Matching(list));

        list.SearchText = "servermgr";
        Assert.Equal(["InitOxide"], Matching(list));

        list.SearchText = "spawn(";
        Assert.Equal(["OnEntitySpawned"], Matching(list));

        list.SearchText = "String";
        Assert.Equal(Matching(list).Length, list.VisibleCount);
        Assert.All(list.Items.Where(static item => !item.IsFilteredOut), static item => Assert.Contains("String", item.MethodText, StringComparison.Ordinal));

        list.SearchText = "nothing matches this";
        Assert.Empty(list.Items);
        Assert.Equal(0, list.VisibleCount);
        Assert.Equal(5, list.TotalCount);

        list.SearchText = null!;
        Assert.Equal(5, list.VisibleCount);

        list.SearchText = "  OnPlayerInit  ";
        Assert.Equal(["OnPlayerInit"], Matching(list));
    }

    [Fact]
    public async Task Filtering_keeps_the_project_order_and_does_not_touch_the_session()
    {
        var (session, list) = await CreateAsync();
        var all = list.Items.Select(static item => item.Id).ToList();
        var changed = 0;
        session.Changed += (_, _) => changed++;

        list.SearchText = "Player";
        list.SearchText = string.Empty;

        Assert.Equal(all, list.Items.Select(static item => item.Id));
        Assert.Equal(0, changed);
    }

    [Fact]
    public async Task Kind_filter_and_failed_only_combine()
    {
        var (session, list) = await CreateAsync();
        var hurt = list.Items.Single(static item => item.Name == "OnPlayerHurt").Id;
        var init = list.Items.Single(static item => item.Name == "OnPlayerInit").Id;
        list.SetFailedHooks(new HashSet<HookId> { hurt, init });
        var resolvedOrder = EditorCorpus.Flatten(session.Resolved).Select(static h => h.Hook.Name).ToArray();

        list.KindFilter = HookKindFilter.Simple;
        Assert.Equal(resolvedOrder.Where(static n => n is "OnPlayerHurt" or "OnEntitySpawned" or "OnPlayerKilled"), Matching(list));
        Assert.Equal(3, list.VisibleCount);

        list.FailedOnly = true;
        Assert.Equal(["OnPlayerHurt"], Matching(list));

        list.KindFilter = HookKindFilter.All;
        Assert.Equal(resolvedOrder.Where(static n => n is "OnPlayerHurt" or "OnPlayerInit"), Matching(list));
        Assert.Equal(2, list.VisibleCount);

        list.KindFilter = HookKindFilter.Modify;
        Assert.Equal(["OnPlayerInit"], Matching(list));

        list.KindFilter = HookKindFilter.InitializeOxide;
        Assert.Empty(list.Items);

        list.KindFilter = HookKindFilter.All;
        list.SearchText = "hurt";
        Assert.Equal(["OnPlayerHurt"], Matching(list));

        list.FailedOnly = false;
        list.SearchText = string.Empty;
        Assert.Equal(5, list.VisibleCount);
        Assert.Equal(5, list.TotalCount);
        Assert.Equal(resolvedOrder, Matching(list));
    }

    [Fact]
    public async Task SetFailedHooks_marks_the_rows_and_FailedOnly_follows_it()
    {
        var (_, list) = await CreateAsync();
        var hurt = list.Items.Single(static item => item.Name == "OnPlayerHurt");
        var spawned = list.Items.Single(static item => item.Name == "OnEntitySpawned");
        list.FailedOnly = true;
        Assert.Empty(list.Items);

        list.SetFailedHooks(new HashSet<HookId> { hurt.Id });
        Assert.True(hurt.Failed);
        Assert.False(spawned.Failed);
        Assert.Equal([hurt], list.Items.Where(static item => !item.IsFilteredOut));

        list.SetFailedHooks(new HashSet<HookId> { spawned.Id });
        Assert.False(hurt.Failed);
        Assert.Equal([spawned], list.Items.Where(static item => !item.IsFilteredOut));

        list.SetFailedHooks(new HashSet<HookId>());
        Assert.Empty(list.Items);
        Assert.Throws<ArgumentNullException>(() => list.SetFailedHooks(null!));
    }

    [Fact]
    public async Task An_edit_updates_the_list_row_without_losing_selection()
    {
        var (session, list) = await CreateAsync();
        var row = list.Items.Single(static item => item.Name == "OnPlayerHurt");
        var other = list.Items.Single(static item => item.Name == "OnPlayerInit");
        list.SelectedItem = row;
        var events = Watch(list);
        var rowChanges = new List<string?>();
        row.PropertyChanged += (_, e) => rowChanges.Add(e.PropertyName);
        var otherChanges = new List<string?>();
        other.PropertyChanged += (_, e) => otherChanges.Add(e.PropertyName);
        var listChanges = new List<string?>();
        list.PropertyChanged += (_, e) => listChanges.Add(e.PropertyName);

        session.Apply("rename", EditorCorpus.Rename(row.Id, "OnPlayerHurtRenamed"));

        Assert.Empty(events);
        Assert.Same(row, list.Items.Single(static item => item.Name == "OnPlayerHurt"));
        Assert.Equal("OnPlayerHurtRenamed", row.HookName);
        Assert.Contains(nameof(HookListItemViewModel.HookName), rowChanges);
        Assert.Empty(otherChanges);
        Assert.Same(row, list.SelectedItem);
        Assert.DoesNotContain(nameof(HookListViewModel.SelectedItem), listChanges);
        Assert.DoesNotContain(nameof(HookListViewModel.VisibleCount), listChanges);
        Assert.Equal(5, list.TotalCount);
    }

    [Fact]
    public async Task Unrelated_events_do_not_raise_anything()
    {
        var (session, list) = await CreateAsync();
        var row = list.Items[0];
        var events = Watch(list);
        var rowChanges = new List<string?>();
        row.PropertyChanged += (_, e) => rowChanges.Add(e.PropertyName);

        session.Apply("edit", EditorCorpus.SetIndex(list.Items.Single(static item => item.Name == "OnPlayerHurt").Id, 9));
        await session.SaveAsAsync(_temp.Combine("saved", "x.opproj"), cancellationToken: Token);

        Assert.Empty(events);
        Assert.Empty(rowChanges);
    }

    [Fact]
    public async Task A_converted_hook_keeps_its_row_and_changes_its_kind()
    {
        var (session, list) = await CreateAsync();
        var row = list.Items.Single(static item => item.Name == "OnPlayerInit");
        var events = Watch(list);

        session.Apply("convert", project => HookEdits.ConvertToSimple(project, row.Id, ReturnBehavior.Continue, ArgumentBehavior.All, null));

        Assert.Empty(events);
        Assert.Equal(HookKind.Simple, row.Kind);
        Assert.Same(row, list.Items.Single(static item => item.Name == "OnPlayerInit"));
    }

    [Fact]
    public async Task An_edit_that_makes_a_row_stop_matching_removes_only_that_row()
    {
        var (session, list) = await CreateAsync();
        list.SearchText = "OnPlayer";
        var hurt = list.Items.Single(static item => item.Name == "OnPlayerHurt");
        var keptRows = list.Items.Where(static item => item.Name != "OnPlayerHurt").ToArray();
        var events = Watch(list);

        session.Apply("rename", EditorCorpus.Rename(hurt.Id, "Renamed"));
        // The search matches HookName, Name, type and method: "OnPlayerHurt" is still the Name, so the row stays.
        Assert.Empty(events);
        Assert.Equal(2, keptRows.Length);

        // Another hook of its method still matches, so the row stays and is marked.
        session.Apply("rename", project => HookEdits.UpdateSimple(project, hurt.Id, hook => hook with { Name = "Other", HookName = "Else" }));
        Assert.Empty(events);
        Assert.True(hurt.IsFilteredOut);
        Assert.Equal(2, list.VisibleCount);

        // A hook that is alone on its method goes.
        var init = list.Items.Single(static item => item.Name == "OnPlayerInit");
        var others = list.Items.Where(item => item != init).ToArray();
        session.Apply("rename", project => HookEdits.UpdateModify(project, init.Id, static hook => hook with { Name = "Gone", HookName = "Gone" }));
        Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Remove, events[0].Action);
        Assert.Same(init, events[0].OldItems![0]);
        Assert.Equal(others, list.Items);
        Assert.Equal(1, list.VisibleCount);
    }

    [Fact]
    public async Task An_edit_that_makes_a_row_start_matching_inserts_it_at_its_project_position()
    {
        var (session, list) = await CreateAsync();
        var ordered = list.Items.ToArray();
        var middle = ordered[2];
        list.SearchText = "zzz-marker";
        Assert.Empty(list.Items);
        var events = Watch(list);

        // Two rows (positions 1 and 3) start to match, one after the other; each lands in project order.
        session.Apply("rename", EditorCorpus.Rename(ordered[3].Id, "zzz-marker-b"));
        session.Apply("rename", EditorCorpus.Rename(ordered[1].Id, "zzz-marker-a"));

        Assert.All(events, static e => Assert.Equal(NotifyCollectionChangedAction.Add, e.Action));
        Assert.Equal(2, events.Count);
        Assert.Equal([ordered[1], ordered[3]], list.Items);
        Assert.NotNull(middle);
        Assert.Equal(2, list.VisibleCount);
    }

    [Fact]
    public async Task A_removed_hook_rebuilds_the_list_and_undo_restores_it_with_the_same_rows()
    {
        var (session, list) = await CreateAsync();
        var rows = list.Items.ToArray();
        var gone = rows.Single(static item => item.Name == "OnPlayerInit");
        var selected = rows.Single(static item => item.Name == "OnEntitySpawned");
        list.SelectedItem = selected;

        session.Apply("remove", EditorCorpus.Remove(gone.Id));

        Assert.Equal(4, list.TotalCount);
        Assert.Equal(4, list.VisibleCount);
        Assert.DoesNotContain(gone, list.Items);
        Assert.Same(selected, list.SelectedItem);
        Assert.Same(selected, list.Items.Single(static item => item.Name == "OnEntitySpawned"));

        session.Undo();

        Assert.Equal(5, list.TotalCount);
        Assert.Equal(EditorCorpus.Flatten(session.Resolved).Select(static h => h.Hook.Id), list.Items.Select(static item => item.Id));
        Assert.Same(selected, list.SelectedItem);
        Assert.Same(selected, list.Items.Single(static item => item.Name == "OnEntitySpawned"));
        Assert.All(list.Items.Where(static item => item.Name != "OnPlayerInit"), item => Assert.Contains(item, rows));
    }

    [Fact]
    public async Task Hooks_that_change_their_order_keep_their_rows_and_the_list_follows_the_resolver()
    {
        var (session, list) = await CreateAsync();
        var rows = list.Items.ToArray();
        var hurt = rows.Single(static item => item.Name == "OnPlayerHurt");
        list.SelectedItem = hurt;
        var before = list.Items.Select(static item => item.Id).ToArray();

        session.Apply("reorder", project => HookEdits.UpdateSimple(project, hurt.Id, hook => hook with { Order = 50 }));

        var after = EditorCorpus.Flatten(session.Resolved).Select(static h => h.Hook.Id).ToArray();
        Assert.NotEqual(before, after);
        Assert.Equal(after, list.Items.Select(static item => item.Id));
        Assert.All(list.Items, item => Assert.Contains(item, rows));
        Assert.Same(hurt, list.SelectedItem);
    }

    [Fact]
    public async Task The_selection_is_cleared_when_its_hook_disappears()
    {
        var (session, list) = await CreateAsync();
        var gone = list.Items.Single(static item => item.Name == "OnPlayerInit");
        list.SelectedItem = gone;

        session.Apply("remove", EditorCorpus.Remove(gone.Id));

        Assert.Null(list.SelectedItem);
        Assert.Null(list.Find(gone.Id));
    }

    [Fact]
    public async Task Find_returns_hidden_rows_too()
    {
        var (_, list) = await CreateAsync();
        var hurt = list.Items.Single(static item => item.Name == "OnPlayerHurt");

        list.SearchText = "nothing matches this";

        Assert.Same(hurt, list.Find(hurt.Id));
        Assert.Null(list.Find(new HookId("0000000000000000")));
    }

    [Fact]
    public async Task Dispose_stops_the_list_following_the_session()
    {
        var (session, list) = await CreateAsync();
        var row = list.Items.Single(static item => item.Name == "OnPlayerHurt");

        list.Dispose();
        session.Apply("rename", EditorCorpus.Rename(row.Id, "Changed"));
        list.Dispose();

        Assert.Equal("OnPlayerHurt", row.HookName);
        Assert.Throws<ArgumentNullException>(() => new HookListViewModel(null!));
    }

    [Fact]
    public async Task Items_is_one_stable_collection()
    {
        var (session, list) = await CreateAsync();
        var items = list.Items;

        session.Apply("remove", EditorCorpus.Remove(list.Items[0].Id));
        list.SearchText = "x";
        list.KindFilter = HookKindFilter.Modify;

        Assert.Same(items, list.Items);
    }

    private static LayerChoice Choice(HookListViewModel list, string text) => Assert.Single(list.LayerChoices, choice => choice.Text == text);

    [Fact]
    public async Task The_layer_filter_lists_every_file_and_shows_only_its_hooks()
    {
        // B is overridden in custom.opj: both files have it.
        var chain = HookChains.Chain(2);
        chain[1] = ((SimpleHook)chain[1]) with { HookName = "OnSecond" };
        var changed = ((SimpleHook)chain[1]) with { InjectionIndex = 9 };
        var other = EditorCorpus.Simple("Spawned", EditorCorpus.Other, "BaseNetworkable", EditorCorpus.Spawn);
        var (session, list) = await CreateAsync(HookChains.Project(chain, [changed, other]));

        Assert.Equal([new LayerChoice(null, "All layer files"), new LayerChoice(0, "rust.opj"), new LayerChoice(1, "custom.opj")], list.LayerChoices);
        Assert.Equal(new LayerChoice(null, "All layer files"), list.SelectedLayer);
        Assert.True(list.ShowsLayerFilter);

        list.SelectedLayer = Choice(list, "custom.opj");
        Assert.Equal(["B", "Spawned"], Matching(list).Order(StringComparer.Ordinal));
        Assert.Equal(2, list.VisibleCount);
        Assert.Equal(3, list.TotalCount);

        list.SelectedLayer = Choice(list, "rust.opj");
        Assert.Equal(["A", "B"], Matching(list));

        // The filter goes with the others, and a view that hands back nothing changes nothing.
        list.SearchText = "onsecond";
        Assert.Equal(["B"], Matching(list));
        list.SelectedLayer = null!;
        Assert.Equal(Choice(list, "rust.opj"), list.SelectedLayer);
        list.SearchText = string.Empty;

        // An edit keeps it: the override is gone, so custom.opj has one hook left.
        list.SelectedLayer = Choice(list, "custom.opj");
        session.Apply("remove", project => HookEdits.RemoveHook(project, changed.Id));
        Assert.Equal(["Spawned"], Matching(list));
        session.Undo();
        Assert.Equal(["B", "Spawned"], Matching(list).Order(StringComparer.Ordinal));

        list.SelectedLayer = Choice(list, "All layer files");
        Assert.Equal(3, list.VisibleCount);

        // A chosen file that goes away (the undo of adding one) shows everything again, although no hook changed.
        session.Apply("add a layer file", static p => p with { Layers = p.Layers.Add(new Layer("extra", LayerRole.Custom, false, null, [])) });
        list.SelectedLayer = Choice(list, "extra.opj");
        Assert.Empty(list.Items);
        session.Undo();
        Assert.Equal(new LayerChoice(null, "All layer files"), list.SelectedLayer);
        Assert.Equal(3, list.VisibleCount);

        var (_, single) = await CreateAsync(HookChains.Project(chain) with { Name = "One" }, "one");
        Assert.False(single.ShowsLayerFilter);
    }

    [Fact]
    public async Task Two_layers_with_the_same_name_filter_apart()
    {
        var first = EditorCorpus.Simple("First", EditorCorpus.Main, "BasePlayer", EditorCorpus.Hurt);
        var second = EditorCorpus.Simple("Second", EditorCorpus.Main, "BasePlayer", EditorCorpus.Init);
        var project = new Project("Twins", @"C:\Game\Managed", null,
        [
            new Layer("custom", LayerRole.Base, false, null, [new Manifest(EditorCorpus.Main, [first], [], [])]),
            new Layer("custom", LayerRole.Custom, false, null, [new Manifest(EditorCorpus.Main, [second], [], [])]),
        ]);
        var (_, list) = await CreateAsync(project);

        Assert.Equal(["All layer files", "custom.opj", "custom-2.opj"], list.LayerChoices.Select(static choice => choice.Text));
        list.SelectedLayer = Choice(list, "custom.opj");
        Assert.Equal(["First"], Names(list));
        list.SelectedLayer = Choice(list, "custom-2.opj");
        Assert.Equal(["Second"], Names(list));
        Assert.Equal("custom-2.opj", Assert.Single(list.Items).LayerFileName);
    }

    [Fact]
    public async Task Later_hooks_on_a_method_follow_the_first_in_apply_order()
    {
        // A, B built on A, C built on B, all on one method; a hook on another method is alone.
        var alone = EditorCorpus.Simple("Alone", EditorCorpus.Main, "BasePlayer", EditorCorpus.Init);
        var (_, list) = await CreateAsync(HookChains.Project([.. HookChains.Chain(3), alone]));
        var rows = list.Items.ToDictionary(static item => item.Name);

        Assert.All(new[] { "A", "B", "C" }, name => Assert.Equal(3, rows[name].ChainCount));
        Assert.Equal([0, 1, 2], new[] { "A", "B", "C" }.Select(name => rows[name].ChainPosition));
        Assert.All(new[] { "A", "B", "C" }, name => Assert.Equal("3 hooks on this method, applied in this order: A, B, C", rows[name].ChainToolTip));
        Assert.Equal((0, 1), (rows["Alone"].ChainPosition, rows["Alone"].ChainCount));
        Assert.Null(rows["Alone"].ChainToolTip);

        // The first shows the count; the later ones are nested under it and go by their unique names.
        Assert.Equal((false, true), (rows["A"].IsNested, rows["A"].ShowsChainCount));
        Assert.Equal((true, false), (rows["B"].IsNested, rows["B"].ShowsChainCount));
        Assert.Equal((true, false), (rows["C"].IsNested, rows["C"].ShowsChainCount));
        Assert.Equal((false, false), (rows["Alone"].IsNested, rows["Alone"].ShowsChainCount));
        Assert.Equal("rust.opj", rows["B"].LayerFileName);
        Assert.Equal("B · rust.opj · BasePlayer::Hurt(Single, String) · 2 of 3 on this method", rows["B"].ToolTip);
        Assert.Equal("Alone · rust.opj · BasePlayer::Init()", rows["Alone"].ToolTip);
    }

    [Fact]
    public async Task A_later_hook_nests_only_inside_its_file_and_category()
    {
        var chain = HookChains.Chain(3).Cast<SimpleHook>().ToArray();
        // Three hooks of one method; only C builds on B (a clone would have the category of its base).
        var (session, list) = await CreateAsync(HookChains.Project(
            chain[0] with { Category = "Server" },
            chain[1] with { Category = "Player", HookName = "OnSecond", BaseHookName = null },
            chain[2] with { Category = "Player", HookName = "OnThird" }));
        var rows = list.Items.ToDictionary(static item => item.Name);

        // B is a plain row in the other category; C nests under B there, and sorts by B's unique name.
        Assert.Equal((false, true), (rows["A"].IsNested, rows["A"].ShowsChainCount));
        Assert.Equal((false, false), (rows["B"].IsNested, rows["B"].ShowsChainCount));
        Assert.Equal((true, false), (rows["C"].IsNested, rows["C"].ShowsChainCount));
        Assert.Equal("B", rows["C"].SortName);
        Assert.Equal(3, rows["B"].ChainCount);

        // A rename of the one they nest under moves them along.
        session.Apply("rename", project => HookEdits.UpdateSimple(project, rows["B"].Id, static hook => hook with { Name = "Another" }));
        Assert.Equal("Another", rows["C"].SortName);

        // A filter that matches only the nested one keeps the row it hangs under, so the two look as before.
        list.SearchText = "OnThird";
        Assert.Equal(["Another", "C"], Names(list));
        Assert.Equal((false, true), (rows["B"].IsNested, rows["B"].ShowsChainCount));
        Assert.Equal((true, false), (rows["C"].IsNested, rows["C"].ShowsChainCount));
        Assert.Equal((true, false), (rows["B"].IsFilteredOut, rows["C"].IsFilteredOut));
        list.SearchText = string.Empty;
        Assert.Equal((true, false), (rows["C"].IsNested, rows["C"].ShowsChainCount));
    }

    [Fact]
    public async Task A_filter_keeps_the_whole_chain_of_a_matching_hook_and_counts_only_the_matches()
    {
        var chain = HookChains.Chain(3).Cast<SimpleHook>().ToArray();
        var alone = EditorCorpus.Simple("Alone", EditorCorpus.Main, "BasePlayer", EditorCorpus.Init);
        var (_, list) = await CreateAsync(HookChains.Project(chain[0], chain[1], chain[2] with { HookName = "OnThird" }, alone));
        var rows = list.Items.ToDictionary(static item => item.Name);
        var file = list.Groups.GetEntry(rows["A"].FileKey);
        var category = list.Groups.GetEntry(rows["A"].CategoryKey);
        Assert.Equal((4, 4), (file.Count, category.Count));
        var counts = new List<string?>();
        category.PropertyChanged += (_, e) => counts.Add(e.PropertyName);

        list.SearchText = "OnThird";

        Assert.Equal(["A", "B", "C"], Names(list));
        Assert.Equal([true, true, false], list.Items.Select(static item => item.IsFilteredOut));
        Assert.Equal((false, true), (rows["A"].IsNested, rows["A"].ShowsChainCount));
        Assert.True(rows["B"].IsNested && rows["C"].IsNested);
        Assert.Equal((1, 1, 1), (list.VisibleCount, file.Count, category.Count));
        Assert.Contains(nameof(HookGroupEntry.Count), counts);
        Assert.EndsWith("outside the filter", rows["A"].ToolTip, StringComparison.Ordinal);
        Assert.DoesNotContain("outside the filter", rows["C"].ToolTip, StringComparison.Ordinal);

        list.SearchText = string.Empty;

        Assert.All(list.Items, static item => Assert.False(item.IsFilteredOut));
        Assert.Equal((4, 4, 4), (list.VisibleCount, file.Count, category.Count));

        // The same for the hooks that failed; a chain with no match goes as a whole.
        list.SetFailedHooks(new HashSet<HookId> { rows["B"].Id });
        list.FailedOnly = true;
        Assert.Equal(["A", "B", "C"], Names(list));
        Assert.Equal([true, false, true], list.Items.Select(static item => item.IsFilteredOut));
        Assert.Equal(1, list.VisibleCount);

        list.SetFailedHooks(new HashSet<HookId>());
        Assert.Empty(list.Items);
        Assert.Equal(0, list.VisibleCount);
    }

    [Fact]
    public async Task Rows_say_which_file_they_are_from_what_they_override_and_whether_they_are_saved()
    {
        var chain = HookChains.Chain(2);
        var changed = ((SimpleHook)chain[0]) with { InjectionIndex = 9 };
        var other = EditorCorpus.Simple("Spawned", EditorCorpus.Other, "BaseNetworkable", EditorCorpus.Spawn);
        var (session, list) = await CreateAsync(HookChains.Project(chain, [changed, other]));
        var rows = list.Items.ToDictionary(static item => item.Name);

        // The first layer file is not named on its rows.
        Assert.Equal((false, false, "rust.opj"), (rows["B"].ShowsLayerFile, rows["B"].IsOverride, rows["B"].LayerFileName));
        Assert.Equal((true, true, "custom.opj"), (rows["A"].ShowsLayerFile, rows["A"].IsOverride, rows["A"].LayerFileName));
        Assert.Equal((true, false), (rows["Spawned"].ShowsLayerFile, rows["Spawned"].IsOverride));
        Assert.All(list.Items, static row => Assert.False(row.IsUnsaved));

        var changes = new List<string?>();
        rows["B"].PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        session.Apply("edit", EditorCorpus.SetIndex(rows["B"].Id, 3));
        Assert.True(rows["B"].IsUnsaved);
        Assert.False(rows["A"].IsUnsaved);

        await session.SaveAsync(Token);
        Assert.False(rows["B"].IsUnsaved);
        Assert.Equal([nameof(HookListItemViewModel.IsUnsaved), nameof(HookListItemViewModel.IsUnsaved)], changes);
    }

    [Fact]
    public async Task Opening_a_hook_the_layer_filter_hides_resets_the_filter()
    {
        var (session, list) = await CreateAsync();
        var shell = new EditorViewModel(session, new FakeDialogService(), new FakeFilePickerService(), new FakeWindowService(), new FakeGameAssemblyService(), new FakePatchRunner());
        shell.HookList.SelectedLayer = Choice(shell.HookList, "custom.opj");
        var killed = shell.HookList.Items.Single(static row => !row.IsFilteredOut).Id;

        // One the filter shows keeps it, and so does one that is on screen for its chain only.
        shell.OpenHookCommand.Execute(killed);
        Assert.Equal("custom.opj", shell.HookList.SelectedLayer.Text);
        shell.OpenHookCommand.Execute(EditorCorpus.PlayerHurt.Id);
        Assert.Equal("custom.opj", shell.HookList.SelectedLayer.Text);
        Assert.Equal("OnPlayerHurt", shell.SelectedTab!.Title);

        shell.OpenHookCommand.Execute(EditorCorpus.PlayerInit.Id);
        Assert.Equal(new LayerChoice(null, "All layer files"), shell.HookList.SelectedLayer);
        Assert.Equal(5, shell.HookList.VisibleCount);
        Assert.Equal("OnPlayerInit", shell.SelectedTab!.Title);
    }

    [Fact]
    public async Task The_real_Rust_list_has_867_rows_and_builds_in_under_a_second()
    {
        var path = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_OPJ");
        Assert.SkipWhen(string.IsNullOrEmpty(path) || !File.Exists(path), "OXIDE_TEST_RUST_OPJ is not set.");
        var session = await ProjectSession.OpenAsync(path!, Token);

        var watch = Stopwatch.StartNew();
        var list = new HookListViewModel(session);
        watch.Stop();

        Assert.Equal(867, list.TotalCount);
        Assert.Equal(867, list.VisibleCount);
        Assert.Equal(867, list.Items.Count);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), $"Building the list took {watch.Elapsed}.");
        Assert.Equal(867, list.Items.Select(static item => item.Id).Distinct().Count());

        // Disabled hooks are listed too; the listing is the patch-visible project plus them, in the same order.
        Assert.Equal(
            EditorCorpus.Flatten(session.Resolved).Select(static h => h.Hook.Id),
            list.Items.Where(static item => !item.Disabled).Select(static item => item.Id));
        Assert.All(list.Items, static item => Assert.False(string.IsNullOrEmpty(item.MethodText)));
    }

    [Fact]
    public async Task Filtering_867_rows_by_search_is_responsive()
    {
        var path = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_OPJ");
        Assert.SkipWhen(string.IsNullOrEmpty(path) || !File.Exists(path), "OXIDE_TEST_RUST_OPJ is not set.");
        var session = await ProjectSession.OpenAsync(path!, Token);
        var list = new HookListViewModel(session);
        var all = list.Items.ToArray();
        var project = session.Project;
        var resolved = session.Resolved;

        var typed = "";
        foreach (var letter in "onplayer")
        {
            typed += letter;
            list.SearchText = typed;
            Assert.Equal(all.Count(row => Matches(row, typed)), list.VisibleCount);
            Assert.Equal(list.Items.Count, list.VisibleCount);
        }

        Assert.NotEmpty(list.Items);
        Assert.True(list.Items.Count < all.Length);
        Assert.Equal(all.Where(row => Matches(row, typed)), list.Items);
        list.SearchText = string.Empty;
        Assert.Equal(all, list.Items);

        // Filtering never re-reads or re-merges the project.
        Assert.Same(project, session.Project);
        Assert.Same(resolved, session.Resolved);
    }

    [Fact]
    public async Task An_edit_in_the_real_Rust_list_updates_one_row_and_nothing_else()
    {
        var path = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_OPJ");
        Assert.SkipWhen(string.IsNullOrEmpty(path) || !File.Exists(path), "OXIDE_TEST_RUST_OPJ is not set.");
        var session = await ProjectSession.OpenAsync(path!, Token);
        var list = new HookListViewModel(session);
        var rows = list.Items.ToArray();
        var target = rows.First(static item => item.Kind == HookKind.Simple);
        var changedRows = new List<string>();
        foreach (var row in rows)
        {
            row.PropertyChanged += (sender, _) => changedRows.Add(((HookListItemViewModel)sender!).Name);
        }

        var events = Watch(list);

        session.Apply("rename", EditorCorpus.Rename(target.Id, target.HookName + "Edited"));

        Assert.Empty(events);
        Assert.Equal([target.Name], changedRows.Distinct());
        Assert.Equal(867, list.TotalCount);
        Assert.Equal(rows, list.Items);
        Assert.EndsWith("Edited", target.HookName, StringComparison.Ordinal);
    }

    private static bool Matches(HookListItemViewModel row, string search) =>
        row.HookName.Contains(search, StringComparison.OrdinalIgnoreCase)
        || row.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
        || row.TypeName.Contains(search, StringComparison.OrdinalIgnoreCase)
        || row.MethodText.Contains(search, StringComparison.OrdinalIgnoreCase);
}
