using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using Mono.Cecil.Cil;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Editing;

/// <summary>
/// The hook editing operations: pure <c>Project -&gt; Project</c> functions for <see cref="ProjectSession.Apply(string, Func{Project, Project})"/>.
/// <para>
/// The hook edited is the occurrence of the <see cref="HookId"/> in the last layer that has it; in a <see cref="Layer.ReadOnly"/> layer this throws <see cref="InvalidOperationException"/>.
/// An edit that changes nothing returns the same <see cref="Project"/> instance.
/// An edit that changes the method, the injection index, what the index counts or how many instructions the hook covers clears <see cref="HookDefinition.ContextFingerprint"/>.
/// </para>
/// </summary>
public static class HookEdits
{
    private static readonly ImmutableArray<string> _knownOpCodes = BuildOpCodes();

    // Boxed once, so the property returns the same instance on every call.
    private static readonly IReadOnlyList<string> _knownOpCodeList = _knownOpCodes;

    /// <summary>
    /// The IL opcode names a Modify hook accepts, spelled as in the <c>.opj</c> format: the field names of Cecil's <c>OpCodes</c> in lower case, as the patch engine builds them.
    /// Sorted ordinally.
    /// </summary>
    public static IReadOnlyList<string> KnownOpCodes => _knownOpCodeList;

    /// <summary>
    /// The <see cref="HookKind"/> of <paramref name="hook"/>.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="hook"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="hook"/> is of a kind the editor does not know.</exception>
    public static HookKind KindOf(HookDefinition hook)
    {
        ArgumentNullException.ThrowIfNull(hook);

        return hook switch
        {
            SimpleHook => HookKind.Simple,
            ModifyHook => HookKind.Modify,
            InitOxideHook => HookKind.InitializeOxide,
            CSharpHook => HookKind.CSharp,
            _ => throw new ArgumentException($"Hook '{hook.Name}' is of an unknown kind ({hook.GetType().Name}).", nameof(hook)),
        };
    }

    /// <summary>
    /// Adds a hook on a method, applied after <paramref name="after"/>: a clone of it with none of its settings. It is a Modify hook without instructions after a Modify hook,
    /// else a Simple hook that calls its hook, continues and passes no arguments.
    /// <para>
    /// It is named after <paramref name="after"/> with <c> [patch]</c>, or <c>On</c> and the method's name, made unique with <c> (2)</c>, <c> (3)</c>, ...
    /// It goes last in the layer file <paramref name="layerIndex"/>, or that of <paramref name="after"/> when later; a read-only file is passed over for an earlier one,
    /// never back past that of <paramref name="after"/>.
    /// </para>
    /// </summary>
    /// <param name="project">The project to edit; it is not changed.</param>
    /// <param name="key">The method.</param>
    /// <param name="place">The injection index of the hook and what it counts.</param>
    /// <param name="msilHash">The hash of the method's body (Core's <c>MethodHasher.Hash</c>).</param>
    /// <param name="after">The last hook of the method that the patch engine applies; null when there is none.</param>
    /// <param name="layerIndex">The layer file that the hook is meant for.</param>
    /// <returns>The project with the hook, and the hook's identity (<see cref="HookId.From"/>).</returns>
    /// <exception cref="ArgumentNullException">An argument, or the signature of <paramref name="key"/>, is null.</exception>
    /// <exception cref="ArgumentException">The assembly or the type of <paramref name="key"/> is blank.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The index of <paramref name="place"/> is negative, or the project has no layer file <paramref name="layerIndex"/>.</exception>
    /// <exception cref="InvalidOperationException">The project has no layer file that can be written for the hook.</exception>
    public static (Project Project, HookId Id) AddToMethod(Project project, MethodKey key, NewHookPlace place, string msilHash, HookDefinition? after, int layerIndex)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(key.AssemblyName, nameof(key));
        ArgumentException.ThrowIfNullOrWhiteSpace(key.TypeName, nameof(key));
        ArgumentNullException.ThrowIfNull(key.Signature, nameof(key));
        ArgumentNullException.ThrowIfNull(msilHash);
        ArgumentOutOfRangeException.ThrowIfNegative(place.Index, nameof(place));

        layerIndex = LayerForNewHook(project, after, layerIndex);
        var layer = project.Layers[layerIndex];
        var manifestIndex = ManifestIndexOf(layer, key.AssemblyName);
        var manifest = manifestIndex < layer.Manifests.Length ? layer.Manifests[manifestIndex] : new Manifest(key.AssemblyName, [], [], []);

