namespace Oxide.Patcher.App.Support;

/// <summary>
/// A new empty folder under the system temp folder, deleted on dispose.
/// </summary>
internal sealed class TempDirectory : IDisposable
{
    public TempDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "oxide-app-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string Combine(params string[] parts) => System.IO.Path.Combine([Path, .. parts]);

    /// <summary>
    /// Every file under the folder with its last write time and length, to tell that nothing was written.
    /// </summary>
    public string Snapshot() =>
        string.Join('\n', Directory.EnumerateFileSystemEntries(Path, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(entry => File.Exists(entry) ? $"{entry}|{new FileInfo(entry).Length}|{File.GetLastWriteTimeUtc(entry):O}" : entry));

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
            // Best effort: a file still held by a test must not fail it.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
