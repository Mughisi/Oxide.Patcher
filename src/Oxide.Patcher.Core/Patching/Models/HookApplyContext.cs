using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Weaving;

namespace Oxide.Patcher.Patching.Models;

/// <summary>
/// What an applier needs to apply a hook to one method.
/// </summary>
/// <param name="Assembly">The assembly being patched.</param>
/// <param name="Method">The hooked method. Its body is still the vanilla body: all changes go through <paramref name="Weaver"/>.</param>
/// <param name="Weaver">The editable copy of the method body, shared by every hook of the method.</param>
/// <param name="Oxide">The Oxide.Core interface, or null when Oxide.Core could not be loaded.</param>
/// <param name="Loader">The assembly loader of the run.</param>
/// <param name="HooksById">Every hook of the run by identity, for hooks that refer to other hooks.</param>
/// <param name="Diagnostics">Receives what the applier reports.</param>
public sealed record HookApplyContext(
    AssemblyDefinition Assembly,
    MethodDefinition Method,
    ILWeaver Weaver,
    OxideInterface? Oxide,
    AssemblyLoader Loader,
    IReadOnlyDictionary<HookId, HookDefinition> HooksById,
    IDiagnosticSink Diagnostics)
{
    /// <summary>
    /// The modifiers the run applies (the engine applies them after the hooks): what they make accessible counts as accessible.
    /// </summary>
    public IReadOnlyList<ModifierDefinition> Modifiers { get; init; } = [];

    /// <summary>
    /// The new fields of the manifest of <see cref="Assembly"/>, the same for every hook of the assembly in one run. The engine adds them before any hook is applied.
    /// </summary>
    public IReadOnlyList<NewField> NewFields { get; init; } = [];
}
