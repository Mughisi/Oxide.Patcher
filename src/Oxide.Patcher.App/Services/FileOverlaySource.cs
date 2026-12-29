using Oxide.Patcher.Assemblies;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// An <see cref="IAssemblySource"/> that is another source with one path answered from a file elsewhere on disk: how a patch run takes
/// Oxide.Core from a folder other than the game's. The file is only read. When the file does not exist the path reads as missing, even if
/// the base source has a file there, so a wrong path chosen by the user is reported instead of silently replaced.
/// </summary>
internal sealed class FileOverlaySource : IAssemblySource
{
    private readonly IAssemblySource _base;
    private readonly string _overlaidPath;
    private readonly string _file;

    /// <summary>
    /// Creates the overlay.
    /// </summary>
    /// <param name="baseSource">Answers every path but <paramref name="relativePath"/>.</param>
    /// <param name="relativePath">The path (in the base source's terms) that is answered from <paramref name="file"/>.</param>
    /// <param name="file">The file on disk.</param>
    public FileOverlaySource(IAssemblySource baseSource, string relativePath, string file)
    {
        ArgumentNullException.ThrowIfNull(baseSource);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(file);

        _base = baseSource;
        _overlaidPath = Normalize(relativePath);
        _file = file;
    }

    /// <inheritdoc />
    public bool Exists(string relativePath) => IsOverlaid(relativePath) ? File.Exists(_file) : _base.Exists(relativePath);

    /// <inheritdoc />
    public Stream OpenRead(string relativePath)
    {
        if (!IsOverlaid(relativePath))
        {
            return _base.OpenRead(relativePath);
        }

        try
        {
            return new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
        }
        catch (DirectoryNotFoundException ex)
        {
            throw new FileNotFoundException($"The file '{_file}' does not exist.", _file, ex);
        }
    }

    /// <inheritdoc />
    public IEnumerable<string> EnumerateFiles(string searchPattern) => _base.EnumerateFiles(searchPattern);

    private bool IsOverlaid(string relativePath) => string.Equals(Normalize(relativePath), _overlaidPath, StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string path) =>
        string.Join('/', path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).Where(segment => segment != "."));
}
