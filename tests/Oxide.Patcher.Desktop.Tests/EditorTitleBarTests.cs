using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.Desktop.Tests.Support;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests;

/// <summary>
/// The title bar the editor window draws itself: what is on it, what its buttons ask of Windows, and that nothing is lost when the window is maximised.
/// </summary>
public class EditorTitleBarTests
{
    private static Button Caption(EditorRig rig, string name) => WindowHelpers.ButtonNamed(rig.Window, name);

    private static Rect InWindow(EditorRig rig, FrameworkElement element) => element.TransformToAncestor(rig.Window).TransformBounds(new Rect(element.RenderSize));

    [Fact]
    public void The_window_draws_its_own_title_bar_and_Windows_still_handles_the_window()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();

            var chrome = WindowChrome.GetWindowChrome(rig.Window);
            Assert.NotNull(chrome);
            Assert.Equal(34, chrome.CaptionHeight);
            Assert.True(chrome.ResizeBorderThickness.Left > 0);
            Assert.Equal(0, chrome.GlassFrameThickness.Top);
            Assert.False(chrome.UseAeroCaptionButtons);

            // The frame's own behaviour (snapping, Alt+Space) stays because the window is still an ordinary one that can be sized.
            Assert.Equal(WindowStyle.SingleBorderWindow, rig.Window.WindowStyle);
            Assert.Equal(ResizeMode.CanResize, rig.Window.ResizeMode);

            var title = rig.Find<TextBlock>("Window title");
            Assert.Equal("Rust (Oxide) — Oxide Patcher", title.Text);
            Assert.Equal(((SolidColorBrush)rig.Window.FindResource("Brush.TextMuted")).Color, ((SolidColorBrush)title.Foreground).Color);
            Assert.Equal(12, title.FontSize);

            var icon = Caption(rig, "System menu");
            var minimize = Caption(rig, "Minimize");
            var maximize = Caption(rig, "Maximize");
            var close = Caption(rig, "Close");
            Assert.All([icon, minimize, maximize, close], static button =>
            {
                Assert.True(WindowChrome.GetIsHitTestVisibleInChrome(button));
                Assert.True(button.IsVisible);
            });
            Assert.All([minimize, maximize, close], static button => Assert.True(button is { Focusable: true, IsTabStop: true }));
            Assert.False(Caption(rig, "Restore").IsVisible);

