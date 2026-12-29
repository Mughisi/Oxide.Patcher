using Microsoft.Win32;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services.Platform;

namespace Oxide.Patcher.Desktop.Services;

/// <summary>
/// The file and folder pickers of the application: the Windows common dialogs, shown on the UI thread (so the methods can be called from any thread), modal to the active window.
/// A cancelled dialog gives null. A path that comes back is always a full path (never relative or malformed): the callers use it without further checks.
/// The dialogs do not ask before replacing a file: the save flows of the editor ask themselves.
/// </summary>
/// <param name="mainThread">Reaches the UI thread.</param>
/// <param name="owners">Finds the window a dialog belongs to.</param>
internal sealed class WpfFilePickerService(MainThread mainThread, IActiveWindowProvider owners) : IFilePickerService
{
    /// <inheritdoc />
    public async ValueTask<string?> PickOpenFileAsync(string title, IReadOnlyList<FileTypeFilter> filters)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(filters);

        return await mainThread.RunAsync(() =>
        {
            var dialog = new OpenFileDialog
            {
                Title = title,
                Filter = FileDialogHelpers.BuildFilter(filters),
                CheckFileExists = true,
                Multiselect = false,
            };

            return Run(dialog) ? FileDialogHelpers.NormalizePath(dialog.FileName) : null;
        });
    }

    /// <inheritdoc />
    public async ValueTask<string?> PickSaveFileAsync(string title, string suggestedName, IReadOnlyList<FileTypeFilter> filters)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(suggestedName);
        ArgumentNullException.ThrowIfNull(filters);

        return await mainThread.RunAsync(() =>
        {
            var dialog = new SaveFileDialog
            {
                Title = title,
                FileName = suggestedName,
                Filter = FileDialogHelpers.BuildFilter(filters),
                DefaultExt = FileDialogHelpers.DefaultExtension(filters),
                AddExtension = true,
                OverwritePrompt = false,
            };

            return Run(dialog) ? FileDialogHelpers.NormalizePath(dialog.FileName) : null;
        });
    }

    /// <inheritdoc />
    public async ValueTask<string?> PickFolderAsync(string title)
    {
        ArgumentNullException.ThrowIfNull(title);

        return await mainThread.RunAsync(() =>
        {
            var dialog = new OpenFolderDialog { Title = title, Multiselect = false };

            return Run(dialog) ? FileDialogHelpers.NormalizePath(dialog.FolderName) : null;
        });
    }

    // Modal to the active window, or to nothing (then the dialog is modal to the thread's windows) when none is shown. True when the user accepted.
    private bool Run(CommonDialog dialog)
    {
        var owner = owners.GetActiveWindow();

        return (owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) == true;
    }
}
