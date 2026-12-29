using Oxide.Patcher.App.Editing;
using Oxide.Patcher.Decompile.Mapping;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Models.Hooks;

/// <summary>
/// The hooks a project has on one method, for the views that draw them.
/// </summary>
internal static class MethodHooks
{
    /// <summary>
    /// Gets the hooks on a method in the order <see cref="HookCodeMapper"/> asks for: the enabled ones as the patch engine applies them
    /// (<see cref="ProjectSession.Resolved"/>), followed by the disabled ones (<see cref="ProjectSession.Listing"/>).
    /// </summary>
    /// <param name="session">The open project.</param>
    /// <param name="method">The method.</param>
    /// <returns>The hooks; empty when the method has none.</returns>
    public static List<HookDefinition> On(ProjectSession session, MethodKey method) =>
    [
        .. Applied(session.Resolved, method),
        .. session.Listing.Manifests.SelectMany(static manifest => manifest.Hooks).Select(static resolved => resolved.Hook).Where(hook => hook.Disabled && IsOn(hook, method)),
    ];

    /// <summary>
    /// Gets the hooks on a method in the order the merged project lists them, each disabled one in its own place.
    /// </summary>
    /// <param name="session">The open project.</param>
    /// <param name="method">The method.</param>
    /// <returns>The hooks; empty when the method has none.</returns>
    public static IEnumerable<HookDefinition> Listed(ProjectSession session, MethodKey method) =>
        session.Listing.Manifests.SelectMany(static manifest => manifest.Hooks).Select(static resolved => resolved.Hook).Where(hook => IsOn(hook, method));

    /// <summary>
    /// Gets the merged project as <paramref name="hook"/> sees it, see <see cref="WithHookOn"/>.
    /// </summary>
    /// <param name="session">The open project.</param>
    /// <param name="hook">The hook; null changes nothing.</param>
    /// <returns>The merged project.</returns>
    public static ResolvedProject ResolvedWith(ProjectSession session, HookId? hook)
    {
        var project = WithHookOn(session.Project, hook);

        return ReferenceEquals(project, session.Project) ? session.Resolved : new LayerMerger().Merge(project);
    }

    /// <summary>
    /// Gets the enabled hooks of a merged project on a method, in the order the patch engine applies them.
    /// </summary>
    /// <param name="resolved">The merged project.</param>
    /// <param name="method">The method.</param>
    /// <returns>The hooks; empty when the method has none.</returns>
    public static IEnumerable<HookDefinition> Applied(ResolvedProject resolved, MethodKey method) =>
        resolved.Manifests.SelectMany(static manifest => manifest.Hooks).Select(static hook => hook.Hook).Where(hook => IsOn(hook, method));

