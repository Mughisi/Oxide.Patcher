using System.Collections.Immutable;
using Oxide.Patcher.Diagnostics;

namespace Oxide.Patcher.App.Editing.Exceptions;

/// <summary>
/// A project could not be opened: the file is missing, unreadable or not a project. <see cref="Diagnostics"/> says why.
/// </summary>
public sealed class ProjectOpenException : IOException
{
    /// <summary>
    /// Creates the exception with a default message.
    /// </summary>
    public ProjectOpenException()
        : this("The project could not be opened.")
    {
    }

    /// <summary>
    /// Creates the exception with a message.
    /// </summary>
    /// <param name="message">What happened.</param>
    public ProjectOpenException(string message)
        : base(message)
    {
        Diagnostics = [];
    }

    /// <summary>
    /// Creates the exception with a message and an inner exception.
    /// </summary>
    /// <param name="message">What happened.</param>
    /// <param name="innerException">The cause.</param>
    public ProjectOpenException(string message, Exception innerException)
        : base(message, innerException)
    {
        Diagnostics = [];
    }

    /// <summary>
    /// Creates the exception from the problems the loader found.
    /// </summary>
    /// <param name="path">The file that was opened.</param>
    /// <param name="diagnostics">The problems the loader reported.</param>
    public ProjectOpenException(string path, ImmutableArray<Diagnostic> diagnostics)
        : base(Describe(path, diagnostics))
    {
        Diagnostics = diagnostics.IsDefault ? [] : diagnostics;
    }

    /// <summary>
    /// What the loader reported; the errors say why the project could not be opened.
    /// </summary>
    public ImmutableArray<Diagnostic> Diagnostics { get; }

    private static string Describe(string path, ImmutableArray<Diagnostic> diagnostics)
    {
        var first = diagnostics.IsDefaultOrEmpty ? null : diagnostics.FirstOrDefault(static d => d.Severity == Severity.Error) ?? diagnostics[0];

        return first is null ? $"'{path}' could not be opened as a project." : $"'{path}' could not be opened as a project: {first.Message}";
    }
}
