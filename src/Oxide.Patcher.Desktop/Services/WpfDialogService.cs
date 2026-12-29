using System.Windows;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Desktop.Models;
using Oxide.Patcher.Desktop.ViewModels;
using Oxide.Patcher.Desktop.Views.Dialogs;

namespace Oxide.Patcher.Desktop.Services;

/// <summary>
/// The dialogs of the application as modal WPF windows. Every method can be called from any thread: the dialog is created and shown on the UI thread (<see cref="MainThread"/>), modal to the
/// window that is active (or centred on the screen when no window is shown), and the caller continues when the user has answered. A dialog closed with its window button gives the answer of
/// its cancel button.
/// </summary>
/// <param name="mainThread">Reaches the UI thread.</param>
/// <param name="owners">Finds the window a dialog belongs to.</param>
internal sealed class WpfDialogService(MainThread mainThread, IActiveWindowProvider owners) : IDialogService
{
    /// <inheritdoc />
    public async ValueTask<bool> ConfirmAsync(string title, string message, string accept, string cancel, ConfirmDefault defaultChoice = ConfirmDefault.Accept)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(accept);
        ArgumentNullException.ThrowIfNull(cancel);

        var yes = new DialogChoice(accept, IsDefault: defaultChoice == ConfirmDefault.Accept);
        var no = new DialogChoice(cancel, IsDefault: defaultChoice == ConfirmDefault.Cancel, IsCancel: true);

        return await mainThread.RunAsync(() => ReferenceEquals(ShowMessage(title, message, [yes, no]), yes));
    }

    /// <inheritdoc />
    public async ValueTask<SaveChoice> AskToSaveAsync(string documentName)
    {
        ArgumentNullException.ThrowIfNull(documentName);

        var save = new DialogChoice("Save", IsDefault: true);
        var discard = new DialogChoice("Don't save");
        var cancel = new DialogChoice("Cancel", IsCancel: true);

        return await mainThread.RunAsync(() =>
        {
            var chosen = ShowMessage("Unsaved changes", $"{documentName} has unsaved changes. Do you want to save them before closing?", [save, discard, cancel]);

            return ReferenceEquals(chosen, save) ? SaveChoice.Save : ReferenceEquals(chosen, discard) ? SaveChoice.Discard : SaveChoice.Cancel;
        });
    }

    /// <inheritdoc />
    public async ValueTask<bool> PromptConvertAsync(ConvertDialogViewModel dialog)
    {
        ArgumentNullException.ThrowIfNull(dialog);

        return await mainThread.RunAsync(() => ShowModal(new PromptConvertDialog(dialog)) == true);
    }

    /// <inheritdoc />
    public async ValueTask ShowErrorAsync(string title, string message)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(message);

        var ok = new DialogChoice("OK", IsDefault: true, IsCancel: true);
        await mainThread.RunAsync(() => ShowMessage(title, message, [ok]));
    }

    /// <inheritdoc />
    public async ValueTask ShowDetailsAsync(string title, string message, IReadOnlyList<string> details)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(details);

        var ok = new DialogChoice("OK", IsDefault: true, IsCancel: true);
        await mainThread.RunAsync(() => ShowMessage(title, message, [ok], details));
    }

    /// <inheritdoc />
    public async ValueTask<bool> ConfirmDetailsAsync(string title, string message, IReadOnlyList<string> details, string accept, string cancel)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(details);
        ArgumentNullException.ThrowIfNull(accept);
        ArgumentNullException.ThrowIfNull(cancel);

        var yes = new DialogChoice(accept);
        var no = new DialogChoice(cancel, IsDefault: true, IsCancel: true);

        return await mainThread.RunAsync(() => ReferenceEquals(ShowMessage(title, message, [yes, no], details), yes));
    }

    // Runs on the UI thread. Returns the button the user chose (the cancel button when the window was closed).
    private DialogChoice ShowMessage(string title, string message, IReadOnlyList<DialogChoice> choices, IReadOnlyList<string>? details = null)
    {
        var viewModel = new MessageDialogViewModel(title, message, choices, details);
        _ = ShowModal(new MessageDialog(viewModel));

        return viewModel.Result;
    }

    private bool? ShowModal(Window dialog)
    {
        var owner = owners.GetActiveWindow();
        if (owner is not null && owner.IsVisible && !ReferenceEquals(owner, dialog))
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        return dialog.ShowDialog();
    }
}
