using System.Collections.Immutable;
using Oxide.Patcher.App.Models.Services;

namespace Oxide.Patcher.App.Services.Exceptions;

/// <summary>
/// Preparing the new game files failed on a file. The assemblies in <see cref="Refreshed"/> have their new <c>_Original</c> copy; every other one has its old copy, under its own name or,
/// when the message says so, under a backup name.
/// </summary>
public sealed class OriginalsRefreshException : IOException
{
    /// <summary>
    /// Creates the exception with no assembly.
    /// </summary>
    public OriginalsRefreshException()
        : this("The new game files could not be prepared.")
    {
    }

    /// <summary>
    /// Creates the exception with a message.
    /// </summary>
    /// <param name="message">What happened.</param>
    public OriginalsRefreshException(string message)
        : base(message)
    {
        Assembly = string.Empty;
        Refreshed = [];
    }

    /// <summary>
    /// Creates the exception with a message and an inner exception.
    /// </summary>
    /// <param name="message">What happened.</param>
    /// <param name="innerException">The cause.</param>
    public OriginalsRefreshException(string message, Exception innerException)
        : base(message, innerException)
    {
        Assembly = string.Empty;
        Refreshed = [];
    }

    /// <summary>
    /// Creates the exception for a failed assembly.
    /// </summary>
    /// <param name="message">What happened.</param>
    /// <param name="assembly">The assembly it failed on.</param>
    /// <param name="refreshed">The assemblies that were refreshed before it failed.</param>
    /// <param name="innerException">The cause.</param>
    public OriginalsRefreshException(string message, string assembly, ImmutableArray<RefreshedOriginal> refreshed, Exception innerException)
        : base(message, innerException)
    {
        Assembly = assembly;
        Refreshed = refreshed;
    }

    /// <summary>
    /// The assembly it failed on, as it was asked for.
    /// </summary>
    public string Assembly { get; }

    /// <summary>
    /// The assemblies that were refreshed before the failure, with their backups; empty when nothing changed.
    /// </summary>
    public ImmutableArray<RefreshedOriginal> Refreshed { get; }
}
