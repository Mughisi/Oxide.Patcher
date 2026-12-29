using System.Collections.Immutable;

namespace Oxide.Patcher.Docs.Models;

/// <summary>
/// The hooked method as the documentation shows it: name, readable return type and its parameters.
/// </summary>
public sealed record DocsMethodData
{
    /// <summary>
    /// The method name.
    /// </summary>
    public string? MethodName { get; init; }

    /// <summary>
    /// The readable return type, for example <c>void</c> or <c>List&lt;string&gt;</c>.
    /// </summary>
    public string? ReturnType { get; init; }

    /// <summary>
    /// Parameter name to readable type name, in declaration order; a repeated name keeps its first position and the last type.
    /// </summary>
    public IReadOnlyDictionary<string, string> Arguments { get; init; } = ImmutableDictionary<string, string>.Empty;
}
