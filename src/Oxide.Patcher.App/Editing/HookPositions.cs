using System.Globalization;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.Editing;

/// <summary>
/// What a picked instruction is stored as, and where a stored index is now; only a pick writes an index and its base. A row is a position in <see cref="MethodPreview.Rows"/>,
/// the method as the earlier hooks leave it, which an <see cref="IndexBase.Modified"/> index counts. An incomplete preview only gives the numbers of the game method.
/// </summary>
public static class HookPositions
{
    private const string _removed = "An earlier hook removes this instruction.";
    private const string _notApplied = "The earlier hooks cannot be applied, so the picked instruction cannot be counted after them.";
    private const string _unknown = "The earlier hooks cannot be applied, so it is not known which instruction this number means.";

    /// <summary>
    /// What a pick of a row of the method with the earlier hooks is stored as.
    /// </summary>
    /// <param name="preview">The method with the hooks before this one.</param>
    /// <param name="row">The picked row.</param>
    /// <param name="current">What the index of the hook counts now; null for a new hook.</param>
    /// <returns>The place, or why the row has none.</returns>
    public static (NewHookPlace? Place, string? Reason) FromRow(MethodPreview preview, int row, IndexBase? current)
    {
        ArgumentNullException.ThrowIfNull(preview);

        if (row < 0 || row >= preview.Rows.Length)
        {
            return (null, Missing(row));
        }

        if (preview.IsIncomplete)
        {
            return current == IndexBase.Original && preview.Rows[row].OriginalIndex is { } game
                ? (new NewHookPlace(game, IndexBase.Original), null)
                : (null, _notApplied);
        }

        // A hook that moves keeps what it counts. A new one counts the game method until an earlier hook changes it: the legacy export has to leave out a hook
        // that counts the game method behind one that changes it.
        var countsOriginal = current == IndexBase.Original || (current is null && !preview.ChangesBody);

        // An instruction an earlier hook inserted has no number in the game method, so its place counts the rows whatever the hook counted.
        return countsOriginal && preview.Rows[row].OriginalIndex is { } original
            ? (new NewHookPlace(original, IndexBase.Original), null)
            : (new NewHookPlace(row, IndexBase.Modified), null);
    }

    /// <summary>
    /// What a pick of an instruction of the untouched game method is stored as.
    /// </summary>
    /// <param name="preview">The method with the hooks before this one; null, or incomplete, when they cannot all be applied.</param>
    /// <param name="originalIndex">The number of the instruction in the game method.</param>
    /// <param name="current">What the index of the hook counts now; null for a new hook.</param>
    /// <param name="earlierHooksChangeBody">Whether a hook before this one changes the body; used when there is no complete <paramref name="preview"/> to say so.</param>
    /// <returns>The place, or why the instruction has none.</returns>
    public static (NewHookPlace? Place, string? Reason) FromOriginal(MethodPreview? preview, int originalIndex, IndexBase? current, bool earlierHooksChangeBody)
    {
        if (preview is { IsIncomplete: false })
        {
            var (row, reason) = RowOf(preview, originalIndex, IndexBase.Original);

            return row is { } found ? FromRow(preview, found, current) : (null, reason);
        }

        if (originalIndex < 0 || originalIndex >= preview?.OriginalCount)
        {
            return (null, Missing(originalIndex));
        }

        if (!earlierHooksChangeBody)
        {
            return (new NewHookPlace(originalIndex, current ?? IndexBase.Original), null);
        }

        return current == IndexBase.Original ? (new NewHookPlace(originalIndex, IndexBase.Original), null) : (null, _notApplied);
    }

    /// <summary>
    /// The row a stored index points at.
    /// </summary>
    /// <param name="preview">The method with the hooks before this one.</param>
    /// <param name="index">The injection index.</param>
    /// <param name="indexBase">What <paramref name="index"/> counts.</param>
    /// <returns>The row, or why the index has none.</returns>
    public static (int? Row, string? Reason) RowOf(MethodPreview preview, int index, IndexBase indexBase)
    {
        ArgumentNullException.ThrowIfNull(preview);

        // The rows lack what an earlier hook inserts, so a number that counts it may well be past them.
        if (indexBase == IndexBase.Modified && preview.IsIncomplete && index >= 0)
        {
            return (null, _unknown);
        }

        var count = indexBase == IndexBase.Original ? preview.OriginalCount : preview.Rows.Length;
        if (index < 0 || index >= count)
        {
            return (null, Missing(index));
        }

        if (indexBase == IndexBase.Modified)
        {
            return (index, null);
        }

        for (var row = 0; row < preview.Rows.Length; row++)
        {
            if (preview.Rows[row].OriginalIndex == index)
            {
                return (row, null);
            }
        }

        return (null, _removed);
    }

    private static string Missing(int index) => string.Create(CultureInfo.InvariantCulture, $"The method has no instruction #{index}.");
}