            // Icon at the left, the title between, the three at the right, in that order, and the shell under the bar.
            Assert.True(InWindow(rig, icon).Left < 12);
            Assert.True(InWindow(rig, icon).Right < InWindow(rig, title).Left);
            Assert.True(InWindow(rig, title).Right < InWindow(rig, minimize).Left);
            Assert.True(InWindow(rig, minimize).Right <= InWindow(rig, maximize).Left + 0.5);
            Assert.True(InWindow(rig, maximize).Right <= InWindow(rig, close).Left + 0.5);
            var content = (FrameworkElement)VisualTreeHelper.GetChild(rig.Window, 0);
            Assert.InRange(content.ActualWidth - InWindow(rig, close).Right, 0, 2);
            Assert.True(InWindow(rig, close).Top <= 2);
            var body = (FrameworkElement)rig.Window.FindName("EditorBody");
            Assert.True(InWindow(rig, body).Top >= InWindow(rig, close).Bottom - 0.5);
            Assert.InRange(InWindow(rig, body).Bottom, content.ActualHeight - 2, content.ActualHeight + 0.5);
        });
    }

    [Fact]
    public void The_title_follows_the_name_of_the_project_without_the_star()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();

            Assert.True(rig.ViewModel.ApplyEdit("Rename", static project => project with { Name = "Edited" }));
            await rig.SettleAsync();

            Assert.Equal("Edited — Oxide Patcher", rig.Find<TextBlock>("Window title").Text);
            Assert.Equal("Edited*", rig.Window.Title);
        });
    }

    [Fact]
    public void Tab_reaches_the_three_buttons_and_they_minimize_maximize_and_restore()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var minimize = Caption(rig, "Minimize");
            var maximize = Caption(rig, "Maximize");
            var close = Caption(rig, "Close");

            Assert.True(minimize.Focus());
            Assert.True(minimize.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
            Assert.Same(maximize, Keyboard.FocusedElement);
            Assert.True(maximize.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
            Assert.Same(close, Keyboard.FocusedElement);

            WindowHelpers.Click(maximize);
            await StaRunner.WaitUntilAsync(() => rig.Window.WindowState == WindowState.Maximized);
            await rig.SettleAsync();
            Assert.False(maximize.IsVisible);
            var restore = Caption(rig, "Restore");
            Assert.True(restore.IsVisible);

            WindowHelpers.Click(restore);
            await StaRunner.WaitUntilAsync(() => rig.Window.WindowState == WindowState.Normal);

            WindowHelpers.Click(minimize);
            await StaRunner.WaitUntilAsync(() => rig.Window.WindowState == WindowState.Minimized);
            rig.Window.WindowState = WindowState.Normal;
        });
    }

    [Fact]
    public void Maximized_nothing_is_cut_off_and_nothing_lies_over_the_taskbar()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();

            // On the primary screen: its work area is the one WPF tells.
            rig.Window.Left = 40;
            rig.Window.Top = 40;
            await rig.SettleAsync();
            rig.Window.WindowState = WindowState.Maximized;
            await rig.SettleAsync();

            var toDip = PresentationSource.FromVisual(rig.Window)!.CompositionTarget.TransformFromDevice;
            var area = SystemParameters.WorkArea;
            foreach (var part in new[] { (FrameworkElement)rig.Window.FindName("TitleBar"), (FrameworkElement)rig.Window.FindName("EditorBody") })
            {
                var topLeft = toDip.Transform(part.PointToScreen(new Point(0, 0)));
                var bottomRight = toDip.Transform(part.PointToScreen(new Point(part.ActualWidth, part.ActualHeight)));
                Assert.True(
                    topLeft.X >= area.Left - 0.5 && topLeft.Y >= area.Top - 0.5 && bottomRight.X <= area.Right + 0.5 && bottomRight.Y <= area.Bottom + 0.5,
                    $"{part.Name} is at {topLeft} to {bottomRight}; the work area is {area}.");
            }

            // And it fills the work area: the room for the overhang is not more than the overhang.
            var bar = (FrameworkElement)rig.Window.FindName("TitleBar");
            Assert.InRange(bar.ActualWidth, area.Width - 2, area.Width + 0.5);
        });
    }

    [Fact]
    public void A_click_on_the_icon_opens_the_system_menu_below_the_bar()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            var asked = new List<Point>();
            rig.Window.ShowSystemMenu = asked.Add;

            WindowHelpers.Click(Caption(rig, "System menu"));
            await rig.SettleAsync();

            var toDip = PresentationSource.FromVisual(rig.Window)!.CompositionTarget.TransformFromDevice;
            var bar = (FrameworkElement)rig.Window.FindName("TitleBar");
            Assert.Equal(toDip.Transform(bar.PointToScreen(new Point(0, bar.ActualHeight))), Assert.Single(asked));
        });
    }

    [Fact]
    public void The_close_button_closes_as_any_close_does_and_asks_about_unsaved_changes()
    {
        StaRunner.RunAsync(async () =>
        {
            using var rig = await EditorRig.ShowAsync();
            Assert.True(rig.ViewModel.ApplyEdit("Rename", static project => project with { Name = "Edited" }));
            rig.Dialogs.SaveAnswer = SaveChoice.Cancel;

            WindowHelpers.Click(Caption(rig, "Close"));
            await StaRunner.WaitUntilAsync(() => rig.Dialogs.SaveQuestions.Count == 1 && !rig.ViewModel.IsBusy);
            await rig.SettleAsync();
            Assert.Empty(rig.Windows.Closed);
            Assert.True(rig.Window.IsVisible);

            // It is a close of the window, not the "Close project" command: the application ends after the last one.
            var gate = new TaskCompletionSource();
            rig.Dialogs.SaveAnswer = SaveChoice.Discard;
            rig.Dialogs.SaveGate = gate.Task;
            WindowHelpers.Click(Caption(rig, "Close"));
            await StaRunner.WaitUntilAsync(() => rig.Dialogs.SaveQuestions.Count == 2);
            Assert.True(rig.Window.CloseRequestedByUser);
            gate.SetResult();
            await StaRunner.WaitUntilAsync(() => rig.Windows.Closed.Count == 1);
        });
    }
}
