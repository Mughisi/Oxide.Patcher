using System.Collections.Immutable;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;
using Oxide.Patcher.Serialization.V2;

namespace Oxide.Patcher.Serialization.Legacy;

/// <summary>
/// Which hooks of one assembly a legacy file has to leave out, and why. The rest can always be listed so that both patchers apply it like the project does
/// (see <see cref="OpjV1Arrangement"/>). Left out are:
/// <list type="bullet">
/// <item>a hook the format has no words for, and a hook that this patcher does not apply but the old one would;</item>
/// <item>a hook with an <see cref="IndexBase.Original"/> index behind a written hook that changes its method: v1 counts the body as the hooks before left it, which
/// gives the same instruction only when none of them changed it;</item>
/// <item>what depends on a left out hook: every clone of it and, when the project applies it, every later hook on its method that counts what it adds.</item>
/// </list>
/// A hook only depends on hooks applied before it, so one pass over the merged order decides them all.
/// </summary>
internal sealed class OpjV1Omissions
{
    private readonly Func<HookDefinition, string?> _inexpressible;
    private readonly IReadOnlyDictionary<HookDefinition, string> _refused;
    private readonly Dictionary<string, HookDefinition> _byName;
    private readonly HashSet<HookDefinition> _applied;

    private readonly Dictionary<HookDefinition, string> _reasons = new(ReferenceEqualityComparer.Instance);

    // By method: the first written hook that changes the body, and the left out hooks the project changes it with.
    private readonly Dictionary<HookedMethod, HookDefinition> _changedBy = [];
    private readonly Dictionary<HookedMethod, List<HookDefinition>> _missing = [];

    // The one clone of a flagged base that is written unflagged; only the link keeps the old patcher from applying it.
    private readonly Dictionary<HookDefinition, HookDefinition> _heldBack = new(ReferenceEqualityComparer.Instance);

    private OpjV1Omissions(IReadOnlyList<HookDefinition> merged, Func<HookDefinition, string?> inexpressible, IReadOnlyDictionary<HookDefinition, string> refused)
    {
        _inexpressible = inexpressible;
        _refused = refused;
        _byName = HookSequences.ByName(merged);
        _applied = new HashSet<HookDefinition>(HookSequences.OfThisPatcher(merged), ReferenceEqualityComparer.Instance);
        foreach (var hook in merged)
        {
            Decide(hook);
        }
    }

    /// <summary>
    /// Why each hook that cannot be written cannot be.
    /// </summary>
    /// <param name="merged">The hooks of the assembly in the order the project applies them.</param>
    /// <param name="inexpressible">Why the format has no words for a hook, or null.</param>
    /// <param name="refused">Hooks that are left out whatever the rules say, with the reason (compared by reference).</param>
    /// <returns>The reasons by hook (compared by reference); a hook that is not in it is written.</returns>
    public static IReadOnlyDictionary<HookDefinition, string> Of(
        IReadOnlyList<HookDefinition> merged, Func<HookDefinition, string?> inexpressible, IReadOnlyDictionary<HookDefinition, string> refused) =>
        new OpjV1Omissions(merged, inexpressible, refused)._reasons;

    private void Decide(HookDefinition hook)
    {
        var method = HookedMethod.Of(hook);
        var changes = _applied.Contains(hook) && hook is not ModifyHook { RemoveCount: 0, Instructions.IsDefaultOrEmpty: true };
        if (Reason(hook, method) is { } reason)
        {
            _reasons.Add(hook, reason);
            if (changes)
            {
                if (!_missing.TryGetValue(method, out var missing))
                {
                    _missing.Add(method, missing = []);
                }

                missing.Add(hook);
            }
        }
        else if (changes)
        {
            _changedBy.TryAdd(method, hook);
        }
    }

    private string? Reason(HookDefinition hook, HookedMethod method)
    {
        if (_refused.TryGetValue(hook, out var refused))
        {
            return refused;
        }

        if (!ReferenceEquals(_byName[hook.Name], hook))
        {
            return "another hook of the assembly has the same name";
        }

        if (_inexpressible(hook) is { } inexpressible)
        {
            return inexpressible;
        }

        if (!hook.Flagged && (HookSequences.Refusal(hook) ?? (hook is ModifyHook modify && HookSequences.JumpsIntoWhatItRemoves(modify) ? "it jumps to an instruction it removes" : null)) is { } refusal)
        {
            return $"this patcher does not apply it ({refusal}), but the old patcher could";
        }

        if (IsInCycle(hook))
        {
            return "its base hooks form a cycle, so it is never applied";
        }

        if (HookSequences.BaseOf(hook, _byName) is { } parent && _reasons.ContainsKey(parent))
        {
            return $"it is a clone of '{parent.Name}', which is not in the file";
        }

        if (_applied.Contains(hook) && _missing.GetValueOrDefault(method)?.Find(m => DependsOn(hook, m)) is { } missing)
        {
            return IsOriginal(hook)
                ? $"it refers to the method as '{missing.Name}' leaves it, and '{missing.Name}' is not in the file"
                : $"its injection index counts what '{missing.Name}' adds to the method, and '{missing.Name}' is not in the file";
        }

        if (IsOriginal(hook) && _changedBy.TryGetValue(method, out var earlier))
        {
            return $"its injection index counts the instructions of the original method body, and '{earlier.Name}' changes that method before it in the exported file, "
                + "where the legacy format counts the body as earlier hooks left it";
        }

        return hook.Flagged || _applied.Contains(hook) ? null : ReasonNotApplied(hook);
    }

