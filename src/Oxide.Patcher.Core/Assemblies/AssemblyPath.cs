namespace Oxide.Patcher.Assemblies;

/// <summary>
/// Validates and normalises the relative paths accepted by <see cref="IAssemblySource"/> and <see cref="IAssemblySink"/>.
/// </summary>
internal static class AssemblyPath
{
    /// <summary>
    /// The longest single path segment (file or folder name) accepted; NTFS and the usual Linux file systems allow 255.
    /// </summary>
    private const int _maxSegmentLength = 255;

    /// <summary>
    /// Turns a relative path into its canonical form: segments separated by <c>/</c>, no empty or <c>.</c> segments and no <c>..</c>.
    /// </summary>
    /// <param name="path">The path to normalise.</param>
    /// <param name="normalized">The canonical path when this returns true.</param>
    /// <returns>
    /// False when the path is empty, rooted, contains a NUL character, leaves the folder, has a segment longer than 255 characters, has a
    /// segment containing <c>:</c> (a drive letter or an NTFS alternate data stream such as <c>a.dll:x</c>), or has a segment Windows does not treat
    /// as an ordinary file name: a reserved device name (<c>CON.dll</c>, <c>nul</c>, <c>COM1</c>) or one ending in a dot or a space
    /// (<see cref="WindowsFileNames"/>).
    /// </returns>
    public static bool TryNormalize(string? path, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\0', StringComparison.Ordinal))
        {
            return false;
        }

        var unified = path.Replace('\\', '/');
        if (unified[0] == '/')
        {
            return false;
        }

        var segments = new List<string>();
        foreach (var segment in unified.Split('/'))
        {
            if (segment.Length == 0 || segment == ".")
            {
                continue;
            }

            if (segment.Length > _maxSegmentLength || segment.Contains(':', StringComparison.Ordinal))
            {
                return false;
            }

            if (segment != ".." && (WindowsFileNames.IsReservedDeviceName(segment) || WindowsFileNames.EndsWithDotOrSpace(segment)))
            {
                return false;
            }

            if (segment == "..")
            {
                if (segments.Count == 0)
                {
                    return false;
                }

                segments.RemoveAt(segments.Count - 1);
                continue;
            }

            segments.Add(segment);
        }

        if (segments.Count == 0)
        {
            return false;
        }

        normalized = string.Join('/', segments);

        return true;
    }

    /// <summary>
    /// Normalises a path or throws <see cref="ArgumentException"/>.
    /// </summary>
    public static string Normalize(string? path, string parameterName)
    {
        if (!TryNormalize(path, out var normalized))
        {
            throw new ArgumentException($"'{path}' is not a valid path relative to the assembly folder.", parameterName);
        }

        return normalized;
    }
}
