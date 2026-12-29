using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Oxide.Patcher.App.ViewModels.Hooks;

namespace Oxide.Patcher.Desktop.Behaviors;

/// <summary>
/// An attached behavior that connects a control of a hook editor to <see cref="HookEditorViewModel.Commit"/>. <see cref="EditorProperty"/> is set on the root of a view and
/// inherited; <see cref="TriggersProperty"/> says on which events of a control the editor is asked. The control hands its value to its binding before the editor is asked.
/// </summary>
internal static class CommitOn
{
    /// <summary>
    /// Identifies the editor; inherited down the element tree.
    /// </summary>
    public static readonly DependencyProperty EditorProperty = DependencyProperty.RegisterAttached(
        "Editor",
        typeof(HookEditorViewModel),
        typeof(CommitOn),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits));

    /// <summary>
    /// Identifies the events of a control that ask the editor to commit.
    /// </summary>
    public static readonly DependencyProperty TriggersProperty = DependencyProperty.RegisterAttached(
        "Triggers",
        typeof(CommitTriggers),
        typeof(CommitOn),
        new PropertyMetadata(CommitTriggers.None, OnTriggersChanged));

    /// <summary>
    /// Identifies what says which modifier keys are held during a key press, inherited down the element tree; without it the keyboard does. Tests set it.
    /// </summary>
    internal static readonly DependencyProperty ModifiersProperty = DependencyProperty.RegisterAttached(
        "Modifiers",
        typeof(Func<ModifierKeys>),
        typeof(CommitOn),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits));

    /// <summary>
    /// Identifies the mark of a part of a view whose buttons take what is typed themselves, inherited down the element tree: a box that loses the focus to something there is not
    /// applied. A part that is marked and asks on lost focus itself applies it once the focus leaves it for anything but such a box.
    /// </summary>
    public static readonly DependencyProperty KeepsPendingProperty = DependencyProperty.RegisterAttached(
        "KeepsPending",
        typeof(bool),
        typeof(CommitOn),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    private static readonly RoutedEventHandler _lostFocus = OnLostFocus;
    private static readonly KeyEventHandler _keyDown = OnPreviewKeyDown;
    private static readonly SelectionChangedEventHandler _selectionChanged = OnSelectionChanged;
    private static readonly RoutedEventHandler _toggled = OnToggled;
    private static readonly EventHandler<SelectionChangedEventArgs> _dateChanged = OnDateChanged;

    /// <summary>
    /// Gets the editor an element asks to commit.
    /// </summary>
    /// <param name="element">The element.</param>
    /// <returns>The editor, or null.</returns>
    public static HookEditorViewModel? GetEditor(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);

        return (HookEditorViewModel?)element.GetValue(EditorProperty);
    }

    /// <summary>
    /// Sets the editor an element, and the elements below it, ask to commit.
    /// </summary>
    /// <param name="element">The element.</param>
    /// <param name="value">The editor.</param>
    public static void SetEditor(DependencyObject element, HookEditorViewModel? value)
    {
        ArgumentNullException.ThrowIfNull(element);

        element.SetValue(EditorProperty, value);
    }

    /// <summary>
    /// Gets the events of an element that ask the editor to commit.
    /// </summary>
    /// <param name="element">The element.</param>
    /// <returns>The triggers.</returns>
    public static CommitTriggers GetTriggers(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);

        return (CommitTriggers)element.GetValue(TriggersProperty);
    }

    /// <summary>
    /// Sets the events of an element that ask the editor to commit.
    /// </summary>
    /// <param name="element">The element.</param>
    /// <param name="value">The triggers.</param>
    public static void SetTriggers(DependencyObject element, CommitTriggers value)
    {
        ArgumentNullException.ThrowIfNull(element);

        element.SetValue(TriggersProperty, value);
    }

    /// <summary>
    /// Gets whether an element is in a part that takes what is typed itself.
    /// </summary>
    /// <param name="element">The element.</param>
    /// <returns>True when it is.</returns>
    public static bool GetKeepsPending(DependencyObject element)
    {
        ArgumentNullException.ThrowIfNull(element);

        return (bool)element.GetValue(KeepsPendingProperty);
    }

    /// <summary>
    /// Marks an element, and the elements below it, as a part that takes what is typed itself.
    /// </summary>
    /// <param name="element">The element.</param>
    /// <param name="value">Whether it is one.</param>
    public static void SetKeepsPending(DependencyObject element, bool value)
    {
        ArgumentNullException.ThrowIfNull(element);

        element.SetValue(KeepsPendingProperty, value);
    }

    private static void OnTriggersChanged(DependencyObject element, DependencyPropertyChangedEventArgs e)
    {
        if (element is not UIElement target)
        {
            return;
        }

        // The old handlers go and the new ones come: a handler is added once per kind of event, whatever the flags that ask for it.
        target.RemoveHandler(UIElement.LostFocusEvent, _lostFocus);
        target.RemoveHandler(UIElement.PreviewKeyDownEvent, _keyDown);
        target.RemoveHandler(Selector.SelectionChangedEvent, _selectionChanged);
        target.RemoveHandler(ToggleButton.CheckedEvent, _toggled);
        target.RemoveHandler(ToggleButton.UncheckedEvent, _toggled);
        target.RemoveHandler(DatePicker.SelectedDateChangedEvent, _dateChanged);

        var triggers = (CommitTriggers)e.NewValue;
        if (triggers.HasFlag(CommitTriggers.LostFocus))
        {
            target.AddHandler(UIElement.LostFocusEvent, _lostFocus);
        }

        if ((triggers & (CommitTriggers.Enter | CommitTriggers.CtrlEnter | CommitTriggers.BeforeSave)) != 0)
        {
            target.AddHandler(UIElement.PreviewKeyDownEvent, _keyDown);
        }

        if (triggers.HasFlag(CommitTriggers.Changed))
        {
            target.AddHandler(Selector.SelectionChangedEvent, _selectionChanged);
            target.AddHandler(ToggleButton.CheckedEvent, _toggled);
            target.AddHandler(ToggleButton.UncheckedEvent, _toggled);
            target.AddHandler(DatePicker.SelectedDateChangedEvent, _dateChanged);
        }
    }

    private static void OnLostFocus(object sender, RoutedEventArgs e)
    {
        var element = (DependencyObject)sender;

        // Where the focus has gone: to a part that takes what is typed itself, or from such a part to a box that applies it when it is left in turn.
        var held = FocusManager.GetFocusedElement(FocusManager.GetFocusScope(element)) is DependencyObject next
            && (GetKeepsPending(next) || (GetKeepsPending(element) && GetTriggers(next).HasFlag(CommitTriggers.LostFocus)));
        Commit(element, e.OriginalSource as DependencyObject, held: held);
    }

    private static void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var element = (DependencyObject)sender;
        var triggers = GetTriggers(element);
        var modifiers = element.GetValue(ModifiersProperty) is Func<ModifierKeys> held ? held() : Keyboard.Modifiers;

        // Enter in a choice box whose list is open picks the highlighted item and closes the list: it is the box's own key then, and the choice commits (Changed).
        if (e.Key == Key.Enter && sender is ComboBox { IsDropDownOpen: true })
        {
            return;
        }

        if (e.Key == Key.Enter
            && ((modifiers == ModifierKeys.None && triggers.HasFlag(CommitTriggers.Enter)) || (modifiers == ModifierKeys.Control && triggers.HasFlag(CommitTriggers.CtrlEnter))))
        {
            if (GetEditor(element) is not null)
            {
                Commit(element, e.OriginalSource as DependencyObject);
                e.Handled = true;
            }
        }
        else if (e.Key == Key.S && modifiers == ModifierKeys.Control && triggers.HasFlag(CommitTriggers.BeforeSave))
        {
            Commit(element, e.OriginalSource as DependencyObject, saving: true);
        }
    }

    private static void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // A selection of a control inside this one (a list in a pop-up) is not this control's change.
        if (ReferenceEquals(e.OriginalSource, sender))
        {
            CommitLater((FrameworkElement)sender);
        }
    }

    private static void OnDateChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender))
        {
            CommitLater((FrameworkElement)sender!);
        }
    }

    private static void OnToggled(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender))
        {
            CommitLater((FrameworkElement)sender);
        }
    }

    /// <summary>
    /// Asks the editor once the input that changed the control has been handled: the view-model also changes a choice box while it reloads its fields, and must not be asked
    /// half way through. The editor asked is the one the control belonged to when it changed.
    /// </summary>
    private static void CommitLater(FrameworkElement element)
    {
        if (!element.IsLoaded || GetEditor(element) is not { } editor)
        {
            return;
        }

        _ = element.Dispatcher.BeginInvoke(DispatcherPriority.Send, () =>
        {
            if (element.IsLoaded && ReferenceEquals(GetEditor(element), editor))
            {
                Commit(element, null);
            }
            else if (!((INotifyDataErrorInfo)editor).HasErrors)
            {
                // Text that is no number in a box of that editor holds the commit back, as it does in Commit.
                _ = editor.Commit();
            }
        });
    }

    /// <summary>
    /// Hands the control's value to its binding and asks the editor to commit. While a box of the editor holds text its binding could not hand over,
    /// the other pending fields are not committed, unless <paramref name="saving"/>.
    /// </summary>
    private static void Commit(DependencyObject element, DependencyObject? origin, bool saving = false, bool held = false)
    {
        if (GetEditor(element) is not { } editor)
        {
            return;
        }

        // What the control holds goes to its binding first: the editor has the value when it commits, whatever the binding's own update trigger is.
        UpdateSource(element);
        if (origin is not null && !ReferenceEquals(origin, element))
        {
            UpdateSource(origin);
        }

        if (held)
        {
            return;
        }

        // A box with a value the editor cannot be given shows its own error; committing the rest would look like it all worked.
        // A KeepsPending part stands beside the boxes, not around them, so it asks the editor whether it has errors.
        if (!saving && (HasInvalidInput(element) || (GetKeepsPending(element) && ((INotifyDataErrorInfo)editor).HasErrors)))
        {
            return;
        }

        _ = editor.Commit();
    }

    /// <summary>
    /// Whether a control of the view the element is in (the one that set the editor) has a value that its binding could not hand over.
    /// </summary>
    private static bool HasInvalidInput(DependencyObject element)
    {
        var root = element;
        while (root.ReadLocalValue(EditorProperty) == DependencyProperty.UnsetValue && (LogicalTreeHelper.GetParent(root) ?? (root is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(root) : null)) is { } parent)
        {
            root = parent;
        }

        return AnyInvalid(root);
    }

    private static bool AnyInvalid(DependencyObject element)
    {
        if (Validation.GetHasError(element))
        {
            return true;
        }

        if (element is not (Visual or System.Windows.Media.Media3D.Visual3D))
        {
            return false;
        }

        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
        {
            if (AnyInvalid(VisualTreeHelper.GetChild(element, index)))
            {
                return true;
            }
        }

        return false;
    }

    private static void UpdateSource(DependencyObject element)
    {
        switch (element)
        {
            case TextBox:
                Update(element, TextBox.TextProperty);
                break;
            case ComboBox:
                Update(element, ComboBox.TextProperty);
                Update(element, Selector.SelectedItemProperty);
                Update(element, Selector.SelectedValueProperty);
                break;
            case ToggleButton:
                Update(element, ToggleButton.IsCheckedProperty);
                break;
        }
    }

    private static void Update(DependencyObject element, DependencyProperty property) => BindingOperations.GetBindingExpression(element, property)?.UpdateSource();
}
