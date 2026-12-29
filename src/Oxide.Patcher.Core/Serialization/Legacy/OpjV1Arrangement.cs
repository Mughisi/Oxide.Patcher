using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.Serialization.Legacy;

/// <summary>
/// The order and the clone links of the hooks in a legacy file, so that the old patcher, and this one reading the file back, apply to every method what the
/// project applies to it, in that order. A method keeps the author's listing and links when that gives the right result; otherwise its hooks take their places
/// in the order they are applied in, and a <c>BaseHookName</c> link that would make the old patcher go wrong is dropped.
/// <para>Methods do not depend on each other.</para>
/// </summary>
internal sealed class OpjV1Arrangement
{
    private readonly List<HookDefinition> _merged;
    private readonly Dictionary<string, HookDefinition> _byName;
    private readonly HashSet<HookDefinition> _heldBack;
    private readonly Dictionary<HookedMethod, List<string>> _expected;

    // The one clone of each base hook that is linked to it.
    private readonly Dictionary<HookDefinition, HookDefinition> _cloneOf = new(ReferenceEqualityComparer.Instance);

    private OpjV1Arrangement(IEnumerable<HookDefinition> merged, IReadOnlyDictionary<HookDefinition, string> omitted)
    {
        var all = merged.ToList();
        _expected = HookSequences.ByMethod(HookSequences.OfThisPatcher(all).Where(h => !omitted.ContainsKey(h)));
        _merged = all.FindAll(h => !omitted.ContainsKey(h));
        _byName = HookSequences.ByName(_merged);
        _heldBack = OpjV1Omissions.HeldBack(_merged, _byName);
    }

    /// <summary>
    /// What the project applies to each method, without the hooks that are left out.
    /// </summary>
    public IReadOnlyDictionary<HookedMethod, List<string>> Expected => _expected;

    public IReadOnlyList<OpjV1Entry> Entries { get; private set; } = [];

    /// <summary>
    /// Arranges the hooks of one assembly.
    /// </summary>
    /// <param name="listed">The hooks in the order an author lists them.</param>
    /// <param name="merged">The same hooks in the order the project applies them.</param>
    /// <param name="omitted">The hooks that are not written (see <see cref="OpjV1Omissions"/>).</param>
    /// <returns>The arrangement.</returns>
    public static OpjV1Arrangement Of(IEnumerable<HookDefinition> listed, IEnumerable<HookDefinition> merged, IReadOnlyDictionary<HookDefinition, string> omitted)
    {
        var arrangement = new OpjV1Arrangement(merged, omitted);
        arrangement.Arrange(listed.Where(h => !omitted.ContainsKey(h)).ToList());

        return arrangement;
    }

    private void Arrange(List<HookDefinition> list)
    {
        // Links: first those that hold a hook back, then those of applied hooks; a flagged hook does not need its link.
        foreach (var hook in _merged.OrderBy(h => _heldBack.Contains(h) ? 0 : h.Flagged ? 2 : 1))
        {
            Link(hook);
        }

        var (old, reread) = Applied(list);
        foreach (var method in _merged.GroupBy(HookedMethod.Of).Where(m => !AsExpected(m.Key, old, reread)).ToList())
        {
            var places = Enumerable.Range(0, list.Count).Where(i => HookedMethod.Of(list[i]) == method.Key).ToList();
            foreach (var (place, hook) in places.Zip(method))
            {
                list[place] = hook;
            }

            Relink([.. method], method.Key);
        }

        Entries = [.. list.Select(h => new OpjV1Entry(h, Written(h)))];
    }

