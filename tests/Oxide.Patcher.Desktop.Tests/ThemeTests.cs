using System.Windows;
using System.Windows.Media;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The keys of the theme dictionary (<c>Themes/Dark.xaml</c>). <see cref="BrushKeys"/> and the other lists below are the list of record of what the views may use with
/// <c>DynamicResource</c>: a new key is added to Dark.xaml and to the list here.
/// </summary>
public partial class ThemeTests
{
    [System.Text.RegularExpressions.GeneratedRegex(@"\{DynamicResource\s+([^\s}]+)\s*\}")]
    private static partial System.Text.RegularExpressions.Regex DynamicResourceUse();

    [System.Text.RegularExpressions.GeneratedRegex(@"\{StaticResource\s+(Brush|Style|Font|Color)\.")]
    private static partial System.Text.RegularExpressions.Regex StaticThemeUse();

    /// <summary>
    /// Surfaces, text, accent, status colours and the hook-kind chip colours.
    /// </summary>
    public static readonly string[] BrushKeys =
    [
        "Brush.Surface",
        "Brush.Panel",
        "Brush.PanelRaised",
        "Brush.PanelHover",
        "Brush.Chrome",
        "Brush.Border",
        "Brush.Text",
        "Brush.TextMuted",
        "Brush.OnAccent",
        "Brush.Accent",
        "Brush.AccentHover",
        "Brush.Danger",
        "Brush.Warning",
        "Brush.Success",
        "Brush.Info",
        "Brush.Chip.Simple",
        "Brush.Chip.Modify",
        "Brush.Chip.InitOxide",
        "Brush.Chip.CSharp",
        "Brush.CaptionCloseHover",
        "Brush.InjectionRow",
        "Brush.WarningSoft",
        "Brush.DangerSoft",
        "Brush.InfoSoft",
        "Brush.Code.Keyword",
        "Brush.Code.Type",
        "Brush.Code.Method",
        "Brush.Code.String",
        "Brush.Code.Number",
        "Brush.Code.Comment",
        "Brush.Code.Preprocessor",
        "Brush.Code.SelectedLine",
        "Brush.Code.Selection",
        "Brush.Strip",
        "Brush.AccentSoft",
        "Brush.SuccessSoft",
        "Brush.EarlierHook",
    ];

    /// <summary>
    /// The monospace font family and the icon font of the caption buttons and glyphs.
    /// </summary>
    public static readonly string[] FontKeys = ["Font.Mono", "Font.Icons"];

    /// <summary>
    /// The control templates of the dictionary.
    /// </summary>
    public static readonly string[] TemplateKeys = ["Template.Validation.WholeNumber", "Template.Validation.Frame"];

    /// <summary>
    /// The styles of the dictionary (the base look of the controls is Fluent's).
    /// </summary>
    public static readonly string[] StyleKeys =
    [
        "Style.Button.Card",
        "Style.Button.Ghost",
        "Style.Button.GhostDimmable",
        "Style.Button.Rail",
        "Style.Button.Caption",
        "Style.Button.CaptionClose",
        "Style.Button.TabClose",
        "Style.Button.Accent",
        "Style.Button.Line",
        "Style.ToggleButton.Check",
        "Style.ToggleButton.Segment",
        "Style.RadioButton.Rail",
        "Style.RadioButton.Tab",
        "Style.RadioButton.Segment",
        "Style.Border.Chip",
        "Style.Button.Icon",
        "Style.ToggleButton.Icon",
        "Style.Border.Banner",
        "Style.Border.Banner.Warning",
        "Style.Border.Banner.Danger",
        "Style.Border.Banner.Info",
        "Style.Text.Error",
        "Style.Text.Muted",
        "Style.Text.Mono",
        "Style.Text.Heading",
        "Style.Text.Section",
        "Style.ListBoxItem.Row",
        "Style.Border.Card",
        "Style.Border.KindBadge",
        "Style.Text.CardTitle",
        "Style.HeaderedContentControl.Card",
        "Style.ListBox.Pills",
        "Style.ListBoxItem.Pill",
        "Style.ListBox.Segments",
        "Style.ListBoxItem.Segment",
        "Style.Button.ScopeRow",
    ];

    private static ResourceDictionary LoadDark() =>
        (ResourceDictionary)Application.LoadComponent(new Uri("/Oxide.Patcher.Desktop;component/Themes/Dark.xaml", UriKind.Relative));

    [Fact]
    public void The_theme_dictionary_defines_every_brush_key_the_views_use()
    {
        StaRunner.Run(() =>
        {
            var dark = LoadDark();

            foreach (var key in BrushKeys)
            {
                Assert.True(dark.Contains(key), $"Dark.xaml does not define {key}.");
                Assert.IsType<SolidColorBrush>(dark[key]);
            }

            foreach (var key in FontKeys)
            {
                Assert.True(dark.Contains(key), $"Dark.xaml does not define {key}.");
            }

            foreach (var key in StyleKeys)
            {
                Assert.True(dark.Contains(key), $"Dark.xaml does not define {key}.");
                Assert.IsType<Style>(dark[key]);
            }

            foreach (var key in TemplateKeys)
            {
                Assert.True(dark.Contains(key), $"Dark.xaml does not define {key}.");
                Assert.IsType<System.Windows.Controls.ControlTemplate>(dark[key]);
            }
        });
    }

