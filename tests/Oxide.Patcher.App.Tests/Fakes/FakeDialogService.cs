using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.ViewModels.Shell;

namespace Oxide.Patcher.App.Fakes;

/// <summary>
/// An <see cref="IDialogService"/> that records every call and answers from queued or preset values.
/// </summary>
internal sealed class FakeDialogService : IDialogService
{
    /// <summary>
    /// What <see cref="ConfirmAsync"/> answers.
    /// </summary>
    public bool ConfirmAnswer { get; set; } = true;

    /// <summary>
    /// What <see cref="AskToSaveAsync"/> answers.
    /// </summary>
    public SaveChoice SaveAnswer { get; set; } = SaveChoice.Save;

    /// <summary>
    /// When set, the answer of <see cref="AskToSaveAsync"/>: the question stays open until it completes.
    /// </summary>
    public Task<SaveChoice>? OpenSaveQuestion { get; set; }

    /// <summary>
    /// What <see cref="PromptConvertAsync"/> answers (true: the user accepted).
    /// </summary>
    public bool ConvertAnswer { get; set; } = true;

    /// <summary>
    /// Runs on the dialog view-model before <see cref="PromptConvertAsync"/> answers: what the user typed into the dialog.
    /// </summary>
    public Action<ConvertDialogViewModel>? ConvertScript { get; set; }

    public List<(string Title, string Message, string Accept, string Cancel)> Confirmations { get; } = [];

    /// <summary>
    /// The dialog view-models <see cref="PromptConvertAsync"/> was called with, in order.
    /// </summary>
    public List<ConvertDialogViewModel> ConvertPrompts { get; } = [];

    public List<string> SaveQuestions { get; } = [];

    public List<(string Title, string Message)> Errors { get; } = [];

    /// <summary>
    /// The calls of <see cref="ShowDetailsAsync"/>, in order.
    /// </summary>
    public List<(string Title, string Message, IReadOnlyList<string> Details)> DetailDialogs { get; } = [];

    /// <summary>
    /// The default button of each question of <see cref="Confirmations"/>, in the same order.
    /// </summary>
    public List<ConfirmDefault> ConfirmDefaults { get; } = [];

    /// <summary>
    /// When set, answers <see cref="ConfirmAsync"/> from the message instead of <see cref="ConfirmAnswer"/>; the task is the dialog that is open.
    /// </summary>
    public Func<string, Task<bool>>? OnConfirm { get; set; }

    public ValueTask<bool> ConfirmAsync(string title, string message, string accept, string cancel, ConfirmDefault defaultChoice = ConfirmDefault.Accept)
    {
        Confirmations.Add((title, message, accept, cancel));
        ConfirmDefaults.Add(defaultChoice);

        return OnConfirm is { } answer ? new ValueTask<bool>(answer(message)) : ValueTask.FromResult(ConfirmAnswer);
    }

    public ValueTask<SaveChoice> AskToSaveAsync(string documentName)
    {
        SaveQuestions.Add(documentName);

        return OpenSaveQuestion is { } open ? new ValueTask<SaveChoice>(open) : ValueTask.FromResult(SaveAnswer);
    }

    public ValueTask<bool> PromptConvertAsync(ConvertDialogViewModel dialog)
    {
        ConvertPrompts.Add(dialog);
        ConvertScript?.Invoke(dialog);

        return ValueTask.FromResult(ConvertAnswer);
    }

    /// <summary>
    /// Runs as <see cref="ShowErrorAsync"/> is called: what has happened by the time the dialog opens.
    /// </summary>
    public Action<string>? OnError { get; set; }

    public ValueTask ShowErrorAsync(string title, string message)
    {
        Errors.Add((title, message));
        OnError?.Invoke(message);

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// What <see cref="ConfirmDetailsAsync"/> answers.
    /// </summary>
    public bool DetailsAnswer { get; set; } = true;

    /// <summary>
    /// The calls of <see cref="ConfirmDetailsAsync"/>, in order.
    /// </summary>
    public List<(string Title, string Message, IReadOnlyList<string> Details, string Accept, string Cancel)> DetailQuestions { get; } = [];

    public ValueTask<bool> ConfirmDetailsAsync(string title, string message, IReadOnlyList<string> details, string accept, string cancel)
    {
        DetailQuestions.Add((title, message, [.. details], accept, cancel));

        return ValueTask.FromResult(DetailsAnswer);
    }

    public ValueTask ShowDetailsAsync(string title, string message, IReadOnlyList<string> details)
    {
        DetailDialogs.Add((title, message, [.. details]));

        return ValueTask.CompletedTask;
    }
}
