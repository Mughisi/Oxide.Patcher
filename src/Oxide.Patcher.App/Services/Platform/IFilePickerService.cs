using Oxide.Patcher.App.Models.Services;

namespace Oxide.Patcher.App.Services.Platform;

/// <summary>
/// Lets the user pick files and folders; implemented by the views (and by fakes in tests).
/// </summary>
public interface IFilePickerService
{
    /// <summary>
    /// Asks for an existing file.
    /// </summary>
    /// <param name="title">The dialog title.</param>
    /// <param name="filters">The file types offered.</param>
    /// <returns>The full path, or null when the user cancelled.</returns>
    ValueTask<string?> PickOpenFileAsync(string title, IReadOnlyList<FileTypeFilter> filters);

    /// <summary>
    /// Asks for the path of a file to write; the file may not exist yet.
    /// </summary>
    /// <param name="title">The dialog title.</param>
    /// <param name="suggestedName">The file name the dialog starts with.</param>
    /// <param name="filters">The file types offered.</param>
    /// <returns>The full path, or null when the user cancelled.</returns>
    ValueTask<string?> PickSaveFileAsync(string title, string suggestedName, IReadOnlyList<FileTypeFilter> filters);

    /// <summary>
    /// Asks for an existing folder.
    /// </summary>
    /// <param name="title">The dialog title.</param>
    /// <returns>The full path, or null when the user cancelled.</returns>
    ValueTask<string?> PickFolderAsync(string title);
}
