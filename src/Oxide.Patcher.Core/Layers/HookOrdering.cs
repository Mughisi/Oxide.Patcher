using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Layers;

/// <summary>
/// Puts the effective hooks of one assembly into application order and reports the problems of the clone links
/// (<see cref="HookDefinition.BaseHookName"/>) and of hooks sharing a position. Pure functions, no state.
/// </summary>
internal static class HookOrdering
{
    /// <summary>
    /// Puts the hooks of one assembly into application order: <see cref="MergeCandidate.Compare"/> (slot, then id), except that clone chains
    /// (<see cref="HookDefinition.BaseHookName"/>) are placed as the legacy engine applies them, so that <c>IndexBase.Modified</c> indices see the same body.
    /// A chain sharing a layer slot is one block, base first, at the position of its last clone; a base with several clones is applied once, with its first clone;
    /// a clone whose base is in another layer sorts by its own slot but stays after the base. A missing base (OXP1103) or a cycle (OXP1104) is reported and the hooks are kept.
    /// </summary>
    /// <param name="candidates">The effective hooks of one assembly.</param>
    /// <param name="assembly">The assembly name, for the diagnostics.</param>
    /// <param name="diagnostics">Receives the diagnostics.</param>
    /// <returns>The hooks in ascending application order.</returns>
    public static List<MergeCandidate> Arrange(List<MergeCandidate> candidates, string assembly, List<Diagnostic> diagnostics)
    {
        candidates.Sort(MergeCandidate.Compare);
        var count = candidates.Count;
        var baseOf = ResolveBases(candidates, assembly, diagnostics);
        var cycleMembers = FindCycles(candidates, baseOf, assembly, diagnostics);
        var (key, depth) = PlaceChains(candidates, baseOf, cycleMembers);

        // Kahn's algorithm that always takes the hook with the lowest (chain key, depth in chain, sorted position) among those whose
        // base is already placed.
        var dependents = new List<int>?[count];
        var waiting = new bool[count];
        for (var i = 0; i < count; i++)
        {
            var parent = baseOf[i];
            if (parent < 0 || cycleMembers[i])
            {
                continue;
            }

            (dependents[parent] ??= []).Add(i);
            waiting[i] = true;
        }

        var ready = new PriorityQueue<int, (int Key, int Depth, int Position)>();
        for (var i = 0; i < count; i++)
        {
            if (!waiting[i])
            {
                ready.Enqueue(i, (key[i], depth[i], i));
            }
        }

        var ordered = new List<MergeCandidate>(count);
        while (ready.TryDequeue(out var next, out _))
        {
            ordered.Add(candidates[next]);
            if (dependents[next] is { } children)
            {
                foreach (var child in children)
                {
                    ready.Enqueue(child, (key[child], depth[child], child));
                }
            }
        }

        return ordered;
    }

    // Per hook: the sorted position it is ordered by (its own, or that of the first leaf clone of its same-slot-layer chain) and its depth
    // in that chain, so a chain comes out contiguous with the base first. Leaves are visited in ascending order and a walk stops at the
    // first hook already keyed, so the whole pass is linear and needs no recursion.
    private static (int[] Key, int[] Depth) PlaceChains(List<MergeCandidate> candidates, int[] baseOf, bool[] cycleMembers)
    {
        var count = candidates.Count;
        var link = new int[count];
        var hasClone = new bool[count];
        for (var i = 0; i < count; i++)
        {
            var parent = baseOf[i];
            link[i] = parent >= 0 && !cycleMembers[i] && !cycleMembers[parent] && candidates[parent].Slot.LayerIndex == candidates[i].Slot.LayerIndex ? parent : -1;
            if (link[i] >= 0)
            {
                hasClone[link[i]] = true;
            }
        }

        var key = new int[count];
        Array.Fill(key, int.MaxValue);
        for (var i = 0; i < count; i++)
        {
            if (hasClone[i])
            {
                continue;
            }

            key[i] = i;
            for (var parent = link[i]; parent >= 0 && key[parent] == int.MaxValue; parent = link[parent])
            {
                key[parent] = i;
            }
        }

        var depth = new int[count];
        Array.Fill(depth, -1);
        var path = new Stack<int>();
        for (var i = 0; i < count; i++)
        {
            var current = i;
            while (current >= 0 && depth[current] < 0)
            {
                path.Push(current);
                current = link[current];
            }

            var level = current < 0 ? -1 : depth[current];
            while (path.Count > 0)
            {
                depth[path.Pop()] = ++level;
            }
        }

        return (key, depth);
    }

    /// <summary>
    /// Reports OXP1101 for every position of a method that hooks from several layers inject at. Hooks of the same layer at the
    /// same position are the author's own business and are not reported.
    /// </summary>
    /// <param name="ordered">The hooks of one assembly in application order.</param>
    /// <param name="assembly">The assembly name, for the diagnostics.</param>
    /// <param name="diagnostics">Receives the diagnostics.</param>
    public static void ReportPositionConflicts(List<MergeCandidate> ordered, string assembly, List<Diagnostic> diagnostics)
    {
        var groups = new Dictionary<PositionKey, List<MergeCandidate>>();
        var firstSeen = new List<PositionKey>();
        foreach (var candidate in ordered)
        {
            if (!TryGetPosition(candidate.Hook, out var index, out var indexBase))
            {
                continue;
            }

            var key = new PositionKey(candidate.Hook.TypeName, candidate.Hook.Signature, indexBase, index);
            if (!groups.TryGetValue(key, out var group))
            {
                group = [];
                groups.Add(key, group);
                firstSeen.Add(key);
            }

            group.Add(candidate);
        }

        foreach (var key in firstSeen)
        {
            var group = groups[key];
            if (group.Select(static c => c.LayerIndex).Distinct().Count() < 2)
            {
                continue;
            }

            var names = string.Join(", ", group.Select(static c => $"'{c.Hook.Name}' (layer '{c.LayerName}')"));
            diagnostics.Add(new Diagnostic(
                DiagnosticCodes.SamePositionConflict,
                Severity.Warning,
                $"Hooks from different layers inject at {key.IndexBase} index {key.Index} of {key.Type}::{key.Signature.Name} in '{assembly}': {names}.",
                group[^1].Hook.Id,
                assembly));
        }
    }

