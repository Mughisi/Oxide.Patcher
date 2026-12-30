using System.Collections.Immutable;
using System.Globalization;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.Text;

/// <summary>
/// Puts the hooks of a method into its IL: a header in front of the instructions each earlier hook inserted, the instructions the shown hook inserts, and a mark on
/// those it removes, which stay where they are.
/// </summary>
public static class IlLayout
{
    private const string _branchPrefix = "-> ";

    /// <summary>
    /// The rows to show.
    /// </summary>
    /// <param name="preview">The method with the earlier hooks, and what the shown hook does to it.</param>
    /// <param name="own">The hook that is shown; null in a view of the method.</param>
    /// <param name="ownRow">The row the shown hook goes in front of, from which it removes; null when it has no place.</param>
    /// <param name="hooks">The hooks of the method in the order they apply, which numbers them.</param>
    /// <returns>The rows in the order they are shown.</returns>
    public static ImmutableArray<ListedInstructionRow> Of(MethodPreview preview, HookDefinition? own, int? ownRow, IReadOnlyList<HookDefinition> hooks)
    {
        ArgumentNullException.ThrowIfNull(preview);

        return Of(preview, own, ownRow, hooks, [.. preview.Rows.Select(static row => new ListedInstructionRow(row.Instruction))]);
    }

    /// <summary>
    /// The rows to show, made of rows that are there already, one for each instruction of the listed body; their <see cref="ListedInstructionRow.Kind"/> and
    /// <see cref="ListedInstructionRow.Hook"/> are set to what they are in this layout.
    /// </summary>
    /// <param name="preview">The method with the earlier hooks; null when the listed body is the game's own.</param>
    /// <param name="own">The hook that is shown; null in a view of the method.</param>
    /// <param name="ownRow">The row the shown hook goes in front of; null when it has no place.</param>
    /// <param name="hooks">The hooks of the method in the order they apply.</param>
    /// <param name="rows">The rows of the listed body.</param>
    /// <returns>The rows in the order they are shown.</returns>
    internal static ImmutableArray<ListedInstructionRow> Of(
        MethodPreview? preview,
        HookDefinition? own,
        int? ownRow,
        IReadOnlyList<HookDefinition> hooks,
        ImmutableArray<ListedInstructionRow> rows)
    {
        ArgumentNullException.ThrowIfNull(hooks);

        // Rows that are not those of the preview (the game's own body shown beside it) have no hooks in them.
        if (preview is not null && preview.Rows.Length != rows.Length)
        {
            preview = null;
        }

        var woven = own is not null && preview?.Own is { Outcome: HookOutcome.Applied } result ? result : null;
        var inserted = woven?.Inserted ?? [];
        var shortOperands = new Dictionary<int, string>();
        for (var i = 0; i < inserted.Length && i < woven!.ShortOperands.Length; i++)
        {
            if (woven.ShortOperands[i] is { } shortened)
            {
                shortOperands[inserted[i].Index] = shortened;
            }
        }
        var removed = preview?.Own is not { Outcome: HookOutcome.Applied } ? (From: 0, To: 0) : (own, ownRow) switch
        {
            (CSharpHook { Mode: CSharpHookMode.ReplaceBody }, _) => (From: 0, To: rows.Length),
            (ModifyHook modify, { } first) => (From: first, To: Math.Min(rows.Length, first + Math.Max(0, modify.RemoveCount))),
            (CSharpHook { Mode: CSharpHookMode.Replace } csharp, { } first) => (From: first, To: Math.Min(rows.Length, first + Math.Max(0, csharp.ReplaceCount))),
            _ => (From: 0, To: 0),
        };
        var insertedAt = inserted.ToDictionary(static instruction => instruction.Index);

        // In the order of the body the shown hook makes; the number it shows for a position of that body is what a branch of an inserted instruction needs.
        var order = new List<(ListedInstruction? Inserted, int Row)>(rows.Length + inserted.Length);
        var shownAs = new Dictionary<int, string>();
        var position = 0;
        var next = 0;
        while (next < rows.Length || insertedAt.ContainsKey(position))
        {
            if (insertedAt.TryGetValue(position, out var instruction))
            {
                shownAs[position++] = "inserted";
                order.Add((instruction, -1));
                continue;
            }

            if (next < removed.From || next >= removed.To)
            {
                shownAs[position++] = next.ToString(CultureInfo.InvariantCulture);
            }

            order.Add((null, next++));
        }

        var shown = ImmutableArray.CreateBuilder<ListedInstructionRow>(order.Count);
        HookId? running = null;
        var ownNamed = false;
        foreach (var (instruction, row) in order)
        {
            var isRemoved = instruction is null && row >= removed.From && row < removed.To;
            if (own is not null && !ownNamed && (instruction is not null || isRemoved))
            {
                ownNamed = true;
                running = null;
                var detail = inserted.Length > 0 ? Count(inserted.Length) : "removes " + Count(removed.To - removed.From);
                shown.Add(ListedInstructionRow.Header(own.Id, own.Name, "this hook · " + detail, isOwn: true, isFlagged: false));
            }

            if (instruction is not null)
            {
                shown.Add(ListedInstructionRow.Inserted(Retarget(instruction, shownAs), own!.Id, shortOperands.GetValueOrDefault(instruction.Index)));
                continue;
            }

            var listed = rows[row];
            var earlier = preview?.Rows[row].Hook;

            // The rows of a preview that is being made again can still have a hook that was deleted since.
            if (earlier is { } gone && !isRemoved && !hooks.Any(each => each.Id == gone))
            {
                running = null;
                continue;
            }

            if (earlier is { } hook && !isRemoved && running != hook)
            {
                var count = 1;
                while (row + count < preview!.Rows.Length && preview.Rows[row + count].Hook == hook)
                {
                    count++;
                }

                shown.Add(Header(hooks, hook, count));
            }

            running = earlier;
            listed.Hook = earlier;
            listed.Kind = isRemoved ? IlRowKind.Removed : earlier is null ? IlRowKind.Game : IlRowKind.EarlierHook;
            shown.Add(listed);
        }

        return shown.ToImmutable();
    }

    private static ListedInstructionRow Header(IReadOnlyList<HookDefinition> hooks, HookId id, int count)
    {
        var position = 0;
        while (position < hooks.Count && hooks[position].Id != id)
        {
            position++;
        }

        var name = position < hooks.Count ? hooks[position].Name : id.Value;

        return ListedInstructionRow.Header(id, name, string.Create(CultureInfo.InvariantCulture, $"hook {position + 1} · {Count(count)}"), isOwn: false, isFlagged: false);
    }

    private static string Count(int count) => string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? "instruction" : "instructions")}");

    // The targets of an inserted branch count the body with the hook in it; the list numbers the instructions as they were before.
    private static ListedInstruction Retarget(ListedInstruction instruction, Dictionary<int, string> shownAs)
    {
        if (!instruction.Operand.StartsWith(_branchPrefix, StringComparison.Ordinal))
        {
            return instruction;
        }

        var targets = instruction.Operand[_branchPrefix.Length..]
            .Split(", ")
            .Select(target => int.TryParse(target, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && shownAs.TryGetValue(index, out var number) ? number : target);

        return instruction with { Operand = _branchPrefix + string.Join(", ", targets) };
    }
}
