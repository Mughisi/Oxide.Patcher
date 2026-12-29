using System.Collections.Immutable;
using System.Globalization;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Editing;

/// <summary>
/// Finds the hooks whose injection index counts another body after an edit: those of <see cref="IndexBase.Modified"/> that a patch run applies and that have other
/// hooks ahead of them than before, the same ones in another order, or one that now changes the method elsewhere or otherwise. Nothing is renumbered.
/// </summary>
internal static class IndexShifts
{
    // How many hooks are named; more are counted.
    private const int _named = 3;

    /// <summary>
    /// Says which hooks have to be looked at after the edit that turns <paramref name="before"/> into <paramref name="after"/>.
    /// </summary>
    /// <param name="before">The merged project before the edit.</param>
    /// <param name="after">The merged project after it.</param>
    /// <returns>One sentence; null when no hook has to be looked at.</returns>
    public static string? Warning(ResolvedProject before, ResolvedProject after)
    {
        var was = Places(before).ToList();
        var byId = new Dictionary<HookId, Place>();
        var byName = new Dictionary<(string Assembly, string Name), Place>();
        foreach (var place in was)
        {
            _ = byId.TryAdd(place.Hook.Id, place);
            _ = byName.TryAdd(NameOf(place.Hook), place);
        }

        var names = Places(after)
            .Where(place => place.IsApplied && HookDeletion.CountsEarlierInstructions(place.Hook))
            .Where(place => !SameCode(byId.GetValueOrDefault(place.Hook.Id) ?? byName.GetValueOrDefault(NameOf(place.Hook)), place.Earlier))
            .Select(static place => place.Hook.Name)
            .ToList();
        if (names.Count == 0)
        {
            return null;
        }

        if (names.Count == 1)
        {
            return $"The injection index of {names[0]} counts what earlier hooks add, and they changed: check where it lands.";
        }

        var who = names.Count > _named
            ? string.Create(CultureInfo.InvariantCulture, $"{names.Count} hooks")
            : $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}";

        return $"The injection indexes of {who} count what earlier hooks add, and they changed: check where they land.";
    }

    private static (string Assembly, string Name) NameOf(HookDefinition hook) => (hook.AssemblyName.ToUpperInvariant(), hook.Name);

    // A hook with no place before was not there, so nothing was ahead of it.
    private static bool SameCode(Place? before, ImmutableArray<HookDefinition> now)
    {
        var then = before?.Earlier ?? [];

        return then.Length == now.Length && then.Zip(now).All(static pair => HookDeletion.SameCode(pair.First, pair.Second));
    }

    // Every enabled hook of the merged project, in the order of its method, with the hooks ahead of it that a patch run applies and that change the body.
    private static IEnumerable<Place> Places(ResolvedProject resolved)
    {
        foreach (var assembly in resolved.Manifests.GroupBy(static manifest => manifest.AssemblyName, StringComparer.OrdinalIgnoreCase))
        {
            var hooks = assembly.SelectMany(static manifest => manifest.Hooks).Select(static each => each.Hook).ToList();
            var byName = new Dictionary<string, HookDefinition>(StringComparer.Ordinal);
            foreach (var hook in hooks)
            {
                _ = byName.TryAdd(hook.Name, hook);
            }

            foreach (var method in hooks.GroupBy(MethodHooks.MethodOf))
            {
                var earlier = ImmutableArray<HookDefinition>.Empty;
                foreach (var hook in method)
                {
                    var applied = !MethodHooks.IsSkipped(hook, byName);
                    yield return new Place(hook, earlier, applied);
                    if (applied && !HookDeletion.ChangesNothing(hook))
                    {
                        earlier = earlier.Add(hook);
                    }
                }
            }
        }
    }

    private sealed record Place(HookDefinition Hook, ImmutableArray<HookDefinition> Earlier, bool IsApplied);
}
