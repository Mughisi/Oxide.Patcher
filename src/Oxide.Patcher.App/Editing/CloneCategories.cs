using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Editing;

/// <summary>
/// Keeps the category of a clone (a hook that builds on another, <see cref="HookDefinition.BaseHookName"/>) that of the first hook of its chain, over all layers.
/// Hooks in a circular chain, and a hook whose base is not there, set their own category.
/// </summary>
internal static class CloneCategories
{
    /// <summary>
    /// The first hook of the chain of every hook that builds on another.
    /// </summary>
    /// <param name="listing">The merged project, disabled hooks included (<see cref="ProjectSession.Listing"/>).</param>
    /// <returns>By the id of the clone; a hook that sets its own category is not in it.</returns>
    public static Dictionary<HookId, HookDefinition> FirstHooks(ResolvedProject listing)
    {
        var result = new Dictionary<HookId, HookDefinition>();
        foreach (var manifest in listing.Manifests)
        {
            var byName = new Dictionary<string, HookDefinition>(StringComparer.Ordinal);
            foreach (var resolved in manifest.Hooks)
            {
                byName.TryAdd(resolved.Hook.Name, resolved.Hook);
            }

            foreach (var resolved in manifest.Hooks)
            {
                if (FirstOf(resolved.Hook, byName) is { } first)
                {
                    result.TryAdd(resolved.Hook.Id, first);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Gives every clone the category of its first hook. Only the version that applies is changed, and never in a read-only layer.
    /// </summary>
    /// <param name="project">The project; it is not changed.</param>
    /// <returns>The aligned project (<paramref name="project"/> itself when nothing differs) and how many clones changed.</returns>
    public static (Project Project, int Count) Align(Project project)
    {
        var listing = new LayerMerger().MergeIncludingDisabled(project);
        var first = FirstHooks(listing);

        return SetEffective(project, Versions(listing).Where(version => first.ContainsKey(version.Hook.Id)), version => first[version.Hook.Id].Category);
    }

    /// <summary>
    /// <see cref="Align"/> for one chain, the one the hook <paramref name="id"/> is in: what an edit calls that gives its first hook another category, or makes another version
    /// of a hook of it apply.
    /// </summary>
    /// <param name="project">The project; it is not changed.</param>
    /// <param name="id">A hook of the chain.</param>
    /// <returns>The project, <paramref name="project"/> itself when nothing differs.</returns>
    public static Project AlignChain(Project project, HookId id)
    {
        var listing = new LayerMerger().MergeIncludingDisabled(project);
        var first = FirstHooks(listing);
        var head = first.TryGetValue(id, out var found) ? found.Id : id;

        return SetEffective(project, Versions(listing).Where(version => first.TryGetValue(version.Hook.Id, out var own) && own.Id == head), version => first[version.Hook.Id].Category)
            .Project;
    }

    private static HookDefinition? FirstOf(HookDefinition hook, Dictionary<string, HookDefinition> byName)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal) { hook.Name };
        var current = hook;
        while (current.BaseHookName is { Length: > 0 } baseName && byName.TryGetValue(baseName, out var found))
        {
            if (!visited.Add(baseName))
            {
                return null;
            }

            current = found;
        }

        return ReferenceEquals(current, hook) ? null : current;
    }

    private static IEnumerable<ResolvedHook> Versions(ResolvedProject listing) => listing.Manifests.SelectMany(static manifest => manifest.Hooks);

    private static (string Assembly, string Name) NameOf(HookDefinition hook) => (hook.AssemblyName.ToUpperInvariant(), hook.Name);

    // Sets the categories of the listed versions in the layers they apply from.
    private static (Project Project, int Count) SetEffective(Project project, IEnumerable<ResolvedHook> versions, Func<ResolvedHook, string?> categoryOf)
    {
        var wanted = new Dictionary<(int LayerIndex, HookId Id), string?>();
        foreach (var version in versions)
        {
            wanted.TryAdd((version.LayerIndex, version.Hook.Id), categoryOf(version));
        }

        return wanted.Count == 0
            ? (project, 0)
            : Set(project, (layerIndex, hook) => ProjectSession.IdOf(hook) is var id && wanted.TryGetValue((layerIndex, id), out var category) ? (id, category) : null);
    }

    // Gives every stored hook of the writable layers the category the target has for it. The count is of the members of which a version changed.
    private static (Project Project, int Count) Set(Project project, Func<int, HookDefinition, (HookId Member, string? Category)?> targetOf)
    {
        var changed = new HashSet<HookId>();
        var layers = project.Layers;
        for (var layerIndex = 0; layerIndex < layers.Length; layerIndex++)
        {
            if (layers[layerIndex].ReadOnly)
            {
                continue;
            }

            var manifests = layers[layerIndex].Manifests;
            for (var manifestIndex = 0; manifestIndex < manifests.Length; manifestIndex++)
            {
                var hooks = manifests[manifestIndex].Hooks;
                for (var hookIndex = 0; hookIndex < hooks.Length; hookIndex++)
                {
                    var hook = hooks[hookIndex];
                    if (targetOf(layerIndex, hook) is not { } target || string.Equals(hook.Category ?? string.Empty, target.Category ?? string.Empty, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    hooks = hooks.SetItem(hookIndex, hook with { Category = string.IsNullOrEmpty(target.Category) ? null : target.Category });
                    changed.Add(target.Member);
                }

                if (hooks != manifests[manifestIndex].Hooks)
                {
                    manifests = manifests.SetItem(manifestIndex, manifests[manifestIndex] with { Hooks = hooks });
                }
            }

            if (manifests != layers[layerIndex].Manifests)
            {
                layers = layers.SetItem(layerIndex, layers[layerIndex] with { Manifests = manifests });
            }
        }

        return changed.Count == 0 ? (project, 0) : (project with { Layers = layers }, changed.Count);
    }
}
