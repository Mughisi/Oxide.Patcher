using System.Collections.Immutable;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Layers.Models;

/// <summary>
/// The merged content of one assembly.
/// </summary>
/// <param name="AssemblyName">The assembly file name.</param>
/// <param name="Hooks">The effective hooks in ascending application order.</param>
/// <param name="Modifiers">The effective modifiers in a canonical order.</param>
/// <param name="Fields">The effective new fields in a canonical order.</param>
public sealed record ResolvedManifest(
    string AssemblyName,
    ImmutableArray<ResolvedHook> Hooks,
    ImmutableArray<ModifierDefinition> Modifiers,
    ImmutableArray<NewField> Fields);
