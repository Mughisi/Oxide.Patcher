using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Desktop.Commands;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Desktop.Views.Code;
using Oxide.Patcher.Desktop.Views.Hooks;
using Oxide.Patcher.Desktop.Views.Patching;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// "Hooks on this method": the bar of a hook tab and of a method tab.
/// </summary>
public class HookChainBarTests
{
    private const string _add = "+ Add hook to this method";
    private const string _title = "HOOKS ON THIS METHOD";

    private static MethodKey Hurt { get; } =
        new(EditorProjects.Main, "BasePlayer", new MethodSignature(MethodExposure.Public, "System.Void", "Hurt", ["System.Single", "System.String"]));

    private static SimpleHook OnHurt(string name, int order, string? baseName = null) =>
        EditorProjects.Simple(name, EditorProjects.Main, "BasePlayer", Hurt.Signature) with { Order = order, BaseHookName = baseName, IndexBase = IndexBase.Original };

    private static Project ProjectOf(string gameFolder, params HookDefinition[] hooks) =>
        new("Chain", gameFolder, null, [new Layer("main", LayerRole.Custom, false, "build-1", [new Manifest(EditorProjects.Main, [.. hooks], [], [])])]);

    private static HookChainBar Bar(EditorRig rig) => WindowHelpers.Descendants<HookChainBar>(rig.Window).Single(static bar => bar.IsVisible);

    private static Button[] Pills(EditorRig rig) =>
        [.. WindowHelpers.Descendants<Button>(Bar(rig)).Where(static button => button.IsVisible && button.DataContext is ChainPill)];

    private static async Task<EditorRig> OpenHookAsync(string name, params HookDefinition[] hooks)
    {
        var rig = await EditorRig.ShowAsync(game => ProjectOf(game, hooks));
        rig.ViewModel.OpenHookCommand.Execute(rig.ViewModel.HookList.Items.Single(row => row.Name == name).Id);
        await rig.SettleAsync();

        return rig;
    }

    private static Point TopLeft(FrameworkElement element, Visual root) => element.TransformToAncestor(root).Transform(default);

    [Fact]
    public void The_bar_shows_numbered_pills_with_arrows_and_marks_this_hook()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await OpenHookAsync(
                "OnSecond",
                OnHurt("OnFirst", 0),
                OnHurt("OnSecond", 1, "OnFirst"),
                OnHurt("OnThird", 2) with { Disabled = true },
                OnHurt("OnFourth", 3) with { Flagged = true });

            var bar = Bar(rig);
            Assert.Contains(_title, WindowHelpers.VisibleTexts(bar));
            var pills = Pills(rig);
            Assert.Equal(["Hook 1: OnFirst", "Hook 2: OnSecond", "Hook 3: OnThird", "Hook 4: OnFourth"], pills.Select(static pill => AutomationProperties.GetName(pill)));
            var texts = WindowHelpers.VisibleTexts(bar).ToList();
            Assert.Equal(3, texts.Count(static text => text == "\u2192"));
            Assert.Equal(["1", "S", "OnFirst", "2", "S", "OnSecond", "3", "S", "OnThird", "disabled", "4", "S", "OnFourth", "flagged"], pills.SelectMany(static pill => WindowHelpers.VisibleTexts(pill)));
            Assert.Equal("The hook you are editing", pills[1].ToolTip);
            Assert.Equal("Open OnFirst (Simple, applied first)", pills[0].ToolTip);

            // This hook stands out; a disabled one is struck through.
            var accent = rig.Window.FindResource("Brush.Accent");
            Assert.Same(accent, pills[1].BorderBrush);
            Assert.NotSame(accent, pills[0].BorderBrush);
            Assert.Equal(FontWeights.SemiBold, pills[1].FontWeight);
            TextBlock NameOf(int pill, string name) => WindowHelpers.Descendants<TextBlock>(pills[pill]).Single(block => block.Text == name);
            Assert.Equal(TextDecorations.Strikethrough, NameOf(2, "OnThird").TextDecorations);
            Assert.True(NameOf(0, "OnFirst").TextDecorations is null or { Count: 0 });

            var add = WindowHelpers.Descendants<Button>(bar).Single(static button => Equals(button.Content, _add));
            Assert.Equal("Adds a hook on this method, applied after the last one", add.ToolTip);
            Assert.Equal("Add hook to this method", AutomationProperties.GetName(add));
            Assert.DoesNotContain("None yet", texts);

