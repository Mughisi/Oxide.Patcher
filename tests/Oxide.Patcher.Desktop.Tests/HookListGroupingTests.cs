using System.Collections.Immutable;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Desktop.Grouping;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Models;
using Xunit;
using Path = System.Windows.Shapes.Path;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The hook list as a tree: file (the assembly) &gt; category &gt; hook, both group levels collapsible (the state is the view-model's <see cref="HookGroupState"/>).
/// </summary>
public class HookListGroupingTests
{
    private const string _main = EditorProjects.Main;
    private const string _other = EditorProjects.Other;

    private static ListBox HookList(EditorRig rig) => rig.Find<ListBox>("Hook list");

    private static string Title(CollectionViewGroup group) => ((HookGroupName)group.Name).Title;

    /// <summary>
    /// The shape of the view's groups, independent of which containers are realised: <c>file[category(hook,hook) category(...)] file[...]</c>.
    /// </summary>
    private static string Shape(ListBox list) =>
        string.Join(
            " ",
            list.Items.Groups!.Cast<CollectionViewGroup>().Select(file =>
                Title(file) + "[" + string.Join(" ", file.Items.Cast<CollectionViewGroup>().Select(category => Title(category) + "(" + string.Join(",", category.Items.Cast<HookListItemViewModel>().Select(static row => row.Name)) + ")")) + "]"));

    private static void AssertShape(string expected, ListBox list) => Assert.True(expected == Shape(list), "Expected: " + expected + Environment.NewLine + "Actual:   " + Shape(list));

    private static IEnumerable<Expander> Expanders(EditorRig rig) => WindowHelpers.Descendants<Expander>(HookList(rig));

    private static Expander Group(EditorRig rig, string key) =>
        Expanders(rig).Single(expander => expander.DataContext is CollectionViewGroup { Name: HookGroupName name } && name.Path == key);

    private static bool Realised(EditorRig rig, string key) =>
        Expanders(rig).Any(expander => expander.DataContext is CollectionViewGroup { Name: HookGroupName name } && name.Path == key);

    private static ToggleButton Header(Expander group) => (ToggleButton)group.Template.FindName("HeaderToggle", group);

    /// <summary>
    /// A click on the header: the toggle does what a click on it does.
    /// </summary>
    private static void Click(Expander group) => ((IToggleProvider)new ToggleButtonAutomationPeer(Header(group)).GetPattern(PatternInterface.Toggle)).Toggle();

    private static List<string> RealisedRows(EditorRig rig) =>
        [.. WindowHelpers.Descendants<ListBoxItem>(HookList(rig)).Select(static item => ((HookListItemViewModel)item.DataContext).Name)];

    private static string CatKey(string file, string category) => HookGroupState.CategoryKey(file, category);

    private static HookListItemViewModel Row(EditorRig rig, string name) => rig.ViewModel.HookList.Items.Single(row => row.Name == name);

    private static string TextOf(Expander group) => string.Join(" ", WindowHelpers.VisibleTexts(Header(group)));

    private static Task<EditorRig> ShowAsync() => EditorRig.ShowAsync(EditorProjects.Categorised);

    [Fact]
    public void Hooks_are_grouped_File_then_Category_then_Hook_in_the_order_above()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await ShowAsync();

            // Files by name, categories by name with "(no category)" last, hooks by hook name inside a category; the view-model's list itself stays flat and in project order.
            Assert.Equal(
                "Assembly-CSharp.dll[Player(OnPlayerHurt,OnPlayerInit,OnPlayerKilled) Server(InitOxide) (no category)(OnLoose)] Rust.Global.dll[Entity(OnEntitySpawned) Player(OnPlayerDisconnected)]",
                Shape(HookList(rig)));
            Assert.Equal(7, rig.ViewModel.HookList.Items.Count);

            // The tree as drawn: file header, category headers, rows, in that order.
            Assert.Equal(
                [_main, CatKey(_main, "Player"), CatKey(_main, "Server"), CatKey(_main, "(no category)"), _other, CatKey(_other, "Entity"), CatKey(_other, "Player")],
                Expanders(rig).Select(static expander => ((HookGroupName)((CollectionViewGroup)expander.DataContext).Name).Path));
            Assert.Equal(["OnPlayerHurt", "OnPlayerInit", "OnPlayerKilled", "InitOxide", "OnLoose", "OnEntitySpawned", "OnPlayerDisconnected"], RealisedRows(rig));
        });
    }

    private static ListBoxItem Container(EditorRig rig, string name) => (ListBoxItem)HookList(rig).ItemContainerGenerator.ContainerFromItem(Row(rig, name));

    private static FrameworkElement? Visible(DependencyObject row, string part) =>
        WindowHelpers.Descendants<FrameworkElement>(row).SingleOrDefault(element => element.Name == part && element.IsVisible);

    private static double BadgeLeft(EditorRig rig, string name) => Visible(Container(rig, name), "Badge")!.TranslatePoint(default, HookList(rig)).X;

    private static double Top(EditorRig rig, string name) => Container(rig, name).TranslatePoint(default, HookList(rig)).Y;

    /// <summary>
    /// The whole row: what carries its tooltip, and takes the pointer everywhere so that the tooltip opens wherever it rests.
    /// </summary>
    private static string RowToolTip(EditorRig rig, string name)
    {
        var row = Assert.IsType<Grid>(Visible(Container(rig, name), "Row"));
        Assert.NotNull(row.Background);

        return Assert.IsType<string>(row.ToolTip);
    }

    [Fact]
    public void Later_hooks_are_indented_under_the_first_with_an_elbow_and_the_first_shows_the_count()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(EditorProjects.Chained);
            const string first = "OnZulu", second = "OnZulu [alpha]", third = "OnZulu [bravo]", alone = "OnMike";

            // The hooks of one method stay together, in apply order, and sort by the unique name of the first of them (OnMike calls OnZzz).
            var tops = new[] { alone, first, second, third }.Select(name => Top(rig, name)).ToList();
            Assert.Equal(tops.Order(), tops);

            foreach (var name in new[] { second, third })
            {
                Assert.NotNull(Visible(Container(rig, name), "Elbow"));
                Assert.Equal(BadgeLeft(rig, first) + 22, BadgeLeft(rig, name), 1.0);
                Assert.Null(Visible(Container(rig, name), "ChainCount"));

            }

            foreach (var name in new[] { first, alone })
            {
                Assert.Null(Visible(Container(rig, name), "Elbow"));
            }

            Assert.Equal(BadgeLeft(rig, alone), BadgeLeft(rig, first), 1.0);

            // Every row, nested or not, goes by its unique name; the method is in the tooltip.
            foreach (var name in new[] { alone, first, second, third })
            {
                var texts = WindowHelpers.VisibleTexts(Container(rig, name)).ToList();
                Assert.Contains(name, texts);
                Assert.DoesNotContain("OnZzz", texts);
                Assert.DoesNotContain(texts, static text => text.Contains("::", StringComparison.Ordinal));
                Assert.Equal(name, AutomationProperties.GetName(Container(rig, name)));
                Assert.Contains(name == alone ? "BasePlayer::Init()" : "BasePlayer::Hurt(Single, String)", RowToolTip(rig, name), StringComparison.Ordinal);
            }
            var count = Visible(Container(rig, first), "ChainCount")!;
            Assert.Contains("3", WindowHelpers.VisibleTexts(count));
            Assert.Equal("3 hooks on this method, applied in this order: OnZulu, OnZulu [alpha], OnZulu [bravo]", count.ToolTip);
            Assert.Null(Visible(Container(rig, alone), "ChainCount"));

            // A filter that matches only a later one keeps the chain as it was, with the others faded.
            rig.ViewModel.HookList.SearchText = "alpha";
            await rig.SettleAsync();
            Assert.NotNull(Visible(Container(rig, second), "Elbow"));
            Assert.NotNull(Visible(Container(rig, first), "ChainCount"));
            Assert.Equal(0.4, Visible(Container(rig, first), "Label")!.Opacity);
            Assert.Equal(0.4, Visible(Container(rig, first), "Badge")!.Opacity);
            Assert.Equal(1, Visible(Container(rig, second), "Label")!.Opacity);
            rig.ViewModel.HookList.SearchText = string.Empty;
            await rig.SettleAsync();
            Assert.Equal(1, Visible(Container(rig, first), "Label")!.Opacity);
            tops = [.. new[] { alone, first, second, third }.Select(name => Top(rig, name))];
            Assert.Equal(tops.Order(), tops);
        });
    }

    /// <summary>
    /// Three chains: an IL hook with a Simple and an IL clone, a Simple hook with an IL clone, and a Simple hook with an IL and a Simple clone.
    /// </summary>
    private static Project Clones(string gameFolder)
    {
        static HookDefinition OnType(HookDefinition hook, string type, int order) => hook with { TypeName = type, Signature = EditorProjects.Simple("x", _main, type).Signature, Order = order };

        HookDefinition[] hooks =
        [
            OnType(EditorProjects.Modify("Aa", _main, "BasePlayer"), "BasePlayer", 0),
            OnType(EditorProjects.Simple("Aa [2]", _main, "BasePlayer"), "BasePlayer", 1),
            OnType(EditorProjects.Modify("Aa [3]", _main, "BasePlayer"), "BasePlayer", 2),
            OnType(EditorProjects.Simple("Bb", _main, "BaseNetworkable"), "BaseNetworkable", 0),
            OnType(EditorProjects.Modify("Bb [2]", _main, "BaseNetworkable"), "BaseNetworkable", 1),
            OnType(EditorProjects.Simple("Cc", _main, "ServerMgr"), "ServerMgr", 0),
            OnType(EditorProjects.Modify("Cc [2]", _main, "ServerMgr"), "ServerMgr", 1),
            OnType(EditorProjects.Simple("Cc [3]", _main, "ServerMgr"), "ServerMgr", 2),
        ];

        return new Project("Clones", gameFolder, null, [new Layer("main", LayerRole.Custom, false, "build-1", [new Manifest(_main, [.. hooks], [], [])])]);
    }

    private static Path ElbowOf(EditorRig rig, string name) => Assert.IsType<Path>(Visible(Container(rig, name), "Elbow"));

    /// <summary>
    /// Where the line of an elbow is in the list: the middle of its upright stroke and the point it starts at.
    /// </summary>
    private static Point LineStart(EditorRig rig, string name)
    {
        var elbow = ElbowOf(rig, name);
        var bounds = elbow.Data.Bounds;

        return elbow.TranslatePoint(new Point(bounds.Left, bounds.Top), HookList(rig));
    }

    private static Rect BadgeOf(EditorRig rig, string name)
    {
        var badge = Visible(Container(rig, name), "Badge")!;

        return new Rect(badge.TranslatePoint(default, HookList(rig)), badge.RenderSize);
    }

    /// <summary>
    /// A later hook's line hangs under the middle of the first hook's badge, from that badge for the first of them and from the line above for the next.
    /// </summary>
    private static void AssertHangsUnder(EditorRig rig, string head, params string[] later)
    {
        var badge = BadgeOf(rig, head);
        for (var i = 0; i < later.Length; i++)
        {
            var start = LineStart(rig, later[i]);
            Assert.Equal(badge.Left + (badge.Width / 2), start.X, 1.0);

            // The first line starts where the badge ends. The next one starts where the line above turns towards its own badge (8.5 below that row's top), so there is no gap.
            Assert.Equal(i == 0 ? badge.Bottom : Top(rig, later[i - 1]) + 8.5, start.Y, 1.0);

            // The line is drawn whole: nothing cuts off the part above its own row.
            Assert.Null(System.Windows.Controls.Primitives.LayoutInformation.GetLayoutClip(ElbowOf(rig, later[i])));
        }
    }

    [Fact]
    public void The_elbow_hangs_from_the_middle_of_the_first_hooks_badge_for_both_kinds_and_several_clones()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(Clones);

            AssertHangsUnder(rig, "Aa", "Aa [2]", "Aa [3]");
            AssertHangsUnder(rig, "Bb", "Bb [2]");
            AssertHangsUnder(rig, "Cc", "Cc [2]", "Cc [3]");

            // A filter that does not match the middle one leaves it in place, faded, so the lines are as before.
            rig.ViewModel.HookList.KindFilter = HookKindFilter.Simple;
            await rig.SettleAsync();
            AssertHangsUnder(rig, "Cc", "Cc [2]", "Cc [3]");
            Assert.Equal(0.4, Visible(Container(rig, "Cc [2]"), "Label")!.Opacity);

            // The line of a faded row is as strong as that of any other.
            Assert.Equal(1, Visible(Container(rig, "Cc [2]"), "Row")!.Opacity);
            Assert.Equal(ElbowOf(rig, "Cc [3]").Opacity, ElbowOf(rig, "Cc [2]").Opacity);

            rig.ViewModel.HookList.KindFilter = HookKindFilter.All;
            await rig.SettleAsync();
            AssertHangsUnder(rig, "Cc", "Cc [2]", "Cc [3]");
        });
    }

    [Fact]
    public void The_elbow_follows_when_the_row_above_moves_away_without_the_count_changing()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(Clones);
            var middle = Row(rig, "Cc [2]").Id;

            // The middle clone moves to a category of its own: the same rows are shown, and the last one comes right under the first.
            Assert.True(rig.ViewModel.ApplyEdit("Category", project => ChangeCategory(project, middle, "Moved")));
            await rig.SettleAsync();
            Assert.Equal(8, rig.ViewModel.HookList.VisibleCount);
            AssertHangsUnder(rig, "Cc", "Cc [3]");

            _ = rig.Session.Undo();
            await rig.SettleAsync();
            AssertHangsUnder(rig, "Cc", "Cc [2]", "Cc [3]");
        });
    }

    [Fact]
    public void A_row_shows_no_type_or_method_and_has_them_in_its_tooltip()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await ShowAsync();

            Assert.DoesNotContain(WindowHelpers.VisibleTexts(HookList(rig)), static text => text.Contains("::", StringComparison.Ordinal));
            Assert.Contains("ServerMgr::Init()", RowToolTip(rig, "InitOxide"), StringComparison.Ordinal);
            Assert.Contains("BaseNetworkable::Hurt(Single, String)", RowToolTip(rig, "OnEntitySpawned"), StringComparison.Ordinal);
        });
    }

    [Fact]
    public void Headers_show_the_name_and_count_with_a_chevron_and_everything_starts_expanded()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await ShowAsync();

            var file = Group(rig, _main);
            var player = Group(rig, CatKey(_main, "Player"));
            Assert.True(file.IsExpanded);
            Assert.True(player.IsExpanded);
            Assert.Equal(_main + " 5", TextOf(file).Replace("\uE70D", string.Empty, StringComparison.Ordinal).Trim());
            Assert.Contains("Player", WindowHelpers.VisibleTexts(player));
            Assert.Contains("3", WindowHelpers.VisibleTexts(Header(player)));
            Assert.Equal("Assembly-CSharp.dll, 5 hooks, expanded", AutomationProperties.GetName(file));
            Assert.Equal("Player, 3 hooks, expanded", AutomationProperties.GetName(player));
            Assert.Equal("Server, 1 hook, expanded", AutomationProperties.GetName(Group(rig, CatKey(_main, "Server"))));

            // The whole header row is the click target, and the chevron comes from the icon font of the theme.
            Assert.True(Header(file).ActualWidth > HookList(rig).ActualWidth * 0.8, $"The header is {Header(file).ActualWidth} wide in a list {HookList(rig).ActualWidth} wide.");
            Assert.True(Header(file).IsHitTestVisible);
            var chevron = WindowHelpers.Descendants<TextBlock>(Header(file)).Single(block => Equals(block.FontFamily, rig.Window.FindResource("Font.Icons")));
            var expandedGlyph = chevron.Text;
            Click(file);
            await rig.SettleAsync();
            Assert.NotEqual(expandedGlyph, chevron.Text);
        });
    }

    [Fact]
    public void A_click_on_a_file_header_collapses_it_and_the_next_click_restores_it_with_the_category_state_it_had()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await ShowAsync();
            var state = rig.ViewModel.HookList.Groups;
            Click(Group(rig, CatKey(_main, "Server")));
            await rig.SettleAsync();
            Assert.True(state.IsCollapsed(CatKey(_main, "Server")));

            var file = Group(rig, _main);
            Click(file);
            await rig.SettleAsync();

            // The file's categories and rows are gone, its header stays with the count; the other file is untouched.
            Assert.True(state.IsCollapsed(_main));
            Assert.False(file.IsExpanded);
            Assert.Equal("Assembly-CSharp.dll, 5 hooks, collapsed", AutomationProperties.GetName(file));
            Assert.Contains("5", WindowHelpers.VisibleTexts(Header(file)));
            Assert.Equal(["OnEntitySpawned", "OnPlayerDisconnected"], RealisedRows(rig));
            Assert.DoesNotContain(Expanders(rig), expander => expander.DataContext is CollectionViewGroup { Name: HookGroupName n } && n.Path.StartsWith(_main + "|", StringComparison.Ordinal));
            Assert.Equal(7, HookList(rig).Items.Count);

            Click(file);
            await rig.SettleAsync();

            // Back: Player is open, Server was collapsed before and still is.
            Assert.True(file.IsExpanded);
            Assert.Equal(["OnPlayerHurt", "OnPlayerInit", "OnPlayerKilled", "OnLoose", "OnEntitySpawned", "OnPlayerDisconnected"], RealisedRows(rig));
            Assert.False(Group(rig, CatKey(_main, "Server")).IsExpanded);
            Assert.True(Group(rig, CatKey(_main, "Player")).IsExpanded);
        });
    }

    [Fact]
    public void Collapsing_one_category_leaves_its_siblings_and_the_other_file_expanded()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await ShowAsync();

            Click(Group(rig, CatKey(_main, "Player")));
            await rig.SettleAsync();

            Assert.Equal(["InitOxide", "OnLoose", "OnEntitySpawned", "OnPlayerDisconnected"], RealisedRows(rig));
            Assert.True(Group(rig, _main).IsExpanded);
            Assert.True(Group(rig, CatKey(_main, "Server")).IsExpanded);
            Assert.True(Group(rig, _other).IsExpanded);

            // "Player" of the other file is another group.
            Assert.True(Group(rig, CatKey(_other, "Player")).IsExpanded);
            Assert.Contains("3", WindowHelpers.VisibleTexts(Header(Group(rig, CatKey(_main, "Player")))));
        });
    }

    [Fact]
    public void The_collapse_state_survives_search_the_kind_filter_a_rename_and_undo()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await ShowAsync();
            var list = rig.ViewModel.HookList;
            Click(Group(rig, CatKey(_main, "Player")));
            Click(Group(rig, _other));
            await rig.SettleAsync();

            list.SearchText = "Hurt";
            await rig.SettleAsync();
            list.SearchText = string.Empty;
            await rig.SettleAsync();
            list.KindFilter = HookKindFilter.Modify;
            await rig.SettleAsync();
            list.KindFilter = HookKindFilter.All;
            await rig.SettleAsync();
            Assert.True(list.Groups.IsCollapsed(CatKey(_main, "Player")));
            Assert.True(list.Groups.IsCollapsed(_other));
            Assert.False(Group(rig, CatKey(_main, "Player")).IsExpanded);
            Assert.False(Group(rig, _other).IsExpanded);

            // A rename re-sorts inside the category, and the group stays collapsed.
            Assert.True(rig.ViewModel.ApplyEdit("Rename", EditorRename(Row(rig, "OnPlayerKilled").Id, "AAA")));
            await rig.SettleAsync();
            Assert.StartsWith("Assembly-CSharp.dll[Player(AAA,OnPlayerHurt,OnPlayerInit)", Shape(HookList(rig)), StringComparison.Ordinal);
            Assert.False(Group(rig, CatKey(_main, "Player")).IsExpanded);

            _ = rig.Session.Undo();
            await rig.SettleAsync();
            Assert.StartsWith("Assembly-CSharp.dll[Player(OnPlayerHurt,OnPlayerInit,OnPlayerKilled)", Shape(HookList(rig)), StringComparison.Ordinal);
            Assert.False(Group(rig, CatKey(_main, "Player")).IsExpanded);
            Assert.False(Group(rig, _other).IsExpanded);
        });
    }

    private static Func<Project, Project> EditorRename(HookId id, string name) =>
        project => HookEdits.UpdateSimple(project, id, hook => hook with { Name = name });

    [Fact]
    public void A_search_shows_its_matches_inside_collapsed_groups_and_clearing_it_collapses_them_again()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await ShowAsync();
            var list = rig.ViewModel.HookList;
            Click(Group(rig, _main));
            Click(Group(rig, CatKey(_other, "Entity")));
            await rig.SettleAsync();
            Assert.Equal(["OnPlayerDisconnected"], RealisedRows(rig));

            list.SearchText = "Spawned";
            await rig.SettleAsync();
            Assert.Equal(["OnEntitySpawned"], RealisedRows(rig));
            Assert.True(Group(rig, CatKey(_other, "Entity")).IsExpanded);

            list.SearchText = "OnPlayerHurt";
            await rig.SettleAsync();
            Assert.Equal(["OnPlayerHurt"], RealisedRows(rig));
            Assert.True(Group(rig, _main).IsExpanded);
            Assert.Equal("Assembly-CSharp.dll, 1 hook, expanded", AutomationProperties.GetName(Group(rig, _main)));

            list.SearchText = string.Empty;
            await rig.SettleAsync();
            Assert.False(Group(rig, _main).IsExpanded);
            Assert.False(Group(rig, CatKey(_other, "Entity")).IsExpanded);
            Assert.Equal(["OnPlayerDisconnected"], RealisedRows(rig));
        });
    }

    [Fact]
    public void A_click_on_a_header_while_a_search_shows_every_group_open_changes_nothing()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await ShowAsync();
            var list = rig.ViewModel.HookList;
            list.SearchText = "OnPlayer";
            await rig.SettleAsync();
            var file = Group(rig, _main);
            Assert.True(file.IsExpanded);

            Click(file);
            Assert.True(KeyInput.Press(Header(file), Key.Space));
            await rig.SettleAsync();

            Assert.True(file.IsExpanded);
            Assert.True(Header(file).IsChecked);
            Assert.Equal(["OnPlayerHurt", "OnPlayerInit", "OnPlayerKilled", "OnPlayerDisconnected"], RealisedRows(rig));
            list.SearchText = string.Empty;
            await rig.SettleAsync();
            Assert.True(file.IsExpanded);
            Assert.False(list.Groups.IsCollapsed(_main));
        });
    }

    [Fact]
    public void Selecting_a_hook_in_a_collapsed_file_and_category_expands_exactly_those_two_groups()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await ShowAsync();
            var list = rig.ViewModel.HookList;
            foreach (var category in new[] { "Player", "Server", "(no category)" })
            {
                list.Groups.Toggle(CatKey(_main, category));
            }

            list.CollapseAllCommand.Execute(null);
            await rig.SettleAsync();
            Assert.Equal([], RealisedRows(rig));
            Assert.Equal(2, Expanders(rig).Count());

            // Programmatic selection.
            list.SelectedItem = Row(rig, "InitOxide");
            await rig.SettleAsync();
            Assert.Equal(["InitOxide"], RealisedRows(rig));
            Assert.True(Group(rig, _main).IsExpanded);
            Assert.True(Group(rig, CatKey(_main, "Server")).IsExpanded);
            Assert.False(Group(rig, CatKey(_main, "Player")).IsExpanded);
            Assert.False(Group(rig, CatKey(_main, "(no category)")).IsExpanded);
            Assert.False(Group(rig, _other).IsExpanded);
            Assert.Contains(HookList(rig).ItemContainerGenerator.ContainerFromItem(Row(rig, "InitOxide")), WindowHelpers.Descendants<ListBoxItem>(HookList(rig)));

            // The shell's OpenHook for a hook that is already the selected one, whose groups were collapsed again.
            list.CollapseAllCommand.Execute(null);
            await rig.SettleAsync();
            rig.ViewModel.OpenHookCommand.Execute(Row(rig, "InitOxide").Id);
            await rig.SettleAsync();
            Assert.Equal(["InitOxide"], RealisedRows(rig));

            // And for another hook, in the other file.
            list.CollapseAllCommand.Execute(null);
            rig.ViewModel.OpenHookCommand.Execute(Row(rig, "OnEntitySpawned").Id);
            await rig.SettleAsync();
            Assert.Equal(["OnEntitySpawned", "OnPlayerDisconnected"], RealisedRows(rig));
            Assert.True(Group(rig, _other).IsExpanded);
            Assert.True(Group(rig, CatKey(_other, "Entity")).IsExpanded);
            Assert.False(Group(rig, _main).IsExpanded);
        });
    }

    [Fact]
    public void The_Collapse_all_and_Expand_all_menu_items_work_on_the_list_and_on_a_header()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await ShowAsync();
            var list = HookList(rig);
            Click(Group(rig, CatKey(_main, "Player")));
            await rig.SettleAsync();

            var menu = list.ContextMenu!;
            menu.PlacementTarget = list;

            // Choosing an item closes the menu, so each one is chosen from a menu that was just opened, as a user does.
            async Task ChooseAsync(string header)
            {
                menu.IsOpen = true;
                await rig.SettleAsync();
                var item = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, header));
                Assert.NotNull(item.Command);
                ((IInvokeProvider)new MenuItemAutomationPeer(item).GetPattern(PatternInterface.Invoke)).Invoke();
                await rig.SettleAsync();
                menu.IsOpen = false;
                await rig.SettleAsync();
            }

            await ChooseAsync("Collapse all");

            Assert.Equal([], RealisedRows(rig));
            Assert.False(Group(rig, _main).IsExpanded);
            Assert.False(Group(rig, _other).IsExpanded);

            await ChooseAsync("Expand all");

            // The rows are made once the groups have opened, which takes longer on a slow machine.
            await StaRunner.WaitUntilAsync(() => RealisedRows(rig).Count == 7);
            Assert.Equal(7, RealisedRows(rig).Count);
            Assert.All(Expanders(rig), static expander => Assert.True(expander.IsExpanded));
        });
    }

    [Fact]
    public void Space_and_Enter_on_a_focused_header_toggle_it_and_the_automation_name_and_pattern_follow()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await ShowAsync();
            var file = Group(rig, _main);
            var toggle = Header(file);
            Assert.True(toggle.Focusable);
            Assert.True(toggle.IsTabStop);
            _ = toggle.Focus();

            Assert.True(KeyInput.Press(toggle, Key.Space));
            await rig.SettleAsync();
            Assert.False(file.IsExpanded);
            Assert.Equal("Assembly-CSharp.dll, 5 hooks, collapsed", AutomationProperties.GetName(file));
            var peer = (ExpanderAutomationPeer)UIElementAutomationPeer.CreatePeerForElement(file);
            Assert.Equal(ExpandCollapseState.Collapsed, ((IExpandCollapseProvider)peer.GetPattern(PatternInterface.ExpandCollapse)).ExpandCollapseState);
            Assert.Equal("Assembly-CSharp.dll, 5 hooks, collapsed", peer.GetName());

            Assert.True(KeyInput.Press(toggle, Key.Enter));
            await rig.SettleAsync();
            Assert.True(file.IsExpanded);
            Assert.Equal(ExpandCollapseState.Expanded, ((IExpandCollapseProvider)peer.GetPattern(PatternInterface.ExpandCollapse)).ExpandCollapseState);

            // UI Automation can expand and collapse it too.
            ((IExpandCollapseProvider)peer.GetPattern(PatternInterface.ExpandCollapse)).Collapse();
            await rig.SettleAsync();
            Assert.True(rig.ViewModel.HookList.Groups.IsCollapsed(_main));
            Assert.Equal("Assembly-CSharp.dll, 5 hooks, collapsed", AutomationProperties.GetName(file));
        });
    }

    [Fact]
    public void Enter_on_a_row_still_opens_it_and_Down_moves_to_the_next_visible_row()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await ShowAsync();
            var list = HookList(rig);
            Click(Group(rig, CatKey(_main, "Server")));
            await rig.SettleAsync();

            // Enter on a row opens the hook (the shell's OpenHook).
            var hurt = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(Row(rig, "OnPlayerHurt"));
            Assert.True(KeyInput.Press(hurt, Key.Enter));
            Assert.Contains(rig.ViewModel.Tabs, static tab => tab.Title == "OnPlayerHurt");

            // Down from the last visible row of Player goes past the hidden Server rows, not into them.
            var killed = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(Row(rig, "OnPlayerKilled"));
            killed.IsSelected = true;
            _ = killed.Focus();
            _ = KeyInput.Press(killed, Key.Down);
            await rig.SettleAsync();
            Assert.NotEqual("InitOxide", rig.ViewModel.HookList.SelectedItem?.Name);
        });
    }

    [Fact]
    public void Two_thousand_hooks_stay_virtualized_and_nothing_is_realised_when_every_group_is_collapsed()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(game => EditorProjects.Many(game, 2000));
            var list = HookList(rig);
            Assert.InRange(WindowHelpers.Descendants<ListBoxItem>(list).Count(), 1, 150);

            rig.ViewModel.HookList.CollapseAllCommand.Execute(null);
            await rig.SettleAsync();
            Assert.Empty(WindowHelpers.Descendants<ListBoxItem>(list));
            Assert.Equal(3, Expanders(rig).Count());
            Assert.Equal(2000, rig.ViewModel.HookList.Items.Count);

            // One file open: its categories are headers only (12 categories, all but the first collapsed would still be few containers).
            Click(Group(rig, _main));
            await rig.SettleAsync();
            Assert.InRange(WindowHelpers.Descendants<ListBoxItem>(list).Count(), 1, 150);

            rig.ViewModel.HookList.ExpandAllCommand.Execute(null);
            await rig.SettleAsync();
            Assert.InRange(WindowHelpers.Descendants<ListBoxItem>(list).Count(), 1, 150);
        });
    }

    [Fact]
    public void The_headers_are_themed_and_fall_back_to_no_default_template()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await ShowAsync();
            var dark = rig.Window.Resources.MergedDictionaries.Last();
            static Color Colour(Brush brush) => ((SolidColorBrush)brush).Color;

            foreach (var key in new[] { _main, CatKey(_main, "Player") })
            {
                var group = Group(rig, key);
                var toggle = Header(group);

                // Our own templates of the expander and of its toggle (the Aero2 and Fluent ones have no part called Band or ExpandSite), no style of the header set in place of the theme's,
                // and the brushes of the dark dictionary for the icon and the texts.
                Assert.NotNull(group.Template.FindName("ExpandSite", group));
                Assert.NotNull(toggle.Template.FindName("Band", toggle));
                Assert.Contains(toggle.Template.Triggers.OfType<Trigger>(), static trigger => trigger.Property == UIElement.IsMouseOverProperty);
                Assert.Contains(toggle.Template.Triggers.OfType<Trigger>(), static trigger => trigger.Property == UIElement.IsKeyboardFocusedProperty);
                var chevron = WindowHelpers.Descendants<TextBlock>(toggle).Single(block => Equals(block.FontFamily, dark["Font.Icons"]));
                Assert.Equal(Colour((Brush)dark["Brush.TextMuted"]), Colour(chevron.Foreground));
                Assert.All(WindowHelpers.Descendants<TextBlock>(toggle), static block => Assert.NotEqual(Colors.Black, Colour(block.Foreground)));
            }

            // The file header is the strip of the theme, the category header has no fill of its own.
            var fileBand = (Border)Header(Group(rig, _main)).Template.FindName("Band", Header(Group(rig, _main)));
            Assert.Equal(Colour((Brush)dark["Brush.Strip"]), Colour(fileBand.Background));
            var categoryBand = (Border)Header(Group(rig, CatKey(_main, "Player"))).Template.FindName("Band", Header(Group(rig, CatKey(_main, "Player"))));
            Assert.Equal(Colors.Transparent, Colour(categoryBand.Background));
            await Task.CompletedTask;
        });
    }

    // ------------------------------------------------------------------------------------------------------------------------ regrouping after edits

    [Fact]
    public void A_changed_category_moves_the_hook_creates_the_new_group_and_drops_the_emptied_one()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await ShowAsync();
            var list = HookList(rig);
            var server = Row(rig, "InitOxide");
            Click(Group(rig, CatKey(_main, "Server")));
            await rig.SettleAsync();

            // Into the existing Player group: it sorts by name inside it, and Server, now empty, is gone.
            Assert.True(rig.ViewModel.ApplyEdit("Category", project => ChangeCategory(project, server.Id, "Player")));
            await rig.SettleAsync();
            AssertShape("Assembly-CSharp.dll[Player(InitOxide,OnPlayerHurt,OnPlayerInit,OnPlayerKilled) (no category)(OnLoose)] Rust.Global.dll[Entity(OnEntitySpawned) Player(OnPlayerDisconnected)]", list);
            Assert.False(Realised(rig, CatKey(_main, "Server")));

            // Into a category that is new: the group appears in its place.
            Assert.True(rig.ViewModel.ApplyEdit("Category", project => ChangeCategory(project, server.Id, "Alpha")));
            await rig.SettleAsync();
            AssertShape("Assembly-CSharp.dll[Alpha(InitOxide) Player(OnPlayerHurt,OnPlayerInit,OnPlayerKilled) (no category)(OnLoose)] Rust.Global.dll[Entity(OnEntitySpawned) Player(OnPlayerDisconnected)]", list);
            Assert.True(Group(rig, CatKey(_main, "Alpha")).IsExpanded);

            // Out of any category: the group of the hooks without one, which stays last.
            Assert.True(rig.ViewModel.ApplyEdit("Category", project => ChangeCategory(project, server.Id, null)));
            await rig.SettleAsync();
            AssertShape("Assembly-CSharp.dll[Player(OnPlayerHurt,OnPlayerInit,OnPlayerKilled) (no category)(InitOxide,OnLoose)] Rust.Global.dll[Entity(OnEntitySpawned) Player(OnPlayerDisconnected)]", list);
            Assert.False(Realised(rig, CatKey(_main, "Alpha")));

            // Undo goes back through all of it; the collapsed state of "Server" came back with the group.
            _ = rig.Session.Undo();
            _ = rig.Session.Undo();
            _ = rig.Session.Undo();
            _ = rig.Session.Undo();
            await rig.SettleAsync();
            AssertShape("Assembly-CSharp.dll[Player(OnPlayerHurt,OnPlayerInit,OnPlayerKilled) Server(InitOxide) (no category)(OnLoose)] Rust.Global.dll[Entity(OnEntitySpawned) Player(OnPlayerDisconnected)]", list);
            Assert.False(Group(rig, CatKey(_main, "Server")).IsExpanded);
            _ = rig.Session.Redo();
            await rig.SettleAsync();
            Assert.Equal(7, list.Items.Count);
        });
    }

    [Fact]
    public void A_rename_re_sorts_the_hook_inside_its_category_and_added_or_removed_hooks_regroup()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await ShowAsync();
            var list = HookList(rig);

            Assert.True(rig.ViewModel.ApplyEdit("Rename", EditorRename(Row(rig, "OnPlayerKilled").Id, "OnAaa")));
            await rig.SettleAsync();
            Assert.StartsWith("Assembly-CSharp.dll[Player(OnAaa,OnPlayerHurt,OnPlayerInit)", Shape(list), StringComparison.Ordinal);
            Assert.Equal(["OnAaa", "OnPlayerHurt", "OnPlayerInit"], RealisedRows(rig).Take(3));

            // A new hook in a new file and category; a hook removed (its category group, now empty, goes).
            Assert.True(rig.ViewModel.ApplyEdit("Add", project => AddHook(project, EditorProjects.Simple("OnZed", "Zed.dll", "Zed", category: "Zeds"))));
            await rig.SettleAsync();
            Assert.EndsWith("Zed.dll[Zeds(OnZed)]", Shape(list), StringComparison.Ordinal);
            Assert.True(Group(rig, "Zed.dll").IsExpanded);

            Assert.True(rig.ViewModel.ApplyEdit("Remove", project => RemoveHook(project, Row(rig, "InitOxide").Id)));
            await rig.SettleAsync();
            Assert.DoesNotContain("Server(", Shape(list), StringComparison.Ordinal);
            Assert.False(Realised(rig, CatKey(_main, "Server")));

            _ = rig.Session.Undo();
            _ = rig.Session.Undo();
            _ = rig.Session.Undo();
            await rig.SettleAsync();
            AssertShape("Assembly-CSharp.dll[Player(OnPlayerHurt,OnPlayerInit,OnPlayerKilled) Server(InitOxide) (no category)(OnLoose)] Rust.Global.dll[Entity(OnEntitySpawned) Player(OnPlayerDisconnected)]", list);
        });
    }

    private static Project ChangeCategory(Project project, HookId id, string? category) =>
        HookEdits.ReplaceHook(project, id, FindHook(project, id) with { Category = category });

    private static HookDefinition FindHook(Project project, HookId id) =>
        project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks).Single(hook => hook.Id == id);

    private static Project AddHook(Project project, HookDefinition hook)
    {
        var layer = project.Layers[0];
        var manifests = layer.Manifests.Add(new Manifest(hook.AssemblyName, [hook], [], []));

        return project with { Layers = project.Layers.SetItem(0, layer with { Manifests = manifests }) };
    }

    private static Project RemoveHook(Project project, HookId id)
    {
        var layer = project.Layers[0];
        var manifests = layer.Manifests.Select(manifest => manifest with { Hooks = [.. manifest.Hooks.Where(hook => hook.Id != id)] }).ToImmutableArray();

        return project with { Layers = project.Layers.SetItem(0, layer with { Manifests = manifests }) };
    }

    // ------------------------------------------------------------------------------------------------------------------------ real data

    [Fact]
    public void The_real_Rust_project_groups_into_38_categories_over_its_files()
    {
        var path = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_OPJ");
        Assert.SkipWhen(string.IsNullOrEmpty(path) || !File.Exists(path), "OXIDE_TEST_RUST_OPJ is not set.");
        StaRunner.RunAsync(async () =>
        {
            var session = await ProjectSession.OpenAsync(path!, TestContext.Current.CancellationToken);
            var list = new HookListViewModel(session);
            var view = new CollectionViewSource { Source = list.Items }.View;
            HookListGrouping.Configure(view, list.Groups);

            var files = view.Groups!.Cast<CollectionViewGroup>().ToList();
            var csharp = files.Single(file => Title(file) == "Assembly-CSharp.dll");
            var categories = csharp.Items.Cast<CollectionViewGroup>().ToList();

            // 38 categories over the whole project, Player has 190 hooks in all (ten of them clones whose own category in the file is another one); in Assembly-CSharp.dll it is 37 groups and 189
            // Player hooks (the other one is in Facepunch.Network.dll).
            Assert.Equal(37, categories.Count);
            Assert.Equal(189, categories.Single(category => Title(category) == "Player").ItemCount);
            var everyCategory = files.SelectMany(static file => file.Items.Cast<CollectionViewGroup>()).ToList();
            Assert.Equal(38, everyCategory.Select(Title).Distinct().Count());
            Assert.Equal(190, everyCategory.Where(category => Title(category) == "Player").Sum(static category => category.ItemCount));
            Assert.Equal(files.Select(Title).Order(StringComparer.OrdinalIgnoreCase), files.Select(Title));
            Assert.DoesNotContain(files.SelectMany(static file => file.Items.Cast<CollectionViewGroup>()), category => Title(category) == "(no category)");
            Assert.Equal(list.TotalCount, files.Sum(static file => file.Items.Cast<CollectionViewGroup>().Sum(static category => category.ItemCount)));
            Assert.Equal(categories.Select(Title).Order(StringComparer.OrdinalIgnoreCase), categories.Select(Title));
        });
    }
}
