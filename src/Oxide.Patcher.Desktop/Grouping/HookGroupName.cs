using System.Windows.Data;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.ViewModels.Hooks;

namespace Oxide.Patcher.Desktop.Grouping;

/// <summary>
/// The name of a group of the hook list (what <see cref="CollectionViewGroup.Name"/> is): the title the header shows, the key path the collapse state is kept under
/// (<see cref="HookGroupState"/>) and that state as an observable <see cref="Entry"/> for the header to bind to. Two names are equal when their paths are.
/// </summary>
internal sealed class HookGroupName(string path, string title, HookGroupEntry entry) : IEquatable<HookGroupName>
{
    /// <summary>
    /// The key path of the group.
    /// </summary>
    public string Path { get; } = path;

    /// <summary>
    /// The text of the header: the assembly, or the category as <see cref="HookListItemViewModel.CategoryGroup"/> has it.
    /// </summary>
    public string Title { get; } = title;

    /// <summary>
    /// Whether the group is expanded, observable and settable.
    /// </summary>
    public HookGroupEntry Entry { get; } = entry;

    /// <inheritdoc />
    public bool Equals(HookGroupName? other) => other is not null && string.Equals(Path, other.Path, StringComparison.Ordinal);

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as HookGroupName);

    /// <inheritdoc />
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Path);

    /// <inheritdoc />
    public override string ToString() => Title;
}
