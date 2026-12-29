using Oxide.Patcher.Assemblies;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// An <see cref="IAssemblySource"/> that is another source with some files answered by their <c>_Original</c> copy: for a file that is the same game build as
/// its copy, so that a patched file is not taken for a new build. A file that adds no call into Oxide cannot be told from one by its code.
/// </summary>
internal sealed class SameBuildSource : IAssemblySource
{
    private readonly IAssemblySource _base;
    private readonly Dictionary<string, string> _originals;

    /// <summary>
    /// Creates the source.
    /// </summary>
    /// <param name="baseSource">Answers everything else.</param>
    /// <param name="originals">By the path (in the base source's terms) of each such file, the path of its copy.</param>
    public SameBuildSource(IAssemblySource baseSource, IEnumerable<(string File, string Original)> originals)
    {
        ArgumentNullException.ThrowIfNull(baseSource);
        ArgumentNullException.ThrowIfNull(originals);

        _base = baseSource;
        _originals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // Two spellings of one path (X.dll and ./X.dll) name one file with one copy.
        foreach (var (file, original) in originals)
        {
            _originals[Normalize(file)] = original;
        }
    }

    /// <inheritdoc />
    public bool Exists(string relativePath) => _base.Exists(relativePath);

    /// <inheritdoc />
    public Stream OpenRead(string relativePath) => _base.OpenRead(_originals.GetValueOrDefault(Normalize(relativePath), relativePath));

    /// <inheritdoc />
    public IEnumerable<string> EnumerateFiles(string searchPattern) => _base.EnumerateFiles(searchPattern);

    private static string Normalize(string path) =>
        string.Join('/', path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).Where(static segment => segment != "."));
}