        var existing = project.Layers.SelectMany(static each => each.Manifests).SelectMany(static each => each.Hooks).ToList();
        // Also not a name that a hook waits for as its base, which may be gone: the new hook would be taken for it, and the two could build on each other.
        var names = existing.Select(static hook => hook.Name).Concat(existing.Select(static hook => hook.BaseHookName).OfType<string>()).ToHashSet(StringComparer.Ordinal);
        var ids = existing.Select(static hook => hook.Id).ToHashSet();
        var subject = "On" + HookSubject(key);
        var stem = after is null ? subject : Patched(after.Name);
        var hookName = after is null ? subject : Patched(after.HookName);
        var name = stem;
        var id = HookId.From(manifest.AssemblyName, key.TypeName, key.Signature, name);

        // A hook that was renamed keeps the identity its first name gave it, so the name alone does not tell.
        for (var number = 2; names.Contains(name) || ids.Contains(id); number++)
        {
            name = $"{stem} ({number.ToString(CultureInfo.InvariantCulture)})";
            id = HookId.From(manifest.AssemblyName, key.TypeName, key.Signature, name);
        }

        // The category of a chain is that of its first hook, see CloneCategories.
        var category = after is null ? null
            : CloneCategories.FirstHooks(new LayerMerger().MergeIncludingDisabled(project)).TryGetValue(after.Id, out var head) ? head.Category
            : after.Category;

        var order = NextOrder(layer);
        HookDefinition added = after is ModifyHook
            ? new ModifyHook(id, name, hookName, null, category, manifest.AssemblyName, key.TypeName, key.Signature, msilHash, false, null, after.Name, order, null)
            {
                InjectionIndex = place.Index,
                IndexBase = place.Base,
                Instructions = [],
            }
            : new SimpleHook(id, name, hookName, null, category, manifest.AssemblyName, key.TypeName, key.Signature, msilHash, false, null, after?.Name, order, null)
            {
                InjectionIndex = place.Index,
                IndexBase = place.Base,
                ReturnBehavior = ReturnBehavior.Continue,
                ArgumentBehavior = ArgumentBehavior.None,
                ArgumentString = string.Empty,
            };

        var changed = manifest with { Hooks = manifest.Hooks.Add(added) };
        var manifests = manifestIndex < layer.Manifests.Length ? layer.Manifests.SetItem(manifestIndex, changed) : layer.Manifests.Add(changed);

