using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Collections.Specialized;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.Decompile.Browsing.Models;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// The code browser: the lazy tree, the search and what they ask the shell to open.
/// </summary>
public sealed class CodeBrowserViewModelTests
{
    private const string _game = BrowserRig.Game;

    private static readonly TimeSpan _debounce = TimeSpan.FromMilliseconds(200);

    private static SearchResult MethodResult(MethodSignature signature) =>
        new(MemberKind.Method, _game, BrowserRig.Player, signature.Name, signature, 1);

    private static SearchResult TypeResult(string type) => new(MemberKind.NestedType, _game, type, "public class " + type, null, 1);

    [Fact]
    public Task Nothing_is_read_until_the_browser_is_loaded() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();

        Assert.Empty(rig.Code.BrowserRequests);
        Assert.Empty(rig.Browser.Calls);
        Assert.Empty(rig.ViewModel.Roots);
    });

    [Fact]
    public Task Roots_list_managed_assemblies_with_project_assemblies_first() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync(BrowserRig.Hook("a", BrowserRig.Heal));
        rig.Browser.OnManaged = _ => ValueTask.FromResult<ImmutableArray<string>>(["Alpha.dll", "zeta.dll", _game.ToUpperInvariant(), "Beta.dll"]);

        await rig.LoadAsync();

        Assert.Equal([_game.ToUpperInvariant(), "Alpha.dll", "Beta.dll", "zeta.dll"], rig.ViewModel.Roots.Select(root => root.Name));
        Assert.Equal([true, false, false, false], rig.ViewModel.Roots.Select(root => root.IsProjectAssembly));
        Assert.All(rig.ViewModel.Roots, root => Assert.Equal(CodeNodeKind.Assembly, root.Kind));
        Assert.Equal(CodeNodeKind.Loading, Assert.Single(rig.Root("Alpha.dll").Children).Kind);
        Assert.Null(rig.ViewModel.Message);
        Assert.False(rig.ViewModel.IsLoading);
        Assert.Equal([rig.GameFolder], rig.Code.BrowserRequests);
    });

    [Fact]
    public Task The_browser_is_asked_off_the_UI_thread() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        var ui = Environment.CurrentManagedThreadId;

        _ = await rig.ExpandPlayerAsync();
        rig.ViewModel.SearchText = "Heal";
        rig.Clock.Advance(_debounce);
        await rig.ViewModel.SearchTask;

        Assert.Equal(5, rig.Browser.Calls.Count);
        Assert.All(rig.Browser.Calls, call => Assert.NotEqual(ui, call.Thread));
    });

    [Fact]
    public Task No_game_folder_a_missing_one_or_one_without_managed_assemblies_is_said() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        rig.Browser.Names.Clear();

        await rig.LoadAsync();

        Assert.Empty(rig.ViewModel.Roots);
        Assert.Contains("no managed assemblies", rig.ViewModel.Message, StringComparison.Ordinal);

        rig.Session.Apply("folder", project => project with { TargetDirectory = string.Empty });
        await rig.ViewModel.RootsTask;
        Assert.Contains("no game folder", rig.ViewModel.Message, StringComparison.Ordinal);

        var missing = rig.Temp.Combine("gone");
        rig.Session.Apply("folder", project => project with { TargetDirectory = missing });
        await rig.ViewModel.RootsTask;
        Assert.Contains("does not exist", rig.ViewModel.Message, StringComparison.Ordinal);
        Assert.Contains(missing, rig.ViewModel.Message, StringComparison.Ordinal);
    });

    [Fact]
    public Task A_node_loads_its_children_on_first_expansion_only_and_shows_the_loading_row_meanwhile() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        var namespaces = new TaskCompletionSource<ImmutableArray<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Browser.OnNamespaces = (_, _) => new ValueTask<ImmutableArray<string>>(namespaces.Task);
        await rig.LoadAsync();
        var assembly = rig.Root(_game);
        Assert.Equal(0, rig.Browser.CountOf($"namespaces {_game}"));

        // The view sets IsExpanded; the command is the other way in.
        assembly.IsExpanded = true;
        var expanding = rig.ExpandAsync(assembly);
        await BrowserRig.WaitAsync(() => rig.Browser.CountOf($"namespaces {_game}") == 1);

        Assert.Equal(CodeNodeKind.Loading, Assert.Single(assembly.Children).Kind);
        Assert.False(expanding.IsCompleted);

        namespaces.SetResult([string.Empty, "Game"]);
        await expanding;

        Assert.Equal(["(global namespace)", "Game"], assembly.Children.Select(child => child.Display));
        Assert.All(assembly.Children, child => Assert.Equal(CodeNodeKind.Namespace, child.Kind));

        assembly.IsExpanded = false;
        await rig.ExpandAsync(assembly);
        Assert.Equal(1, rig.Browser.CountOf($"namespaces {_game}"));
    });

    [Fact]
    public Task The_tree_goes_down_to_the_members() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        rig.Browser.Members[(_game, BrowserRig.Player)].AddRange(
        [
            FakeAssemblyBrowser.Member(MemberKind.Field, "Health"),
            FakeAssemblyBrowser.Member(MemberKind.Property, "Name"),
            FakeAssemblyBrowser.Member(MemberKind.Event, "Died"),
            FakeAssemblyBrowser.Member(MemberKind.NestedType, "Slot`1"),
        ]);

        var type = await rig.ExpandPlayerAsync();

        Assert.Equal((CodeNodeKind.Type, "Player", BrowserRig.Player, _game), (type.Kind, type.Display, type.TypeFullName, type.Assembly));
        Assert.Equal(
            [CodeNodeKind.Method, CodeNodeKind.Method, CodeNodeKind.Field, CodeNodeKind.Property, CodeNodeKind.Event, CodeNodeKind.Type],
            type.Children.Select(child => child.Kind));
        var heal = BrowserRig.Child(type, "Heal");
        Assert.Equal(new MethodKey(_game, BrowserRig.Player, BrowserRig.Heal), heal.Method);
        Assert.Empty(heal.Children);
        var nested = BrowserRig.Child(type, "Slot`1");
        Assert.Equal((BrowserRig.Player + "/Slot`1", "Slot"), (nested.TypeFullName, nested.Display));
        Assert.Equal(CodeNodeKind.Loading, Assert.Single(nested.Children).Kind);
    });

    [Fact]
    public Task A_failed_load_shows_one_error_row() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        rig.Browser.OnNamespaces = (_, _) => throw new IOException("the share\r\nis gone");
        await rig.LoadAsync();
        var assembly = rig.Root(_game);

        await rig.ExpandAsync(assembly);

        var row = Assert.Single(assembly.Children);
        Assert.Equal(CodeNodeKind.Message, row.Kind);
        Assert.Contains("the share is gone", row.Display, StringComparison.Ordinal);

        // Expanding it again tries again.
        rig.Browser.OnNamespaces = null;
        assembly.IsExpanded = false;
        await rig.ExpandAsync(assembly);
        Assert.Equal("Game", Assert.Single(assembly.Children).Display);
    });

    [Fact]
    public Task An_assembly_that_gives_no_namespaces_shows_one_row_saying_so() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        rig.Browser.Namespaces[_game].Clear();
        await rig.LoadAsync();
        var assembly = rig.Root(_game);

        await rig.ExpandAsync(assembly);

        Assert.Equal(CodeNodeKind.Message, Assert.Single(assembly.Children).Kind);
    });

    [Fact]
    public Task Compiler_generated_types_are_hidden_until_the_toggle_and_the_toggle_keeps_expansion_state() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        rig.Browser.Types[(_game, "Game")].Add(FakeAssemblyBrowser.Summary(_game, "Game.<>c", "<>c", "Game", generated: true));
        _ = await rig.ExpandPlayerAsync();
        rig.Browser.Add("Other.dll", "Other", "Thing");
        Assert.False(rig.ViewModel.ShowCompilerGenerated);
        var assembly = rig.Root(_game);
        Assert.Equal(["Player"], assembly.Children.Single().Children.Select(child => child.Name));

        rig.ViewModel.ShowCompilerGenerated = true;
        await rig.ViewModel.RootsTask;

        // The assembly node is the same; what was open is open again, what was not is not.
        Assert.Same(assembly, rig.Root(_game));
        Assert.True(assembly.IsExpanded);
        var space = Assert.Single(assembly.Children);
        Assert.True(space.IsExpanded);
        Assert.Equal(["Player", "<>c"], space.Children.Select(child => child.Name));
        var player = BrowserRig.Child(space, "Player");
        Assert.True(player.IsExpanded);
        Assert.Equal(["Heal", "Update"], player.Children.Select(child => child.Name));
        Assert.False(BrowserRig.Child(space, "<>c").IsExpanded);
        Assert.False(rig.Root("Other.dll").IsExpanded);

        rig.ViewModel.ShowCompilerGenerated = false;
        await rig.ViewModel.RootsTask;
        Assert.Equal(["Player"], assembly.Children.Single().Children.Select(child => child.Name));
        Assert.True(assembly.Children.Single().Children.Single().IsExpanded);
    });

    [Fact]
    public Task The_selected_row_is_selected_again_after_the_tree_is_read_again() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        var type = await rig.ExpandPlayerAsync();
        var before = BrowserRig.Child(type, "Heal");
        before.IsSelected = true;

        rig.ViewModel.ShowCompilerGenerated = true;
        await rig.ViewModel.RootsTask;

        var player = rig.Root(_game).Children.Single().Children.Single();
        var heal = BrowserRig.Child(player, "Heal");
        Assert.NotSame(before, heal);
        Assert.True(heal.IsSelected);
        Assert.False(BrowserRig.Child(player, "Update").IsSelected);
        Assert.False(player.IsSelected);
    });

    [Fact]
    public Task Toggling_twice_while_the_tree_is_still_loading_keeps_what_was_open() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        _ = await rig.ExpandPlayerAsync();
        var held = new TaskCompletionSource<ImmutableArray<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Browser.OnNamespaces = (_, ct) => new ValueTask<ImmutableArray<string>>(held.Task.WaitAsync(ct));

        rig.ViewModel.ShowCompilerGenerated = true;

        // The second toggle comes while the assembly node waits for its namespaces: what was open is then only remembered, not there.
        await BrowserRig.WaitAsync(() => rig.Browser.CountOf($"namespaces {_game}") == 2);
        Assert.Equal(CodeNodeKind.Loading, Assert.Single(rig.Root(_game).Children).Kind);
        rig.Browser.OnNamespaces = null;
        rig.ViewModel.ShowCompilerGenerated = false;
        await rig.ViewModel.RootsTask;
        held.SetResult(["Old"]);

        var player = rig.Root(_game).Children.Single().Children.Single();
        Assert.True(player.IsExpanded);
        Assert.Equal(2, player.Children.Count);
    });

    [Fact]
    public Task A_node_opened_while_the_tree_is_being_read_again_gets_its_rows_once() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        await rig.LoadAsync();
        var names = new TaskCompletionSource<ImmutableArray<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new TaskCompletionSource<ImmutableArray<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Browser.OnManaged = _ => new ValueTask<ImmutableArray<string>>(names.Task);
        rig.Browser.OnNamespaces = (_, _) => new ValueTask<ImmutableArray<string>>(first.Task);
        rig.Code.Invalidate(rig.GameFolder);
        var assembly = rig.Root(_game);

        var opening = rig.ExpandAsync(assembly);
        await BrowserRig.WaitAsync(() => rig.Browser.CountOf($"namespaces {_game}") == 1);
        rig.Browser.OnNamespaces = null;
        names.SetResult([_game]);
        await rig.ViewModel.RootsTask;
        // The late answer of the read that was given up.
        first.SetResult(["Old"]);
        await opening;

        Assert.Equal(["Game"], assembly.Children.Select(child => child.Display));
    });

    [Fact]
    public Task A_read_that_fails_keeps_what_was_open_for_the_next_one() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        _ = await rig.ExpandPlayerAsync();
        var assembly = rig.Root(_game);
        rig.Browser.OnNamespaces = (_, _) => throw new IOException("locked");
        rig.ViewModel.ShowCompilerGenerated = true;
        await rig.ViewModel.RootsTask;
        Assert.Equal(CodeNodeKind.Message, Assert.Single(assembly.Children).Kind);

        rig.Browser.OnNamespaces = null;
        rig.ViewModel.ShowCompilerGenerated = false;
        await rig.ViewModel.RootsTask;

        var player = assembly.Children.Single().Children.Single();
        Assert.True(player.IsExpanded);
        Assert.Equal(2, player.Children.Count);
    });

    [Fact]
    public Task Reading_the_tree_again_does_not_move_assemblies_that_keep_their_place() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        rig.Browser.Add("Alpha.dll", "Alpha", "Thing");
        await rig.LoadAsync();
        var changes = new List<NotifyCollectionChangedAction>();
        rig.ViewModel.Roots.CollectionChanged += (_, e) => changes.Add(e.Action);

        rig.ViewModel.ShowCompilerGenerated = true;
        await rig.ViewModel.RootsTask;

        Assert.Empty(changes);
    });

    [Fact]
    public Task A_project_edit_that_changes_no_hook_leaves_the_tree_alone() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync(BrowserRig.Hook("a", BrowserRig.Heal));
        _ = await rig.ExpandPlayerAsync();
        var asked = 0;
        rig.ViewModel.GoToHookCommand.CanExecuteChanged += (_, _) => asked++;

        rig.Session.Apply("name", project => project with { Name = "Other" });
        Assert.Equal(0, asked);

        rig.Session.Apply("add", project => Oxide.Patcher.App.Editing.HookEdits.AddToMethod(project, new MethodKey(_game, BrowserRig.Player, BrowserRig.Update), new Oxide.Patcher.App.Models.Editing.NewHookPlace(0, IndexBase.Original), "hash", null, project.Layers.Length - 1).Project);
        Assert.Equal(1, asked);
    });

    [Fact]
    public Task Changed_game_files_run_the_search_again() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        rig.Browser.OnSearch = (_, _) => ValueTask.FromResult<ImmutableArray<SearchResult>>([MethodResult(BrowserRig.Heal)]);
        rig.ViewModel.SearchText = "e";
        rig.Clock.Advance(_debounce);
        await rig.ViewModel.SearchTask;
        rig.Browser.OnSearch = (_, _) => ValueTask.FromResult<ImmutableArray<SearchResult>>([MethodResult(BrowserRig.Update)]);

        rig.Code.Invalidate(rig.GameFolder);

        Assert.Empty(rig.ViewModel.SearchResults);
        rig.Clock.Advance(_debounce);
        await rig.ViewModel.SearchTask;
        Assert.Equal([MethodResult(BrowserRig.Update)], rig.ViewModel.SearchResults);
    });

    [Fact]
    public Task Refresh_of_a_folder_that_is_gone_drops_the_results_too() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        await rig.LoadAsync();
        rig.Browser.OnSearch = (_, _) => ValueTask.FromResult<ImmutableArray<SearchResult>>([MethodResult(BrowserRig.Heal)]);
        rig.ViewModel.SearchText = "Heal";
        rig.Clock.Advance(_debounce);
        await rig.ViewModel.SearchTask;
        Directory.Delete(rig.GameFolder);

        rig.ViewModel.RefreshCommand.Execute(null);

        Assert.Empty(rig.ViewModel.Roots);
        Assert.Empty(rig.ViewModel.SearchResults);
        Assert.Contains("does not exist", rig.ViewModel.SearchMessage, StringComparison.Ordinal);
    });

    [Fact]
    public Task A_member_read_that_was_superseded_is_cancelled_and_not_shown() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        await rig.LoadAsync();
        var assembly = rig.Root(_game);
        await rig.ExpandAsync(assembly);
        var space = assembly.Children.Single();
        await rig.ExpandAsync(space);
        var held = new TaskCompletionSource<ImmutableArray<MemberSummary>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var token = CancellationToken.None;
        rig.Browser.OnMembers = (_, ct) =>
        {
            token = ct;

            return new ValueTask<ImmutableArray<MemberSummary>>(held.Task);
        };
        var opening = rig.ExpandAsync(space.Children.Single());
        await BrowserRig.WaitAsync(() => rig.Browser.CountOf($"members {_game} {BrowserRig.Player}") == 1);
        rig.Browser.OnMembers = null;

        rig.Code.Invalidate(rig.GameFolder);
        await rig.ViewModel.RootsTask;
        held.SetResult([FakeAssemblyBrowser.Member(MemberKind.Field, "Old")]);
        await opening;

        Assert.True(token.IsCancellationRequested);
        var player = rig.Root(_game).Children.Single().Children.Single();
        Assert.Equal(["Heal", "Update"], player.Children.Select(node => node.Name));
    });

    [Fact]
    public Task Nothing_more_is_added_when_the_browser_is_disposed_between_two_batches() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        rig.Browser.Types[(_game, "Game")] = [.. Enumerable.Range(0, 1200).Select(i => FakeAssemblyBrowser.Summary(_game, $"Game.T{i:0000}", $"T{i:0000}", "Game"))];
        await rig.LoadAsync();
        var assembly = rig.Root(_game);
        await rig.ExpandAsync(assembly);
        var space = assembly.Children.Single();
        var expanding = rig.ExpandAsync(space);
        await BrowserRig.WaitAsync(() => space.Children.Count == 501);

        rig.ViewModel.Dispose();
        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await expanding;

        Assert.Equal(501, space.Children.Count);
    });

    [Fact]
    public Task Changes_are_raised_on_the_UI_thread() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        var ui = Environment.CurrentManagedThreadId;
        var threads = new ConcurrentBag<int>();
        void Watch(object node)
        {
            if (node is System.ComponentModel.INotifyPropertyChanged source)
            {
                source.PropertyChanged += (_, _) => threads.Add(Environment.CurrentManagedThreadId);
            }
        }

        void WatchRows(System.Collections.Specialized.INotifyCollectionChanged rows) => rows.CollectionChanged += (_, e) =>
        {
            threads.Add(Environment.CurrentManagedThreadId);
            foreach (var item in e.NewItems?.OfType<CodeNodeViewModel>() ?? [])
            {
                Watch(item);
                WatchRows(item.Children);
            }
        };
        Watch(rig.ViewModel);
        WatchRows(rig.ViewModel.Roots);
        WatchRows(rig.ViewModel.SearchResults);
        rig.Browser.OnSearch = (_, _) => ValueTask.FromResult<ImmutableArray<SearchResult>>([MethodResult(BrowserRig.Heal)]);

        _ = await rig.ExpandPlayerAsync();
        rig.ViewModel.SearchText = "Heal";
        rig.Clock.Advance(_debounce);
        await rig.ViewModel.SearchTask;

        Assert.True(threads.Count > 8);
        Assert.All(threads, thread => Assert.Equal(ui, thread));
    });

    [Fact]
    public Task A_folder_with_5000_types_in_one_namespace_expands_in_batches_of_500() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        rig.Browser.Types[(_game, "Game")] = [.. Enumerable.Range(0, 5000).Select(i => FakeAssemblyBrowser.Summary(_game, $"Game.T{i:0000}", $"T{i:0000}", "Game"))];
        await rig.LoadAsync();
        var assembly = rig.Root(_game);
        await rig.ExpandAsync(assembly);
        var space = assembly.Children.Single();
        var added = 0;
        space.Children.CollectionChanged += (_, e) => added += e.Action == NotifyCollectionChangedAction.Add ? e.NewItems!.Count : 0;

        var expanding = rig.ExpandAsync(space);
        for (var batch = 1; batch <= 10; batch++)
        {
            var expected = batch * 500;
            await BrowserRig.WaitAsync(() => added >= expected);

            // The UI thread is free again, and nothing more comes until time has passed: one batch is all that runs in one go.
            await Task.Delay(20, TestContext.Current.CancellationToken);
            Assert.Equal(expected, added);
            if (batch < 10)
            {
                Assert.Equal(CodeNodeKind.Loading, space.Children[^1].Kind);
                Assert.Equal(expected + 1, space.Children.Count);
                Assert.False(expanding.IsCompleted);
                rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
            }
        }

        await expanding;
        Assert.Equal(5000, space.Children.Count);
        Assert.Equal(("T0000", "T4999"), (space.Children[0].Name, space.Children[^1].Name));
    });

    [Fact]
    public Task Search_is_debounced_cancels_the_previous_search_and_shows_results_for_the_last_text_only() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        var pending = new Dictionary<string, (TaskCompletionSource<ImmutableArray<SearchResult>> Result, CancellationToken Token)>();
        rig.Browser.OnSearch = (query, ct) =>
        {
            var result = new TaskCompletionSource<ImmutableArray<SearchResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (pending)
            {
                pending[query] = (result, ct);
            }

            return new ValueTask<ImmutableArray<SearchResult>>(result.Task);
        };
        int Asked()
        {
            lock (pending)
            {
                return pending.Count;
            }
        }

        rig.ViewModel.SearchText = "H";
        Assert.True(rig.ViewModel.IsSearching);
        rig.Clock.Advance(TimeSpan.FromMilliseconds(100));
        rig.ViewModel.SearchText = "He";
        rig.Clock.Advance(TimeSpan.FromMilliseconds(199));
        await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.Equal(0, Asked());

        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
        await BrowserRig.WaitAsync(() => Asked() == 1);
        var first = rig.ViewModel.SearchTask;

        rig.ViewModel.SearchText = "Heal";
        Assert.True(pending["He"].Token.IsCancellationRequested);
        rig.Clock.Advance(_debounce);
        await BrowserRig.WaitAsync(() => Asked() == 2);
        Assert.True(rig.ViewModel.IsSearching);

        // The late answer of the search that was given up is not shown.
        pending["He"].Result.SetResult([MethodResult(BrowserRig.Update)]);
        await first;
        Assert.Empty(rig.ViewModel.SearchResults);
        Assert.True(rig.ViewModel.IsSearching);

        pending["Heal"].Result.SetResult([MethodResult(BrowserRig.Heal)]);
        await rig.ViewModel.SearchTask;
        Assert.Equal([MethodResult(BrowserRig.Heal)], rig.ViewModel.SearchResults);
        Assert.False(rig.ViewModel.IsSearching);
        Assert.Null(rig.ViewModel.SearchMessage);

        rig.ViewModel.SearchText = "  ";
        Assert.Empty(rig.ViewModel.SearchResults);
        Assert.False(rig.ViewModel.IsSearching);
        rig.Clock.Advance(_debounce);
        Assert.Equal(2, Asked());
    });

    [Fact]
    public Task A_search_says_when_it_finds_nothing_when_there_is_more_and_when_it_fails() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        async Task SearchAsync(string text)
        {
            rig.ViewModel.SearchText = text;
            rig.Clock.Advance(_debounce);
            await rig.ViewModel.SearchTask;
        }

        await SearchAsync("nothing");
        Assert.Equal("Nothing matches.", rig.ViewModel.SearchMessage);

        rig.Browser.OnSearch = (_, _) => ValueTask.FromResult(Enumerable.Range(0, 201).Select(i => TypeResult("Game.T" + i)).ToImmutableArray());
        await SearchAsync("T");
        Assert.Equal(200, rig.ViewModel.SearchResults.Count);
        Assert.Contains("200", rig.ViewModel.SearchMessage, StringComparison.Ordinal);

        rig.Browser.OnSearch = (_, _) => throw new IOException("the share is gone");
        await SearchAsync("x");
        Assert.Empty(rig.ViewModel.SearchResults);
        Assert.False(rig.ViewModel.IsSearching);
        Assert.Contains("the share is gone", rig.ViewModel.SearchMessage, StringComparison.Ordinal);
    });

    [Fact]
    public Task Opening_a_method_result_calls_OpenMethod_and_a_type_result_OpenType() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        var type = await rig.ExpandPlayerAsync();

        rig.ViewModel.OpenCommand.Execute(MethodResult(BrowserRig.Heal));
        rig.ViewModel.OpenCommand.Execute(TypeResult("Game.Player/Slot"));
        rig.ViewModel.OpenCommand.Execute(BrowserRig.Child(type, "Update"));
        rig.ViewModel.OpenCommand.Execute(type);
        rig.ViewModel.OpenCommand.Execute(new SearchResult(MemberKind.Field, _game, BrowserRig.Player, "public int Health", null, 1));

        Assert.Equal([new MethodKey(_game, BrowserRig.Player, BrowserRig.Heal), new MethodKey(_game, BrowserRig.Player, BrowserRig.Update)], rig.OpenedMethods);

        // A field has no view of its own: its type is opened.
        Assert.Equal([(_game, "Game.Player/Slot"), (_game, BrowserRig.Player), (_game, BrowserRig.Player)], rig.OpenedTypes);
        Assert.False(rig.ViewModel.OpenCommand.CanExecute(rig.Root(_game)));
        Assert.False(rig.ViewModel.OpenCommand.CanExecute(null));
    });

    [Fact]
    public Task HookThisMethod_asks_the_shell_for_a_method_node_or_result_only() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        var type = await rig.ExpandPlayerAsync();

        rig.ViewModel.HookThisMethodCommand.Execute(BrowserRig.Child(type, "Heal"));
        rig.ViewModel.HookThisMethodCommand.Execute(MethodResult(BrowserRig.Update));

        Assert.Equal([new MethodKey(_game, BrowserRig.Player, BrowserRig.Heal), new MethodKey(_game, BrowserRig.Player, BrowserRig.Update)], rig.HookedMethods);
        Assert.False(rig.ViewModel.HookThisMethodCommand.CanExecute(type));
        Assert.False(rig.ViewModel.HookThisMethodCommand.CanExecute(TypeResult(BrowserRig.Player)));
    });

    [Fact]
    public Task HookCount_comes_from_the_project_hooks_and_updates_when_a_hook_is_added_or_removed() => UiThread.RunAsync(async () =>
    {
        var heal = BrowserRig.Hook("a", BrowserRig.Heal);
        var nested = BrowserRig.Hook("b", BrowserRig.Update, type: BrowserRig.Player + "/Slot");
        var disabled = BrowserRig.Hook("c", BrowserRig.Heal) with { Disabled = true };
        using var rig = await BrowserRig.CreateAsync(heal, nested, disabled);
        rig.Browser.Add("Other.dll", "Other", "Thing");

        var type = await rig.ExpandPlayerAsync();
        var assembly = rig.Root(_game);
        var space = assembly.Children.Single();
        var update = BrowserRig.Child(type, "Update");
        int[] Counts() => [assembly.HookCount, space.HookCount, type.HookCount, BrowserRig.Child(type, "Heal").HookCount, update.HookCount];

        Assert.Equal([3, 3, 3, 2, 0], Counts());
        Assert.Equal(0, rig.Root("Other.dll").HookCount);

        rig.Session.Apply("add", project => Oxide.Patcher.App.Editing.HookEdits.AddToMethod(project, update.Method!.Value, new Oxide.Patcher.App.Models.Editing.NewHookPlace(0, IndexBase.Original), "hash", null, project.Layers.Length - 1).Project);
        Assert.Equal([4, 4, 4, 2, 1], Counts());

        rig.Session.Apply("remove", EditorCorpus.Remove(heal.Id));
        Assert.Equal([3, 3, 3, 1, 1], Counts());
        rig.Session.Undo();
        Assert.Equal([4, 4, 4, 2, 1], Counts());
    });

    [Fact]
    public Task A_project_that_gains_a_manifest_moves_its_assembly_to_the_front() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync(BrowserRig.Hook("a", BrowserRig.Heal));
        rig.Browser.Add("Alpha.dll", "Alpha", "Thing");
        await rig.LoadAsync();
        var alpha = rig.Root("Alpha.dll");
        Assert.Same(alpha, rig.ViewModel.Roots[1]);

        rig.Session.Apply("add", project => Oxide.Patcher.App.Editing.HookEdits.AddToMethod(project, new MethodKey("Alpha.dll", "Alpha.Thing", BrowserRig.Update), new Oxide.Patcher.App.Models.Editing.NewHookPlace(0, IndexBase.Original), "hash", null, project.Layers.Length - 1).Project);

        Assert.Same(alpha, rig.ViewModel.Roots[0]);
        Assert.True(alpha.IsProjectAssembly);
        Assert.Equal(1, alpha.HookCount);
    });

    [Fact]
    public Task GoToHook_with_two_hooks_opens_the_first_by_order_and_says_so() => UiThread.RunAsync(async () =>
    {
        var second = BrowserRig.Hook("second", BrowserRig.Heal, order: 1);
        var first = BrowserRig.Hook("first", BrowserRig.Heal, order: 0);
        var only = BrowserRig.Hook("only", BrowserRig.Update, order: 2);
        using var rig = await BrowserRig.CreateAsync(second, first, only);
        var type = await rig.ExpandPlayerAsync();

        rig.ViewModel.GoToHookCommand.Execute(BrowserRig.Child(type, "Heal"));

        Assert.Equal([first.Id], rig.OpenedHooks);
        Assert.Contains("2 hooks", rig.ViewModel.Notice, StringComparison.Ordinal);
        Assert.Contains("first", rig.ViewModel.Notice, StringComparison.Ordinal);

        rig.ViewModel.GoToHookCommand.Execute(MethodResult(BrowserRig.Update));
        Assert.Equal([first.Id, only.Id], rig.OpenedHooks);
        Assert.Null(rig.ViewModel.Notice);
        Assert.False(rig.ViewModel.GoToHookCommand.CanExecute(type));
    });

    [Fact]
    public Task GoToHook_cannot_execute_for_a_method_without_hooks_until_one_is_added() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        var type = await rig.ExpandPlayerAsync();
        var heal = BrowserRig.Child(type, "Heal");
        var asked = 0;
        rig.ViewModel.GoToHookCommand.CanExecuteChanged += (_, _) => asked++;
        Assert.False(rig.ViewModel.GoToHookCommand.CanExecute(heal));

        rig.Session.Apply("add", project => Oxide.Patcher.App.Editing.HookEdits.AddToMethod(project, heal.Method!.Value, new Oxide.Patcher.App.Models.Editing.NewHookPlace(0, IndexBase.Original), "hash", null, project.Layers.Length - 1).Project);

        Assert.True(rig.ViewModel.GoToHookCommand.CanExecute(heal));
        Assert.True(asked > 0);
    });

    [Fact]
    public Task Changing_the_game_folder_rebuilds_the_roots_and_drops_stale_search_results() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        _ = await rig.ExpandPlayerAsync();
        rig.Browser.OnSearch = (_, _) => ValueTask.FromResult<ImmutableArray<SearchResult>>([MethodResult(BrowserRig.Heal)]);
        rig.ViewModel.SearchText = "Heal";
        rig.Clock.Advance(_debounce);
        await rig.ViewModel.SearchTask;
        Assert.Single(rig.ViewModel.SearchResults);
        var other = new FakeAssemblyBrowser();
        other.Add("New.dll", "New", "Thing");
        var folder = rig.Temp.Combine("other");
        Directory.CreateDirectory(folder);
        rig.Code.OnBrowserFor = asked => asked == folder ? other : rig.Browser;

        rig.Session.Apply("folder", project => project with { TargetDirectory = folder });

        Assert.Empty(rig.ViewModel.SearchResults);
        await rig.ViewModel.RootsTask;
        var root = Assert.Single(rig.ViewModel.Roots);
        Assert.Equal("New.dll", root.Name);
        Assert.False(root.IsExpanded);
        rig.Clock.Advance(_debounce);
        await rig.ViewModel.SearchTask;
        Assert.Empty(rig.ViewModel.SearchResults);
        Assert.Equal(1, other.CountOf("search Heal"));
    });

    [Fact]
    public Task Changed_game_files_rebuild_the_tree_and_keep_what_was_open() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        _ = await rig.ExpandPlayerAsync();
        rig.Browser.Add("Added.dll", "Added", "Thing");
        rig.Browser.Members[(_game, BrowserRig.Player)].RemoveAt(1);

        // Another folder's files changing is none of the browser's business.
        rig.Code.Invalidate(rig.Temp.Combine("elsewhere"));
        Assert.Equal(1, rig.Browser.CountOf("managed"));

        rig.Code.Invalidate(rig.GameFolder + Path.DirectorySeparatorChar);
        await rig.ViewModel.RootsTask;

        Assert.Equal([_game, "Added.dll"], rig.ViewModel.Roots.Select(node => node.Name));
        var player = rig.Root(_game).Children.Single().Children.Single();
        Assert.True(player.IsExpanded);
        Assert.Equal(["Heal"], player.Children.Select(node => node.Name));
    });

    [Fact]
    public Task A_network_folder_that_was_never_probed_is_refreshed_when_its_files_change_and_on_request() => UiThread.RunAsync(async () =>
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Network paths are Windows paths.");
        const string share = @"\\nowhere.invalid\games\Managed";
        using var rig = await BrowserRig.CreateAsync(share, []);
        var names = rig.Browser.Names.ToArray();
        rig.Browser.Names.Clear();
        await rig.LoadAsync();
        Assert.Empty(rig.ViewModel.Roots);
        Assert.Contains("no managed assemblies", rig.ViewModel.Message, StringComparison.Ordinal);

        rig.Browser.Names.AddRange(names);
        rig.ViewModel.RefreshCommand.Execute(null);
        await rig.ViewModel.RootsTask;

        Assert.Equal([share], rig.Code.Invalidations);
        Assert.Single(rig.ViewModel.Roots);
        Assert.Null(rig.ViewModel.Message);

        rig.Browser.Names.Clear();
        rig.Code.Invalidate(share);
        await rig.ViewModel.RootsTask;
        Assert.Empty(rig.ViewModel.Roots);
    });

    [Fact]
    public Task Dispose_cancels_loads_and_searches() => UiThread.RunAsync(async () =>
    {
        using var rig = await BrowserRig.CreateAsync();
        var tokens = new ConcurrentQueue<CancellationToken>();
        rig.Browser.OnNamespaces = (_, ct) =>
        {
            tokens.Enqueue(ct);

            return new ValueTask<ImmutableArray<string>>(new TaskCompletionSource<ImmutableArray<string>>().Task.WaitAsync(ct));
        };
        rig.Browser.OnSearch = (_, ct) =>
        {
            tokens.Enqueue(ct);

            return new ValueTask<ImmutableArray<SearchResult>>(new TaskCompletionSource<ImmutableArray<SearchResult>>().Task.WaitAsync(ct));
        };
        await rig.LoadAsync();
        var assembly = rig.Root(_game);
        var expanding = rig.ExpandAsync(assembly);
        rig.ViewModel.SearchText = "x";
        rig.Clock.Advance(_debounce);
        await BrowserRig.WaitAsync(() => tokens.Count == 2);
        Assert.Equal(1, rig.Code.ListenerCount);

        rig.ViewModel.Dispose();

        await expanding;
        await rig.ViewModel.SearchTask;
        Assert.All(tokens, token => Assert.True(token.IsCancellationRequested));
        Assert.Equal(0, rig.Code.ListenerCount);
        Assert.Equal(CodeNodeKind.Loading, Assert.Single(assembly.Children).Kind);

        // Nothing starts any more.
        rig.ViewModel.SearchText = "y";
        rig.Session.Apply("folder", project => project with { TargetDirectory = rig.Temp.Path });
        await rig.LoadAsync();
        rig.ViewModel.RefreshCommand.Execute(null);
        assembly.IsExpanded = false;
        await rig.ExpandAsync(assembly);
        rig.ViewModel.Dispose();
        Assert.Equal(1, rig.Browser.CountOf("managed"));
        Assert.Equal(2, tokens.Count);
        Assert.Empty(rig.Code.Invalidations);
    });
}