            // The bar is over the code and the configuration, under the header.
            var tab = WindowHelpers.Descendants<HookEditorTabView>(rig.Window).Single(static view => view.IsVisible);
            var header = WindowHelpers.Descendants<HookHeaderView>(tab).Single();
            var pane = WindowHelpers.Descendants<MethodCodePaneView>(tab).Single();
            Assert.True(TopLeft(bar, tab).Y >= TopLeft(header, tab).Y + header.ActualHeight - 0.5);
            Assert.True(TopLeft(pane, tab).Y >= TopLeft(bar, tab).Y + bar.ActualHeight - 0.5);
            Assert.InRange(bar.ActualWidth, tab.ActualWidth - 0.5, tab.ActualWidth + 0.5);
        });
    }

    [Fact]
    public void A_pill_opens_its_hook()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await OpenHookAsync("OnSecond", OnHurt("OnFirst", 0), OnHurt("OnSecond", 1, "OnFirst"));

            WindowHelpers.Click(Pills(rig)[0]);
            await rig.SettleAsync();

            Assert.Equal("OnFirst", rig.ViewModel.SelectedTab!.Title);
            Assert.Same(rig.Window.FindResource("Brush.Accent"), Pills(rig)[0].BorderBrush);
        });
    }

    [Fact]
    public void A_warning_names_the_base_and_opens_it()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await OpenHookAsync("OnSecond", OnHurt("OnFirst", 0) with { Flagged = true }, OnHurt("OnSecond", 1, "OnFirst"));

            Assert.Contains("OnFirst is flagged. This hook builds on it, so a patch run skips this hook too.", WindowHelpers.VisibleTexts(Bar(rig)));
            var open = rig.Find<Button>("Open OnFirst");
            Assert.Equal(["Open OnFirst"], WindowHelpers.VisibleTexts(open));

            WindowHelpers.Click(open);
            await rig.SettleAsync();

            Assert.Equal("OnFirst", rig.ViewModel.SelectedTab!.Title);
            Assert.DoesNotContain(WindowHelpers.Descendants<Button>(Bar(rig)), static button => button.IsVisible && button.Content is string text && text.StartsWith("Open ", StringComparison.Ordinal));
        });
    }

    [Fact]
    public void A_long_chain_wraps_and_the_add_button_stays_visible()
    {
        StaRunner.RunAsync(async () =>
        {
            var hooks = Enumerable.Range(0, 9)
                .Select(static i => (HookDefinition)OnHurt($"OnPlayerHurtWithARatherLongName{i}", i))
                .Append(OnHurt("OnPlayerHurtWithANameThatIsFarTooLongForOnePillOfTheBarAndIsCutOffAtItsEnd", 9))
                .ToArray();
            using var rig = await OpenHookAsync("OnPlayerHurtWithARatherLongName0", hooks);
            rig.Window.Width = 900;
            rig.Window.Height = 800;
            await rig.SettleAsync();

            var bar = Bar(rig);
            var pills = Pills(rig);
            Assert.Equal(10, pills.Length);
            Assert.True(pills.Select(pill => Math.Round(TopLeft(pill, bar).Y)).Distinct().Count() > 1, "The pills are on one line.");
            Assert.All(pills, pill => Assert.InRange(TopLeft(pill, bar).X + pill.ActualWidth, 0, bar.ActualWidth + 0.5));
            Assert.All(pills, static pill => Assert.InRange(pill.ActualWidth, 1, 290.5));
            var add = WindowHelpers.Descendants<Button>(bar).Single(static button => Equals(button.Content, _add));
            Assert.True(add.IsVisible);
            Assert.InRange(TopLeft(add, bar).X + add.ActualWidth, add.ActualWidth, bar.ActualWidth + 0.5);
            Assert.True(add.ActualWidth >= add.DesiredSize.Width - add.Margin.Left - add.Margin.Right - 0.5);
        });
    }

    [Fact]
    public void In_a_narrow_tab_the_pills_go_under_the_title_and_the_button()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await OpenHookAsync("OnFirst", OnHurt("OnFirst", 0), OnHurt("OnSecond", 1));
            rig.Window.Width = 640;
            rig.Window.Height = 800;
            await rig.SettleAsync();

            var bar = Bar(rig);
            Assert.True(bar.ActualWidth < 400, $"The bar is {bar.ActualWidth} wide.");
            var add = WindowHelpers.Descendants<Button>(bar).Single(static button => Equals(button.Content, _add));
            Assert.InRange(TopLeft(add, bar).X + add.ActualWidth, add.ActualWidth, bar.ActualWidth + 0.5);
            Assert.All(Pills(rig), pill =>
            {
                Assert.True(pill.ActualWidth > 80, $"A pill is {pill.ActualWidth} wide.");
                Assert.InRange(TopLeft(pill, bar).X + pill.ActualWidth, 0, bar.ActualWidth + 0.5);
                Assert.True(TopLeft(pill, bar).Y >= TopLeft(add, bar).Y + add.ActualHeight - 0.5);
            });
        });
    }

    [Fact]
    public void A_long_chain_in_a_low_tab_scrolls_and_leaves_room_for_the_code()
    {
        StaRunner.RunAsync(async () =>
        {
            var hooks = Enumerable.Range(0, 30).Select(static i => (HookDefinition)OnHurt($"OnPlayerHurtWithARatherLongName{i}", i)).ToArray();
            using var rig = await OpenHookAsync("OnPlayerHurtWithARatherLongName0", hooks);
            rig.Window.Width = 1100;
            rig.Window.Height = 600;
            await rig.SettleAsync();
            await rig.SettleAsync();

            var tab = WindowHelpers.Descendants<HookEditorTabView>(rig.Window).Single(static view => view.IsVisible);
            var bar = Bar(rig);
            var scroll = WindowHelpers.Descendants<ScrollViewer>(bar).First();
            Assert.True(scroll.ScrollableHeight > 0, "The pills do not scroll.");
            Assert.True(bar.ActualHeight <= tab.ActualHeight / 3 + 0.5, $"The bar takes {bar.ActualHeight} of {tab.ActualHeight}.");
            Assert.True(WindowHelpers.Descendants<MethodCodePaneView>(tab).Single().ActualHeight > 150);
        });
    }

    [Fact]
    public void A_warning_stays_in_view_under_a_long_chain()
    {
        StaRunner.RunAsync(async () =>
        {
            var hooks = Enumerable.Range(0, 30).Select(static i => (HookDefinition)OnHurt($"OnPlayerHurtWithARatherLongName{i}", i)).ToArray();
            hooks[0] = hooks[0] with { Flagged = true };
            hooks[1] = OnHurt("OnSecond", 1, hooks[0].Name);
            using var rig = await OpenHookAsync("OnSecond", hooks);
            rig.Window.Width = 1100;
            rig.Window.Height = 600;
            await rig.SettleAsync();
            await rig.SettleAsync();

            var bar = Bar(rig);
            var open = rig.Find<Button>($"Open {hooks[0].Name}");
            Assert.True(open.ActualHeight > 0);
            Assert.InRange(TopLeft(open, bar).Y + open.ActualHeight, open.ActualHeight, bar.ActualHeight + 0.5);
            Assert.True(WindowHelpers.Descendants<ScrollViewer>(bar).First().ScrollableHeight > 0);
        });
    }

    [Theory]
    [InlineData(640, 480, true)]
    [InlineData(800, 600, true)]
    [InlineData(640, 480, false)]
    public void In_a_low_tab_the_bar_is_one_line_with_the_add_button_and_the_warning(double width, double height, bool drawer)
    {
        StaRunner.RunAsync(async () =>
        {
            const string warning = "OnFirst is flagged. This hook builds on it, so a patch run skips this hook too.";
            using var rig = await OpenHookAsync("OnSecond", OnHurt("OnFirst", 0) with { Flagged = true }, OnHurt("OnSecond", 1, "OnFirst"));
            rig.Window.Width = width;
            rig.Window.Height = height;
            await rig.SettleAsync();
            if (drawer)
            {
                WindowHelpers.Descendants<PatchRunDrawer>(rig.Window).Single().Show(PatchDrawerTab.Log);
            }

            await rig.SettleAsync();
            await rig.SettleAsync();

            var bar = Bar(rig);
            Assert.InRange(bar.ActualHeight, 18, 30);
            var add = rig.Find<Button>("Add hook to this method");
            var open = rig.Find<Button>("Open OnFirst");
            Assert.All(new[] { add, open }, button =>
            {
                Assert.True(button.IsVisible && button.ActualHeight > 14, $"{button.Content} is {button.ActualHeight} high.");
                Assert.InRange(TopLeft(button, bar).Y, -0.5, bar.ActualHeight - button.ActualHeight + 0.5);
                Assert.InRange(TopLeft(button, bar).X, -0.5, bar.ActualWidth - button.ActualWidth + 0.5);
            });

            // Enough of the warning to say which hook it is about, and all of it on the pointer resting there.
            var sentence = WindowHelpers.Descendants<TextBlock>(bar).Single(block => block.Text == warning);
            Assert.True(sentence.IsVisible && sentence.ActualWidth >= 60, $"The warning is {sentence.ActualWidth} wide.");
            Assert.Equal(warning, sentence.ToolTip);

            // And on the button of it, which the keyboard reaches.
            Assert.Equal(warning, open.ToolTip);
            Assert.Equal(warning, AutomationProperties.GetHelpText(open));

            // What there is no room for is gone, so the Tab key does not stop on it.
            Assert.Empty(Pills(rig));
            Assert.DoesNotContain(_title, WindowHelpers.VisibleTexts(bar));

            // With room again it is the whole bar.
            rig.Window.Width = 1440;
            rig.Window.Height = 960;
            await rig.SettleAsync();
            await rig.SettleAsync();
            Assert.Contains(_title, WindowHelpers.VisibleTexts(bar));
            Assert.Equal(2, Pills(rig).Length);
            Assert.Equal(_add, add.Content);
            Assert.Equal(DependencyProperty.UnsetValue, add.ReadLocalValue(Control.PaddingProperty));
            Assert.True(TopLeft(open, bar).Y >= TopLeft(add, bar).Y + add.ActualHeight - 0.5);
        });
    }

    // Where the tab is narrow the button stands under the title, so the whole bar needs more height than one row of it: at no height may what the bar gets cut the button.
    [Fact]
    public void In_a_narrow_tab_without_a_warning_the_add_button_shows_whole_at_every_height()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await OpenHookAsync("OnSecond", OnHurt("OnFirst", 0), OnHurt("OnSecond", 1, "OnFirst"));
            rig.Window.Width = 640;
            var forms = new HashSet<bool>();
            for (var height = 440; height <= 560; height += 4)
            {
                rig.Window.Height = height;
                await rig.SettleAsync();
                await rig.SettleAsync();

                var bar = Bar(rig);
                var add = rig.Find<Button>("Add hook to this method");
                var scroll = WindowHelpers.Descendants<ScrollViewer>(bar).First();
                var bottom = TopLeft(add, scroll).Y + add.ActualHeight;
                Assert.True(add.IsVisible && bottom <= scroll.ActualHeight + 0.5, $"At {height} the button ends at {bottom} of the {scroll.ActualHeight} that show.");
                forms.Add(WindowHelpers.VisibleTexts(bar).Contains(_title));
            }

            // Both the one line and the whole bar were among them.
            Assert.Equal(2, forms.Count);
        });
    }

    [Fact]
    public void The_method_tab_has_the_bar_in_place_of_Go_to_hook()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(game => ProjectOf(game, OnHurt("OnFirst", 0)));
            rig.ViewModel.OpenMethodCommand.Execute(Hurt);
            await rig.SettleAsync();

            var view = WindowHelpers.Descendants<MethodTabView>(rig.Window).Single();
            var bar = Bar(rig);
            Assert.Same(bar, WindowHelpers.Descendants<HookChainBar>(view).Single());
            Assert.Equal(["Hook 1: OnFirst"], Pills(rig).Select(static pill => AutomationProperties.GetName(pill)));
            Assert.DoesNotContain(WindowHelpers.Descendants<Button>(view), static button => Equals(button.Content, "Go to hook"));
            var pane = WindowHelpers.Descendants<MethodCodePaneView>(view).Single();
            Assert.True(TopLeft(pane, view).Y >= TopLeft(bar, view).Y + bar.ActualHeight - 0.5);

            // A method without hooks says so.
            rig.ViewModel.OpenMethodCommand.Execute(Hurt with { TypeName = "Elsewhere" });
            await rig.SettleAsync();
            Assert.Contains("None yet", WindowHelpers.VisibleTexts(Bar(rig)));
            Assert.Empty(Pills(rig));
        });
    }
}
