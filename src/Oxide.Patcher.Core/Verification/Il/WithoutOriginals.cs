using Oxide.Patcher.Assemblies;

namespace Oxide.Patcher.Verification.Il;

/// <summary>
/// A view of an assembly source without its <c>X_Original</c> copies, so that an <see cref="AssemblyLoader"/> over it reads <c>X.dll</c> itself (still
/// refusing one with Oxide calls). Used by the review when the caller confirms <c>X.dll</c> is the new game build.
/// </summary>
internal sealed class WithoutOriginals(IAssemblySource inner) : IAssemblySource
{
    private const string _suffix = "_Original";

    /// <inheritdoc />
    public bool Exists(string relativePath) => !IsOriginal(relativePath) && inner.Exists(relativePath);

    /// <inheritdoc />
    public Stream OpenRead(string relativePath) =>
        IsOriginal(relativePath) ? throw new FileNotFoundException("Pristine copies are hidden in this view.", relativePath) : inner.OpenRead(relativePath);

    /// <inheritdoc />
    public IEnumerable<string> EnumerateFiles(string searchPattern) => inner.EnumerateFiles(searchPattern).Where(path => !IsOriginal(path));

    private static bool IsOriginal(string path) =>
        Path.GetFileNameWithoutExtension(path).EndsWith(_suffix, StringComparison.OrdinalIgnoreCase);
}
