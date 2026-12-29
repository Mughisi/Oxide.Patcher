using Oxide.Patcher.App.Models.Services;

namespace Oxide.Patcher.Desktop.Services;

/// <summary>
/// The pure parts of the pickers: the filter string of the Windows dialogs and the check of the path that comes back.
/// </summary>
internal static class FileDialogHelpers
{
    private const string _allFiles = "All files (*.*)|*.*";

    /// <summary>
    /// Builds the <c>Filter</c> string of a Windows file dialog: <c>Description (pattern)|pattern|...</c>. A pipe in a description is replaced (it would end the entry); a blank pattern
    /// means every file. No filter at all offers every file.
    /// </summary>
    /// <param name="filters">The file types.</param>
    /// <returns>The filter string.</returns>
    public static string BuildFilter(IReadOnlyList<FileTypeFilter> filters)
    {
        ArgumentNullException.ThrowIfNull(filters);

        if (filters.Count == 0)
        {
            return _allFiles;
        }

        return string.Join('|', filters.Select(static filter =>
        {
            var pattern = string.IsNullOrWhiteSpace(filter.Pattern) ? "*.*" : filter.Pattern.Replace('|', ';').Trim();

            return $"{filter.Description.Replace('|', '/')} ({pattern})|{pattern}";
        }));
    }

    /// <summary>
    /// The extension (without the dot) the save dialog adds to a name typed without one: the first pattern of the first filter; empty when that is not a concrete extension.
    /// </summary>
    /// <param name="filters">The file types.</param>
    /// <returns>The extension, or an empty string.</returns>
    public static string DefaultExtension(IReadOnlyList<FileTypeFilter> filters)
    {
        ArgumentNullException.ThrowIfNull(filters);

        if (filters.Count == 0)
        {
            return string.Empty;
        }

        var first = filters[0].Pattern.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? string.Empty;
        if (!first.StartsWith("*.", StringComparison.Ordinal))
        {
            return string.Empty;
        }

        var extension = first[2..];

        return extension.Length > 0 && extension.IndexOfAny(['*', '?']) < 0 ? extension : string.Empty;
    }

    /// <summary>
    /// Makes a path that came from a picker a full path.
    /// </summary>
    /// <param name="path">What the dialog returned.</param>
    /// <returns>The full path; null when <paramref name="path"/> is blank or cannot be a path.</returns>
    public static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
