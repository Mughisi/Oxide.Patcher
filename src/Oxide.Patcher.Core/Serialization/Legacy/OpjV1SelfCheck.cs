using System.Collections.Immutable;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.V2;

namespace Oxide.Patcher.Serialization.Legacy;

/// <summary>
/// Reads the finished bytes of a legacy file back and compares, hook by hook and method by method, what this patcher and the old one make of
/// them with what the project makes.
/// </summary>
internal static class OpjV1SelfCheck
{
    /// <summary>
    /// Compares a file with what it was written from.
    /// </summary>
    /// <param name="content">The finished file.</param>
    /// <param name="manifests">The hooks written for each assembly.</param>
    /// <returns>The hooks (compared by reference) the file does not carry as the project means them, with the reason; empty when the file is right.</returns>
    public static Dictionary<HookDefinition, string> Differences(ReadOnlyMemory<byte> content, IReadOnlyList<(string Assembly, OpjV1Arrangement Hooks)> manifests)
    {
        var wrong = new Dictionary<HookDefinition, string>(ReferenceEqualityComparer.Instance);
        var (project, _) = LegacyOpjReader.Read(content);
        var listed = project?.Layers.Single().Manifests ?? [];
        var merged = project is null ? [] : new LayerMerger().Merge(project).Manifests;
        for (var m = 0; m < manifests.Count; m++)
        {
            var (assembly, arrangement) = manifests[m];
            var hooks = m < listed.Length && listed[m].AssemblyName == assembly ? listed[m].Hooks : [];
            CompareHooks(arrangement.Entries, hooks, wrong);
            CompareMethods(arrangement, hooks, merged.FirstOrDefault(r => string.Equals(r.AssemblyName, assembly, StringComparison.OrdinalIgnoreCase)), wrong);
        }

        return wrong;
    }

    private static void CompareHooks(IReadOnlyList<OpjV1Entry> entries, ImmutableArray<HookDefinition> hooks, Dictionary<HookDefinition, string> wrong)
    {
        var byName = HookSequences.ByName(hooks);
        foreach (var entry in entries)
        {
            if (!byName.TryGetValue(entry.Written.Name, out var read) || !SamePatch(entry.Written, read))
            {
                wrong.TryAdd(entry.Source, "the exported file does not read back as the same hook");
            }
        }
    }

    private static void CompareMethods(OpjV1Arrangement arrangement, ImmutableArray<HookDefinition> hooks, ResolvedManifest? merged, Dictionary<HookDefinition, string> wrong)
    {
        // A hook that is already wrong upsets its method; look at the methods when the hooks are right.
        if (wrong.Count > 0)
        {
            return;
        }

        var expected = new Dictionary<HookedMethod, List<string>>(arrangement.Expected);
        var reread = HookSequences.ByMethod(HookSequences.OfThisPatcher(merged is null ? [] : merged.Hooks.Select(static h => h.Hook)));
        var old = HookSequences.OfTheOldPatcher(hooks) is { } sequence ? HookSequences.ByMethod(sequence) : null;
        foreach (var method in arrangement.Entries.GroupBy(static e => HookedMethod.Of(e.Source)))
        {
            if (old is not null && HookSequences.Same(expected, old, method.Key) && HookSequences.Same(expected, reread, method.Key))
            {
                continue;
            }

            foreach (var entry in method)
            {
                wrong.Add(entry.Source, $"the exported file would not patch {entry.Source.TypeName}::{entry.Source.Signature.Name} as the project does");
            }
        }
    }

    /// <summary>
    /// Whether two hooks patch the same: everything but the texts for people, the layer data and the way an index is counted.
    /// </summary>
    private static bool SamePatch(HookDefinition written, HookDefinition read)
    {
        if (written.GetType() != read.GetType() || written.Name != read.Name || written.HookName != read.HookName || written.TypeName != read.TypeName
            || written.Signature != read.Signature || written.Flagged != read.Flagged || (written.BaseHookName ?? string.Empty) != (read.BaseHookName ?? string.Empty)
            || HookOrdering.TryGetPosition(written, out var index, out _) != HookOrdering.TryGetPosition(read, out var readIndex, out _) || index != readIndex)
        {
            return false;
        }

        return (written, read) switch
        {
            (SimpleHook a, SimpleHook b) => a.ReturnBehavior == b.ReturnBehavior && a.ArgumentBehavior == b.ArgumentBehavior && a.ArgumentString == b.ArgumentString
                && a.Deprecation?.ReplacementHook == b.Deprecation?.ReplacementHook && DateOf(a) == DateOf(b),
            (ModifyHook a, ModifyHook b) => a.RemoveCount == b.RemoveCount
                && OpjV2Writer.Items(a.Instructions).Select(Normalised).SequenceEqual(OpjV2Writer.Items(b.Instructions).Select(Normalised)),
            _ => true
        };
    }

    private static string? DateOf(SimpleHook hook) => hook.Deprecation is { } deprecation ? OpjV1Writer.FormatDate(deprecation.RemovalDate) : null;

    private static InstructionData Normalised(InstructionData instruction) =>
        OpjV1Writer.TryOperand(instruction.Operand, out var operand) ? instruction with { Operand = operand } : instruction;
}
