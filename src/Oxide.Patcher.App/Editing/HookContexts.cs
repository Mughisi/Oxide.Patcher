using System.Collections.Immutable;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Editing;

/// <summary>
/// Context fingerprints computed for hooks (<see cref="HookDefinition.ContextFingerprint"/>), each held for the place the hook was at when it was computed
/// (<see cref="HookPositionKey"/>), until they are put into a project.
/// <para>
/// Not thread-safe.
/// </para>
/// </summary>
public sealed class HookContexts
{
    private readonly Dictionary<HookPositionKey, string> _recorded;

    /// <summary>
    /// Creates an empty set.
    /// </summary>
    public HookContexts() => _recorded = [];

    private HookContexts(Dictionary<HookPositionKey, string> recorded) => _recorded = recorded;

    /// <summary>
    /// Holds the fingerprints of hooks. A later one for the same place replaces an earlier one.
    /// </summary>
    /// <param name="project">The project the fingerprints were computed from: it says where each hook was.</param>
    /// <param name="stamps">The fingerprint of each hook; one for a hook the merged project does not have, or that has no injection index, is ignored.</param>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> or <paramref name="stamps"/> is null.</exception>
    public void Record(Project project, IEnumerable<(HookId Id, string Fingerprint)> stamps)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(stamps);

        var hooks = new LayerMerger().Merge(project).Manifests
            .SelectMany(static manifest => manifest.Hooks)
            .ToLookup(static resolved => resolved.Hook.Id, static resolved => resolved.Hook);
        foreach (var (id, fingerprint) in stamps)
        {
            // An id that two assemblies share does not say which of the two was stamped.
            if (hooks[id].ToList() is [var hook] && KeyOf(hook) is { } key)
            {
                _recorded[key] = fingerprint;
            }
        }
    }

    /// <summary>
    /// Gives every hook that has no fingerprint the one held for the place it is at now. Hooks in a read-only layer are left alone.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <returns>The project with the fingerprints; <paramref name="project"/> itself when none applies.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> is null.</exception>
    public Project Apply(Project project)
    {
        ArgumentNullException.ThrowIfNull(project);

        return Apply(project, new Dictionary<HookDefinition, HookDefinition>(ReferenceEqualityComparer.Instance));
    }

    /// <summary>
    /// <see cref="Apply(Project)"/> for one of several projects that share hook records, which go on sharing them.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <param name="filled">The hooks filled so far, by the record each was made from; the same dictionary for all of the projects.</param>
    /// <returns>The project with the fingerprints; <paramref name="project"/> itself when none applies.</returns>
    internal Project Apply(Project project, Dictionary<HookDefinition, HookDefinition> filled)
    {
        ImmutableArray<Layer>.Builder? layers = null;
        for (var i = 0; i < project.Layers.Length; i++)
        {
            var layer = Apply(project.Layers[i], filled);
            if (!ReferenceEquals(layer, project.Layers[i]))
            {
                layers ??= project.Layers.ToBuilder();
                layers[i] = layer;
            }
        }

        return layers is null ? project : project with { Layers = layers.DrainToImmutable() };
    }

    /// <summary>
    /// <see cref="Apply(Project, Dictionary{HookDefinition, HookDefinition})"/> for one layer.
    /// </summary>
    /// <param name="layer">The layer.</param>
    /// <param name="filled">The hooks filled so far, by the record each was made from.</param>
    /// <returns>The layer with the fingerprints; <paramref name="layer"/> itself when none applies.</returns>
    internal Layer Apply(Layer layer, Dictionary<HookDefinition, HookDefinition> filled)
    {
        if (layer.ReadOnly || _recorded.Count == 0)
        {
            return layer;
        }

        ImmutableArray<Manifest>.Builder? manifests = null;
        for (var i = 0; i < layer.Manifests.Length; i++)
        {
            var manifest = layer.Manifests[i];
            ImmutableArray<HookDefinition>.Builder? hooks = null;
            for (var j = 0; j < manifest.Hooks.Length; j++)
            {
                if (Fill(manifest.Hooks[j], filled) is { } hook)
                {
                    hooks ??= manifest.Hooks.ToBuilder();
                    hooks[j] = hook;
                }
            }

            if (hooks is not null)
            {
                manifests ??= layer.Manifests.ToBuilder();
                manifests[i] = manifest with { Hooks = hooks.DrainToImmutable() };
            }
        }

        return manifests is null ? layer : layer with { Manifests = manifests.DrainToImmutable() };
    }

    /// <summary>
    /// The project with no context fingerprint at all, to compare two projects by everything else.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <returns>The project without them.</returns>
    internal static Project Without(Project project) => project with
    {
        Layers =
        [
            .. project.Layers.Select(static layer => layer with
            {
                Manifests =
                [
                    .. layer.Manifests.Select(static manifest => manifest with { Hooks = [.. manifest.Hooks.Select(static hook => hook with { ContextFingerprint = null })] }),
                ],
            }),
        ],
    };

    /// <summary>
    /// A set of its own with what is held now.
    /// </summary>
    /// <returns>The copy.</returns>
    internal HookContexts Copy() => new(new Dictionary<HookPositionKey, string>(_recorded));

    // The hook with its fingerprint; null when it has one, or none is held for where it is.
    private HookDefinition? Fill(HookDefinition hook, Dictionary<HookDefinition, HookDefinition> filled)
    {
        if (filled.TryGetValue(hook, out var known))
        {
            return known;
        }

        if (hook.ContextFingerprint is not null || KeyOf(hook) is not { } key || !_recorded.TryGetValue(key, out var fingerprint))
        {
            return null;
        }

        return filled[hook] = hook with { ContextFingerprint = fingerprint };
    }

    private static HookPositionKey? KeyOf(HookDefinition hook)
    {
        if (HookEdits.PlaceOf(hook) is not { } place)
        {
            return null;
        }

        var signature = hook.Signature;
        var parameters = signature.Parameters.IsDefault ? [] : signature.Parameters;
        var text = $"{signature.Exposure} {signature.ReturnType} {signature.Name}({string.Join(',', parameters)})";

        return new HookPositionKey(ProjectSession.IdOf(hook), hook.AssemblyName, hook.TypeName, text, place.Index, place.Base, place.Covered, hook.MsilHash);
    }
}
