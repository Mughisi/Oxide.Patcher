using System.Globalization;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Models.Hooks;

/// <summary>
/// One hook of the chain that <see cref="HookChainViewModel"/> shows.
/// </summary>
/// <param name="Id">The hook.</param>
/// <param name="Number">Its place among the hooks of the method, counted from 1.</param>
/// <param name="Kind">Its kind.</param>
/// <param name="Name">Its unique name.</param>
/// <param name="IsThis">Whether it is the hook of the tab.</param>
/// <param name="Tags">What there is to say about it: <c>not saved</c>, <c>disabled</c>, <c>flagged</c>, <c>failed</c>, those that hold, in that order.</param>
public sealed record ChainPill(HookId Id, int Number, HookKind Kind, string Name, bool IsThis, IReadOnlyList<string> Tags)
{
    /// <summary>
    /// What the pill says when the pointer rests on it.
    /// </summary>
    public string Hint { get; init; } = string.Empty;

    /// <summary>
    /// What names the pill: its number and the name of the hook.
    /// </summary>
    public string Label => string.Create(CultureInfo.InvariantCulture, $"Hook {Number}: {Name}");

    /// <summary>
    /// Whether it is the first of the chain: no arrow stands before it.
    /// </summary>
    public bool IsFirst => Number == 1;

    /// <summary>
    /// Whether the hook is switched off.
    /// </summary>
    public bool IsOff => Tags.Contains("disabled");

    /// <summary>
    /// Two pills are equal when they show the same.
    /// </summary>
    /// <param name="other">The other pill.</param>
    /// <returns>True when nothing that is shown differs.</returns>
    public bool Equals(ChainPill? other) =>
        other is not null && Id == other.Id && Number == other.Number && Kind == other.Kind && Name == other.Name && IsThis == other.IsThis && Hint == other.Hint
        && Tags.SequenceEqual(other.Tags, StringComparer.Ordinal);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Id, Number, Kind, Name, IsThis);
}
