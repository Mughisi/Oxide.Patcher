using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Desktop.Commands;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Desktop.Views.Code;
using Oxide.Patcher.Desktop.Views.Hooks;
using Oxide.Patcher.Desktop.Views.Patching;
using Oxide.Patcher.Desktop.Views.Projects;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The layer files of a hook on its tab: the bar that overrides it in a later file, and "Save to" of a hook that is not saved yet.
/// </summary>
public class LayerBarTests
{
    private const string _sentence = "Saving changes that file. An override leaves it as it is.";
    private const string _combo = "Layer file to override in";
    private const string _saveTo = "Save to layer file";

    private static MethodSignature Hurt { get; } = new(MethodExposure.Public, "System.Void", "Hurt", ["System.Single", "System.String"]);

    private static SimpleHook OnHurt(string name) => EditorProjects.Simple(name, EditorProjects.Main, "BasePlayer", Hurt) with { IndexBase = IndexBase.Original };

    // A hook in the first file; every further file is empty.
    private static Func<string, Project> Files(params string[] names) => gameFolder =>
        new("Layers", gameFolder, null,
        [
            .. names.Select((name, index) => new Layer(
                name,
                LayerRole.Custom,
                false,
                "build-1",
                index == 0 ? [new Manifest(EditorProjects.Main, [OnHurt("OnHurtFirst")], [], [])] : [])),
        ]);

    private static async Task<EditorRig> OpenAsync(params string[] files)
    {
        var rig = await EditorRig.ShowAsync(Files(files));
        rig.Window.Width = 1280;
        rig.Window.Height = 800;
        rig.ViewModel.OpenHookCommand.Execute(rig.ViewModel.HookList.Items.Single().Id);
        await rig.SettleAsync();

        return rig;
    }

    // A hook as "Add hook" makes it, which no file has yet, with its tab in front.
    private static async Task AddHookAsync(EditorRig rig)
    {
        var after = In(rig, 0)[0];
        var added = default(HookId);
        Assert.True(rig.ViewModel.ApplyEdit("add", project =>
        {
            var (next, id) = HookEdits.AddToMethod(project, new MethodKey(EditorProjects.Main, "BasePlayer", Hurt), new NewHookPlace(0, IndexBase.Original), "hash=", after, 0);
            added = id;

            return next;
        }));
        rig.ViewModel.OpenHookCommand.Execute(added);
        await rig.SettleAsync();
    }

    private static HookEditorTabView Tab(EditorRig rig) => WindowHelpers.Descendants<HookEditorTabView>(rig.Window).Single(static view => view.IsVisible);

    private static LayerBar Bar(EditorRig rig) => WindowHelpers.Descendants<LayerBar>(Tab(rig)).Single();

    private static SimpleHookEditorViewModel Editor(EditorRig rig) => Assert.IsType<SimpleHookEditorViewModel>(rig.ViewModel.SelectedTab!.Content);

    private static HookDefinition[] In(EditorRig rig, int layer) => [.. rig.Session.Project.Layers[layer].Manifests.SelectMany(static manifest => manifest.Hooks)];

    private static ComboBox? Combo(EditorRig rig, string name) =>
        WindowHelpers.Descendants<ComboBox>(Tab(rig)).SingleOrDefault(box => box.IsVisible && AutomationProperties.GetName(box) == name);

    private static List<string> Buttons(DependencyObject root) =>
        WindowHelpers.Descendants<Button>(root).Where(static button => button.IsVisible).Select(static button => AutomationProperties.GetName(button)).ToList();

