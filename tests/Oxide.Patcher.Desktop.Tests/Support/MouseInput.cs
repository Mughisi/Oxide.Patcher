using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Oxide.Patcher.Desktop.Tests.Support;

/// <summary>
/// Button presses on an element, routed as the input system routes them (so that the elements around it get their right button and double click events), without moving the pointer of the machine.
/// </summary>
internal static class MouseInput
{
    public static void Click(UIElement target) => Press(target, MouseButton.Left, 1);

    public static void DoubleClick(UIElement target)
    {
        Press(target, MouseButton.Left, 1);
        Press(target, MouseButton.Left, 2);
    }

    public static void RightClick(UIElement target) => Press(target, MouseButton.Right, 1);

    /// <summary>
    /// Asks for the context menu at an element, as a right click there does; true when the elements around it refuse to open one.
    /// </summary>
    public static bool AsksForNoMenu(FrameworkElement target)
    {
        var args = (ContextMenuEventArgs)Activator.CreateInstance(
            typeof(ContextMenuEventArgs), System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, binder: null, [target, true], culture: null)!;
        target.RaiseEvent(args);

        return args.Handled;
    }

    // Nothing else is held while the events are raised: a list selects differently with Ctrl or Shift, and the events say what the real buttons do.
    private static void Press(UIElement target, MouseButton button, int clicks) => KeyInput.WithNothingHeld(() =>
    {
        foreach (var routed in new[] { Mouse.PreviewMouseDownEvent, Mouse.MouseDownEvent, Mouse.PreviewMouseUpEvent, Mouse.MouseUpEvent })
        {
            var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, button) { RoutedEvent = routed };
            typeof(MouseButtonEventArgs).GetProperty(nameof(MouseButtonEventArgs.ClickCount))!.GetSetMethod(nonPublic: true)!.Invoke(args, [clicks]);
            target.RaiseEvent(args);
        }
    });
}
