namespace Oxide.Patcher.App.Services;

/// <summary>
/// The file-system questions the settings and the patch run ask (does this file, this folder exist). A seam so a test can count them: the view-models must ask only when
/// the user commits, refreshes or runs, never per keystroke or per hook edit.
/// </summary>
internal interface IFileSystemProbe
{
    /// <summary>
    /// Whether a file exists at <paramref name="path"/>.
    /// </summary>
    /// <param name="path">The path to probe.</param>
    /// <returns>True when it does.</returns>
    bool FileExists(string path);

    /// <summary>
    /// Whether a folder exists at <paramref name="path"/>.
    /// </summary>
    /// <param name="path">The path to probe.</param>
    /// <returns>True when it does.</returns>
    bool DirectoryExists(string path);
}
