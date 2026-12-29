using System.Collections.Immutable;

namespace Oxide.Patcher.Docs.Models;

/// <summary>
/// The content of a <c>docs.json</c> file: the documented hooks.
/// </summary>
/// <param name="Hooks">The hooks, assemblies in name order and the hooks of each in application order.</param>
public sealed record DocsData(ImmutableArray<DocsHook> Hooks);
