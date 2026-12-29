using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;
using Oxide.Patcher.App.ViewModels.Launcher;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Desktop.Views.Projects;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The launcher window: its cards, search, actions, window controls and accessibility, over a view-model with fake services (no <see cref="Application"/> is created).
/// </summary>
public class LauncherWindowTests
{
    private const string _rustName = "Rust (Oxide)";

    // Three cards: one whose project file exists (it can be opened), one whose folder is gone and one with no recorded hook count.
    private static async Task<(LauncherRig Rig, string RustPath, TempDirectory Temp)> ShowThreeCardsAsync()
    {
        var temp = new TempDirectory();
        var rustPath = await TestApp.WriteProjectAsync(temp.Combine("rust"), _rustName);
        var rig = await LauncherRig.ShowAsync(
            LauncherRig.Recent(rustPath, _rustName, 180, 867),
            LauncherRig.Recent(temp.Combine("gone", "Valheim.opproj"), "Valheim", 60 * 24 * 3, 1),
            LauncherRig.Recent(temp.Combine("rust", "Other.opproj"), "Other", 2, null));

        return (rig, rustPath, temp);
    }

    private static Button CardButton(Window window, string name) => WindowHelpers.ButtonNamed(window, "Open " + name);

    private static void Press(UIElement element, Key key, RoutedEvent routedEvent)
    {
        var source = PresentationSource.FromVisual(element) ?? throw new InvalidOperationException("The element is not in a window.");
        KeyInput.WithNothingHeld(() => element.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = routedEvent }));
    }

    [Fact]
    public void The_window_renders_cards_for_the_view_model_projects()
    {
        StaRunner.RunAsync(async () =>
        {
            var (rig, rustPath, temp) = await ShowThreeCardsAsync();
            using (temp)
            using (rig)
            {
                var cards = WindowHelpers.Descendants<ProjectCardView>(rig.Window).ToList();
                Assert.Equal(3, cards.Count);
                var texts = WindowHelpers.VisibleTexts(rig.Window).ToList();

                // The facts of each card, as the view-model words them (relative to the fixed clock).
                Assert.Contains(_rustName, texts);
                Assert.Contains(rustPath, texts);
                Assert.Contains("opened 3 hours ago", texts);
                Assert.Contains("867 hooks", texts);
                Assert.Contains("Valheim", texts);
                Assert.Contains("1 hook", texts);
                Assert.Contains("opened 3 days ago", texts);
                Assert.Contains("opened 2 minutes ago", texts);
                Assert.Equal(2, texts.Count(static text => text.EndsWith("hook", StringComparison.Ordinal) || text.EndsWith("hooks", StringComparison.Ordinal)));

                // The path is trimmed with an ellipsis and the whole path is in a tooltip.
                var pathBlock = WindowHelpers.Descendants<TextBlock>(rig.Window).First(block => block.Text == rustPath);
                Assert.Equal(TextTrimming.CharacterEllipsis, pathBlock.TextTrimming);
                Assert.Equal(rustPath, pathBlock.ToolTip);

                // Facts only: no claim about the hooks of a card.
                Assert.DoesNotContain(texts, static text => text.Contains("up to date", StringComparison.OrdinalIgnoreCase) || text.Contains("need review", StringComparison.OrdinalIgnoreCase));
            }
        });
    }

    [Fact]
    public void Search_text_binding_filters_the_cards()
    {
        StaRunner.RunAsync(async () =>
        {
            var (rig, _, temp) = await ShowThreeCardsAsync();
            using (temp)
            using (rig)
            {
                var search = WindowHelpers.Descendants<TextBox>(rig.Window).Single(static box => AutomationProperties.GetName(box) == "Search projects");

                search.Text = "val";
                Assert.Equal("val", rig.ViewModel.SearchText);
                await LauncherRig.SettleAsync(rig.Window);
                var remaining = WindowHelpers.Descendants<ProjectCardView>(rig.Window).ToList();
                Assert.Single(remaining);
                Assert.Equal("Valheim", Assert.IsType<ProjectCardViewModel>(remaining[0].DataContext).Name);
                Assert.DoesNotContain("No project matches the search.", WindowHelpers.VisibleTexts(rig.Window));

                search.Text = "zzz";
                await LauncherRig.SettleAsync(rig.Window);
                Assert.Empty(WindowHelpers.Descendants<ProjectCardView>(rig.Window));
                Assert.Contains("No project matches the search.", WindowHelpers.VisibleTexts(rig.Window));

                search.Text = string.Empty;
                await LauncherRig.SettleAsync(rig.Window);
                Assert.Equal(3, WindowHelpers.Descendants<ProjectCardView>(rig.Window).Count());

                // The view-model's side reaches the box too.
                rig.ViewModel.SearchText = "rust";
                await LauncherRig.SettleAsync(rig.Window);
                Assert.Equal("rust", search.Text);
                Assert.Equal(2, WindowHelpers.Descendants<ProjectCardView>(rig.Window).Count());
            }
        });
    }

    [Fact]
    public void Clicking_a_card_runs_the_open_command()
    {
        StaRunner.RunAsync(async () =>
        {
            var (rig, rustPath, temp) = await ShowThreeCardsAsync();
            using (temp)
            using (rig)
            {
                WindowHelpers.Click(CardButton(rig.Window, _rustName));
                await StaRunner.WaitUntilAsync(() => rig.Windows.Opened.Count == 1);

                Assert.Equal(Path.GetFullPath(rustPath), rig.Windows.Opened[0].FilePath);
            }
        });
    }

    [Fact]
    public void Enter_and_Space_on_a_focused_card_run_the_open_command()
    {
        StaRunner.RunAsync(async () =>
        {
            var (rig, rustPath, temp) = await ShowThreeCardsAsync();
            using (temp)
            using (rig)
            {
                var card = CardButton(rig.Window, _rustName);
                Assert.True(card.Focusable);
                Assert.True(card.IsTabStop);

                Press(card, Key.Enter, Keyboard.KeyDownEvent);
                await StaRunner.WaitUntilAsync(() => rig.Windows.Opened.Count == 1);
                Assert.Equal(Path.GetFullPath(rustPath), rig.Windows.Opened[0].FilePath);

                // Space clicks when it is released, like on any button; nothing is held between the press and the release either.
                KeyInput.WithNothingHeld(() =>
                {
                    Press(card, Key.Space, Keyboard.KeyDownEvent);
                    Press(card, Key.Space, Keyboard.KeyUpEvent);
                });
                await StaRunner.WaitUntilAsync(() => rig.Windows.Opened.Count == 2);
            }
        });
    }

    [Fact]
    public void The_search_box_has_the_keyboard_focus_after_load()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await LauncherRig.ShowAsync();

            var search = WindowHelpers.Descendants<TextBox>(rig.Window).Single(static box => AutomationProperties.GetName(box) == "Search projects");
            Assert.Same(search, FocusManager.GetFocusedElement(rig.Window));
        });
    }

    [Fact]
    public void The_open_button_runs_the_open_file_command()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await LauncherRig.ShowAsync();

            WindowHelpers.Click(WindowHelpers.ButtonNamed(rig.Window, "Open a project or hook file"));
            await StaRunner.WaitUntilAsync(() => rig.Picker.OpenCalls == 1);

            Assert.Contains("Open a project or hook file…", WindowHelpers.VisibleTexts(rig.Window));
        });
    }

    [Fact]
    public void The_remove_button_takes_the_card_off_the_list()
    {
        StaRunner.RunAsync(async () =>
        {
            var (rig, _, temp) = await ShowThreeCardsAsync();
            using (temp)
            using (rig)
            {
                WindowHelpers.Click(WindowHelpers.ButtonNamed(rig.Window, "Remove Valheim from the list"));
                await StaRunner.WaitUntilAsync(() => rig.ViewModel.Projects.Count == 2);
                await LauncherRig.SettleAsync(rig.Window);

                Assert.Equal(2, WindowHelpers.Descendants<ProjectCardView>(rig.Window).Count());
                Assert.DoesNotContain(rig.Store.Projects, static project => project.Name == "Valheim");
            }
        });
    }

    [Fact]
    public void There_is_no_project_less_continue_button()
    {
        StaRunner.RunAsync(async () =>
        {
            var (rig, _, temp) = await ShowThreeCardsAsync();
            using (temp)
            using (rig)
            {
                // Every text and every automation name in the window, visible or not.
                var names = WindowHelpers.Descendants<DependencyObject>(rig.Window).Select(static element => AutomationProperties.GetName(element));
                var texts = WindowHelpers.Descendants<TextBlock>(rig.Window).Select(static block => block.Text);
                var contents = WindowHelpers.Descendants<ContentControl>(rig.Window).Select(static control => control.Content as string);

                Assert.DoesNotContain(names.Concat(texts).Concat(contents), static value => value is not null && value.Contains("Continue without", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(names.Concat(texts).Concat(contents), static value => value is not null && value.Contains("without a project", StringComparison.OrdinalIgnoreCase));
            }
        });
    }

    [Fact]
    public void No_binding_errors_are_reported()
    {
        StaRunner.RunAsync(async () =>
        {
            // Attached before the window exists: its bindings are evaluated while it loads.
            using var listener = new BindingErrorListener();
            var (rig, _, temp) = await ShowThreeCardsAsync();
            using (temp)
            using (rig)
            {
                rig.ViewModel.SearchText = "zzz";
                await LauncherRig.SettleAsync(rig.Window);
                rig.ViewModel.SearchText = "o";
                await LauncherRig.SettleAsync(rig.Window);
                rig.ViewModel.SearchText = string.Empty;
                await LauncherRig.SettleAsync(rig.Window);

                // Removing a card and an empty list exercise the remaining paths of the templates.
                WindowHelpers.Click(WindowHelpers.ButtonNamed(rig.Window, "Remove Other from the list"));
                await StaRunner.WaitUntilAsync(() => rig.ViewModel.Projects.Count == 2);
                await LauncherRig.SettleAsync(rig.Window);

                Assert.Empty(listener.Errors);
            }
        });
    }

    [Fact]
    public void An_empty_launcher_has_no_binding_errors_either()
    {
        StaRunner.RunAsync(async () =>
        {
            using var listener = new BindingErrorListener();
            using var rig = await LauncherRig.ShowAsync();

            Assert.Empty(listener.Errors);
        });
    }

    [Fact]
    public void The_binding_error_check_sees_a_real_error()
    {
        StaRunner.Run(() =>
        {
            using var listener = new BindingErrorListener();
            var block = new TextBlock();
            _ = block.SetBinding(TextBlock.TextProperty, new Binding("ThereIsNoSuchProperty"));
            var window = new Window { Content = block, DataContext = new object(), ShowActivated = false };
            window.Show();
            window.UpdateLayout();
            window.Close();

            Assert.NotEmpty(listener.Errors);
            Assert.Contains("ThereIsNoSuchProperty", string.Concat(listener.Errors), StringComparison.Ordinal);
        });
    }

    [Fact]
    public void A_card_whose_folder_is_missing_says_so_and_the_others_do_not()
    {
        StaRunner.RunAsync(async () =>
        {
            var (rig, _, temp) = await ShowThreeCardsAsync();
            using (temp)
            using (rig)
            {
                var texts = WindowHelpers.VisibleTexts(rig.Window).ToList();

                // Only the Valheim card (its folder is gone) has the line: a fact from the view-model, not a claim about hooks.
                Assert.Single(texts, static text => text == "Project folder not found");
                Assert.Single(texts, static text => text.StartsWith("The folder of this project is not available", StringComparison.Ordinal));
            }
        });
    }

    [Fact]
    public void The_footnote_says_where_the_card_facts_come_from_and_claims_no_check()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await LauncherRig.ShowAsync();

            var note = WindowHelpers.VisibleTexts(rig.Window).Single(static text => text.StartsWith("Cards show", StringComparison.Ordinal));
            Assert.Equal("Cards show when you last opened a project and how many hooks it had then. Nothing here is checked against your game files.", note);
        });
    }

    [Fact]
    public void The_empty_state_shows_when_there_are_no_cards_and_not_when_there_are()
    {
        StaRunner.RunAsync(async () =>
        {
            using (var empty = await LauncherRig.ShowAsync())
            {
                Assert.Contains("No recent projects yet. Use Open a project or hook file to start.", WindowHelpers.VisibleTexts(empty.Window));
                Assert.Empty(WindowHelpers.Descendants<ProjectCardView>(empty.Window));
                Assert.DoesNotContain("No project matches the search.", WindowHelpers.VisibleTexts(empty.Window));
            }

            var (rig, _, temp) = await ShowThreeCardsAsync();
            using (temp)
            using (rig)
            {
                Assert.DoesNotContain(WindowHelpers.VisibleTexts(rig.Window), static text => text.StartsWith("No recent projects", StringComparison.Ordinal));
                Assert.DoesNotContain("No project matches the search.", WindowHelpers.VisibleTexts(rig.Window));
            }
        });
    }

    [Fact]
    public void A_failed_open_shows_the_error_line()
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            Directory.CreateDirectory(temp.Combine("bad"));
            var bad = temp.Combine("bad", "broken.opproj");
            await File.WriteAllTextAsync(bad, "this is not a project");
            using var rig = await LauncherRig.ShowAsync(LauncherRig.Recent(bad, "Broken"));
            Assert.Null(rig.ViewModel.Error);

            WindowHelpers.Click(CardButton(rig.Window, "Broken"));
            await StaRunner.WaitUntilAsync(() => rig.ViewModel.Error is not null);
            await LauncherRig.SettleAsync(rig.Window);

            Assert.Contains(rig.ViewModel.Error!, WindowHelpers.VisibleTexts(rig.Window));
            Assert.Empty(rig.Windows.Opened);
        });
    }

    [Fact]
    public void The_window_has_no_title_bar_and_the_controls_are_in_the_chrome()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await LauncherRig.ShowAsync();

            var chrome = WindowChrome.GetWindowChrome(rig.Window);
            Assert.NotNull(chrome);
            Assert.True(chrome.CaptionHeight > 0);
            Assert.True(chrome.ResizeBorderThickness.Left > 0);
            Assert.Equal(0, chrome.GlassFrameThickness.Top);

            var minimize = WindowHelpers.ButtonNamed(rig.Window, "Minimize");
            var maximize = WindowHelpers.ButtonNamed(rig.Window, "Maximize");
            var close = WindowHelpers.ButtonNamed(rig.Window, "Close");
            Assert.All([minimize, maximize, close], button =>
            {
                Assert.True(WindowChrome.GetIsHitTestVisibleInChrome(button));
                Assert.True(button.IsVisible);
                Assert.False(button.IsTabStop);
            });

            Assert.Same(SystemCommands.MinimizeWindowCommand, minimize.Command);
            Assert.Same(SystemCommands.MaximizeWindowCommand, maximize.Command);
            Assert.Same(SystemCommands.CloseWindowCommand, close.Command);

            // The window is not maximized, so only Maximize is shown; Restore is its other state.
            var restore = WindowHelpers.ButtonNamed(rig.Window, "Restore");
            Assert.Same(SystemCommands.RestoreWindowCommand, restore.Command);
            Assert.False(restore.IsVisible);

            // The controls sit at the top right, in the full-height right column.
            var origin = close.TranslatePoint(new Point(close.ActualWidth, 0), rig.Window);
            var content = (FrameworkElement)System.Windows.Media.VisualTreeHelper.GetChild(rig.Window, 0);
            Assert.True(origin.X > content.ActualWidth - 4, $"The close button ends at x={origin.X}, the window is {content.ActualWidth} wide.");
            Assert.True(origin.Y < 4);
        });
    }

    [Fact]
    public void The_close_button_closes_the_window_and_Escape_does_nothing()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await LauncherRig.ShowAsync();
            var closed = false;
            rig.Window.Closed += (_, _) => closed = true;

            var search = WindowHelpers.Descendants<TextBox>(rig.Window).Single(static box => AutomationProperties.GetName(box) == "Search projects");
            Press(search, Key.Escape, Keyboard.KeyDownEvent);
            Press(search, Key.Escape, Keyboard.KeyUpEvent);
            await LauncherRig.SettleAsync(rig.Window);
            Assert.False(closed);
            Assert.True(rig.Window.IsVisible);

            WindowHelpers.Click(WindowHelpers.ButtonNamed(rig.Window, "Close"));
            await LauncherRig.SettleAsync(rig.Window);

            Assert.True(closed);
        });
    }

    [Fact]
    public void Every_interactive_element_has_an_automation_name_and_the_tab_order_follows_the_layout()
    {
        StaRunner.RunAsync(async () =>
        {
            var (rig, _, temp) = await ShowThreeCardsAsync();
            using (temp)
            using (rig)
            {
                var interactive = WindowHelpers.Descendants<Control>(rig.Window)
                    .Where(static control => control is Button or TextBox && !IsInsideTemplateOfFluentControl(control))
                    .ToList();

                // The search box, three cards with their Remove buttons, the Open button of the rail and the three window controls (plus the hidden Restore).
                Assert.True(interactive.Count == 1 + 3 + 3 + 1 + 4, $"Found: {string.Join(", ", interactive.Select(static c => c.GetType().Name + ':' + AutomationProperties.GetName(c) + ':' + c.Name))}");
                Assert.All(interactive, control => Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(control)), $"{control.GetType().Name} has no automation name."));

                // Tab stops, in the order of the visual tree (which is the logical order the Tab key follows): search, then the cards, then the rail.
                var tabStops = interactive.Where(static control => control.IsTabStop && control.IsVisible).Select(static control => AutomationProperties.GetName(control)).ToList();
                Assert.Equal(
                    ["Search projects", "Open " + _rustName, "Remove " + _rustName + " from the list", "Open Valheim", "Remove Valheim from the list", "Open Other", "Remove Other from the list", "Open a project or hook file"],
                    tabStops);
            }
        });
    }

    [Fact]
    public void The_launcher_uses_the_card_and_section_styles_and_keeps_its_functions()
    {
        StaRunner.RunAsync(async () =>
        {
            var (rig, _, temp) = await ShowThreeCardsAsync();
            using (temp)
            using (rig)
            {
                var card = rig.Window.FindResource("Style.Border.Card");
                foreach (var name in new[] { _rustName, "Valheim", "Other" })
                {
                    var button = CardButton(rig.Window, name);
                    var surface = Assert.IsType<Border>(button.Template.FindName("Root", button));
                    Assert.Same(card, surface.Style);
                    var tile = WindowHelpers.Descendants<Border>(button).First(static border => border.Child is TextBlock { Text.Length: 1 });
                    Assert.Equal((40d, 40d), (tile.ActualWidth, tile.ActualHeight));
                }

                TextBlock Block(string text) => WindowHelpers.Descendants<TextBlock>(rig.Window).Single(block => block.Text == text);
                Assert.Same(rig.Window.FindResource("Style.Text.Heading"), Block("Oxide Patcher").Style);
                Assert.Equal(22, Block("Oxide Patcher").FontSize);
                var start = Block("START");
                Assert.Same(rig.Window.FindResource("Style.Text.Section"), start.Style);

                // The column of the actions, on the panel colour, with where the cards' facts come from at its foot.
                var note = WindowHelpers.Descendants<TextBlock>(rig.Window).Single(static block => block.Text.StartsWith("Cards show", StringComparison.Ordinal));
                var column = Ancestors(start).OfType<Border>().First(border => border.Background == rig.Window.FindResource("Brush.Panel"));
                Assert.Contains(column, Ancestors(note));

                // Nothing for what is not built: no checks, filters, pins or downloads.
                Assert.Empty(WindowHelpers.Descendants<System.Windows.Controls.Primitives.ToggleButton>(rig.Window));
                Assert.Empty(WindowHelpers.Descendants<ComboBox>(rig.Window));
                var buttons = WindowHelpers.Descendants<Button>(rig.Window)
                    .Where(static button => !IsInsideTemplateOfFluentControl(button))
                    .Select(static button => AutomationProperties.GetName(button))
                    .Order(StringComparer.Ordinal);
                string[] expected =
                [
                    "Close", "Maximize", "Minimize", "Restore", "Open a project or hook file",
                    "Open " + _rustName, "Open Valheim", "Open Other",
                    "Remove " + _rustName + " from the list", "Remove Valheim from the list", "Remove Other from the list",
                ];
                Assert.Equal(expected.Order(StringComparer.Ordinal), buttons);
            }
        });
    }

    private static Rect BoundsIn(FrameworkElement element, Visual window) => element.TransformToAncestor(window).TransformBounds(new Rect(element.RenderSize));

    private static TextBox SearchBox(Window window) => WindowHelpers.Descendants<TextBox>(window).Single(static box => AutomationProperties.GetName(box) == "Search projects");

    // The buttons that are the cards, in the order of the list: the whole surface of each.
    private static List<Button> CardSurfaces(Window window) =>
        [.. WindowHelpers.Descendants<ProjectCardView>(window).Select(static card => WindowHelpers.Descendants<Button>(card).First())];

    [Theory]
    [InlineData(1100, 3)]
    [InlineData(760, 3)]
    [InlineData(1100, 30)]
    public void The_cards_are_one_to_a_row_on_the_edges_of_the_search_box(double width, int count)
    {
        StaRunner.RunAsync(async () =>
        {
            using var temp = new TempDirectory();
            using var rig = await LauncherRig.ShowAsync([.. Enumerable.Range(0, count).Select(i => LauncherRig.Recent(temp.Combine($"p{i}", "game.opproj"), $"Project {i}", i + 1, 12))]);
            rig.Window.Width = width;
            await LauncherRig.SettleAsync(rig.Window);

            var search = BoundsIn(SearchBox(rig.Window), rig.Window);
            var cards = CardSurfaces(rig.Window).Select(card => BoundsIn(card, rig.Window)).ToList();
            Assert.Equal(count, cards.Count);
            Assert.All(cards, card =>
            {
                Assert.Equal(search.Left, card.Left, 0.5);
                Assert.Equal(search.Right, card.Right, 0.5);
            });
            Assert.All(cards.Zip(cards.Skip(1)), static pair => Assert.True(pair.Second.Top >= pair.First.Bottom, $"{pair.First} and {pair.Second} share a row."));

            // The scroll bar of a long list stands beside the cards, not over them.
            var bar = WindowHelpers.Descendants<ScrollBar>(rig.Window).SingleOrDefault(static bar => bar.Orientation == Orientation.Vertical && bar.IsVisible);
            Assert.Equal(count > 3, bar is not null);
            if (bar is not null)
            {
                Assert.True(BoundsIn(bar, rig.Window).Left >= search.Right - 0.5, $"The bar is at {BoundsIn(bar, rig.Window)}, the cards end at {search.Right}.");
            }
        });
    }

    [Theory]
    [InlineData(1100)]
    [InlineData(760)]
    public void A_card_is_low_with_its_facts_beside_it_and_Remove_at_the_right(double width)
    {
        StaRunner.RunAsync(async () =>
        {
            var (rig, rustPath, temp) = await ShowThreeCardsAsync();
            using (temp)
            using (rig)
            {
                rig.Window.Width = width;
                await LauncherRig.SettleAsync(rig.Window);
                var surfaces = CardSurfaces(rig.Window);
                var heights = surfaces.Select(static card => card.ActualHeight).ToList();

                // Rust, Valheim (with the warning) and Other (no hook count): no taller than the avatar and its room; the warning one a line more, two in the narrowest window.
                Assert.InRange(heights[0], 56, 66);
                Assert.Equal(heights[0], heights[2], 0.5);
                Assert.InRange(heights[1], heights[0] + 10, heights[0] + (width > 1000 ? 24 : 40));

                foreach (var view in WindowHelpers.Descendants<ProjectCardView>(rig.Window))
                {
                    var card = BoundsIn(WindowHelpers.Descendants<Button>(view).First(), rig.Window);
                    var remove = BoundsIn(WindowHelpers.Descendants<Button>(view).Last(), rig.Window);
                    Assert.InRange(card.Right - remove.Right, 6, 16);
                    Assert.Equal((card.Top + card.Bottom) / 2, (remove.Top + remove.Bottom) / 2, 1.0);

                    // Nothing on the card runs under Remove or out of the card.
                    foreach (var block in WindowHelpers.Descendants<TextBlock>(view).Where(static block => block.IsVisible && block.Text.Length > 0 && block.Text != "Remove"))
                    {
                        var bounds = BoundsIn(block, rig.Window);
                        Assert.True(bounds.Right <= remove.Left + 0.5 || bounds.Left >= remove.Right, $"\"{block.Text}\" at {bounds} runs under Remove at {remove}.");
                        Assert.True(bounds.Top >= card.Top && bounds.Bottom <= card.Bottom, $"\"{block.Text}\" at {bounds} is outside the card {card}.");
                    }
                }

                // The avatar, then the name over the path.
                var rust = WindowHelpers.Descendants<ProjectCardView>(rig.Window).First();
                TextBlock On(string text) => WindowHelpers.Descendants<TextBlock>(rust).Single(block => block.Text == text);
                var name = BoundsIn(On(_rustName), rig.Window);
                var path = BoundsIn(On(rustPath), rig.Window);
                Assert.True(path.Top >= name.Bottom - 0.5);
                Assert.Equal(name.Left, path.Left, 0.5);
                Assert.True(On(_rustName).ActualWidth >= 60, $"The name has {On(_rustName).ActualWidth}.");
                Assert.True(On("867 hooks").IsVisible);
                Assert.True(On("opened 3 hours ago").IsVisible);
                Assert.True(path.Width >= 130, $"The path has {path.Width}.");
            }
        });
    }

    [Fact]
    public void The_footnote_icon_is_centred_on_the_first_line_of_its_text()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await LauncherRig.ShowAsync();

            var icon = WindowHelpers.Descendants<TextBlock>(rig.Window).Single(static block => block.Text == "\uE946");
            var note = WindowHelpers.Descendants<TextBlock>(rig.Window).Single(static block => block.Text.StartsWith("Cards show", StringComparison.Ordinal));
            var line = note.ContentStart.GetCharacterRect(System.Windows.Documents.LogicalDirection.Forward);
            var lineCentre = note.TranslatePoint(new Point(0, line.Top + (line.Height / 2)), rig.Window).Y;
            var iconCentre = icon.TranslatePoint(new Point(0, icon.ActualHeight / 2), rig.Window).Y;

            Assert.True(note.ActualHeight > line.Height * 1.5, "The note has more than one line.");
            Assert.Equal(lineCentre, iconCentre, 0.5);
        });
    }

    [Fact]
    public void Maximized_nothing_is_cut_off_and_nothing_lies_over_the_taskbar()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await LauncherRig.ShowAsync();

            // On the primary screen: its work area is the one WPF tells.
            rig.Window.Left = 40;
            rig.Window.Top = 40;
            await LauncherRig.SettleAsync(rig.Window);
            rig.Window.WindowState = WindowState.Maximized;
            await LauncherRig.SettleAsync(rig.Window);

            var toDip = PresentationSource.FromVisual(rig.Window)!.CompositionTarget.TransformFromDevice;
            var area = SystemParameters.WorkArea;
            var body = (FrameworkElement)rig.Window.FindName("LauncherBody");
            var topLeft = toDip.Transform(body.PointToScreen(new Point(0, 0)));
            var bottomRight = toDip.Transform(body.PointToScreen(new Point(body.ActualWidth, body.ActualHeight)));

            Assert.True(
                topLeft.X >= area.Left - 0.5 && topLeft.Y >= area.Top - 0.5 && bottomRight.X <= area.Right + 0.5 && bottomRight.Y <= area.Bottom + 0.5,
                $"The content is at {topLeft} to {bottomRight}; the work area is {area}.");
            Assert.InRange(body.ActualWidth, area.Width - 2, area.Width + 0.5);
            rig.Window.WindowState = WindowState.Normal;
        });
    }

    private static IEnumerable<DependencyObject> Ancestors(DependencyObject element)
    {
        for (var parent = System.Windows.Media.VisualTreeHelper.GetParent(element); parent is not null; parent = System.Windows.Media.VisualTreeHelper.GetParent(parent))
        {
            yield return parent;
        }
    }

    // The parts inside the template of a Fluent control (the scroll bar's buttons, the search box's clear button) are the framework's, not the launcher's.
    private static bool IsInsideTemplateOfFluentControl(DependencyObject element)
    {
        for (var parent = System.Windows.Media.VisualTreeHelper.GetParent(element); parent is not null; parent = System.Windows.Media.VisualTreeHelper.GetParent(parent))
        {
            if (parent is System.Windows.Controls.Primitives.ScrollBar or TextBox)
            {
                return true;
            }
        }

        return false;
    }
}