    private static int[] ResolveBases(List<MergeCandidate> candidates, string assembly, List<Diagnostic> diagnostics)
    {
        var byName = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < candidates.Count; i++)
        {
            if (!byName.TryGetValue(candidates[i].Hook.Name, out var positions))
            {
                positions = [];
                byName.Add(candidates[i].Hook.Name, positions);
            }

            positions.Add(i);
        }

        var baseOf = new int[candidates.Count];
        for (var i = 0; i < candidates.Count; i++)
        {
            baseOf[i] = -1;
            var hook = candidates[i].Hook;
            if (string.IsNullOrEmpty(hook.BaseHookName))
            {
                continue;
            }

            var target = byName.TryGetValue(hook.BaseHookName, out var named) ? Choose(candidates, named, i) : -1;
            if (target < 0)
            {
                diagnostics.Add(new Diagnostic(
                    DiagnosticCodes.MissingBaseHookName,
                    Severity.Warning,
                    $"Could not find base hook '{hook.BaseHookName}' for hook '{hook.Name}' in '{assembly}'.",
                    hook.Id,
                    assembly,
                    Source: candidates[i].LayerName));
                continue;
            }

            baseOf[i] = target;
        }

        return baseOf;
    }

    // Several hooks may carry the name: take the nearest layer at or below the clone, else the nearest above, never the clone itself
    // unless it is the only one (then it names itself, which is a cycle). Positions are sorted, so ties go to the earliest.
    private static int Choose(List<MergeCandidate> candidates, List<int> named, int clone)
    {
        var cloneLayer = candidates[clone].LayerIndex;
        var best = -1;
        foreach (var position in named)
        {
            if (position == clone)
            {
                continue;
            }

            if (best < 0 || Closer(candidates[position].LayerIndex, candidates[best].LayerIndex, cloneLayer))
            {
                best = position;
            }
        }

        return best >= 0 ? best : (named.Contains(clone) ? clone : -1);
    }

    private static bool Closer(int layer, int bestLayer, int cloneLayer)
    {
        var below = layer <= cloneLayer;
        var bestBelow = bestLayer <= cloneLayer;
        if (below != bestBelow)
        {
            return below;
        }

        return below ? layer > bestLayer : layer < bestLayer;
    }

    // Every hook has at most one base, so a cycle is found by walking each chain once; no recursion.
    private static bool[] FindCycles(List<MergeCandidate> candidates, int[] baseOf, string assembly, List<Diagnostic> diagnostics)
    {
        const byte unvisited = 0;
        const byte onPath = 1;
        const byte finished = 2;

        var state = new byte[candidates.Count];
        var cycleMembers = new bool[candidates.Count];
        var path = new List<int>();
        for (var start = 0; start < candidates.Count; start++)
        {
            if (state[start] != unvisited)
            {
                continue;
            }

            path.Clear();
            var current = start;
            while (current >= 0 && state[current] == unvisited)
            {
                state[current] = onPath;
                path.Add(current);
                current = baseOf[current];
            }

            if (current >= 0 && state[current] == onPath)
            {
                var members = path.GetRange(path.IndexOf(current), path.Count - path.IndexOf(current));
                members.Sort();
                foreach (var member in members)
                {
                    cycleMembers[member] = true;
                }

                var names = string.Join(", ", members.Select(m => $"'{candidates[m].Hook.Name}'"));
                diagnostics.Add(new Diagnostic(
                    DiagnosticCodes.BaseHookCycle,
                    Severity.Error,
                    $"Base hooks form a cycle in '{assembly}': {names}. Their order among each other is not defined by the links.",
                    candidates[members[0]].Hook.Id,
                    assembly));
            }

            foreach (var visited in path)
            {
                state[visited] = finished;
            }
        }

        return cycleMembers;
    }

    /// <summary>
    /// The injection index and index base of a hook kind that has them.
    /// </summary>
    public static bool TryGetPosition(HookDefinition hook, out int index, out IndexBase indexBase)
    {
        switch (hook)
        {
            case SimpleHook simple:
                index = simple.InjectionIndex;
                indexBase = simple.IndexBase;

                return true;
            case ModifyHook modify:
                index = modify.InjectionIndex;
                indexBase = modify.IndexBase;

                return true;
            case InitOxideHook init:
                index = init.InjectionIndex;
                indexBase = init.IndexBase;

                return true;
            case CSharpHook csharp:
                index = csharp.InjectionIndex;
                indexBase = IndexBase.Modified;

                return true;
            default:
                index = 0;
                indexBase = default;

                return false;
        }
    }

    private readonly record struct PositionKey(string Type, MethodSignature Signature, IndexBase IndexBase, int Index);
}
