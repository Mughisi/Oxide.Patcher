using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.Desktop.Controls;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Desktop.Views.Review;
using Oxide.Patcher.Verification.Models;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The tab of the review after a game update, its banner and what it shows in each state.
/// </summary>
public class UpdateReviewViewTests
{
    private const string _hurt = "OnPlayerHurt";
    private const string _spawned = "OnEntitySpawned";

    // An editor whose first check found the two hooks moved, with the tab of the review in front.
    private static async Task<EditorRig> ShowReviewAsync(FoundHooksCheck? checks = null)
    {
        var rig = await EditorRig.ShowAsync(checks: checks ?? new FoundHooksCheck(_hurt, _spawned), reviewCode: new FixedReviewCode());
        rig.Window.Width = 1280;
        rig.Window.Height = 800;
        await rig.ViewModel.StartupCheck;
        rig.ViewModel.OpenUpdateReviewCommand.Execute(null);
        await rig.SettleAsync();

        return rig;
    }

    private static List<string> RowNames(ListBox list) =>
        [.. Enumerable.Range(0, list.Items.Count).Select(i => AutomationProperties.GetName((ListBoxItem)list.ItemContainerGenerator.ContainerFromIndex(i)))];

    [Fact]
    public void The_review_lists_the_hooks_and_shows_the_selected_one()
    {
        StaRunner.RunAsync(async () =>
        {
            using var errors = new BindingErrorListener();
            using var rig = await ShowReviewAsync();
            var list = rig.Find<ListBox>("Hooks to review");

            Assert.Equal([$"{_hurt}, Moved, 95%", $"{_spawned}, Moved, 95%"], RowNames(list));
            Assert.Same(rig.ViewModel.Review.SelectedRow, list.SelectedItem);
            Assert.Equal(0.95, rig.Find<ProgressBar>("Match confidence").Value);
            Assert.True(rig.Find<Button>("Accept new position").IsVisible);
            Assert.True(rig.Find<Button>("Accept new position").IsEnabled);
            Assert.False(rig.Find<Button>("Re-target hook").IsVisible);
            Assert.True(rig.Find<Button>("Accept all at 90% or more (2)").IsEnabled);
            var view = Assert.Single(WindowHelpers.Descendants<UpdateReviewView>(rig.Window));
            Assert.Contains("Accept all at 90% or more (2)", WindowHelpers.VisibleTexts(view));
            Assert.Contains("The code around the hook moved.", WindowHelpers.VisibleTexts(view));

            await StaRunner.WaitUntilAsync(() => rig.ViewModel.Review.Code is not null);
            await rig.SettleAsync();
            var code = rig.Find<CodeView>("Code of the old and the new build");
            Assert.True(code.IsVisible);
            Assert.Equal(4, code.Lines!.Count);
            Assert.Equal(2, code.InjectionLine);

            list.SelectedIndex = 1;
            await rig.SettleAsync();

            Assert.Equal(_spawned, rig.ViewModel.Review.SelectedRow!.Name);
            Assert.Equal(_spawned, ((TextBlock)view.FindName("DetailName")).Text);
            Assert.Empty(errors.Errors);
        });
    }

    [Fact]
    public void Accept_removes_the_row_and_selects_the_next()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await ShowReviewAsync();
            var list = rig.Find<ListBox>("Hooks to review");

            WindowHelpers.Click(rig.Find<Button>("Accept new position"));
            await StaRunner.WaitUntilAsync(() => list.Items.Count == 1);
            await rig.SettleAsync();

