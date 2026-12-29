using Oxide.Patcher.App.Models.Services;

namespace Oxide.Patcher.App.Services.Platform;

/// <summary>
/// Asks the user questions and tells them about errors; implemented by the views (and by fakes in tests).
/// </summary>
public interface IDialogService
{
    /// <summary>
    /// Asks a yes/no question.
    /// </summary>
    /// <param name="title">The dialog title.</param>
    /// <param name="message">The question.</param>
    /// <param name="accept">The label of the button that says yes.</param>
    /// <param name="cancel">The label of the button that says no.</param>
    /// <param name="defaultChoice">The button Enter chooses. Escape and closing the dialog always say no.</param>
    /// <returns>True when the user accepted.</returns>
    ValueTask<bool> ConfirmAsync(string title, string message, string accept, string cancel, ConfirmDefault defaultChoice = ConfirmDefault.Accept);

    /// <summary>
    /// Asks whether the changes of a document should be saved before it is closed.
    /// </summary>
    /// <param name="documentName">The name of the document, as the user knows it.</param>
    /// <returns>What the user chose.</returns>
    ValueTask<SaveChoice> AskToSaveAsync(string documentName);

    /// <summary>
    /// Shows the dialog that asks for the settings a Modify hook gets when it is converted to a Simple hook. The dialog edits <paramref name="dialog"/> and may be
    /// accepted only while <see cref="Oxide.Patcher.App.ViewModels.Shell.ConvertDialogViewModel.CanAccept"/> is true.
    /// </summary>
    /// <param name="dialog">The values to edit: the view-model the dialog binds to.</param>
    /// <returns>True when the user accepted (the values are in <paramref name="dialog"/>), false when the user cancelled.</returns>
    ValueTask<bool> PromptConvertAsync(Oxide.Patcher.App.ViewModels.Shell.ConvertDialogViewModel dialog);

    /// <summary>
    /// Tells the user that something went wrong.
    /// </summary>
    /// <param name="title">The dialog title.</param>
    /// <param name="message">What happened, in plain words.</param>
    /// <returns>A task that completes when the user closed the dialog.</returns>
    ValueTask ShowErrorAsync(string title, string message);

    /// <summary>
    /// Tells the user how something went when one line is not enough: a sentence, and under it a list that can be read at leisure and copied.
    /// </summary>
    /// <param name="title">The dialog title.</param>
    /// <param name="message">What happened, in plain words.</param>
    /// <param name="details">One entry for each thing to tell, in the order to show them.</param>
    /// <returns>A task that completes when the user closed the dialog.</returns>
    ValueTask ShowDetailsAsync(string title, string message, IReadOnlyList<string> details);

    /// <summary>
    /// Asks a yes/no question about a list, shown under it as <see cref="ShowDetailsAsync"/> shows one. The question is for a yes that loses something: Enter says no, as Escape and closing
    /// the dialog do.
    /// </summary>
    /// <param name="title">The dialog title.</param>
    /// <param name="message">The question.</param>
    /// <param name="details">One entry for each thing the question is about, in the order to show them.</param>
    /// <param name="accept">The label of the button that says yes.</param>
    /// <param name="cancel">The label of the button that says no.</param>
    /// <returns>True when the user accepted.</returns>
    ValueTask<bool> ConfirmDetailsAsync(string title, string message, IReadOnlyList<string> details, string accept, string cancel);
}
