using System.Collections.Immutable;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Decompile.Mapping;

/// <summary>
/// Puts hooks on the lines of a decompiled method and turns a line back into the instruction a new hook would go to. The code and the instruction list
/// (<see cref="MethodListing.Read"/>) must be of the same body: the original one, except for <see cref="PlaceAt"/> and
/// <see cref="InstructionIndexForLine(DecompiledMethod, ImmutableArray{ListedInstruction}, int, out string?)"/>, which also serve a method with hooks applied. Stateless.
/// </summary>
public static class HookCodeMapper
{
    private const string _modifiedIndex = "The index counts instructions that earlier hooks added, so it has no place in the original code.";
    private const string _negativeIndex = "The injection index is negative.";
    private const string _beyondEnd = "The injection index is beyond the end of the method.";
    private const string _unknownOrder = "The order the hooks of this method are applied in is not known, so this index cannot be placed.";
    private const string _noIndex = "This kind of hook has no injection index.";
    private const string _inTheMiddle = "The hook runs in the middle of this statement.";
    private const string _beforeOwnCode = "The hook is in front of instructions of the code before this statement, so it may not run exactly when the statement starts.";
    private const string _noStatement = "There is no statement on this line.";
    private const string _otherListing = "The listed instructions do not match the decompiled code.";

    /// <summary>
    /// Finds the place of a hook. An index of <see cref="IndexBase.Modified"/> can be placed only when no hook applied before this one changes the body.
    /// A hook that is not at the statement's <see cref="StatementSpan.EntryInstruction"/> is drawn on it as <see cref="AnchorKind.InsideStatement"/> with a note.
    /// </summary>
    /// <param name="hook">A hook of the method.</param>
    /// <param name="code">The decompiled method.</param>
    /// <param name="il">The instructions of the method's original body.</param>
    /// <param name="hooksOnTheMethod">
    /// All hooks of the method, <paramref name="hook"/> among them, in the order the patch engine applies them: those of <see cref="LayerMerger.Merge"/> in the order of
    /// <see cref="ResolvedManifest.Hooks"/>, then the disabled ones. <see cref="LayerMerger.MergeIncludingDisabled"/> and <see cref="HookDefinition.Order"/> do not give
    /// that order. A <see cref="IndexBase.Modified"/> hook that is not in the sequence cannot be placed.
    /// </param>
    /// <returns>The placement, or why there is none.</returns>
    public static HookPlacement Place(HookDefinition hook, DecompiledMethod code, ImmutableArray<ListedInstruction> il, IEnumerable<HookDefinition> hooksOnTheMethod)
    {
        ArgumentNullException.ThrowIfNull(hook);
        ArgumentNullException.ThrowIfNull(hooksOnTheMethod);

        ThrowIfMissing(code, il);

        if (PositionOf(hook) is not var (index, _))
        {
            return NotPlaced(PlacementState.NoIndex, _noIndex);
        }

        if (WhyIndexHasNoPlace(hook, hooksOnTheMethod) is { } why)
        {
            return NotPlaced(PlacementState.NotMappable, why);
        }

        return PlaceAt(index, code, il);
    }

    /// <summary>
    /// Finds the place of an instruction of the body the code shows, whatever a hook's index counts: for code that was decompiled from a method with hooks applied,
    /// the instructions are that body's.
    /// </summary>
    /// <param name="index">The position in <paramref name="il"/>.</param>
    /// <param name="code">The decompiled method.</param>
    /// <param name="il">The instructions of the body <paramref name="code"/> was made from.</param>
    /// <returns>The placement, or why there is none.</returns>
    public static HookPlacement PlaceAt(int index, DecompiledMethod code, ImmutableArray<ListedInstruction> il)
    {
        ThrowIfMissing(code, il);

        if (index < 0 || index >= il.Length)
        {
            return NotPlaced(PlacementState.OutOfRange, index < 0 ? _negativeIndex : _beyondEnd);
        }

        var offset = il[index].Offset;
        var mapping = code.MapAnchor(offset);
        if (mapping.Statement is not { } statement)
        {
            return new HookPlacement(PlacementState.NotMappable, index, offset, null, AnchorKind.Unmapped, mapping.Reason);
        }

        // Not the byte-wise Kind: a statement's range can begin with instructions of the statement before it.
        return mapping.IsEntry
            ? new HookPlacement(PlacementState.Placed, index, offset, statement.StartLine, AnchorKind.Boundary, null)
            : new HookPlacement(PlacementState.Placed, index, offset, statement.StartLine, AnchorKind.InsideStatement,
                statement.NoEntryReason ?? (index < statement.EntryInstruction ? _beforeOwnCode : _inTheMiddle));
    }

