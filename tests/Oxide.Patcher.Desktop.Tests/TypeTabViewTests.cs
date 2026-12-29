using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.Decompile.Browsing.Models;
using Oxide.Patcher.Desktop.Tests.Support;
using Oxide.Patcher.Desktop.Views.Code;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The tab of a type: its declaration and its members.
/// </summary>
public class TypeTabViewTests
{
    private static async Task<TypeTabView> OpenAsync(CodePageRig rig, string type = CodePageRig.Player)
    {
        await rig.ShowCodeAsync();
        rig.Editor.ViewModel.OpenTypeCommand.Execute((EditorProjects.Main, type));
        var info = (TypeInfoViewModel)rig.Editor.ViewModel.SelectedTab!.Content!;
        await StaRunner.WaitUntilAsync(() => !info.IsLoading && (info.Declaration.Length > 0 || info.Message is not null));
        await rig.Editor.SettleAsync();

        return WindowHelpers.Descendants<TypeTabView>(rig.Editor.Window).Single();
    }

    private static ListView ListOf(TypeTabView view, string name) =>
        WindowHelpers.Descendants<ListView>(view).Single(list => AutomationProperties.GetName(list) == name);

    private static void DoubleClick(ListView list, int index)
    {
        var row = (ListViewItem)list.ItemContainerGenerator.ContainerFromIndex(index);
        MouseInput.DoubleClick(WindowHelpers.Descendants<TextBlock>(row).Last());
    }

    [Fact]
    public void The_declaration_and_the_members_are_listed_and_a_double_click_opens_one()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync(browser =>
            {
                browser.Members[(EditorProjects.Main, CodePageRig.Player)].Add(FakeCodeBrowser.Member(MemberKind.NestedType, "State"));
                browser.Types[(EditorProjects.Main, "Game")].Add(FakeCodeBrowser.Summary(EditorProjects.Main, CodePageRig.Player + "/State", "State", "Game"));
                browser.Members[(EditorProjects.Main, CodePageRig.Player + "/State")] = [];
            });
            var view = await OpenAsync(rig);

            var declaration = WindowHelpers.Descendants<TextBlock>(view).Single(static block => block.Text == "public class BasePlayer");
            Assert.StartsWith("Consolas", declaration.FontFamily.Source, StringComparison.Ordinal);
            var texts = WindowHelpers.VisibleTexts(view).ToList();
            Assert.Contains("Methods", texts);
            Assert.Contains("Fields", texts);
            Assert.Contains("public Field health", texts);
            Assert.Equal(["Methods", "Fields", "Nested types"], WindowHelpers.Descendants<ListView>(view).Select(static list => AutomationProperties.GetName(list)));

            // A field has nothing to open; a method and a nested type have.
            var tabs = rig.Editor.ViewModel.Tabs.Count;
            DoubleClick(ListOf(view, "Fields"), 0);
            Assert.Equal(tabs, rig.Editor.ViewModel.Tabs.Count);
            DoubleClick(ListOf(view, "Methods"), 0);
            Assert.Equal("BasePlayer.Heal", rig.Editor.ViewModel.SelectedTab!.Title);

            rig.Editor.ViewModel.SelectedTab = rig.Editor.ViewModel.Tabs[0];
            await rig.Editor.SettleAsync();
            view = WindowHelpers.Descendants<TypeTabView>(rig.Editor.Window).Single();
            DoubleClick(ListOf(view, "Nested types"), 0);
            Assert.Equal(TabKind.Type, rig.Editor.ViewModel.SelectedTab!.Id.Kind);
            Assert.Equal("BasePlayer.State", rig.Editor.ViewModel.SelectedTab.Title);
        });
    }

    [Fact]
    public void Enter_and_F12_open_the_selected_member()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync();
            var view = await OpenAsync(rig);

            foreach (var key in new[] { Key.Enter, Key.F12 })
            {
                rig.Editor.ViewModel.SelectedTab = rig.Editor.ViewModel.Tabs[0];
                await rig.Editor.SettleAsync();
                view = WindowHelpers.Descendants<TypeTabView>(rig.Editor.Window).Single();
                var list = ListOf(view, "Methods");
                list.SelectedIndex = 0;
                var row = (ListViewItem)list.ItemContainerGenerator.ContainerFromIndex(0);
                Assert.True(row.Focus());
                Assert.True(KeyInput.Press(row, key));
                Assert.Equal(TabKind.Method, rig.Editor.ViewModel.SelectedTab!.Id.Kind);
            }
        });
    }

    [Fact]
    public void A_long_member_list_is_virtualised_and_the_wheel_goes_on_to_the_page_at_its_end()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync(browser =>
            {
                var members = browser.Members[(EditorProjects.Main, CodePageRig.Player)];
                for (var i = 0; i < 500; i++)
                {
                    members.Add(FakeCodeBrowser.Member(MemberKind.Field, "field" + i.ToString("D3", System.Globalization.CultureInfo.InvariantCulture)));
                }

                for (var i = 0; i < 40; i++)
                {
                    members.Add(FakeCodeBrowser.Member(MemberKind.Event, "event" + i.ToString("D2", System.Globalization.CultureInfo.InvariantCulture)));
                }
            });
            var view = await OpenAsync(rig);
            var fields = ListOf(view, "Fields");
            Assert.InRange(WindowHelpers.Descendants<ListViewItem>(fields).Count(), 3, 100);

            var page = WindowHelpers.Descendants<ScrollViewer>(view).First(static scroller => scroller.Name == "Page");
            Assert.True(page.ScrollableHeight > 0);
            var inner = WindowHelpers.Descendants<ScrollViewer>(fields).First();
            void Wheel(UIElement target, int delta) =>
                target.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta) { RoutedEvent = UIElement.PreviewMouseWheelEvent });

            // In the middle of the list the wheel is the list's: the page stays.
            var first = WindowHelpers.Descendants<ListViewItem>(fields).First();
            inner.ScrollToVerticalOffset(5);
            await rig.Editor.SettleAsync();
            Wheel(first, -120);
            await rig.Editor.SettleAsync();
            Assert.Equal(0, page.VerticalOffset);

            // At its top, turning up goes to the page; at its bottom, turning down does.
            inner.ScrollToEnd();
            await rig.Editor.SettleAsync();
            Wheel(WindowHelpers.Descendants<ListViewItem>(fields).Last(), -120);
            await rig.Editor.SettleAsync();
            Assert.True(page.VerticalOffset > 0);
            var down = page.VerticalOffset;
            inner.ScrollToHome();
            await rig.Editor.SettleAsync();
            Wheel(WindowHelpers.Descendants<ListViewItem>(fields).First(), 120);
            await rig.Editor.SettleAsync();
            Assert.True(page.VerticalOffset < down);
        });
    }

    [Fact]
    public void A_type_that_is_not_there_says_so()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await CodePageRig.CreateAsync();
            var view = await OpenAsync(rig, "Game.Gone");

            Assert.Contains(((TypeInfoViewModel)view.DataContext).Message!, WindowHelpers.VisibleTexts(view));
        });
    }
}
