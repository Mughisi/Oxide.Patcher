using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using Oxide.Patcher.Desktop.Models;

namespace Oxide.Patcher.Desktop.ViewModels;

/// <summary>
/// What a message dialog shows (a title, a message, sometimes a list of details, the buttons) and which button the user chose. The dialog window binds to it; the dialog service reads <see cref="Chosen"/> after the
/// dialog closed. A dialog closed without a choice (the window's close button) counts as the cancel choice.
/// </summary>
internal sealed class MessageDialogViewModel
{
    /// <summary>
    /// Creates the view-model.
    /// </summary>
    /// <param name="title">The window title.</param>
    /// <param name="message">The text.</param>
    /// <param name="choices">The buttons, left to right; at least one.</param>
    /// <param name="details">What is listed under the message; null or empty for no list.</param>
    /// <exception cref="ArgumentNullException">An argument other than <paramref name="details"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="choices"/> is empty.</exception>
    public MessageDialogViewModel(string title, string message, IReadOnlyList<DialogChoice> choices, IReadOnlyList<string>? details = null)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(choices);
        ArgumentOutOfRangeException.ThrowIfZero(choices.Count);

        Title = title;
        Message = message;
        Choices = choices;

        // A blank line between the entries: a long one wraps, and the next one must not read as its continuation.
        Details = details is null ? string.Empty : string.Join(Environment.NewLine + Environment.NewLine, details);
        ChooseCommand = new RelayCommand<DialogChoice>(Choose);
    }

    /// <summary>
    /// Raised when a choice was made and the window should close.
    /// </summary>
    public event EventHandler? CloseRequested;

    /// <summary>
    /// The window title.
    /// </summary>
    public string Title { get; }

    /// <summary>
    /// The text.
    /// </summary>
    public string Message { get; }

    /// <summary>
    /// The list under the message as one text, so that it can be selected and copied as a whole; empty when there is none.
    /// </summary>
    public string Details { get; }

    /// <summary>
    /// The buttons, left to right.
    /// </summary>
    public IReadOnlyList<DialogChoice> Choices { get; }

    /// <summary>
    /// Chooses the button given as the command parameter.
    /// </summary>
    public ICommand ChooseCommand { get; }

    /// <summary>
    /// The button the user chose; null until then.
    /// </summary>
    public DialogChoice? Chosen { get; private set; }

    /// <summary>
    /// What the dialog came to: the chosen button, or when none was chosen the cancel button (or the last one when there is no cancel button).
    /// </summary>
    public DialogChoice Result => Chosen ?? Choices.FirstOrDefault(static choice => choice.IsCancel) ?? Choices[^1];

    private void Choose(DialogChoice? choice)
    {
        if (choice is null || Chosen is not null || !Choices.Contains(choice))
        {
            return;
        }

        Chosen = choice;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }
}