        return (project with { Layers = project.Layers.SetItem(layerIndex, layer with { Manifests = manifests }) }, id);
    }

    // The layer file a new hook goes to: the one asked for, never one before that of the hook it is applied after.
    private static int LayerForNewHook(Project project, HookDefinition? after, int wanted)
    {
        const string none = "Every layer of the project is read-only; no hook can be added.";
        if (project.Layers.IsEmpty)
        {
            throw new InvalidOperationException(none);
        }

        ArgumentOutOfRangeException.ThrowIfNegative(wanted, "layerIndex");
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(wanted, project.Layers.Length, "layerIndex");

        var first = after is not null && Find(project, after.Id) is { } found ? LayerIndexOf(project, found.Layer) : 0;
        var index = Math.Max(wanted, first);
        while (index >= first && project.Layers[index].ReadOnly)
        {
            index--;
        }

        return index >= first ? index : throw new InvalidOperationException(none);
    }

    // A name followed by " [patch]", which a name of a hook made this way already ends with (a number after it is left off too).
    private static string Patched(string name)
    {
        const string suffix = " [patch]";
        var stem = name;
        var numbered = stem.LastIndexOf(" (", StringComparison.Ordinal);
        if (numbered > 0 && stem[^1] == ')' && stem[..numbered].EndsWith(suffix, StringComparison.Ordinal)
            && int.TryParse(stem.AsSpan(numbered + 2, stem.Length - numbered - 3), NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            stem = stem[..numbered];
        }

        return stem.EndsWith(suffix, StringComparison.Ordinal) ? stem : stem + suffix;
    }

    // What the hook name says it is about: the method, or for a constructor the type, without what a method name cannot hold.
    private static string HookSubject(MethodKey key)
    {
        var kind = key.Signature.Name switch { ".ctor" => "Ctor", ".cctor" => "Cctor", _ => null };
        if (kind is null)
        {
            return key.Signature.Name;
        }

        var type = key.TypeName[(key.TypeName.LastIndexOfAny(['.', '/']) + 1)..];
        var arity = type.IndexOf('`', StringComparison.Ordinal);
        var name = string.Concat((arity < 0 ? type : type[..arity]).Where(static c => char.IsLetterOrDigit(c) || c == '_'));

        return (name.Length > 0 ? char.ToUpperInvariant(name[0]) + name[1..] : name) + kind;
    }

    /// <summary>
    /// Overrides the hook <paramref name="id"/> by copying the version that applies to the later layer file <paramref name="targetLayer"/>. The copy keeps the hook's place in the
    /// apply order, and removing it brings the earlier version back.
    /// </summary>
    /// <param name="project">The project to edit; it is not changed.</param>
    /// <param name="id">The hook.</param>
    /// <param name="targetLayer">The layer file of the override.</param>
    /// <returns>The project with the override.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> is null.</exception>
    /// <exception cref="ArgumentException">The hook is not found.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The project has no layer file <paramref name="targetLayer"/>.</exception>
    /// <exception cref="InvalidOperationException">The layer file does not come after the one the hook applies from, or is read-only.</exception>
    public static Project AddOverride(Project project, HookId id, int targetLayer)
    {
        ArgumentNullException.ThrowIfNull(project);

        var (layerIndex, manifestIndex, hookIndex) = Locate(project, id);
        CheckLayer(project, targetLayer);
        var hook = project.Layers[layerIndex].Manifests[manifestIndex].Hooks[hookIndex];

        return targetLayer > layerIndex
            ? Append(project, targetLayer, hook, id)
            : throw new InvalidOperationException($"An override of '{hook.Name}' goes into a layer file after '{project.Layers[layerIndex].Name}', which it applies from.");
    }

    /// <summary>
    /// Moves the hook <paramref name="id"/>, which only one file has, to the layer file <paramref name="targetLayer"/> (within <see cref="LayersFor"/>) and lists it last there.
    /// A manifest left with nothing is removed.
    /// </summary>
    /// <param name="project">The project to edit; it is not changed.</param>
    /// <param name="id">The hook.</param>
    /// <param name="targetLayer">The layer file.</param>
    /// <returns>The project with the hook in that file, or <paramref name="project"/> itself when it is there already.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> is null.</exception>
    /// <exception cref="ArgumentException">The hook is not found.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The project has no layer file <paramref name="targetLayer"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// Another layer file has a version of the hook, one of the two files is read-only, or the hook would come before the file of the hook it builds on or past that of a
    /// hook that builds on it.
    /// </exception>
    public static Project MoveToLayer(Project project, HookId id, int targetLayer)
    {
        ArgumentNullException.ThrowIfNull(project);

        var (layerIndex, manifestIndex, hookIndex) = Locate(project, id);
        CheckLayer(project, targetLayer);
        if (targetLayer == layerIndex)
        {
            return project;
        }

        var layer = WritableLayer(project, layerIndex, id);
        var manifest = layer.Manifests[manifestIndex];
        var hook = manifest.Hooks[hookIndex];
        if (project.Layers.Count(each => each.Manifests.Any(one => one.Hooks.Any(other => other.Id == id))) > 1)
        {
            throw new InvalidOperationException($"'{hook.Name}' has a version in another layer file; it cannot be moved.");
        }

        var (first, last) = LayersFor(project, id);
        if (targetLayer < first || targetLayer > last)
        {
            throw new InvalidOperationException($"'{hook.Name}' cannot move to '{project.Layers[targetLayer].Name}': it would no longer apply between the hooks it is linked with.");
        }

        var left = manifest with { Hooks = manifest.Hooks.RemoveAt(hookIndex) };
        var manifests = left is { Hooks.IsEmpty: true, Modifiers.IsEmpty: true, Fields.IsEmpty: true }
            ? layer.Manifests.RemoveAt(manifestIndex)
            : layer.Manifests.SetItem(manifestIndex, left);
        var without = project with { Layers = project.Layers.SetItem(layerIndex, layer with { Manifests = manifests }) };

        return Append(without, targetLayer, hook with { Order = NextOrder(without.Layers[targetLayer]) }, id);
    }

    /// <summary>
    /// The layer files the hook <paramref name="id"/> can be in: from the one of the hook it builds on (<see cref="HookDefinition.BaseHookName"/>) to the first one that
    /// has a hook building on it.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <param name="id">The hook.</param>
    /// <returns>The positions of the first and the last of them.</returns>
    /// <exception cref="ArgumentException">The hook is not found.</exception>
    internal static (int First, int Last) LayersFor(Project project, HookId id)
    {
        var (layerIndex, manifestIndex, hookIndex) = Locate(project, id);
        var hook = project.Layers[layerIndex].Manifests[manifestIndex].Hooks[hookIndex];
        var hooks = project.Layers
            .SelectMany(static (layer, index) => layer.Manifests.SelectMany(static manifest => manifest.Hooks).Select(each => (Hook: each, Layer: index)))
            .Where(each => each.Hook.Id != id && SameAssembly(each.Hook, hook))
            .ToList();
        var first = hooks.Where(each => string.Equals(each.Hook.Name, hook.BaseHookName, StringComparison.Ordinal)).Select(static each => each.Layer).DefaultIfEmpty(0).Max();
        var last = hooks.Where(each => string.Equals(each.Hook.BaseHookName, hook.Name, StringComparison.Ordinal)).Select(static each => each.Layer)
            .DefaultIfEmpty(project.Layers.Length - 1).Min();

        return (first, last);
    }

    private static void CheckLayer(Project project, int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index, "targetLayer");
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, project.Layers.Length, "targetLayer");
    }

    // The hook at the end of the manifest of its assembly in a layer file, which is made when the file has none.
    private static Project Append(Project project, int layerIndex, HookDefinition hook, HookId id)
    {
        var layer = WritableLayer(project, layerIndex, id);
        var manifestIndex = ManifestIndexOf(layer, hook.AssemblyName);
        var manifest = manifestIndex < layer.Manifests.Length ? layer.Manifests[manifestIndex] : new Manifest(hook.AssemblyName, [], [], []);
        var changed = manifest with { Hooks = manifest.Hooks.Add(hook) };
        var manifests = manifestIndex < layer.Manifests.Length ? layer.Manifests.SetItem(manifestIndex, changed) : layer.Manifests.Add(changed);

        return project with { Layers = project.Layers.SetItem(layerIndex, layer with { Manifests = manifests }) };
    }

    // The position of the manifest of an assembly; the number of manifests when the layer file has none.
    private static int ManifestIndexOf(Layer layer, string assemblyName)
    {
        var index = 0;
        while (index < layer.Manifests.Length && !string.Equals(layer.Manifests[index].AssemblyName, assemblyName, StringComparison.OrdinalIgnoreCase))
        {
            index++;
        }

        return index;
    }

    // The order of a hook that is listed last in its layer file, so that it is applied after every hook there.
    private static int NextOrder(Layer layer) => layer.Manifests.SelectMany(static each => each.Hooks).Select(static hook => hook.Order).DefaultIfEmpty(-1).Max() + 1;


    /// <summary>
    /// Removes the hook <paramref name="id"/> from the highest-priority layer that has it; a version under it then applies again, and its chain gets the category of its first hook.
    /// When no hook of the assembly has the removed name any more, hooks that build on it are relinked to the name that applies again, else to the removed hook's base, else to none.
    /// </summary>
    /// <param name="project">The project to edit; it is not changed.</param>
    /// <param name="id">The hook to remove.</param>
    /// <returns>The project without the hook.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> is null.</exception>
    /// <exception cref="ArgumentException">The hook is not found.</exception>
    /// <exception cref="InvalidOperationException">The hook's layer is read-only.</exception>
    public static Project RemoveHook(Project project, HookId id)
    {
        ArgumentNullException.ThrowIfNull(project);

        var (layerIndex, manifestIndex, hookIndex) = Locate(project, id);
        var layer = WritableLayer(project, layerIndex, id);
        var manifest = layer.Manifests[manifestIndex];
        var removed = manifest.Hooks[hookIndex];
        var manifests = layer.Manifests.SetItem(manifestIndex, manifest with { Hooks = manifest.Hooks.RemoveAt(hookIndex) });
        var without = project with { Layers = project.Layers.SetItem(layerIndex, layer with { Manifests = manifests }) };

        var names = without.Layers
            .SelectMany(static each => each.Manifests)
            .SelectMany(static each => each.Hooks)
            .Where(hook => SameAssembly(hook, removed))
            .Select(static hook => hook.Name)
            .ToHashSet(StringComparer.Ordinal);
        var result = without;
        if (!names.Contains(removed.Name))
        {
            var under = Find(without, id)?.Hook.Name;
            var target = under is not null && names.Contains(under) ? under : removed.BaseHookName is { } own && names.Contains(own) ? own : null;
            result = Relink(without, removed, target);
        }

        // A version that applies again can be in another category than the one it replaces had: its chain takes that of its first hook.
        return Beneath(without, removed) is { } revealed ? CloneCategories.AlignChain(result, ProjectSession.IdOf(revealed.Hook)) : result;
    }

    /// <summary>
    /// The version of a hook that applies once <paramref name="removed"/> is gone: the topmost hook with its identity, or else the topmost hook of its assembly with its
    /// name (the merge takes that for the same hook too).
    /// </summary>
    /// <param name="without">The project <see cref="RemoveHook"/> returned.</param>
    /// <param name="removed">The hook it removed.</param>
    /// <returns>The hook and its layer, or null when the hook is gone altogether.</returns>
    internal static (HookDefinition Hook, Layer Layer)? Beneath(Project without, HookDefinition removed)
    {
        if (Find(without, removed.Id) is { } same)
        {
            return same;
        }

        foreach (var layer in without.Layers.Reverse())
        {
            foreach (var hook in layer.Manifests.SelectMany(static each => each.Hooks))
            {
                if (SameAssembly(hook, removed) && string.Equals(hook.Name, removed.Name, StringComparison.Ordinal))
                {
                    return (hook, layer);
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Flags the hook <paramref name="id"/> (a patch run skips a flagged hook, and every hook that builds on it) or clears its flag.
    /// </summary>
    /// <param name="project">The project to edit; it is not changed.</param>
    /// <param name="id">The hook.</param>
    /// <param name="flagged">Whether the hook is flagged.</param>
    /// <param name="reason">Why it is flagged; ignored when the flag is cleared, which drops the stored reason.</param>
    /// <returns>A project with the flag set, or <paramref name="project"/> itself when the hook already is that way.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> is null.</exception>
    /// <exception cref="ArgumentException">The hook is not found.</exception>
    /// <exception cref="InvalidOperationException">The hook's layer is read-only.</exception>
    public static Project SetFlag(Project project, HookId id, bool flagged, string? reason = null)
    {
        ArgumentNullException.ThrowIfNull(project);

        return Edit(project, id, hook => hook with { Flagged = flagged, FlagReason = flagged ? reason : null });
    }

    private static bool SameAssembly(HookDefinition hook, HookDefinition other) => string.Equals(hook.AssemblyName, other.AssemblyName, StringComparison.OrdinalIgnoreCase);

    // Every hook that builds on the removed one builds on the target instead. A hook never becomes its own base.
    private static Project Relink(Project project, HookDefinition removed, string? target)
    {
        var layers = project.Layers;
        for (var layerIndex = 0; layerIndex < layers.Length; layerIndex++)
        {
            var manifests = layers[layerIndex].Manifests;
            for (var manifestIndex = 0; manifestIndex < manifests.Length; manifestIndex++)
            {
                var hooks = manifests[manifestIndex].Hooks;
                for (var hookIndex = 0; hookIndex < hooks.Length; hookIndex++)
                {
                    var hook = hooks[hookIndex];
                    if (SameAssembly(hook, removed) && string.Equals(hook.BaseHookName, removed.Name, StringComparison.Ordinal))
                    {
                        hooks = hooks.SetItem(hookIndex, hook with { BaseHookName = string.Equals(target, hook.Name, StringComparison.Ordinal) ? null : target });
                    }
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

        return layers == project.Layers ? project : project with { Layers = layers };
    }

    /// <summary>
    /// Replaces the hook <paramref name="id"/> with <paramref name="replacement"/>, in the same place of the same manifest.
    /// </summary>
    /// <param name="project">The project to edit; it is not changed.</param>
    /// <param name="id">The hook to replace.</param>
    /// <param name="replacement">The new hook; its <see cref="HookDefinition.Id"/> must equal <paramref name="id"/>.</param>
    /// <returns>A project with the hook replaced, or <paramref name="project"/> itself when <paramref name="replacement"/> equals the current hook.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The hook is not found, or <paramref name="replacement"/> has another id.</exception>
    /// <exception cref="InvalidOperationException">The hook's layer is read-only.</exception>
    public static Project ReplaceHook(Project project, HookId id, HookDefinition replacement)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(replacement);

        return Edit(project, id, _ => replacement);
    }

    /// <summary>
    /// Edits the Simple hook <paramref name="id"/> with <paramref name="edit"/>.
    /// </summary>
    /// <param name="project">The project to edit; it is not changed.</param>
    /// <param name="id">The hook to edit.</param>
    /// <param name="edit">Maps the current hook to the edited one (normally with a <c>with</c> expression); it must keep the id.</param>
    /// <returns>A project with the edited hook, or <paramref name="project"/> itself when the edit changes nothing.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The hook is not found or is not a Simple hook, or the edit changed the id.</exception>
    /// <exception cref="InvalidOperationException">The hook's layer is read-only, or <paramref name="edit"/> returned null.</exception>
    public static Project UpdateSimple(Project project, HookId id, Func<SimpleHook, SimpleHook> edit)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(edit);

        return Edit(project, id, hook => hook is SimpleHook simple
            ? edit(simple) ?? throw new InvalidOperationException($"The edit of hook '{hook.Name}' returned null.")
            : throw WrongKind(hook, HookKind.Simple));
    }

    /// <summary>
    /// Edits the Modify hook <paramref name="id"/> with <paramref name="edit"/>.
    /// </summary>
    /// <param name="project">The project to edit; it is not changed.</param>
    /// <param name="id">The hook to edit.</param>
    /// <param name="edit">Maps the current hook to the edited one (normally with a <c>with</c> expression); it must keep the id.</param>
    /// <returns>A project with the edited hook, or <paramref name="project"/> itself when the edit changes nothing.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The hook is not found or is not a Modify hook, or the edit changed the id.</exception>
    /// <exception cref="InvalidOperationException">The hook's layer is read-only, or <paramref name="edit"/> returned null.</exception>
    public static Project UpdateModify(Project project, HookId id, Func<ModifyHook, ModifyHook> edit)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(edit);

        return Edit(project, id, hook => hook is ModifyHook modify
            ? edit(modify) ?? throw new InvalidOperationException($"The edit of hook '{hook.Name}' returned null.")
            : throw WrongKind(hook, HookKind.Modify));
    }

    /// <summary>
    /// Edits the Initialize Oxide hook <paramref name="id"/> with <paramref name="edit"/>.
    /// </summary>
    /// <param name="project">The project to edit; it is not changed.</param>
    /// <param name="id">The hook to edit.</param>
    /// <param name="edit">Maps the current hook to the edited one (normally with a <c>with</c> expression); it must keep the id.</param>
    /// <returns>A project with the edited hook, or <paramref name="project"/> itself when the edit changes nothing.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The hook is not found or is not an Initialize Oxide hook, or the edit changed the id.</exception>
    /// <exception cref="InvalidOperationException">The hook's layer is read-only, or <paramref name="edit"/> returned null.</exception>
    public static Project UpdateInitOxide(Project project, HookId id, Func<InitOxideHook, InitOxideHook> edit)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(edit);

        return Edit(project, id, hook => hook is InitOxideHook initialize
            ? edit(initialize) ?? throw new InvalidOperationException($"The edit of hook '{hook.Name}' returned null.")
            : throw WrongKind(hook, HookKind.InitializeOxide));
    }

    /// <summary>
    /// Edits the C# hook <paramref name="id"/> with <paramref name="edit"/>.
    /// </summary>
    /// <param name="project">The project to edit; it is not changed.</param>
    /// <param name="id">The hook to edit.</param>
    /// <param name="edit">Maps the current hook to the edited one (normally with a <c>with</c> expression); it must keep the id.</param>
    /// <returns>A project with the edited hook, or <paramref name="project"/> itself when the edit changes nothing.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The hook is not found or is not a C# hook, or the edit changed the id.</exception>
    /// <exception cref="InvalidOperationException">The hook's layer is read-only, or <paramref name="edit"/> returned null.</exception>
    public static Project UpdateCSharp(Project project, HookId id, Func<CSharpHook, CSharpHook> edit)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(edit);

        return Edit(project, id, hook => hook is CSharpHook csharp
            ? edit(csharp) ?? throw new InvalidOperationException($"The edit of hook '{hook.Name}' returned null.")
            : throw WrongKind(hook, HookKind.CSharp));
    }

    /// <summary>
    /// Turns the hook <paramref name="id"/> into a Simple hook, keeping its identity and the fields that are not specific to a kind. A hook that already is Simple only gets the new
    /// behaviors and argument string. Converting to Modify and back loses the <see cref="SimpleHook.Deprecation"/> and the <see cref="ModifyHook.ArgumentOverride"/>.
    /// </summary>
    /// <param name="project">The project to edit; it is not changed.</param>
    /// <param name="id">The hook to convert.</param>
    /// <param name="returnBehavior">What the Simple hook does with the value a plugin returns.</param>
    /// <param name="argumentBehavior">Which arguments the Simple hook passes.</param>
    /// <param name="argumentString">The argument string (used with <see cref="ArgumentBehavior.UseArgumentString"/>); may be null.</param>
    /// <returns>A project with the converted hook, or <paramref name="project"/> itself when the hook already is that Simple hook.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> is null.</exception>
    /// <exception cref="ArgumentException">The hook is not found, or is an Initialize-Oxide or a C# hook.</exception>
    /// <exception cref="InvalidOperationException">The hook's layer is read-only.</exception>
    public static Project ConvertToSimple(Project project, HookId id, ReturnBehavior returnBehavior, ArgumentBehavior argumentBehavior, string? argumentString)
    {
        ArgumentNullException.ThrowIfNull(project);

        return Edit(project, id, hook => hook switch
        {
            SimpleHook simple => simple with { ReturnBehavior = returnBehavior, ArgumentBehavior = argumentBehavior, ArgumentString = argumentString },
            ModifyHook modify => new SimpleHook(
                modify.Id, modify.Name, modify.HookName, modify.Description, modify.Category, modify.AssemblyName, modify.TypeName, modify.Signature, modify.MsilHash,
                modify.Flagged, modify.FlagReason, modify.BaseHookName, modify.Order, modify.ContextFingerprint, modify.Disabled)
            {
                InjectionIndex = modify.InjectionIndex,
                IndexBase = modify.IndexBase,
                ReturnBehavior = returnBehavior,
                ArgumentBehavior = argumentBehavior,
                ArgumentString = argumentString,
            },
            _ => throw CannotConvert(hook),
        });
    }

    /// <summary>
    /// Turns the hook <paramref name="id"/> into a Modify hook with the given instructions, keeping its identity and the fields that are not specific to a kind (a
    /// <see cref="SimpleHook.Deprecation"/> is dropped). A hook that already is Modify only gets the new instructions and remove count.
    /// </summary>
    /// <param name="project">The project to edit; it is not changed.</param>
    /// <param name="id">The hook to convert.</param>
    /// <param name="instructions">The instructions to insert.</param>
    /// <param name="removeCount">How many original instructions the hook removes at its injection index.</param>
    /// <returns>A project with the converted hook, or <paramref name="project"/> itself when the hook already is that Modify hook.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="project"/> is null.</exception>
    /// <exception cref="ArgumentException">The hook is not found, or is an Initialize-Oxide or a C# hook.</exception>
    /// <exception cref="InvalidOperationException">The hook's layer is read-only.</exception>
    public static Project ConvertToModify(Project project, HookId id, ImmutableArray<InstructionData> instructions, int removeCount)
    {
        ArgumentNullException.ThrowIfNull(project);

        var list = instructions.IsDefault ? [] : instructions;

        return Edit(project, id, hook => hook switch
        {
            ModifyHook modify => modify with { Instructions = list, RemoveCount = removeCount },
            SimpleHook simple => new ModifyHook(
                simple.Id, simple.Name, simple.HookName, simple.Description, simple.Category, simple.AssemblyName, simple.TypeName, simple.Signature, simple.MsilHash,
                simple.Flagged, simple.FlagReason, simple.BaseHookName, simple.Order, simple.ContextFingerprint, simple.Disabled)
            {
                InjectionIndex = simple.InjectionIndex,
                IndexBase = simple.IndexBase,
                RemoveCount = removeCount,
                Instructions = list,
            },
            _ => throw CannotConvert(hook),
        });
    }

    /// <summary>
    /// Builds an instruction for a Modify hook, with <see cref="InstructionData.ReferencesNewInstruction"/> false. The opcode name is checked against <see cref="KnownOpCodes"/>, the operand is not.
    /// <para>
    /// To equal what the loader reads, the operand of <see cref="OpType.Instruction"/>, <see cref="OpType.Variable"/> and <see cref="OpType.Parameter"/> is a <see cref="long"/> when it
    /// parses as an integer (invariant culture), else the text; for every other kind it is the text as given.
    /// </para>
    /// </summary>
    /// <param name="opCode">The opcode in the <c>.opj</c> spelling (<c>ldarg_0</c>), exactly as in <see cref="KnownOpCodes"/>.</param>
    /// <param name="opType">How the operand is interpreted.</param>
    /// <param name="operand">The operand text; may be null.</param>
    /// <returns>The instruction.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="opCode"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="opCode"/> is not a known opcode name.</exception>
    public static InstructionData NewInstruction(string opCode, OpType opType, string? operand)
    {
        ArgumentNullException.ThrowIfNull(opCode);

        if (_knownOpCodes.BinarySearch(opCode, StringComparer.Ordinal) < 0)
        {
            throw new ArgumentException($"'{opCode}' is not a known IL opcode name (use the underscore spelling, e.g. 'ldarg_0').", nameof(opCode));
        }

        return new InstructionData(opCode, opType, ShapeOperand(opType, operand), false);
    }

    /// <summary>
    /// The list-picked operand kinds hold a number in the legacy files; every other kind holds the text.
    /// </summary>
    private static object? ShapeOperand(OpType opType, string? operand) =>
        opType is OpType.Instruction or OpType.Variable or OpType.Parameter
        && operand is not null
        && long.TryParse(operand.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? number
            : operand;

    private static ImmutableArray<string> BuildOpCodes()
    {
        var names = typeof(OpCodes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(static field => field.FieldType == typeof(OpCode))
            .Select(static field => field.Name.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);

        return [.. names];
    }

    private static ArgumentException WrongKind(HookDefinition hook, HookKind expected) =>
        new($"Hook '{hook.Name}' ({hook.Id}) is a {Named(KindOf(hook))} hook, not a {Named(expected)} hook.", nameof(hook));

    private static ArgumentException CannotConvert(HookDefinition hook) =>
        new($"Hook '{hook.Name}' ({hook.Id}) is a {Named(KindOf(hook))} hook and cannot be converted.", nameof(hook));

    private static string Named(HookKind kind) => kind == HookKind.CSharp ? "C#" : kind.ToString();

    /// <summary>
    /// Finds the hook, refuses a read-only layer, applies <paramref name="transform"/> and writes the result back (or returns the input when nothing changed).
    /// </summary>
    private static Project Edit(Project project, HookId id, Func<HookDefinition, HookDefinition> transform)
    {
        var (layerIndex, manifestIndex, hookIndex) = Locate(project, id);
        var layer = WritableLayer(project, layerIndex, id);
        var manifest = layer.Manifests[manifestIndex];
        var current = manifest.Hooks[hookIndex];
        var updated = transform(current);
        if (updated.Id != id)
        {
            throw new ArgumentException($"The hook's id must stay {id}, but the new hook has id {updated.Id}.", nameof(id));
        }

        if (Equals(current, updated))
        {
            return project;
        }

        if (IsMoved(current, updated))
        {
            updated = updated with { ContextFingerprint = null };
        }

        var manifests = layer.Manifests.SetItem(manifestIndex, manifest with { Hooks = manifest.Hooks.SetItem(hookIndex, updated) });

        return project with { Layers = project.Layers.SetItem(layerIndex, layer with { Manifests = manifests }) };
    }

    // Whether the two versions of a hook are injected at different places or cover different instructions, so that the context of one does not fit the other.
    private static bool IsMoved(HookDefinition current, HookDefinition updated)
    {
        return !SameAssembly(current, updated)
            || !string.Equals(current.TypeName, updated.TypeName, StringComparison.Ordinal)
            || !Equals(current.Signature, updated.Signature)
            || PlaceOf(current) != PlaceOf(updated);
    }

    // The injection point and how many instructions it covers, as Core counts them: what a Modify hook removes or a C# hook replaces, and at least one. Null for a hook without an injection index.
    internal static (int Index, IndexBase Base, int Covered)? PlaceOf(HookDefinition hook) => hook switch
    {
        SimpleHook simple => (simple.InjectionIndex, simple.IndexBase, 1),
        ModifyHook modify => (modify.InjectionIndex, modify.IndexBase, Math.Max(1, modify.RemoveCount)),
        InitOxideHook initialize => (initialize.InjectionIndex, initialize.IndexBase, 1),
        CSharpHook csharp => (csharp.InjectionIndex, IndexBase.Modified, csharp.Mode == CSharpHookMode.Replace ? Math.Max(1, csharp.ReplaceCount) : 1),
        _ => null,
    };

    private static Layer WritableLayer(Project project, int layerIndex, HookId id)
    {
        var layer = project.Layers[layerIndex];

        return layer.ReadOnly
            ? throw new InvalidOperationException($"Layer '{layer.Name}' is read-only; hook {id} cannot be changed there.")
            : layer;
    }

    /// <summary>
    /// Finds the hook <paramref name="id"/> the way the edit operations do (the occurrence in the highest-priority layer wins), for the editor view-models that
    /// show it. Nothing is thrown for a hook that is not there.
    /// </summary>
    /// <param name="project">The project to look in.</param>
    /// <param name="id">The hook.</param>
    /// <returns>The hook and the layer it sits in, or null when the project has no such hook.</returns>
    internal static (HookDefinition Hook, Layer Layer)? Find(Project project, HookId id)
    {
        if (TryLocate(project, id) is not { } at)
        {
            return null;
        }

        var layer = project.Layers[at.Layer];

        return (layer.Manifests[at.Manifest].Hooks[at.Hook], layer);
    }

    /// <summary>
    /// The position of <paramref name="layer"/>, this very object and not one equal to it, among the layers of <paramref name="project"/>; -1 when it is not one of them.
    /// </summary>
    internal static int LayerIndexOf(Project project, Layer layer)
    {
        for (var index = 0; index < project.Layers.Length; index++)
        {
            if (ReferenceEquals(project.Layers[index], layer))
            {
                return index;
            }
        }

        return -1;
    }

    private static (int Layer, int Manifest, int Hook) Locate(Project project, HookId id) =>
        TryLocate(project, id) ?? throw new ArgumentException($"No hook with id {id} exists in the project.", nameof(id));

    private static (int Layer, int Manifest, int Hook)? TryLocate(Project project, HookId id)
    {
        for (var layerIndex = project.Layers.Length - 1; layerIndex >= 0; layerIndex--)
        {
            var manifests = project.Layers[layerIndex].Manifests;
            for (var manifestIndex = 0; manifestIndex < manifests.Length; manifestIndex++)
            {
                var hooks = manifests[manifestIndex].Hooks;
                for (var hookIndex = 0; hookIndex < hooks.Length; hookIndex++)
                {
                    if (hooks[hookIndex].Id == id)
                    {
                        return (layerIndex, manifestIndex, hookIndex);
                    }
                }
            }
        }

        return null;
    }
}