    /// <summary>
    /// Gets why a hook's injection index cannot be read as an index of the original body: the rule <see cref="Place"/> applies to a
    /// <see cref="IndexBase.Modified"/> index, for a caller that shows the instructions without the decompiled code.
    /// </summary>
    /// <param name="hook">A hook of the method.</param>
    /// <param name="hooksOnTheMethod">All hooks of the method in the order the patch engine applies them; see <see cref="Place"/>.</param>
    /// <returns>
    /// A plain sentence; null when the index counts the original body (it may still be outside it), and for a hook of a kind without an index.
    /// </returns>
    public static string? WhyIndexHasNoPlace(HookDefinition hook, IEnumerable<HookDefinition> hooksOnTheMethod)
    {
        ArgumentNullException.ThrowIfNull(hook);
        ArgumentNullException.ThrowIfNull(hooksOnTheMethod);

        return PositionOf(hook) is (_, IndexBase.Modified) ? WhyModifiedHasNoPlace(hook, hooksOnTheMethod) : null;
    }

    /// <summary>
    /// Gets the markers of the hooks that have a line, ordered by line; hooks on the same line by <see cref="HookDefinition.Order"/>, then as given.
    /// A hook without a line has no marker: <see cref="Place"/> says why.
    /// </summary>
    /// <param name="hooksOnTheMethod">
    /// All hooks of the method in the order the patch engine applies them: those of <see cref="LayerMerger.Merge"/>, <em>followed by</em> the disabled
    /// ones; never the order of <see cref="LayerMerger.MergeIncludingDisabled"/> (see <see cref="Place"/>). Flagged and disabled hooks get a marker too.
    /// </param>
    /// <param name="code">The decompiled method.</param>
    /// <param name="il">The instructions of the method's original body.</param>
    /// <returns>The markers.</returns>
    public static ImmutableArray<HookMarker> MarkersFor(IEnumerable<HookDefinition> hooksOnTheMethod, DecompiledMethod code, ImmutableArray<ListedInstruction> il)
    {
        ArgumentNullException.ThrowIfNull(hooksOnTheMethod);

        ThrowIfMissing(code, il);

        var inApplyOrder = hooksOnTheMethod.ToList();
        var markers = ImmutableArray.CreateBuilder<HookMarker>();
        foreach (var hook in inApplyOrder.OrderBy(h => h.Order))
        {
            var placement = Place(hook, code, il, inApplyOrder);
            if (placement.Line is { } line)
            {
                markers.Add(new HookMarker(hook.Id, hook.HookName, line, placement) { IsFlagged = hook.Flagged, IsDisabled = hook.Disabled });
            }
        }

        return [.. markers.OrderBy(m => m.Line)];
    }

    /// <summary>
    /// Gets the instruction a new hook on a line goes to; see the overload that also says why there is none.
    /// </summary>
    /// <param name="code">The decompiled method.</param>
    /// <param name="il">The instructions of the method's original body.</param>
    /// <param name="line">The line, counted from 1.</param>
    /// <returns>An index of <see cref="IndexBase.Original"/>, or null.</returns>
    public static int? InstructionIndexForLine(DecompiledMethod code, ImmutableArray<ListedInstruction> il, int line) =>
        InstructionIndexForLine(code, il, line, out _);

