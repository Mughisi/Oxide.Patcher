namespace Oxide.Patcher.App.Models.Services;

/// <summary>
/// One entry of the file type drop-down of a file picker.
/// </summary>
/// <param name="Description">What the user sees, for example <c>Oxide Patcher projects</c>.</param>
/// <param name="Pattern">The file name pattern, for example <c>*.opproj;*.opj</c>.</param>
public sealed record FileTypeFilter(string Description, string Pattern);