    private static Rect BoundsIn(FrameworkElement element, Visual root) => element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));

    private static TextBox DescriptionBox(EditorRig rig) =>
        WindowHelpers.Descendants<TextBox>(Tab(rig)).Single(static box => AutomationProperties.GetName(box) == "Description");

    [Fact]
    public void With_several_later_files_the_bar_offers_them_and_makes_the_override()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await OpenAsync("rust", "team", "custom");

            var bar = Bar(rig);
            Assert.True(bar.IsVisible);
            var texts = WindowHelpers.VisibleTexts(bar).ToList();
            Assert.Contains("In rust.opj.", texts);
            Assert.Contains(_sentence, texts);
            Assert.Contains("Override in", texts);
            var combo = Combo(rig, _combo)!;
            Assert.Equal(["team.opj", "custom.opj"], combo.Items.Cast<LayerChoice>().Select(static choice => choice.Text));
            Assert.Equal("custom.opj", ((LayerChoice)combo.SelectedItem).Text);
            Assert.Equal(["Create override"], Buttons(bar));

            // Over the whole width of the tab, under the hooks of the method and over the code and the configuration.
            var tab = Tab(rig);
            var chain = WindowHelpers.Descendants<HookChainBar>(tab).Single();
            var pane = WindowHelpers.Descendants<MethodCodePaneView>(tab).Single();
            Assert.InRange(bar.ActualWidth, tab.ActualWidth - 0.5, tab.ActualWidth + 0.5);
            Assert.True(BoundsIn(bar, tab).Top >= BoundsIn(chain, tab).Bottom - 0.5);
            Assert.True(BoundsIn(pane, tab).Top >= BoundsIn(bar, tab).Bottom - 0.5);

            combo.SelectedIndex = 0;
            await rig.SettleAsync();
            WindowHelpers.Click(rig.Find<Button>("Create override"));
            await rig.SettleAsync();

            Assert.Equal("OnHurtFirst", Assert.Single(In(rig, 1)).Name);
            Assert.Empty(In(rig, 2));
            Assert.False(Bar(rig).IsVisible);
            Assert.Contains("team.opj", WindowHelpers.VisibleTexts(WindowHelpers.Descendants<HookHeaderView>(tab).Single()));
            Assert.Contains("Overrides rust.opj", WindowHelpers.VisibleTexts(WindowHelpers.Descendants<HookHeaderView>(tab).Single()));
            Assert.Contains("Override of OnHurtFirst created in team.opj", WindowHelpers.VisibleTexts(rig.Window));
        });
    }

    [Fact]
    public void With_one_later_file_there_is_one_button_that_names_it()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await OpenAsync("rust", "custom");

            var bar = Bar(rig);
            Assert.Contains("In rust.opj.", WindowHelpers.VisibleTexts(bar));
            Assert.Contains(_sentence, WindowHelpers.VisibleTexts(bar));
            Assert.DoesNotContain("Override in", WindowHelpers.VisibleTexts(bar));
            Assert.Null(Combo(rig, _combo));
            Assert.Equal(["Override in custom.opj"], Buttons(bar));
            Assert.Null(Combo(rig, _saveTo));
        });
    }

    // The text in a box is applied when the box loses the focus, which pressing a button does: not when the button that takes it makes the override.
    [Fact]
    public void Typed_text_goes_into_the_override_and_not_into_the_earlier_file()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await OpenAsync("rust", "team", "custom");
            var rust = rig.Session.Project.Layers[0];
            var box = DescriptionBox(rig);
            Assert.True(box.Focus());
            box.Text = "typed";

            // By way of the list, as choosing a file in it does: closed, and with its entries open.
            var list = Combo(rig, _combo)!;
            Assert.True(list.Focus());
            await rig.SettleAsync();
            Assert.Equal(rust, rig.Session.Project.Layers[0]);
            list.IsDropDownOpen = true;
            await rig.SettleAsync();
            _ = ((ComboBoxItem)list.ItemContainerGenerator.ContainerFromIndex(0)).Focus();
            await rig.SettleAsync();
            Assert.Equal(rust, rig.Session.Project.Layers[0]);
            list.IsDropDownOpen = false;
            var button = rig.Find<Button>("Create override");
            Assert.True(button.Focus());
            await rig.SettleAsync();
            Assert.Equal(rust, rig.Session.Project.Layers[0]);
            Assert.True(Editor(rig).HasPendingEdits);

            WindowHelpers.Click(button);
            await rig.SettleAsync();

            Assert.Equal(rust, rig.Session.Project.Layers[0]);
            Assert.Equal("typed", Assert.Single(In(rig, 2)).Description);
            Assert.False(Editor(rig).HasPendingEdits);
        });
    }

    // What was held back for the bar is applied when the focus leaves the bar, unless it goes back to a box, which applies it when it is left.
    [Fact]
    public void Leaving_the_bar_without_an_override_applies_the_text()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await OpenAsync("rust", "custom");
            var rust = rig.Session.Project.Layers[0];
            var box = DescriptionBox(rig);
            Assert.True(box.Focus());
            box.Text = "typed";

            Assert.True(rig.Find<Button>("Override in custom.opj").Focus());
            await rig.SettleAsync();
            Assert.True(box.Focus());
            await rig.SettleAsync();
            Assert.Equal(rust, rig.Session.Project.Layers[0]);

            Assert.True(rig.Find<Button>("Override in custom.opj").Focus());
            Assert.True(rig.Find<Button>("Save hook").Focus());
            await rig.SettleAsync();

            Assert.Equal("typed", Assert.Single(In(rig, 0)).Description);
        });
    }

    // Text that is no number cannot go into the override and must not be lost: it holds everything back, as it does when its own box is left.
    [Fact]
    public void Index_text_that_is_no_number_is_kept_with_its_error_when_the_bar_is_left()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await OpenAsync("rust", "team", "custom");
            var rust = rig.Session.Project.Layers[0];
            var description = DescriptionBox(rig);
            Assert.True(description.Focus());
            description.Text = "typed";
            Assert.True(Combo(rig, _combo)!.Focus());
            await rig.SettleAsync();
            var index = WindowHelpers.Descendants<TextBox>(Tab(rig)).Single(static box => AutomationProperties.GetName(box) == "Injection index");
            Assert.True(index.Focus());
            index.Text = "abc";

            Assert.True(Combo(rig, _combo)!.Focus());
            await rig.SettleAsync();
            Assert.False(rig.Find<Button>("Create override").IsEnabled);
            Assert.True(rig.Find<Button>("Save hook").Focus());
            await rig.SettleAsync();

            Assert.Equal("abc", index.Text);
            Assert.True(Validation.GetHasError(index));
            Assert.Equal(rust, rig.Session.Project.Layers[0]);
            Assert.True(Editor(rig).HasPendingEdits);
        });
    }

    [Fact]
    public void Leaving_the_bar_by_another_tab_applies_the_text()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await OpenAsync("rust", "custom");
            var first = rig.ViewModel.SelectedTab!;
            await AddHookAsync(rig);
            var second = rig.ViewModel.SelectedTab!;
            rig.ViewModel.SelectedTab = first;
            await rig.SettleAsync();
            var box = DescriptionBox(rig);
            Assert.True(box.Focus());
            box.Text = "typed";
            Assert.True(rig.Find<Button>("Override in custom.opj").Focus());
            await rig.SettleAsync();

            // As a click on the tab does: the item of the tab strip takes the focus, then it is selected.
            var item = WindowHelpers.Descendants<ListBoxItem>(rig.Window).Single(item => ReferenceEquals(item.DataContext, second));
            Assert.True(item.Focus());
            item.IsSelected = true;
            await rig.SettleAsync();

            Assert.Same(second, rig.ViewModel.SelectedTab);
            Assert.Equal("typed", In(rig, 0).Single(static hook => hook.Name == "OnHurtFirst").Description);
        });
    }

    // Anywhere else the box applies its text as before.
    [Fact]
    public void Leaving_a_box_for_another_control_still_applies_its_text()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await OpenAsync("rust", "custom");
            var box = DescriptionBox(rig);
            Assert.True(box.Focus());
            box.Text = "typed";

            Assert.True(rig.Find<Button>("Save hook").Focus());
            await rig.SettleAsync();

            Assert.Equal("typed", Assert.Single(In(rig, 0)).Description);
        });
    }

    [Fact]
    public void A_new_hook_has_Save_to_in_its_header_and_no_bar()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await OpenAsync("rust", "custom");

            await AddHookAsync(rig);

            var header = WindowHelpers.Descendants<HookHeaderView>(Tab(rig)).Single();
            Assert.False(Bar(rig).IsVisible);
            Assert.Contains("Save to", WindowHelpers.VisibleTexts(header));
            var combo = Combo(rig, _saveTo)!;
            Assert.Equal(["rust.opj", "custom.opj"], combo.Items.Cast<LayerChoice>().Select(static choice => choice.Text));
            Assert.Equal("rust.opj", ((LayerChoice)combo.SelectedItem).Text);

            // Beside the choice of the kind, inside the header.
            var kind = WindowHelpers.Descendants<RadioButton>(header).First();
            Assert.True(BoundsIn(combo, header).Right <= BoundsIn(kind, header).Left + 0.5);
            var editor = Editor(rig);

            combo.SelectedIndex = 1;
            await rig.SettleAsync();

            Assert.Same(editor, Editor(rig));
            Assert.Single(In(rig, 1));
            Assert.Single(In(rig, 0));
            Assert.Equal("custom.opj", ((LayerChoice)Combo(rig, _saveTo)!.SelectedItem).Text);
            Assert.Contains("custom.opj", WindowHelpers.VisibleTexts(header));
        });
    }

    [Fact]
    public void With_one_layer_file_neither_shows()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await OpenAsync("rust");

            Assert.False(Bar(rig).IsVisible);
            Assert.Equal(0, Bar(rig).ActualHeight);
            Assert.Null(Combo(rig, _saveTo));
            Assert.DoesNotContain("Save to", WindowHelpers.VisibleTexts(Tab(rig)));

            await AddHookAsync(rig);

            Assert.False(Bar(rig).IsVisible);
            Assert.DoesNotContain("Save to", WindowHelpers.VisibleTexts(Tab(rig)));
        });
    }

    // Where the tab is too low for the bar, it is one line with the button: the code and the configuration keep their room.
    [Theory]
    [InlineData(640, 480, true, "rust", "team", "custom")]
    [InlineData(640, 480, false, "rust", "team", "custom")]
    [InlineData(640, 480, true, "rust", "custom")]
    [InlineData(800, 600, true, "rust", "team", "custom")]
    public void In_a_low_tab_the_bar_is_one_line_with_its_button(double width, double height, bool drawer, params string[] files)
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await OpenAsync(files);
            rig.Window.Width = width;
            rig.Window.Height = height;
            await rig.SettleAsync();
            if (drawer)
            {
                WindowHelpers.Descendants<PatchRunDrawer>(rig.Window).Single().Show(PatchDrawerTab.Log);
            }

            await rig.SettleAsync();
            await rig.SettleAsync();

            var tab = Tab(rig);
            var bar = Bar(rig);
            var button = WindowHelpers.Descendants<Button>(bar).Single(static button => button.IsVisible);
            Assert.True(bar.ActualHeight <= 30, $"The bar is {bar.ActualHeight} high in {BoundsIn(bar, tab)} of a tab {tab.ActualHeight} high.");
            var bounds = BoundsIn(button, bar);
            Assert.True(button.ActualHeight > 14 && bounds.Left >= -0.5 && bounds.Right <= bar.ActualWidth + 0.5 && bounds.Bottom <= bar.ActualHeight + 0.5, $"The button is at {bounds} in {bar.ActualWidth} by {bar.ActualHeight}.");
            Assert.True(BoundsIn(button, tab).Bottom <= tab.ActualHeight + 0.5, $"The button ends at {BoundsIn(button, tab).Bottom} of a tab {tab.ActualHeight} high.");
            if (files.Length > 2)
            {
                var combo = Combo(rig, _combo)!;
                Assert.True(combo.ActualWidth > 50 && BoundsIn(combo, bar).Right <= bounds.Left + 0.5, $"The list is {combo.ActualWidth} wide.");
                Assert.Equal("Create override", AutomationProperties.GetName(button));
            }

            var configuration = WindowHelpers.Descendants<SimpleHookEditorView>(tab).Single();
            var scroll = WindowHelpers.Descendants<ScrollViewer>(configuration).First();
            Assert.True(scroll.ViewportHeight >= 20 && BoundsIn(configuration, tab).Bottom <= tab.ActualHeight + 0.5, $"The configuration has {scroll.ViewportHeight} of a tab {tab.ActualHeight} high.");

            // With room again the whole bar is back.
            rig.Window.Width = 1280;
            rig.Window.Height = 800;
            await rig.SettleAsync();
            await rig.SettleAsync();
            Assert.Contains(_sentence, WindowHelpers.VisibleTexts(Bar(rig)));
        });
    }

    [Theory]
    [InlineData(640, 600)]
    [InlineData(800, 600)]
    [InlineData(640, 480)]
    public void In_a_small_window_the_bar_and_Save_to_stay_in_view(double width, double height)
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await OpenAsync("rust", "team", "custom");
            rig.Window.Width = width;
            rig.Window.Height = height;
            await rig.SettleAsync();
            await rig.SettleAsync();

            var tab = Tab(rig);
            var bar = Bar(rig);
            foreach (FrameworkElement control in new FrameworkElement[] { Combo(rig, _combo)!, rig.Find<Button>("Create override") })
            {
                var bounds = BoundsIn(control, bar);
                Assert.True(control.IsVisible && bounds.Left >= -0.5 && bounds.Right <= bar.ActualWidth + 0.5, $"{control.GetType().Name} is at {bounds} in {bar.ActualWidth}.");
                Assert.True(bounds.Bottom <= bar.ActualHeight + 0.5 && control.ActualHeight > 14, $"{control.GetType().Name} is at {bounds} in a bar {bar.ActualHeight} high.");
            }

            // The code and the configuration keep room.
            Assert.True(WindowHelpers.Descendants<MethodCodePaneView>(tab).Single().ActualHeight > 0);
            var configuration = WindowHelpers.Descendants<SimpleHookEditorView>(tab).Single();
            Assert.True(configuration.ActualHeight >= 30 && BoundsIn(configuration, tab).Bottom <= tab.ActualHeight + 0.5, $"The configuration has {configuration.ActualHeight}.");

            await AddHookAsync(rig);

            var header = WindowHelpers.Descendants<HookHeaderView>(Tab(rig)).Single();
            var saveTo = Combo(rig, _saveTo)!;
            var at = BoundsIn(saveTo, header);
            Assert.True(at.Left >= -0.5 && at.Right <= header.ActualWidth + 0.5 && saveTo.ActualWidth > 60, $"Save to is at {at} in {header.ActualWidth}.");

            // The list shows whole, its arrow too, and the method the hook is on stays readable.
            var row = (FrameworkElement)VisualTreeHelper.GetParent(saveTo);
            Assert.True(LayoutInformation.GetLayoutClip(row) is null && LayoutInformation.GetLayoutClip(saveTo) is null, $"Save to is cut off: {row.ActualWidth} of {row.DesiredSize.Width}.");
            var target = WindowHelpers.Descendants<TextBlock>(header).Single(static text => text.IsVisible && text.Text.StartsWith("BasePlayer.Hurt", StringComparison.Ordinal));
            Assert.True(target.ActualWidth >= 100, $"The method has {target.ActualWidth}.");
            Assert.True(WindowHelpers.Descendants<SimpleHookEditorView>(Tab(rig)).Single().ActualHeight >= 30, "The configuration of the new hook has no room.");
        });
    }
}
