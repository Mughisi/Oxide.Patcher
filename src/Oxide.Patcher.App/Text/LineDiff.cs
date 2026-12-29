using System.Collections.Immutable;
using Oxide.Patcher.App.Models.Code;

namespace Oxide.Patcher.App.Text;

/// <summary>
/// Compares two texts line by line by their longest common subsequence. The lines both texts start and end with are taken as they stand; the table has one cell for
/// each pair of the lines between them, so it is meant for texts as short as a method.
/// </summary>
internal static class LineDiff
{
    /// <summary>
    /// Compares two texts.
    /// </summary>
    /// <param name="before">The lines of the old text.</param>
    /// <param name="after">The lines of the new text.</param>
    /// <returns>The lines of both in reading order; where lines are replaced, the removed ones come before the added ones.</returns>
    public static ImmutableArray<DiffLine> Compare(IReadOnlyList<string> before, IReadOnlyList<string> after)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);

        var shorter = Math.Min(before.Count, after.Count);
        var head = 0;
        while (head < shorter && before[head] == after[head])
        {
            head++;
        }

        var tail = 0;
        while (tail < shorter - head && before[before.Count - 1 - tail] == after[after.Count - 1 - tail])
        {
            tail++;
        }

        // Where the lines between the common ones stop, in each text.
        var (oldEnd, newEnd) = (before.Count - tail, after.Count - tail);

        // How many lines the rest of the old text between them, from i, has in common with that of the new one, from j.
        var common = new int[oldEnd - head + 1, newEnd - head + 1];
        for (var i = oldEnd - head - 1; i >= 0; i--)
        {
            for (var j = newEnd - head - 1; j >= 0; j--)
            {
                common[i, j] = before[head + i] == after[head + j] ? common[i + 1, j + 1] + 1 : Math.Max(common[i + 1, j], common[i, j + 1]);
            }
        }

        var lines = ImmutableArray.CreateBuilder<DiffLine>();
        for (var i = 0; i < head; i++)
        {
            Same(i);
        }

        var (old, now) = (head, head);
        while (old < oldEnd || now < newEnd)
        {
            if (old < oldEnd && now < newEnd && before[old] == after[now])
            {
                Same(now);
                old++;
                now++;
            }
            else if (old < oldEnd && (now == newEnd || common[old - head + 1, now - head] >= common[old - head, now - head + 1]))
            {
                lines.Add(new DiffLine(DiffKind.Removed, before[old], null));
                old++;
            }
            else
            {
                lines.Add(new DiffLine(DiffKind.Added, after[now], now + 1));
                now++;
            }
        }

        for (var i = newEnd; i < after.Count; i++)
        {
            Same(i);
        }

        return lines.ToImmutable();

        void Same(int at) => lines.Add(new DiffLine(DiffKind.Same, after[at], at + 1));
    }
}