    // The folder of the Desktop project's sources: the tests run from a bin folder, so look for the solution upwards.
    private static string DesktopSourceFolder()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
        {
            if (File.Exists(Path.Combine(folder.FullName, "Oxide.Patcher.slnx")))
            {
                return Path.Combine(folder.FullName, "src", "Oxide.Patcher.Desktop");
            }
        }

        throw new InvalidOperationException("Oxide.Patcher.slnx was not found above " + AppContext.BaseDirectory);
    }

    [Fact]
    public void Every_theme_key_the_views_use_is_defined_in_the_dark_dictionary_and_none_is_used_statically()
    {
        StaRunner.Run(() =>
        {
            var dark = LoadDark();
            var root = DesktopSourceFolder();

            // Every XAML file of the application except the dictionaries themselves: the windows at the top and everything under Views.
            var files = Directory.EnumerateFiles(root, "*.xaml", SearchOption.AllDirectories)
                .Where(path => !path.StartsWith(Path.Combine(root, "Themes"), StringComparison.OrdinalIgnoreCase)
                    && !path.StartsWith(Path.Combine(root, "obj"), StringComparison.OrdinalIgnoreCase)
                    && !path.StartsWith(Path.Combine(root, "bin"), StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(Path.GetFileName(path), "App.xaml", StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.Contains(files, static path => path.EndsWith("LauncherWindow.xaml", StringComparison.Ordinal));
            Assert.Contains(files, static path => path.EndsWith("ProjectCardView.xaml", StringComparison.Ordinal));

            // The editor: the window and every view under Views, the tab templates included.
            foreach (var expected in new[]
            {
                "EditorWindow.xaml", "HookListView.xaml", "ProjectSettingsView.xaml", "EditorTabTemplates.xaml", "SimpleHookEditorView.xaml", "ModifyHookEditorView.xaml", "InitOxideHookView.xaml",
                "MethodListingView.xaml", "MethodCodePaneView.xaml", "CodeBrowserView.xaml", "CodeTreeView.xaml", "CodeSearchResultsView.xaml", "CodeKindIcon.xaml", "MethodTabView.xaml", "TypeTabView.xaml", "HookEditorTabView.xaml", "HookHeaderView.xaml", "ValidationErrorsView.xaml", "PatchRunDrawer.xaml", "WhereCardView.xaml", "ScopeCardView.xaml", "HookCardView.xaml", "LayerListCard.xaml", "LayerBar.xaml",
            })
            {
                Assert.Contains(files, path => path.EndsWith(expected, StringComparison.Ordinal));
            }

            Assert.Equal(Directory.EnumerateFiles(Path.Combine(root, "Views"), "*.xaml").Count(), files.Count(path => Path.GetDirectoryName(path) == Path.Combine(root, "Views")));

            var used = 0;
            foreach (var file in files)
            {
                var xaml = File.ReadAllText(file);
                foreach (System.Text.RegularExpressions.Match match in DynamicResourceUse().Matches(xaml))
                {
                    var key = match.Groups[1].Value;
                    Assert.True(dark.Contains(key), $"{Path.GetFileName(file)} uses {{DynamicResource {key}}}, which Dark.xaml does not define.");
                    used++;
                }

                // A theme key must follow a theme change, so a view never takes one with StaticResource.
                Assert.False(StaticThemeUse().IsMatch(xaml), $"{Path.GetFileName(file)} takes a theme key with StaticResource.");
            }

            Assert.True(used > 120, $"Only {used} DynamicResource uses were found: the scan is not reading the views.");
        });
    }

    [Theory]
    [InlineData("Brush.Strip", "#FF171A20")]
    [InlineData("Brush.AccentSoft", "#1FF0835B")]
    [InlineData("Brush.SuccessSoft", "#1F6FCF7B")]
    [InlineData("Brush.EarlierHook", "#177DB4FF")]
    [InlineData("Brush.Chip.Modify", "#FFC792EA")]
    public void A_brush_has_the_colour_of_the_design(string key, string colour)
    {
        StaRunner.Run(() => Assert.Equal(colour, ((SolidColorBrush)LoadDark()[key]).Color.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void The_surface_is_dark_the_text_is_light_and_the_chip_colours_differ()
    {
        StaRunner.Run(() =>
        {
            var dark = LoadDark();
            static Color Color(ResourceDictionary d, string key) => ((SolidColorBrush)d[key]).Color;
            static int Sum(Color c) => c.R + c.G + c.B;

            Assert.True(Sum(Color(dark, "Brush.Surface")) < 3 * 64);
            Assert.True(Sum(Color(dark, "Brush.Text")) > 3 * 180);
            Assert.True(Sum(Color(dark, "Brush.Text")) > Sum(Color(dark, "Brush.TextMuted")));
            Assert.Equal(4, new[] { "Brush.Chip.Simple", "Brush.Chip.Modify", "Brush.Chip.InitOxide", "Brush.Chip.CSharp" }.Select(key => Color(dark, key)).Distinct().Count());
            Assert.StartsWith("Consolas", ((FontFamily)dark["Font.Mono"]).Source, StringComparison.Ordinal);
        });
    }
}
