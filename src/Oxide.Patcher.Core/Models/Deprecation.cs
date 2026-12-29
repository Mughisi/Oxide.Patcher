namespace Oxide.Patcher.Models;

/// <summary>
/// Marks a hook as deprecated.
/// </summary>
/// <param name="ReplacementHook">Name of the hook that replaces it.</param>
/// <param name="RemovalDate">Date the hook is planned to be removed.</param>
public sealed record Deprecation(string ReplacementHook, DateTime RemovalDate);
