using System.Collections.Immutable;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Layers;

/// <summary>
/// Merges the layer stack of a project into its effective hooks, modifiers and new fields. A pure function of the project; conflicts are returned as diagnostics, not thrown.
/// <list type="bullet">
/// <item>A higher-layer hook with the same identity (<see cref="HookDefinition.Id"/>, or <see cref="HookId.From"/> when empty) replaces the lower one, or removes it
/// when <see cref="HookDefinition.Disabled"/>. A new id is matched by (assembly, <see cref="HookDefinition.Name"/>), because a v1 file recomputes ids.
/// Of several effective hooks with one name only the one from the highest layer is kept.</item>
/// <item>Hooks apply by layer, then <see cref="HookDefinition.Order"/>, then id; <see cref="Layer.Role"/> plays no part. An overriding hook takes the slot of the
/// lowest hook with its identity, so <c>IndexBase.Modified</c> indices stay valid. Clone chains are ordered as the legacy engine does, see <c>HookOrdering.Arrange</c>.</item>
/// <item>All modifiers or new fields of one (assembly, type, name) come from the highest layer that has any.</item>
/// </list>
/// </summary>
public sealed class LayerMerger
{
    /// <summary>
    /// Merges the layers of a project.
    /// </summary>
    /// <param name="project">The project; its layers are listed lowest first.</param>
    /// <returns>The effective manifests ordered by assembly name, and the conflicts found.</returns>
#pragma warning disable CA1822 // The shared contract makes Merge an instance method so callers can hold and substitute a merger.
    public ResolvedProject Merge(Project project) => MergeCore(project, includeDisabled: false);

    /// <summary>
    /// Merges the layers like <see cref="Merge(Project)"/> but keeps the <see cref="HookDefinition.Disabled"/> hooks, ordered as if enabled, so that an editor can
    /// list and re-enable them. <b>For listing only: the result must never be passed to the patch engine or to an exporter.</b> Its diagnostics are not meant to be shown.
    /// </summary>
    /// <param name="project">The project; its layers are listed lowest first.</param>
    /// <returns>The effective manifests, disabled hooks included.</returns>
    public ResolvedProject MergeIncludingDisabled(Project project) => MergeCore(project, includeDisabled: true);

    /// <summary>
    /// The disabled hooks that are the effective version of their identity, which a patch and an export leave out.
    /// Unlike <see cref="MergeIncludingDisabled(Project)"/> no hook is dropped for sharing its name with another.
    /// </summary>
    /// <param name="project">The project; its layers are listed lowest first.</param>
    /// <returns>The disabled hooks, in the order of their layers and slots.</returns>
    public ImmutableArray<HookDefinition> DisabledHooks(Project project)
    {
        ArgumentNullException.ThrowIfNull(project);

        var layers = Items(project.Layers);
        var effective = SelectHooks(layers, AssemblyNames.Collect(layers), [], includeDisabled: true);

        return [.. effective.Values.Where(static c => c.Hook.Disabled).Order(Comparer<MergeCandidate>.Create(MergeCandidate.Compare)).Select(static c => c.Hook)];
    }

    private ResolvedProject MergeCore(Project project, bool includeDisabled)
#pragma warning restore CA1822
    {
        ArgumentNullException.ThrowIfNull(project);

        var layers = Items(project.Layers);
        var diagnostics = new List<Diagnostic>();
        var assemblies = AssemblyNames.Collect(layers);

        var effective = SelectHooks(layers, assemblies, diagnostics, includeDisabled);
        RemoveDuplicateNames(effective, assemblies, diagnostics);
        var modifiers = MergeByKey(layers, static m => m.Modifiers, static m => (m.AssemblyName, m.TypeName, m.Name), assemblies);
        var fields = MergeByKey(layers, static m => m.Fields, static f => (f.AssemblyName, f.TypeName, f.Name), assemblies);

        var hooksByAssembly = new Dictionary<string, List<MergeCandidate>>(StringComparer.Ordinal);
        foreach (var candidate in effective.Values)
        {
            var assembly = assemblies.Canonical(candidate.Hook.AssemblyName);
            if (!hooksByAssembly.TryGetValue(assembly, out var list))
            {
                list = [];
                hooksByAssembly.Add(assembly, list);
            }

            list.Add(candidate);
        }

        var manifests = ImmutableArray.CreateBuilder<ResolvedManifest>();
        foreach (var assembly in assemblies.Sorted)
        {
            var ordered = hooksByAssembly.TryGetValue(assembly, out var hooks)
                ? HookOrdering.Arrange(hooks, assembly, diagnostics)
                : [];
            HookOrdering.ReportPositionConflicts(ordered, assembly, diagnostics);

            manifests.Add(new ResolvedManifest(
                assembly,
                [.. ordered.Select(static c => new ResolvedHook(c.Hook, c.LayerName) { LayerIndex = c.LayerIndex, OverriddenLayerIndex = c.OverriddenLayerIndex })],
                modifiers.TryGetValue(assembly, out var assemblyModifiers) ? SortModifiers(assemblyModifiers) : [],
                fields.TryGetValue(assembly, out var assemblyFields) ? SortFields(assemblyFields) : []));
        }

        return new ResolvedProject(project, manifests.ToImmutable(), [.. diagnostics]);
    }

