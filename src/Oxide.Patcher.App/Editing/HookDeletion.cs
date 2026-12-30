using System.Globalization;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Editing;

/// <summary>
/// What deleting a hook does to the rest of the project, in the words of the delete bar.
/// </summary>
public static class HookDeletion
{
    private const string _nothing = "No other hook builds on it.";
    private const string _oneIndex = " Its injection index counts the instructions this hook adds: check where it lands.";
    private const string _severalIndexes = " Their injection indexes count the instructions this hook adds: check where they land.";
    private const string _neverLoads = " Without it the patched game never loads Oxide.";

    /// <summary>
    /// Says what <see cref="HookEdits.RemoveHook"/> of <paramref name="id"/> does: which version applies again, or else what becomes of the hooks that build on it, whether the
    /// index of a later hook has to be checked, and whether the patched game would then never load Oxide.
    /// </summary>
    /// <param name="session">The open project.</param>
    /// <param name="id">The hook that would be deleted.</param>
    /// <returns>One to three sentences.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="session"/> is null.</exception>
    /// <exception cref="ArgumentException">The project has no hook <paramref name="id"/>.</exception>
    /// <exception cref="InvalidOperationException">The hook's layer is read-only.</exception>
    public static string Describe(ProjectSession session, HookId id)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (HookEdits.Find(session.Project, id) is not { Hook: { } removed, Layer: { } layer })
        {
            throw new ArgumentException($"No hook with id {id} exists in the project.", nameof(id));
        }

        var without = HookEdits.RemoveHook(session.Project, id);
        var files = session.LayerFileNames;
        var what = HookEdits.Beneath(without, removed) is { Layer: var under }
            ? $"Only the version in {files[HookEdits.LayerIndexOf(session.Project, layer)]} is removed. The one in {files[HookEdits.LayerIndexOf(without, under)]} applies again."
            : LaterHooks(session, without, removed);

