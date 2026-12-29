namespace Oxide.Patcher.Assemblies;

/// <summary>
/// Read access to the files of a game folder. Every path is relative to the folder and may use <c>/</c> or <c>\</c> as the
/// separator; a path that is rooted, empty or leaves the folder through <c>..</c> is not a valid path. All assembly reading in
/// the engine goes through this interface instead of the file system.
/// </summary>
public interface IAssemblySource
{
    /// <summary>
    /// Tells whether a file exists.
    /// </summary>
    /// <param name="relativePath">Path relative to the folder.</param>
    /// <returns>True when the file exists; false when it does not or the path is not valid.</returns>
    bool Exists(string relativePath);

    /// <summary>
    /// Opens a file for reading. The caller disposes the stream.
    /// </summary>
    /// <param name="relativePath">Path relative to the folder.</param>
    /// <returns>A readable stream over the file.</returns>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="ArgumentException">The path is not a valid relative path.</exception>
    Stream OpenRead(string relativePath);

    /// <summary>
    /// Lists the files whose name matches a pattern, in the folder and all its subfolders.
    /// </summary>
    /// <param name="searchPattern">A pattern with <c>*</c> and <c>?</c> wildcards matched case-insensitively against the file name, for example <c>*.dll</c>.</param>
    /// <returns>Paths relative to the folder, separated by <c>/</c>, in ordinal order.</returns>
    IEnumerable<string> EnumerateFiles(string searchPattern);
}
