using System.Collections.Immutable;

namespace Oxide.Patcher.App.Editing.Exceptions;

/// <summary>
/// Saving would write a layer file (<c>&lt;layer name&gt;.opj</c> next to the new project file) that already exists on disk and that the session did not load.
/// Nothing was written. The caller asks the user and, on yes, repeats the save with <c>overwriteExistingLayerFiles: true</c>.
/// </summary>
public sealed class LayerFileExistsException : IOException
{
    /// <summary>
    /// Creates the exception with no paths.
    /// </summary>
    public LayerFileExistsException()
        : this("A layer file that the project did not load already exists.", [])
    {
    }

    /// <summary>
    /// Creates the exception with a message.
    /// </summary>
    /// <param name="message">What happened.</param>
    public LayerFileExistsException(string message)
        : this(message, [])
    {
    }

    /// <summary>
    /// Creates the exception with a message and an inner exception.
    /// </summary>
    /// <param name="message">What happened.</param>
    /// <param name="innerException">The cause.</param>
    public LayerFileExistsException(string message, Exception innerException)
        : base(message, innerException)
    {
        ExistingPaths = [];
    }

    /// <summary>
    /// Creates the exception for the given files.
    /// </summary>
    /// <param name="paths">Full paths of the existing files that the save would overwrite.</param>
    public LayerFileExistsException(IEnumerable<string> paths)
        : this("Saving would overwrite layer files that already exist: " + string.Join(", ", paths), paths)
    {
    }

    private LayerFileExistsException(string message, IEnumerable<string> paths)
        : base(message)
    {
        ExistingPaths = [.. paths];
    }

    /// <summary>
    /// Full paths of the existing layer files that the save would overwrite (their previous content would be kept in a single <c>.bak</c>).
    /// </summary>
    public ImmutableArray<string> ExistingPaths { get; }
}