    private static ReadOnlySpan<T> Span<T>(ImmutableArray<T> items) => items.IsDefault ? [] : items.AsSpan();

    private static ImmutableArray<T> Items<T>(ImmutableArray<T> items) => items.IsDefault ? [] : items;

    private static string KeyOf(HookDefinition hook) =>
        string.IsNullOrEmpty(hook.Id.Value)
            ? HookId.From(hook.AssemblyName, hook.TypeName, hook.Signature, hook.Name).Value
            : hook.Id.Value;

    /// <summary>
    /// Applies the layers bottom to top and returns the winning hook per identity with the slot it is ordered by. A hook with a new id but the current
    /// (assembly, <see cref="HookDefinition.Name"/>) of a lower-layer hook takes that identity (OXP1106).
    /// </summary>
    private static Dictionary<string, MergeCandidate> SelectHooks(ImmutableArray<Layer> layers, AssemblyNames assemblies, List<Diagnostic> diagnostics, bool includeDisabled)
    {
        var effective = new Dictionary<string, MergeCandidate>(StringComparer.Ordinal);

        // The slot of the lowest enabled hook of each identity; it survives a disable, so a hook switched off in one layer and back
        // on in a higher one still sorts where the original did.
        var slots = new Dictionary<string, MergeSlot>(StringComparer.Ordinal);

        // Every identity of the lower layers (also disabled ones), and the current (assembly, Name) of each with its reverse map.
        var known = new HashSet<string>(StringComparer.Ordinal);
        var nameOf = new Dictionary<string, (string Assembly, string Name)>(StringComparer.Ordinal);
        var byName = new Dictionary<(string Assembly, string Name), string>();

        // The highest layer so far that has each identity, enabled or not.
        var highest = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var layerIndex = 0; layerIndex < layers.Length; layerIndex++)
        {
            var layer = layers[layerIndex];
            var inLayer = CollectLayer(layer, layerIndex, diagnostics);

            // Ids this layer names directly; a name match never takes an identity the layer already addresses by id.
            var claimed = new HashSet<string>(inLayer.Select(static c => c.Hook.Id.Value), StringComparer.Ordinal);
            var keys = new List<(MergeCandidate Candidate, string Key)>(inLayer.Count);
            foreach (var candidate in inLayer)
            {
                var key = candidate.Hook.Id.Value;
                var name = (assemblies.Canonical(candidate.Hook.AssemblyName), candidate.Hook.Name);
                if (!known.Contains(key) && byName.TryGetValue(name, out var lowerKey) && claimed.Add(lowerKey))
                {
                    diagnostics.Add(new Diagnostic(
                        DiagnosticCodes.HookMatchedByName,
                        Severity.Warning,
                        $"Layer '{layer.Name}' hook '{candidate.Hook.Name}' has id {key}, which no lower layer has; it was matched by name to the hook "
                        + $"with id {lowerKey}: the id changed because the signature changed.",
                        candidate.Hook.Id,
                        name.Item1,
                        Source: layer.Name));
                    key = lowerKey;
                }

                keys.Add((candidate, key));
                if (includeDisabled || !candidate.Hook.Disabled)
                {
                    slots.TryAdd(key, candidate.Slot);
                    effective[key] = candidate with { Slot = slots[key], OverriddenLayerIndex = highest.TryGetValue(key, out var lower) ? lower : null };
                }
                else if (!effective.Remove(key) && layerIndex > 0)
                {
                    diagnostics.Add(new Diagnostic(
                        DiagnosticCodes.OverrideOfMissingHook,
                        Severity.Warning,
                        $"Layer '{layer.Name}' disables hook '{candidate.Hook.Name}' but no lower layer has it any more.",
                        candidate.Hook.Id,
                        candidate.Hook.AssemblyName,
                        Source: layer.Name));
                }
            }

            // Only now, so that a name match always refers to a lower layer.
            foreach (var (candidate, key) in keys)
            {
                known.Add(key);
                highest[key] = layerIndex;
                var name = (assemblies.Canonical(candidate.Hook.AssemblyName), candidate.Hook.Name);
                if (nameOf.TryGetValue(key, out var previous) && previous != name && byName.TryGetValue(previous, out var owner) && owner == key)
                {
                    byName.Remove(previous);
                }

                nameOf[key] = name;
                byName[name] = key;
            }
        }