    // Without optional links the listed order is the applied order; each is taken back only when it leaves that so.
    private void Relink(List<HookDefinition> hooks, HookedMethod method)
    {
        var optional = hooks.FindAll(h => !_heldBack.Contains(h));
        foreach (var hook in optional)
        {
            Unlink(hook);
        }

        // Flagged bases on other methods, which hold hooks of this one back.
        var context = hooks.Where(_heldBack.Contains).Select(h => HookSequences.BaseOf(h, _byName)!).Where(b => HookedMethod.Of(b) != method).Concat(hooks).ToList();
        foreach (var hook in optional)
        {
            if (Link(hook))
            {
                var (old, reread) = Applied(context);
                if (!AsExpected(method, old, reread))
                {
                    Unlink(hook);
                }
            }
        }
    }

    // Only a hook that is held back is linked across methods, and then its flagged base is not linked further up: read back, this patcher moves
    // a whole chain to its last clone, and with it hooks of the other method.
    private bool Link(HookDefinition hook) =>
        HookSequences.BaseOf(hook, _byName) is { } parent
        && (_heldBack.Contains(hook) || HookedMethod.Of(parent) == HookedMethod.Of(hook))
        && !(_cloneOf.TryGetValue(hook, out var clone) && HookedMethod.Of(clone) != HookedMethod.Of(hook))
        && !SharesResult(hook, parent)
        && _cloneOf.TryAdd(parent, hook);

    // The old patcher weaves a linked chain with one weaver, which keeps the variable of an rN for the hooks further down. A chain with a flag in it is
    // never woven, so it shares nothing.
    private bool SharesResult(HookDefinition hook, HookDefinition parent)
    {
        var above = new HashSet<int>();
        for (var current = parent; current is not null; current = IsLinked(current) ? HookSequences.BaseOf(current, _byName) : null)
        {
            above.UnionWith(Results(current));
        }

        for (var current = hook; current is not null; current = _cloneOf.GetValueOrDefault(current))
        {
            if (HookSequences.FlaggedAtOrAbove(current, _byName) is null && Results(current).Any(above.Contains))
            {
                return true;
            }
        }

        return false;
    }

    // The calls whose results a hook passes, as the old patcher keys them: r0 and r1 are both the first instruction.
    private static IEnumerable<int> Results(HookDefinition hook) =>
        hook is SimpleHook { ArgumentBehavior: ArgumentBehavior.UseArgumentString } simple
            ? HookSequences.ParseArguments(simple.ArgumentString).Expressions.Where(static a => a.Kind == ArgumentKind.Result).Select(static a => Math.Max(a.Index - 1, 0))
            : [];

    private void Unlink(HookDefinition hook)
    {
        if (IsLinked(hook))
        {
            _cloneOf.Remove(HookSequences.BaseOf(hook, _byName)!);
        }
    }

    private bool IsLinked(HookDefinition hook) =>
        HookSequences.BaseOf(hook, _byName) is { } parent && ReferenceEquals(_cloneOf.GetValueOrDefault(parent), hook);

    // A base that is not in the project (switched off, for example) leaves the hook to stand alone in every patcher; the name stays as it is.
    private HookDefinition Written(HookDefinition hook) =>
        HookSequences.BaseOf(hook, _byName) is null || IsLinked(hook) ? hook : hook with { BaseHookName = null };

    private (Dictionary<HookedMethod, List<string>>? Old, Dictionary<HookedMethod, List<string>> Reread) Applied(List<HookDefinition> list)
    {
        var written = list.ConvertAll(Written);
        var candidates = written.Select(static (hook, i) => new MergeCandidate(hook, 0, string.Empty, new MergeSlot(0, i))).ToList();
        var reread = HookSequences.OfThisPatcher(HookOrdering.Arrange(candidates, string.Empty, []).Select(static c => c.Hook));

        return (HookSequences.OfTheOldPatcher(written) is { } old ? HookSequences.ByMethod(old) : null, HookSequences.ByMethod(reread));
    }

    private bool AsExpected(HookedMethod method, Dictionary<HookedMethod, List<string>>? old, Dictionary<HookedMethod, List<string>> reread) =>
        old is not null && HookSequences.Same(_expected, old, method) && HookSequences.Same(_expected, reread, method);
}