    // The project does not apply it, though nothing is wrong with the hook itself: can the old patcher be kept from applying it?
    private string? ReasonNotApplied(HookDefinition hook)
    {
        var parent = HookSequences.BaseOf(hook, _byName)!;
        if (HookSequences.FlaggedAtOrAbove(hook, _byName) is not { } flagged)
        {
            return $"the project does not apply it (its base hook '{parent.Name}' is not applied before it: it is on another method), but the old patcher would";
        }

        if (!ReferenceEquals(flagged, parent))
        {
            return $"the project does not apply it (the hook '{flagged.Name}' it builds on is flagged), but the old patcher only looks at the flag of its immediate base '{parent.Name}' and would";
        }

        return _heldBack.TryAdd(parent, hook)
            ? null
            : $"the project does not apply it (its base hook '{parent.Name}' is flagged), but the old patcher would: its files can hold one clone of a hook, and that is '{_heldBack[parent].Name}'";
    }

    /// <summary>
    /// The unflagged clones of a flagged base. Their link to it must stay: it is all that keeps the old patcher from applying them.
    /// </summary>
    /// <param name="written">The hooks that are written, in merged order.</param>
    /// <param name="byName">The same hooks by name.</param>
    /// <returns>Those clones (compared by reference); <see cref="Of"/> leaves at most one for each base.</returns>
    public static HashSet<HookDefinition> HeldBack(IEnumerable<HookDefinition> written, Dictionary<string, HookDefinition> byName) =>
        new(written.Where(h => !h.Flagged && HookSequences.BaseOf(h, byName) is { Flagged: true }), ReferenceEqualityComparer.Instance);

    private bool IsInCycle(HookDefinition hook)
    {
        var visited = new HashSet<string>(StringComparer.Ordinal);
        for (var current = HookSequences.BaseOf(hook, _byName); current is not null && visited.Add(current.Name); current = HookSequences.BaseOf(current, _byName))
        {
            if (ReferenceEquals(current, hook))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsOriginal(HookDefinition hook) => HookOrdering.TryGetPosition(hook, out _, out var indexBase) && indexBase == IndexBase.Original;

    // Whether a hook lands or reads somewhere else when a hook before it on its method is missing. An original index does not, but the rest of the hook
    // may count: operands and arguments always count the body and the locals as they are.
    private static bool DependsOn(HookDefinition hook, HookDefinition missing) =>
        !IsOriginal(hook)
        || missing is ModifyHook { RemoveCount: > 0 } or CSharpHook { Mode: not CSharpHookMode.Insert }
        || CountsInstructions(hook)
        || (CountsLocals(hook) && MayAddLocals(missing));

    private static bool CountsInstructions(HookDefinition hook) => hook switch
    {
        SimpleHook simple => Arguments(simple).Any(static a => a.Kind == ArgumentKind.Result),
        ModifyHook modify => modify.RemoveCount > 1
            || OpjV2Writer.Items(modify.Instructions).Any(static i => i is { OpType: OpType.Instruction, ReferencesNewInstruction: false })
            || (OpjV2Writer.Items(modify.Instructions) is [var first, ..] && IsStore(first)), // a new local gets its type from the instruction in front
        _ => false
    };

    private static bool CountsLocals(HookDefinition hook) => hook switch
    {
        SimpleHook simple => Arguments(simple).Any(static a => a.Kind == ArgumentKind.Local)
            || (simple.ReturnBehavior == ReturnBehavior.UseArgumentString && ArgumentStringParser.ParseReturn(simple.ArgumentString).Return is { Kind: ReturnTargetKind.Local }),
        ModifyHook modify => OpjV2Writer.Items(modify.Instructions).Any(static i => i.OpType is OpType.Variable or OpType.VariableIndex || IsStore(i) || i.OpCode.StartsWith("ldloc", StringComparison.Ordinal)),
        _ => false
    };

    private static bool MayAddLocals(HookDefinition hook) => hook switch
    {
        SimpleHook simple => simple.Deprecation is not null || simple.ReturnBehavior != ReturnBehavior.Continue || CountsInstructions(simple),
        ModifyHook modify => OpjV2Writer.Items(modify.Instructions).Any(IsStore),
        InitOxideHook => false,
        _ => true
    };

    private static bool IsStore(InstructionData instruction) => instruction.OpCode.StartsWith("stloc", StringComparison.Ordinal);

    // A return mapping that cannot be read must not hide the arguments: the hook is applied with them when its return behaviour does not read the mapping.
    private static ImmutableArray<ArgumentExpression> Arguments(SimpleHook hook) =>
        hook.ArgumentBehavior == ArgumentBehavior.UseArgumentString ? HookSequences.ParseArguments(hook.ArgumentString).Expressions : [];
}