        return effective;
    }

    /// <summary>
    /// Keeps one effective hook per (assembly, <c>Name</c>), the one from the highest layer (ties broken by application order), because clone links
    /// (<see cref="HookDefinition.BaseHookName"/>) need the name to be unique. Each dropped group is reported as OXP1107.
    /// </summary>
    private static void RemoveDuplicateNames(Dictionary<string, MergeCandidate> effective, AssemblyNames assemblies, List<Diagnostic> diagnostics)
    {
        var groups = effective
            .GroupBy(pair => (Assembly: assemblies.Canonical(pair.Value.Hook.AssemblyName), pair.Value.Hook.Name))
            .Where(static g => g.Skip(1).Any())
            .OrderBy(static g => g.Key.Assembly, StringComparer.Ordinal)
            .ThenBy(static g => g.Key.Name, StringComparer.Ordinal)
            .ToList();
        foreach (var group in groups)
        {
            var ranked = group
                .OrderByDescending(static pair => pair.Value.LayerIndex)
                .ThenBy(static pair => pair.Value, Comparer<MergeCandidate>.Create(MergeCandidate.Compare))
                .ToList();
            var kept = ranked[0].Value;
            foreach (var (key, _) in ranked.Skip(1))
            {
                effective.Remove(key);
            }

            var dropped = string.Join(", ", ranked.Skip(1).Select(static pair => $"{pair.Value.Hook.Id} from layer '{pair.Value.LayerName}'"));
            diagnostics.Add(new Diagnostic(
                DiagnosticCodes.DuplicateEffectiveHookName,
                Severity.Error,
                $"Several hooks of '{group.Key.Assembly}' are named '{group.Key.Name}' after the merge; the hook names must be unique. "
                + $"Kept {kept.Hook.Id} from layer '{kept.LayerName}', dropped {dropped}.",
                kept.Hook.Id,
                group.Key.Assembly,
                Source: kept.LayerName));
        }
    }

    /// <summary>
    /// The hooks of one layer, one per identity, sorted by <see cref="MergeCandidate.Compare"/> so that diagnostics do not depend on how
    /// the file listed them. The id is filled in. Of several hooks with one identity the lowest <c>Order</c> is kept (and OXP1105
    /// reported); ties are broken by an ordinal comparison of assembly, type, method name, <c>Name</c>, <c>HookName</c> and injection
    /// index, so the winner does not depend on the listing order.
    /// </summary>
    private static List<MergeCandidate> CollectLayer(Layer layer, int layerIndex, List<Diagnostic> diagnostics)
    {
        var byKey = new Dictionary<string, MergeCandidate>(StringComparer.Ordinal);
        var duplicates = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var manifest in Items(layer.Manifests))
        {
            foreach (var hook in Span(manifest.Hooks))
            {
                var key = KeyOf(hook);
                var candidate = new MergeCandidate(
                    string.IsNullOrEmpty(hook.Id.Value) ? hook with { Id = new HookId(key) } : hook,
                    layerIndex,
                    layer.Name,
                    new MergeSlot(layerIndex, hook.Order));
                if (!byKey.TryGetValue(key, out var existing))
                {
                    byKey.Add(key, candidate);
                    continue;
                }

                duplicates.Add(key);
                if (CompareDuplicates(candidate.Hook, existing.Hook) < 0)
                {
                    byKey[key] = candidate;
                }
            }
        }

        foreach (var key in duplicates)
        {
            var kept = byKey[key].Hook;
            diagnostics.Add(new Diagnostic(
                DiagnosticCodes.DuplicateHookInLayer,
                Severity.Warning,
                $"Layer '{layer.Name}' has several hooks with the identity of '{kept.Name}'; only the one with the lowest order is used.",
                kept.Id,
                kept.AssemblyName,
                Source: layer.Name));
        }

        var result = new List<MergeCandidate>(byKey.Values);
        result.Sort(MergeCandidate.Compare);

        return result;
    }

    private static int CompareDuplicates(HookDefinition left, HookDefinition right)
    {
        var byOrder = left.Order.CompareTo(right.Order);
        if (byOrder != 0)
        {
            return byOrder;
        }

        var byText = string.CompareOrdinal(left.AssemblyName, right.AssemblyName);
        if (byText == 0)
        {
            byText = string.CompareOrdinal(left.TypeName, right.TypeName);
        }

        if (byText == 0)
        {
            byText = string.CompareOrdinal(left.Signature.Name, right.Signature.Name);
        }

        if (byText == 0)
        {
            byText = string.CompareOrdinal(left.Name, right.Name);
        }

        if (byText == 0)
        {
            byText = string.CompareOrdinal(left.HookName, right.HookName);
        }

        if (byText != 0)
        {
            return byText;
        }

        var leftIndex = HookOrdering.TryGetPosition(left, out var l, out _) ? l : int.MinValue;
        var rightIndex = HookOrdering.TryGetPosition(right, out var r, out _) ? r : int.MinValue;

        return leftIndex.CompareTo(rightIndex);
    }

    /// <summary>
    /// For every key the entries of the highest layer that has the key, grouped by canonical assembly name.
    /// </summary>
    private static Dictionary<string, List<T>> MergeByKey<T>(
        ImmutableArray<Layer> layers,
        Func<Manifest, ImmutableArray<T>> itemsOf,
        Func<T, (string Assembly, string Type, string Name)> keyOf,
        AssemblyNames assemblies)
        where T : class
    {
        var groups = new Dictionary<(string, string, string), List<T>>();
        foreach (var layer in layers)
        {
            var inLayer = new Dictionary<(string, string, string), List<T>>();
            foreach (var manifest in Items(layer.Manifests))
            {
                foreach (var item in Span(itemsOf(manifest)))
                {
                    var (assembly, type, name) = keyOf(item);
                    var key = (assemblies.Canonical(assembly), type, name);
                    if (!inLayer.TryGetValue(key, out var list))
                    {
                        list = [];
                        inLayer.Add(key, list);
                    }

                    if (!list.Contains(item))
                    {
                        list.Add(item);
                    }
                }
            }

            foreach (var (key, list) in inLayer)
            {
                groups[key] = list;
            }
        }

        var byAssembly = new Dictionary<string, List<T>>(StringComparer.Ordinal);
        foreach (var ((assembly, _, _), list) in groups)
        {
            if (!byAssembly.TryGetValue(assembly, out var all))
            {
                all = [];
                byAssembly.Add(assembly, all);
            }

            all.AddRange(list);
        }

        return byAssembly;
    }

    private static ImmutableArray<ModifierDefinition> SortModifiers(List<ModifierDefinition> modifiers) =>
        [.. modifiers
            .OrderBy(static m => m.TypeName, StringComparer.Ordinal)
            .ThenBy(static m => m.Name, StringComparer.Ordinal)
            .ThenBy(static m => m.Type)
            .ThenBy(static m => m.Signature.FullTypeName, StringComparer.Ordinal)
            .ThenBy(static m => string.Join(',', Items(m.Signature.Parameters)), StringComparer.Ordinal)
            .ThenBy(static m => string.Join(',', Items(m.Signature.Exposure)), StringComparer.Ordinal)
            .ThenBy(static m => string.Join(',', Items(m.TargetExposure)), StringComparer.Ordinal)
            .ThenBy(static m => m.MsilHash, StringComparer.Ordinal)];

    private static ImmutableArray<NewField> SortFields(List<NewField> fields) =>
        [.. fields
            .OrderBy(static f => f.TypeName, StringComparer.Ordinal)
            .ThenBy(static f => f.Name, StringComparer.Ordinal)
            .ThenBy(static f => f.FieldType, StringComparer.Ordinal)];

    /// <summary>
    /// Assembly file names compared ignoring case; the ordinal-smallest spelling seen is the canonical one.
    /// </summary>
    private sealed class AssemblyNames
    {
        private readonly Dictionary<string, string> _canonical = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The canonical names in ascending ordinal order.
        /// </summary>
        public IEnumerable<string> Sorted => _canonical.Values.Order(StringComparer.Ordinal);

        public static AssemblyNames Collect(ImmutableArray<Layer> layers)
        {
            var names = new AssemblyNames();
            foreach (var layer in layers)
            {
                foreach (var manifest in Items(layer.Manifests))
                {
                    names.Add(manifest.AssemblyName);
                    foreach (var hook in Span(manifest.Hooks))
                    {
                        names.Add(hook.AssemblyName);
                    }

                    foreach (var modifier in Span(manifest.Modifiers))
                    {
                        names.Add(modifier.AssemblyName);
                    }

                    foreach (var field in Span(manifest.Fields))
                    {
                        names.Add(field.AssemblyName);
                    }
                }
            }

            return names;
        }

        public string Canonical(string name) => _canonical.TryGetValue(name, out var canonical) ? canonical : name;

        private void Add(string name)
        {
            if (!_canonical.TryGetValue(name, out var existing) || string.CompareOrdinal(name, existing) < 0)
            {
                _canonical[name] = name;
            }
        }
    }
}