        return what + IndexWarning(session, without, removed) + LoadWarning(without, removed);
    }

    // Only the Initialize Oxide hook loads Oxide into the game.
    private static string LoadWarning(Project without, HookDefinition removed) =>
        removed is InitOxideHook && !new LayerMerger().Merge(without).Manifests.SelectMany(static manifest => manifest.Hooks).Any(static resolved => resolved.Hook is InitOxideHook)
            ? _neverLoads
            : string.Empty;

    // What becomes of the hooks that build on the removed one, directly or through one another.
    private static string LaterHooks(ProjectSession session, Project without, HookDefinition removed)
    {
        var hooks = HooksOfAssembly(session.Listing, removed.AssemblyName);
        var direct = hooks.Where(hook => hook.Id != removed.Id && string.Equals(hook.BaseHookName, removed.Name, StringComparison.Ordinal)).ToList();
        if (direct.Count == 0)
        {
            return _nothing;
        }

        var later = new HashSet<HookId>(direct.Select(static hook => hook.Id));
        var names = new Queue<string>(direct.Select(static hook => hook.Name));
        while (names.TryDequeue(out var name))
        {
            foreach (var hook in hooks.Where(hook => hook.Id != removed.Id && string.Equals(hook.BaseHookName, name, StringComparison.Ordinal)))
            {
                if (later.Add(hook.Id))
                {
                    names.Enqueue(hook.Name);
                }
            }
        }

        var count = later.Count;
        var stay = count == 1 ? "The hook after it stays" : $"The {count.ToString(CultureInfo.InvariantCulture)} hooks after it stay";

        // The base the hooks have afterwards is what the removal really gives them.
        var newBase = HookEdits.Find(without, direct[0].Id)?.Hook.BaseHookName;
        if (newBase is null)
        {
            var firsts = direct.Count == 1
                ? $"{direct[0].Name} becomes the first"
                : $"{string.Join(", ", direct.Take(direct.Count - 1).Select(static hook => hook.Name))} and {direct[^1].Name} become the first";

            return $"{stay}, and {firsts}.";
        }

        return direct.Count == 1 && count > 1
            ? $"{stay} and the next one will build on {newBase}."
            : $"{stay} and will build on {newBase}.";
    }

    // The hooks applied to the method after the removed one whose index counts the body as it is with what that one adds.
    private static string IndexWarning(ProjectSession session, Project without, HookDefinition removed)
    {
        var before = ByName(session.Resolved, removed.AssemblyName);
        var after = new LayerMerger().Merge(without);
        var afterByName = ByName(after, removed.AssemblyName);
        var afterById = HooksOfAssembly(after, removed.AssemblyName).ToDictionary(static hook => hook.Id);

        // The version of a layer file underneath that applies once the hook is gone; null when there is none, or it is off.
        var again = afterById.GetValueOrDefault(removed.Id) ?? afterByName.GetValueOrDefault(removed.Name);
        if (again is null && ChangesNothing(removed))
        {
            return string.Empty;
        }

        // Whether the body is changed otherwise afterwards: what the hook does to it now against what the version underneath does.
        var changes = !SameCode(Woven(removed, before), again is null ? null : Woven(again, afterByName));

        var method = MethodKey.Of(removed);
        var onMethod = MethodHooks.On(session, method);
        var position = onMethod.FindIndex(hook => hook.Id == removed.Id);
        var later = position < 0 ? [] : onMethod.Skip(position + 1).ToList();
        if (again is not null)
        {
            // A version underneath may be applied at another place than the one above it (a hook that is off counts as the last): what follows it counts it too.
            later.AddRange(MethodHooks.Applied(after, method).SkipWhile(hook => hook.Id != again.Id).Skip(1));
        }

        // A hook that is applied without the removed one, and either counts its instructions now or is only held back by it (it builds on a flagged hook).
        var count = later
            .DistinctBy(static hook => hook.Id)
            .Count(hook => hook.Id != removed.Id
                && hook.Id != again?.Id
                && CountsEarlierInstructions(hook)
                && afterById.TryGetValue(hook.Id, out var remaining)
                && IsWoven(remaining, afterByName)
                && (changes || !IsWoven(hook, before)));

        return count switch
        {
            0 => string.Empty,
            1 => _oneIndex,
            _ => _severalIndexes,
        };
    }

    // A Modify hook with nothing to remove and nothing to insert leaves the body as it is.
    internal static bool ChangesNothing(HookDefinition hook) => hook is ModifyHook { RemoveCount: 0, Instructions.IsDefaultOrEmpty: true };

    // The hook as far as it changes the body: null when it is not applied or changes nothing.
    private static HookDefinition? Woven(HookDefinition hook, Dictionary<string, HookDefinition> byName) => IsWoven(hook, byName) && !ChangesNothing(hook) ? hook : null;

    // Whether two versions of a hook put the same code into the method: they differ at most in what the patch engine does not write there.
    internal static bool SameCode(HookDefinition? one, HookDefinition? other) =>
        one is null || other is null
            ? one is null && other is null
            : one.Equals(other with
            {
                Id = one.Id,
                HookName = one.HookName,
                Description = one.Description,
                Category = one.Category,
                MsilHash = one.MsilHash,
                Flagged = one.Flagged,
                FlagReason = one.FlagReason,
                BaseHookName = one.BaseHookName,
                Order = one.Order,
                ContextFingerprint = one.ContextFingerprint,
                Disabled = one.Disabled,
            });

    internal static bool CountsEarlierInstructions(HookDefinition hook) => hook switch
    {
        SimpleHook simple => simple.IndexBase == IndexBase.Modified,
        ModifyHook modify => modify.IndexBase == IndexBase.Modified,
        InitOxideHook initialize => initialize.IndexBase == IndexBase.Modified,
        CSharpHook csharp => csharp.Mode != CSharpHookMode.ReplaceBody,
        _ => false,
    };

    // Whether the patch engine weaves the hook: it is neither disabled nor flagged, and builds on no flagged hook.
    private static bool IsWoven(HookDefinition hook, Dictionary<string, HookDefinition> byName)
    {
        if (hook.Disabled || hook.Flagged)
        {
            return false;
        }

        var visited = new HashSet<string>(StringComparer.Ordinal) { hook.Name };
        var current = hook;
        while (current.BaseHookName is { } baseName && byName.TryGetValue(baseName, out var found) && visited.Add(baseName))
        {
            if (found.Flagged)
            {
                return false;
            }

            current = found;
        }

        return true;
    }

    private static Dictionary<string, HookDefinition> ByName(ResolvedProject resolved, string assembly)
    {
        var byName = new Dictionary<string, HookDefinition>(StringComparer.Ordinal);
        foreach (var hook in HooksOfAssembly(resolved, assembly))
        {
            byName.TryAdd(hook.Name, hook);
        }

        return byName;
    }

    private static List<HookDefinition> HooksOfAssembly(ResolvedProject resolved, string assembly) =>
    [
        .. resolved.Manifests
            .Where(manifest => string.Equals(manifest.AssemblyName, assembly, StringComparison.OrdinalIgnoreCase))
            .SelectMany(static manifest => manifest.Hooks)
            .Select(static hook => hook.Hook),
    ];
}
