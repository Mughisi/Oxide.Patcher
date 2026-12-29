namespace Oxide.Patcher.Assemblies;

/// <summary>
/// The file names Windows does not treat as ordinary files: the reserved device names (<c>CON</c>, <c>NUL</c>, <c>COM1</c>, ...; also with an
/// extension, as in <c>CON.dll</c>) and names ending in a dot or a space.
/// </summary>
internal static class WindowsFileNames
{
    /// <summary>
    /// Whether <paramref name="name"/> (one path segment) is a reserved Windows device name, with or without an extension.
    /// </summary>
    /// <param name="name">A file or folder name.</param>
    /// <returns>True for <c>CON</c>, <c>PRN</c>, <c>AUX</c>, <c>NUL</c>, <c>COM1</c>-<c>COM9</c> and <c>LPT1</c>-<c>LPT9</c> in any case.</returns>
    public static bool IsReservedDeviceName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        var dot = name.IndexOf('.', StringComparison.Ordinal);
        var stem = (dot < 0 ? name : name[..dot]).TrimEnd(' ');

        return stem.ToUpperInvariant() switch
        {
            "CON" or "PRN" or "AUX" or "NUL" => true,
            "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9" => true,
            "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9" => true,
            _ => false,
        };
    }

    /// <summary>
    /// Whether <paramref name="name"/> ends in a dot or a space, which Windows silently strips from a file name.
    /// </summary>
    /// <param name="name">A file or folder name.</param>
    /// <returns>True when the last character is <c>.</c> or a space.</returns>
    public static bool EndsWithDotOrSpace(string name) => name.Length > 0 && name[^1] is '.' or ' ';
}
