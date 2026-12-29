using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;
using Oxide.Patcher.Serialization.Legacy;
using Oxide.Patcher.Serialization.V2;

namespace Oxide.Patcher.Serialization;

/// <summary>
/// Which hooks of one assembly a patcher applies, on which method and in which order, as far as that follows from the project alone (a hook the game
/// turns out not to fit is taken as applied). The legacy export compares these of the project, of its file read back, and of its file in the old patcher.
/// </summary>
internal static class HookSequences
{
    /// <summary>
    /// What this patcher applies (<c>PatchRun.WeaveHooks</c>): method by method, nothing at or below a flag, and a clone only when its base was applied before it.
    /// </summary>
    /// <param name="merged">The hooks in merged order.</param>
    /// <returns>The applied hooks, in the order they are applied in.</returns>
    public static List<HookDefinition> OfThisPatcher(IEnumerable<HookDefinition> merged)
    {
        var hooks = merged.ToList();
        var byName = ByName(hooks);
        var applied = new HashSet<HookDefinition>(ReferenceEqualityComparer.Instance);
        var sequence = new List<HookDefinition>(hooks.Count);
        foreach (var method in hooks.Where(h => FlaggedAtOrAbove(h, byName) is null).GroupBy(HookedMethod.Of))
        {
            foreach (var hook in method)
            {
                if ((BaseOf(hook, byName) is not { } parent || applied.Contains(parent)) && Refusal(hook) is null)
                {
                    applied.Add(hook);
                    sequence.Add(hook);
                }
            }
        }

        return sequence;
    }

    /// <summary>
    /// What the old patcher applies (<c>Project.Load</c>, <c>Patcher.InjectHook</c>, <c>Hook.PreparePatch</c>): the hooks as listed, where a base hook waits for its
    /// clone unless one of the two is flagged, a clone brings its whole chain of base hooks into its own method, and only the immediate base's flag stops it.
    /// </summary>
    /// <param name="listed">The hooks in the order of the file.</param>
    /// <returns>The applied hooks with the method each lands in, or null when the old patcher cannot patch the assembly at all (two clones of one base, or a chain without end).</returns>
    public static List<(HookDefinition Hook, HookedMethod Method)>? OfTheOldPatcher(IReadOnlyList<HookDefinition> listed)
    {
        var byName = ByName(listed);
        var cloneOf = new Dictionary<HookDefinition, HookDefinition>(ReferenceEqualityComparer.Instance);
        foreach (var hook in listed)
        {
            if (BaseOf(hook, byName) is { } parent && !cloneOf.TryAdd(parent, hook))
            {
                return null;
            }
        }

        var sequence = new List<(HookDefinition, HookedMethod)>(listed.Count);
        var chain = new Stack<HookDefinition>();
        foreach (var hook in listed)
        {
            if (hook.Flagged || (cloneOf.TryGetValue(hook, out var clone) && !clone.Flagged) || BaseOf(hook, byName) is { Flagged: true })
            {
                continue;
            }

            for (var current = hook; current is not null; current = BaseOf(current, byName))
            {
                if (chain.Count > listed.Count)
                {
                    return null;
                }

                chain.Push(current);
            }

            while (chain.TryPop(out var next))
            {
                sequence.Add((next, HookedMethod.Of(hook)));
            }
        }

        return sequence;
    }

    /// <summary>
    /// The names of a sequence by the method they land in.
    /// </summary>
    public static Dictionary<HookedMethod, List<string>> ByMethod(IEnumerable<(HookDefinition Hook, HookedMethod Method)> sequence) =>
        sequence.GroupBy(static s => s.Method, static s => s.Hook.Name).ToDictionary(static g => g.Key, static g => g.ToList());

    public static Dictionary<HookedMethod, List<string>> ByMethod(IEnumerable<HookDefinition> sequence) => ByMethod(sequence.Select(static h => (h, HookedMethod.Of(h))));

    /// <summary>
    /// Whether both apply the same hooks to a method in the same order.
    /// </summary>
    public static bool Same(Dictionary<HookedMethod, List<string>> left, Dictionary<HookedMethod, List<string>> right, HookedMethod method) =>
        (left.GetValueOrDefault(method) ?? []).SequenceEqual(right.GetValueOrDefault(method) ?? [], StringComparer.Ordinal);

    public static Dictionary<string, HookDefinition> ByName(IEnumerable<HookDefinition> hooks)
    {
        var byName = new Dictionary<string, HookDefinition>(StringComparer.Ordinal);
        foreach (var hook in hooks)
        {
            byName.TryAdd(hook.Name, hook);
        }

        return byName;
    }

    public static HookDefinition? BaseOf(HookDefinition hook, Dictionary<string, HookDefinition> byName) =>
        string.IsNullOrEmpty(hook.BaseHookName) ? null : byName.GetValueOrDefault(hook.BaseHookName);

    /// <summary>
    /// The nearest flagged hook of a base chain, the hook itself first; null when there is none.
    /// </summary>
    public static HookDefinition? FlaggedAtOrAbove(HookDefinition hook, Dictionary<string, HookDefinition> byName)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        for (var current = hook; current is not null && visited.Add(current.Name); current = BaseOf(current, byName))
        {
            if (current.Flagged)
            {
                return current;
            }
        }

        return null;
    }

    /// <summary>
    /// Why the appliers of this patcher refuse a hook on any method while the old patcher may apply it; null when they do not.
    /// </summary>
    public static string? Refusal(HookDefinition hook)
    {
        switch (hook)
        {
            case SimpleHook { ReturnBehavior: ReturnBehavior.ModifyRefArg }:
                return "its return behavior ModifyRefArg is retired";
            case SimpleHook simple:
                var text = simple.ArgumentString;
                if (simple.ArgumentBehavior == ArgumentBehavior.UseArgumentString && ParseArguments(text).Errors is [var argument, ..])
                {
                    return "its argument string cannot be read: " + argument.Message.TrimEnd('.');
                }

                return simple.ReturnBehavior == ReturnBehavior.UseArgumentString && ArgumentStringParser.ParseReturn(text).Errors is [var mapping, ..]
                    ? "its argument string cannot be read: " + mapping.Message.TrimEnd('.')
                    : null;
            case ModifyHook { RemoveCount: < 0 }:
                return "its remove count is negative";
            case ModifyHook modify:
                if (OpjV2Writer.Items(modify.Instructions).Any(static i => i.Operand is null && i.OpType != OpType.None))
                {
                    return "an instruction has no operand";
                }

                return modify.IndexBase == IndexBase.Modified && JumpsIntoWhatItRemoves(modify) ? "it jumps to an instruction it removes" : null;
            default:
                return null;
        }
    }

    /// <summary>
    /// The argument part of an argument string; a return mapping that cannot be read does not hide the arguments.
    /// </summary>
    public static ParseResult ParseArguments(string? text)
    {
        var arrow = text?.IndexOf("=>", StringComparison.Ordinal) ?? -1;

        return ArgumentStringParser.Parse(arrow < 0 ? text : text![..arrow]);
    }

    /// <summary>
    /// Whether a Modify hook refers to an instruction of the body that it removes, when its index and its operands count the same body.
    /// </summary>
    public static bool JumpsIntoWhatItRemoves(ModifyHook hook) =>
        OpjV2Writer.Items(hook.Instructions).Any(i => i is { OpType: OpType.Instruction, ReferencesNewInstruction: false }
            && OpjV1Writer.TryOperand(i.Operand, out var operand) && operand is long target
            && target >= hook.InjectionIndex && target < (long)hook.InjectionIndex + hook.RemoveCount);
}
