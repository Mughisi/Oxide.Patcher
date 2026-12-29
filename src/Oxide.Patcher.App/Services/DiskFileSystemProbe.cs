namespace Oxide.Patcher.App.Services;

/// <summary>
/// The real thing: <see cref="File.Exists(string?)"/> and <see cref="Directory.Exists(string?)"/>.
/// </summary>
internal sealed class DiskFileSystemProbe : IFileSystemProbe
{
    /// <summary>
    /// The one instance (it has no state).
    /// </summary>
    public static DiskFileSystemProbe Instance { get; } = new();

    /// <inheritdoc />
    public bool FileExists(string path) => File.Exists(path);

    /// <inheritdoc />
    public bool DirectoryExists(string path) => Directory.Exists(path);
}
