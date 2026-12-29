using Oxide.Patcher.App.Services;

namespace Oxide.Patcher.App.Fakes;

/// <summary>
/// An <see cref="IFileSystemProbe"/> that asks the disk and counts how often it was asked.
/// </summary>
internal sealed class CountingFileSystemProbe : IFileSystemProbe
{
    public int FileCalls { get; private set; }

    public int DirectoryCalls { get; private set; }

    public int Calls => FileCalls + DirectoryCalls;

    public bool FileExists(string path)
    {
        FileCalls++;

        return File.Exists(path);
    }

    public bool DirectoryExists(string path)
    {
        DirectoryCalls++;

        return Directory.Exists(path);
    }
}