    /// <summary>
    /// Gets the hooks of a method that a patch run applies, in that order: those of <see cref="Applied"/> without the flagged ones and without the hooks built on a
    /// flagged one (or on each other in a circle), which the patch engine skips.
    /// </summary>
    /// <param name="resolved">The merged project.</param>
    /// <param name="method">The method.</param>
    /// <returns>The hooks; empty when there is none.</returns>
    public static List<HookDefinition> Patched(ResolvedProject resolved, MethodKey method)
    {
        var byName = new Dictionary<string, HookDefinition>(StringComparer.Ordinal);
        foreach (var manifest in resolved.Manifests.Where(manifest => string.Equals(manifest.AssemblyName, method.AssemblyName, StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var each in manifest.Hooks)
            {
                _ = byName.TryAdd(each.Hook.Name, each.Hook);
            }
        }

        return [.. Applied(resolved, method).Where(hook => !IsSkipped(hook, byName))];
    }

    /// <summary>
    /// Gets the hooks of a method that a patch run does not apply and that, once switched on and not flagged, would now come before a hook they came behind: what adding
    /// a hook can do to one that was listed behind the hook the new one builds on, since a chain is applied where its newest hook is listed.
    /// </summary>
    /// <param name="before">The project before the hook was added.</param>
    /// <param name="after">The project with it.</param>
    /// <param name="method">The method.</param>
    /// <returns>The hooks; empty when none changed its place.</returns>
    public static List<HookDefinition> MovedAhead(Project before, Project after, MethodKey method)
    {
        var merger = new LayerMerger();
        var applied = Patched(merger.Merge(before), method).Select(static hook => hook.Id).ToHashSet();

        return [.. Applied(merger.MergeIncludingDisabled(before), method).Where(hook => !applied.Contains(hook.Id) && Moved(hook.Id))];

        List<HookId> OrderWith(Project project, HookId on) => [.. Applied(merger.Merge(WithHookOn(project, on)), method).Select(static hook => hook.Id)];

        bool Moved(HookId id)
        {
            var was = OrderWith(before, id);
            var now = OrderWith(after, id);
            var position = now.IndexOf(id);

            return position >= 0 && was.TakeWhile(each => each != id).Any(each => now.IndexOf(each) > position);
        }
    }

    /// <summary>
    /// Gets the hook a new one is applied after: the last of <see cref="Patched"/>.
    /// </summary>
    /// <param name="resolved">The merged project.</param>
    /// <param name="method">The method.</param>
    /// <returns>The hook; null when a patch run applies none on the method.</returns>
    public static HookDefinition? LastApplied(ResolvedProject resolved, MethodKey method) => Patched(resolved, method) is [.., var last] ? last : null;

    /// <summary>
    /// Whether a hook that a patch run applies (<see cref="Patched"/>) changes the body of a method: a Modify hook without instructions does not.
    /// </summary>
    /// <param name="resolved">The merged project.</param>
    /// <param name="method">The method.</param>
    /// <returns>True when what a new hook counts is no longer the body of the game.</returns>
    public static bool ChangesBody(ResolvedProject resolved, MethodKey method) =>
        Patched(resolved, method).Exists(static hook => hook is not ModifyHook { RemoveCount: 0, Instructions.IsDefaultOrEmpty: true });

    // The base of a hook is found by name. A disabled base is not among the hooks, so the hook stands alone and what is above that base does not reach it.
    internal static bool IsSkipped(HookDefinition hook, Dictionary<string, HookDefinition> byName)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        for (var current = hook; ;)
        {
            if (current.Flagged || !visited.Add(current.Name))
            {
                return true;
            }

            if (current.BaseHookName is not { Length: > 0 } name || !byName.TryGetValue(name, out var parent))
            {
                return false;
            }

            current = parent;
        }
    }

    /// <summary>
    /// Gets the project as <paramref name="hook"/> sees it: with that hook switched on and not flagged, so that the engine takes it where it would go. The project itself
    /// when the hook is that already or is not in it.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <param name="hook">The hook; null changes nothing.</param>
    /// <returns>The project to merge.</returns>
    public static Project WithHookOn(Project project, HookId? hook)
    {
        if (hook is not { } id || HookEdits.Find(project, id) is not { Hook: { } found } || (!found.Disabled && !found.Flagged))
        {
            return project;
        }

        return project with
        {
            Layers =
            [
                .. project.Layers.Select(layer => layer with
                {
                    Manifests =
                    [
                        .. layer.Manifests.Select(manifest => manifest with
                        {
                            Hooks = [.. manifest.Hooks.Select(each => each.Id == id ? each with { Disabled = false, Flagged = false, FlagReason = null } : each)],
                        }),
                    ],
                }),
            ],
        };
    }

    /// <summary>
    /// What names the method of a hook: two hooks are on one method (<see cref="IsOn"/>) when this is equal for them.
    /// </summary>
    /// <param name="hook">The hook.</param>
    /// <returns>A key to group hooks by.</returns>
    public static (string Assembly, string Type, string Name, MethodExposure Exposure, string Parameters, string Returned) MethodOf(HookDefinition hook) =>
        (hook.AssemblyName.ToUpperInvariant(), hook.TypeName, hook.Signature.Name, hook.Signature.Exposure, string.Join(',', hook.Signature.Parameters),
            IsConversion(hook.Signature.Name) ? hook.Signature.ReturnType : string.Empty);

    private static bool IsConversion(string method) => method is "op_Implicit" or "op_Explicit";

    // Name, exposure and parameters name a method, as the engine looks it up (AssemblyIndex.FindMethod): a hook may carry a stale return type.
    // Only the conversion operators are told apart by their return type.
    private static bool IsOn(HookDefinition hook, MethodKey method) =>
        string.Equals(hook.AssemblyName, method.AssemblyName, StringComparison.OrdinalIgnoreCase)
        && string.Equals(hook.TypeName, method.TypeName, StringComparison.Ordinal)
        && string.Equals(hook.Signature.Name, method.Signature.Name, StringComparison.Ordinal)
        && hook.Signature.Exposure == method.Signature.Exposure
        && hook.Signature.Parameters.SequenceEqual(method.Signature.Parameters, StringComparer.Ordinal)
        && (!IsConversion(method.Signature.Name) || string.Equals(hook.Signature.ReturnType, method.Signature.ReturnType, StringComparison.Ordinal));
}