    /// <summary>
    /// Gets the instruction a new hook on a line goes to ("Hook here"): the <see cref="StatementSpan.EntryInstruction"/> of the statement at the line,
    /// so that the hook runs right before it. Where several parts of a loop header share the line, the part that comes first in the IL counts.
    /// </summary>
    /// <param name="code">The decompiled method.</param>
    /// <param name="il">The instructions of the method's original body.</param>
    /// <param name="line">The line, counted from 1.</param>
    /// <param name="reason">A plain sentence that says why there is no index; null when there is one.</param>
    /// <returns>An index of <see cref="IndexBase.Original"/>; null for a line without a statement or whose statement has no safe entry.</returns>
    public static int? InstructionIndexForLine(DecompiledMethod code, ImmutableArray<ListedInstruction> il, int line, out string? reason)
    {
        ThrowIfMissing(code, il);

        if (code.StatementAtLine(line) is not { } statement)
        {
            reason = code.UnmappedAtLine(line)?.Reason ?? _noStatement;

            return null;
        }

        if (statement.EntryInstruction is not { } entry)
        {
            reason = statement.NoEntryReason;

            return null;
        }

        reason = entry < il.Length ? null : _otherListing;

        return entry < il.Length ? entry : null;
    }

    private static (int Index, IndexBase Base)? PositionOf(HookDefinition hook) => hook switch
    {
        SimpleHook simple => (simple.InjectionIndex, simple.IndexBase),
        ModifyHook modify => (modify.InjectionIndex, modify.IndexBase),
        InitOxideHook initialize => (initialize.InjectionIndex, initialize.IndexBase),
        CSharpHook csharp => (csharp.InjectionIndex, IndexBase.Modified),
        _ => null
    };

    /// <summary>
    /// Null when the index of a <see cref="IndexBase.Modified"/> hook counts the original body.
    /// </summary>
    private static string? WhyModifiedHasNoPlace(HookDefinition hook, IEnumerable<HookDefinition> inApplyOrder)
    {
        var hooks = inApplyOrder.ToList();
        var position = hooks.FindIndex(h => h.Id == hook.Id);
        if (position < 0)
        {
            return _unknownOrder;
        }

        // Clone links are by name. A disabled hook is not in the merged project, so it is no base to anything.
        var byName = new Dictionary<string, HookDefinition>(StringComparer.Ordinal);
        foreach (var other in hooks.Where(h => !h.Disabled))
        {
            byName.TryAdd(other.Name, other);
        }

        return hooks.Take(position).Any(h => ChangesTheBody(h, byName)) ? _modifiedIndex : null;
    }

    private static bool ChangesTheBody(HookDefinition hook, Dictionary<string, HookDefinition> byName) =>
        !IsLeftOut(hook, byName) && hook is not ModifyHook { RemoveCount: 0, Instructions.IsDefaultOrEmpty: true };

    /// <summary>
    /// Whether the engine never weaves a hook: it is disabled, or skipped as flagged or as a clone of a flagged hook (<c>PatchRun.SkipBeforeWeaving</c>).
    /// </summary>
    private static bool IsLeftOut(HookDefinition hook, Dictionary<string, HookDefinition> byName)
    {
        if (hook.Disabled || hook.Flagged)
        {
            return true;
        }

        var visited = new HashSet<string>(StringComparer.Ordinal) { hook.Name };
        var current = hook;
        while (current.BaseHookName is { } baseName && byName.TryGetValue(baseName, out var found) && visited.Add(baseName))
        {
            if (found.Flagged)
            {
                return true;
            }

            current = found;
        }

        return false;
    }

    private static HookPlacement NotPlaced(PlacementState state, string reason) => new(state, null, null, null, null, reason);

    private static void ThrowIfMissing(DecompiledMethod code, ImmutableArray<ListedInstruction> il)
    {
        ArgumentNullException.ThrowIfNull(code);

        if (il.IsDefault)
        {
            throw new ArgumentException("The instruction list is not initialised.", nameof(il));
        }
    }
}
