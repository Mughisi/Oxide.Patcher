using System.Collections.Immutable;

namespace Oxide.Patcher.Models;

/// <summary>
/// Element-wise equality and hashing for <see cref="ImmutableArray{T}"/> members of records, whose compiler
/// generated equality would compare the arrays by reference. A default array counts as an empty one.
/// </summary>
internal static class SequenceEquality
{
    /// <summary>
    /// True when both arrays hold equal elements in the same order.
    /// </summary>
    public static bool Equal<T>(ImmutableArray<T> left, ImmutableArray<T> right)
    {
        var leftItems = left.IsDefault ? [] : left.AsSpan();
        var rightItems = right.IsDefault ? [] : right.AsSpan();
        if (leftItems.Length != rightItems.Length)
        {
            return false;
        }

        var comparer = EqualityComparer<T>.Default;
        for (var i = 0; i < leftItems.Length; i++)
        {
            if (!comparer.Equals(leftItems[i], rightItems[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Adds every element of <paramref name="items"/> to <paramref name="hash"/>, in order.
    /// </summary>
    public static void AddTo<T>(ref HashCode hash, ImmutableArray<T> items)
    {
        if (items.IsDefaultOrEmpty)
        {
            return;
        }

        foreach (var item in items)
        {
            hash.Add(item);
        }
    }
}