            Assert.Equal(_spawned, rig.ViewModel.Review.SelectedRow!.Name);
            Assert.Same(rig.ViewModel.Review.SelectedRow, list.SelectedItem);
            Assert.Equal([$"{_spawned}, Moved, 95%"], RowNames(list));
            var accepted = rig.Session.Project.Layers[0].Manifests[0].Hooks.Single(static hook => hook.Name == _hurt);
            Assert.Equal(FoundHooksCheck.Hash, accepted.MsilHash);
        });
    }

    [Fact]
    public void The_list_stays_while_a_decision_is_checked_and_the_focus_comes_back()
    {
        StaRunner.RunAsync(async () =>
        {
            var checks = new FoundHooksCheck(_hurt, _spawned);
            using var rig = await ShowReviewAsync(checks);
            var list = rig.Find<ListBox>("Hooks to review");
            var view = Assert.Single(WindowHelpers.Descendants<UpdateReviewView>(rig.Window));
            var accept = rig.Find<Button>("Accept new position");
            Assert.True(accept.Focus());
            checks.Gate = new TaskCompletionSource();

            WindowHelpers.Click(accept);
            await StaRunner.WaitUntilAsync(() => rig.ViewModel.Review.State == ReviewState.Checking);
            await rig.SettleAsync();

            Assert.True(list.IsVisible);
            Assert.Equal(2, list.Items.Count);
            Assert.False(accept.IsEnabled);

            checks.Gate.SetResult();
            await StaRunner.WaitUntilAsync(() => list.Items.Count == 1);
            await rig.SettleAsync();

            Assert.True(view.IsKeyboardFocusWithin);
        });
    }

    [Fact]
    public void A_narrow_and_low_window_keeps_the_decisions_and_the_code_within_reach()
    {
        StaRunner.RunAsync(async () =>
        {
            var checks = new FoundHooksCheck(_hurt, _spawned)
            {
                OtherItems = [new FlaggedItem(FlaggedItemKinds.Modifier, "BasePlayer::health", EditorProjects.Main, FlagKind.MethodRemoved, "The field is gone.")],
            };
            using var rig = await ShowReviewAsync(checks);
            rig.Window.Width = rig.Window.MinWidth;
            rig.Window.Height = rig.Window.MinHeight;
            await StaRunner.WaitUntilAsync(() => rig.ViewModel.Review.Code is not null);
            await rig.SettleAsync();
            var view = Assert.Single(WindowHelpers.Descendants<UpdateReviewView>(rig.Window));
            var page = (ScrollViewer)view.FindName("PageScroll");

            var code = rig.Find<CodeView>("Code of the old and the new build");
            Assert.True(code.ActualHeight >= 200 && code.ActualWidth >= 200, $"The code is {code.ActualWidth} by {code.ActualHeight}.");
            Assert.True(rig.Find<ListBox>("Hooks to review").ActualHeight >= 100);
            foreach (var name in new[] { "Accept new position", "Keep current position", "Open in editor", "Skip for now" })
            {
                var button = rig.Find<Button>(name);
                button.BringIntoView();
                await rig.SettleAsync();

                var at = button.TransformToAncestor(page).TransformBounds(new Rect(button.RenderSize));
                Assert.True(at.Height > 20 && at.Top >= -0.5 && at.Bottom <= page.ViewportHeight + 0.5, $"{name} is at {at} in a page {page.ViewportHeight} high.");
            }
        });
    }

    [Fact]
    public void The_banner_opens_the_review()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(checks: new FoundHooksCheck(_hurt));
            await rig.ViewModel.StartupCheck;
            await rig.SettleAsync();
            var button = rig.Find<Button>("Review game update");

            Assert.True(button.IsVisible);
            Assert.Contains("1 hook no longer matches the new game files.", WindowHelpers.VisibleTexts(rig.Window));

            WindowHelpers.Click(button);
            await rig.SettleAsync();

            Assert.Equal(TabId.UpdateReview, rig.ViewModel.SelectedTab!.Id);
            Assert.False(button.IsVisible);
            Assert.True(Assert.Single(WindowHelpers.Descendants<UpdateReviewView>(rig.Window)).IsVisible);
        });
    }

    [Fact]
    public void Stale_files_show_only_the_prepare_step()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync(checks: new FakeUpdateCheck(EditorProjects.Main));
            await rig.ViewModel.StartupCheck;
            rig.ViewModel.OpenUpdateReviewCommand.Execute(null);
            await rig.SettleAsync();

            Assert.True(rig.Find<Button>("Prepare the new build").IsVisible);
            Assert.True(rig.Find<Button>("Prepare the new build").IsEnabled);
            Assert.False(rig.Find<ListBox>("Hooks to review").IsVisible);
            Assert.False(rig.Find<Button>("Accept all at 90% or more (0)").IsVisible);
            Assert.False(rig.Find<Button>("Patch the game").IsVisible);
            var view = Assert.Single(WindowHelpers.Descendants<UpdateReviewView>(rig.Window));
            Assert.DoesNotContain("Modifiers and fields that no longer match", WindowHelpers.VisibleTexts(view));
        });
    }

    [Fact]
    public void Every_control_has_an_automation_name()
    {
        StaRunner.RunAsync(async () =>
        {
            var checks = new FoundHooksCheck(_hurt, _spawned)
            {
                OtherItems = [new FlaggedItem(FlaggedItemKinds.Modifier, "BasePlayer::health", EditorProjects.Main, FlagKind.MethodRemoved, "The field is gone.")],
            };
            using var rig = await ShowReviewAsync(checks);
            var view = Assert.Single(WindowHelpers.Descendants<UpdateReviewView>(rig.Window));

            var interactive = WindowHelpers.Descendants<Control>(view)
                .Where(static control => control is Button or TextBox or ToggleButton or ComboBox or ListBox or ListBoxItem or MenuItem or ProgressBar && !IsPartOfFluentTemplate(control))
                .ToList();

            var names = interactive.Select(static control => AutomationProperties.GetName(control)).ToList();
            foreach (var expected in new[]
            {
                "Cancel the check or the preparation", "Check now", "Accept all at 90% or more (2)", "Game update check progress", "Prepare the new build", "Patch the game", "Hooks to review",
                "Proposed positions", "Instruction 4, 95%", "Candidates in the new build", "Match confidence", "Accept new position", "Re-target hook", "Keep current position", "Open in editor",
                "Skip for now",
            })
            {
                Assert.Contains(expected, names);
            }

            Assert.All(interactive, control => Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetName(control)), $"{control.GetType().Name} {control.Name} has no automation name."));
        });
    }

    // The parts inside the template of a Fluent control, such as the buttons of a scroll bar, are the framework's.
    private static bool IsPartOfFluentTemplate(DependencyObject element)
    {
        for (var parent = VisualTreeHelper.GetParent(element); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is ScrollBar or TextBoxBase or ComboBox or DatePicker)
            {
                return true;
            }
        }

        return false;
    }
}
