using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// A click with the middle button on a tab header closes the tab, like its close button.
/// </summary>
public class TabMiddleClickTests
{
    private const string _simple = "OnPlayerHurt";
    private const string _modify = "OnPlayerInit";

    // Finalised before the thread of the test ends: what is left to be finalised after that can end the process.
    private static void Run(Func<Task> body) => StaRunner.RunAsync(async () =>
    {
        await body();
        GC.Collect();
        GC.WaitForPendingFinalizers();
    });

    private static async Task<EditorRig> ShowTwoTabsAsync()
    {
        var rig = await EditorRig.ShowAsync();
        rig.Window.Width = 1280;
        rig.Window.Height = 800;
        foreach (var name in new[] { _simple, _modify })
        {
            rig.ViewModel.OpenHookCommand.Execute(rig.ViewModel.HookList.Items.Single(row => row.Name == name).Id);
            await rig.SettleAsync();
        }

        return rig;
    }

    private static ListBoxItem TabOf(EditorRig rig, string name) =>
        (ListBoxItem)rig.Find<ListBox>("Open tabs").ItemContainerGenerator.ContainerFromItem(rig.ViewModel.Tabs.Single(tab => tab.Title == name));

    private static TextBlock TitleOf(EditorRig rig, string name) => WindowHelpers.Descendants<TextBlock>(TabOf(rig, name)).First(block => block.Text == name);

    private static string[] Open(EditorRig rig) => [.. rig.ViewModel.Tabs.Select(static tab => tab.Title)];

    // The events of a click, in the order the input system raises them; the pointer of the machine stays where it is.
    private static void Raise(UIElement over, bool down, MouseButton button = MouseButton.Middle) => KeyInput.WithNothingHeld(() =>
    {
        foreach (var routed in down ? new[] { Mouse.PreviewMouseDownEvent, Mouse.MouseDownEvent } : [Mouse.PreviewMouseUpEvent, Mouse.MouseUpEvent])
        {
            over.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, button) { RoutedEvent = routed });
        }
    });

    private static void MiddleClick(UIElement over)
    {
        Raise(over, down: true);
        Raise(over, down: false);
    }

    [Fact]
    public void A_middle_click_closes_a_tab_behind_without_coming_to_it()
    {
        Run(async () =>
        {
            using var rig = await ShowTwoTabsAsync();
            var front = rig.ViewModel.SelectedTab!;
            var selections = new List<string?>();
            void Told(object? sender, PropertyChangedEventArgs e)
            {
                if (e.PropertyName == nameof(EditorViewModel.SelectedTab))
                {
                    selections.Add(rig.ViewModel.SelectedTab?.Title);
                }
            }

            rig.ViewModel.PropertyChanged += Told;

            MiddleClick(TitleOf(rig, _simple));
            await rig.SettleAsync();

            Assert.Equal([_modify], Open(rig));
            Assert.Same(front, rig.ViewModel.SelectedTab);
            Assert.Empty(selections);
        });
    }

    [Fact]
    public void A_middle_click_closes_the_tab_in_front()
    {
        Run(async () =>
        {
            using var rig = await ShowTwoTabsAsync();

            MiddleClick(TitleOf(rig, _modify));
            await rig.SettleAsync();

            Assert.Equal([_simple], Open(rig));
        });
    }

    [Fact]
    public void Another_button_a_release_elsewhere_and_a_tab_without_a_close_button_close_nothing()
    {
        Run(async () =>
        {
            using var rig = await ShowTwoTabsAsync();

            Raise(TitleOf(rig, _simple), down: true, MouseButton.XButton1);
            Raise(TitleOf(rig, _simple), down: false, MouseButton.XButton1);
            Raise(TitleOf(rig, _simple), down: true);
            Raise(TitleOf(rig, _modify), down: false);
            Raise(TitleOf(rig, _modify), down: false);
            var close = WindowHelpers.Descendants<Button>(TabOf(rig, _simple)).Single();
            close.Visibility = Visibility.Collapsed;
            MiddleClick(TitleOf(rig, _simple));
            await rig.SettleAsync();

            Assert.Equal([_simple, _modify], Open(rig));
        });
    }

    [Fact]
    public void A_press_that_left_the_strip_closes_nothing_later()
    {
        Run(async () =>
        {
            using var rig = await ShowTwoTabsAsync();
            var strip = rig.Find<ListBox>("Open tabs");

            // Pressed on the tab, taken out of the strip and let go; a later press elsewhere is let go over the tab.
            Raise(TitleOf(rig, _simple), down: true);
            KeyInput.WithNothingHeld(() => strip.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount) { RoutedEvent = Mouse.MouseLeaveEvent }));
            Raise(TitleOf(rig, _simple), down: false);
            await rig.SettleAsync();

            Assert.Equal([_simple, _modify], Open(rig));
        });
    }

    [Fact]
    public void A_middle_click_asks_about_text_that_cannot_be_applied_like_the_close_button()
    {
        Run(async () =>
        {
            using var rig = await ShowTwoTabsAsync();
            MiddleClick(TitleOf(rig, _modify));
            await rig.SettleAsync();
            var editor = Assert.IsType<SimpleHookEditorViewModel>(rig.ViewModel.SelectedTab!.Content);
            editor.ArgumentBehavior = ArgumentBehavior.UseArgumentString;
            await rig.SettleAsync();
            var box = rig.Find<TextBox>("Argument string");
            Assert.True(box.Focus());
            box.SelectAll();
            TextInput.Type(box, "banana");
            await rig.SettleAsync();

            rig.Dialogs.ConfirmAnswer = false;
            MiddleClick(TitleOf(rig, _simple));
            await rig.SettleAsync();
            Assert.Equal([_simple], Open(rig));
            Assert.Equal("banana", editor.ArgumentString);

            rig.Dialogs.ConfirmAnswer = true;
            MiddleClick(TitleOf(rig, _simple));
            await rig.SettleAsync();
            Assert.Empty(Open(rig));
        });
    }
}
