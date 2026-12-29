using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Desktop.Views.Projects;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The "Layer files" card of the project settings.
/// </summary>
public class LayerListCardTests
{
    private const string _intro = "Applied from top to bottom. A later file can override a hook from an earlier one.";

    private static ProjectSettingsView Settings(EditorRig rig) => WindowHelpers.Descendants<ProjectSettingsView>(rig.Window).Single();

    private static Button Named(EditorRig rig, string name) => rig.Find<Button>(name);

    private static async Task<EditorRig> OpenAsync(Action<string>? beforeOpen = null)
    {
        var rig = await EditorRig.ShowAsync(EditorProjects.Layered, beforeOpen: beforeOpen);
        rig.Window.Width = 1280;
        rig.Window.Height = 800;
        await rig.OpenSettingsAsync();

        return rig;
    }

    private static Rect BoundsIn(FrameworkElement element, Visual root) => element.TransformToAncestor(root).TransformBounds(new Rect(element.RenderSize));

    private static TextBlock Text(EditorRig rig, string text) => WindowHelpers.Descendants<TextBlock>(Settings(rig)).Single(block => block.Text == text);

    [Fact]
    public void The_card_lists_the_files_with_their_arrows()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await OpenAsync();

            // Without the labels of the buttons of a row.
            var texts = WindowHelpers.VisibleTexts(Settings(rig)).Where(static text => text is not ("\u2191" or "\u2193" or "Remove")).ToList();
            var start = texts.IndexOf("LAYER FILES");
            Assert.True(start >= 0, "There is no card.");
            Assert.Equal(
                ["LAYER FILES", _intro, "1", "rust.opj", "5 hooks, 1 overridden by a later file", "2", "custom.opj", "2 hooks, 1 overriding an earlier file"],
                texts.Skip(start).Take(8));

            // Under the name of the project, over the game folder.
            Assert.True(start > texts.IndexOf("PROJECT NAME"));
            Assert.True(start < texts.IndexOf("GAME FOLDER"));

            Assert.False(Named(rig, "Apply rust.opj earlier").IsEnabled);
            Assert.True(Named(rig, "Apply rust.opj later").IsEnabled);
            Assert.True(Named(rig, "Apply custom.opj earlier").IsEnabled);
            Assert.False(Named(rig, "Apply custom.opj later").IsEnabled);
            Assert.Equal("Apply rust.opj later", Named(rig, "Apply rust.opj later").ToolTip);
            Assert.True(Named(rig, "Remove rust.opj from the project").IsEnabled);
            Assert.True(Named(rig, "Remove custom.opj from the project").IsEnabled);

            // With room the buttons stand beside the name and its summary.
            var name = BoundsIn(Text(rig, "rust.opj"), Settings(rig));
            var line = Text(rig, "5 hooks, 1 overridden by a later file");
            var summary = BoundsIn(line, Settings(rig));
            var up = BoundsIn(Named(rig, "Apply rust.opj earlier"), Settings(rig));
            Assert.True(up.Left >= summary.Left + line.DesiredSize.Width && up.Top < summary.Bottom && up.Bottom > name.Top, $"The button is at {up}, the text from {summary.Left} for {line.DesiredSize.Width}.");

            var layers = rig.ViewModel.Settings.Layers!;
            Assert.Equal("Add layer file\u2026", Named(rig, "Add layer file").Content);
            Assert.Same(layers.AddCommand, Named(rig, "Add layer file").Command);
            Assert.Equal("New layer file\u2026", Named(rig, "New layer file").Content);
            Assert.Same(layers.CreateCommand, Named(rig, "New layer file").Command);
        });
    }

    [Fact]
    public void The_arrows_move_a_file_and_Remove_takes_it_out()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await OpenAsync();

            WindowHelpers.Click(Named(rig, "Apply custom.opj earlier"));
            await rig.SettleAsync();

            var texts = WindowHelpers.VisibleTexts(Settings(rig)).ToList();
            Assert.True(texts.IndexOf("custom.opj") < texts.IndexOf("rust.opj"));
            Assert.False(Named(rig, "Apply custom.opj earlier").IsEnabled);
            Assert.False(Named(rig, "Apply rust.opj later").IsEnabled);
            Assert.Contains("custom.opj is now applied before rust.opj", WindowHelpers.VisibleTexts(rig.Window));

            WindowHelpers.Click(Named(rig, "Remove custom.opj from the project"));
            await rig.SettleAsync();

            Assert.DoesNotContain("custom.opj", WindowHelpers.VisibleTexts(Settings(rig)));
            Assert.False(Named(rig, "Remove rust.opj from the project").IsEnabled);
            Assert.False(Named(rig, "Apply rust.opj earlier").IsEnabled);
            Assert.False(Named(rig, "Apply rust.opj later").IsEnabled);
        });
    }

    [Fact]
    public void A_locked_list_says_why_and_offers_nothing()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await OpenAsync(static project => File.Delete(Path.Combine(Path.GetDirectoryName(project)!, "custom.opj")));

            Assert.Contains("custom.opj could not be read. Fix the file and open the project again to change the order.", WindowHelpers.VisibleTexts(Settings(rig)));
            Assert.All(
                ["Add layer file", "New layer file", "Apply rust.opj earlier", "Apply rust.opj later", "Remove rust.opj from the project"],
                name => Assert.False(Named(rig, name).IsEnabled, $"{name} is offered."));
        });
    }

    [Fact]
    public void In_a_narrow_window_the_buttons_of_a_row_go_under_its_text_and_stay_in_the_card()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await OpenAsync();
            rig.Window.Width = 640;
            await rig.SettleAsync();

            var view = Settings(rig);

            // The text has the width of the card: the name is on one line, the summary on two at most.
            var summary = Text(rig, "5 hooks, 1 overridden by a later file");
            Assert.True(Text(rig, "rust.opj").ActualHeight < 24, $"The name is {Text(rig, "rust.opj").ActualHeight} high.");
            Assert.True(summary.ActualHeight < 36, $"The summary is {summary.ActualHeight} high and {summary.ActualWidth} wide.");
            Assert.True(BoundsIn(Named(rig, "Apply rust.opj earlier"), view).Top >= BoundsIn(summary, view).Bottom - 0.5, "The buttons are beside the text.");

            foreach (var name in new[] { "Apply rust.opj earlier", "Apply rust.opj later", "Remove rust.opj from the project", "Add layer file", "New layer file" })
            {
                var button = Named(rig, name);
                var bounds = BoundsIn(button, view);
                Assert.True(button.IsVisible && bounds.Left >= -0.5 && bounds.Right <= view.ActualWidth + 0.5, $"{name} is at {bounds} in {view.ActualWidth}.");
                Assert.True(button.ActualWidth >= button.DesiredSize.Width - button.Margin.Left - button.Margin.Right - 0.5, $"{name} is cut off.");
            }
        });
    }
}
