namespace Oxide.Patcher.Assemblies;

/// <summary>
/// Write access to the files of a folder. Used for patched assemblies and for the pristine <c>_Original</c> copies.
/// </summary>
public interface IAssemblySink
{
    /// <summary>
    /// Writes a file, replacing an existing one. The write is atomic per file: after a failure the previous content of the file (or its
    /// absence) is unchanged and no partial file is left behind. Missing folders are created.
    /// </summary>
    /// <param name="relativePath">Path relative to the folder.</param>
    /// <param name="content">The complete new content.</param>
    /// <exception cref="ArgumentException">The path is not a valid relative path.</exception>
    /// <exception cref="IOException">The file could not be written.</exception>
    void Write(string relativePath, ReadOnlyMemory<byte> content);

    /// <summary>
    /// Deletes a file. Deleting a file that does not exist does nothing. Used to take back a file written earlier in the same run when a
    /// later write fails.
    /// </summary>
    /// <param name="relativePath">Path relative to the folder; it must stay inside it.</param>
    /// <exception cref="ArgumentException">The path is not a valid relative path.</exception>
    /// <exception cref="IOException">The file exists but could not be deleted.</exception>
    void Delete(string relativePath);
}
