using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.Decompile.Models;

namespace Oxide.Patcher.App.ViewModels.Code;

/// <summary>
/// One row of the code tree. A node that can have children (an assembly, a namespace, a type) starts with one <see cref="CodeNodeKind.Loading"/> row and
/// reads its children the first time it is expanded.
/// </summary>
public sealed partial class CodeNodeViewModel : ObservableObject
{
    private readonly Action<CodeNodeViewModel>? _expanded;

    internal CodeNodeViewModel(CodeNodeKind kind, string name, string display, Action<CodeNodeViewModel>? expanded = null)
    {
        Kind = kind;
        Name = name;
        Display = display;
        _expanded = expanded;
        if (HasChildren)
        {
            Children.Add(Placeholder());
        }
    }

    /// <summary>
    /// What the row is.
    /// </summary>
    public CodeNodeKind Kind { get; }

    /// <summary>
    /// The name: the assembly file, the namespace (empty for the global one), the type, or the metadata name of a member.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// The text of the row; the C# line of a member.
    /// </summary>
    public string Display { get; }

    /// <summary>
    /// The assembly file name the node belongs to; null for a <see cref="CodeNodeKind.Loading"/> or <see cref="CodeNodeKind.Message"/> row.
    /// </summary>
    public string? Assembly { get; internal init; }

    /// <summary>
    /// The Cecil full name of the type of a type node, or of the declaring type of a member node; otherwise null.
    /// </summary>
    public string? TypeFullName { get; internal init; }

    /// <summary>
    /// The method of a method node; otherwise null.
    /// </summary>
    public MethodKey? Method { get; internal init; }

    /// <summary>
    /// The rows below this one.
    /// </summary>
    public ObservableCollection<CodeNodeViewModel> Children { get; } = [];

    /// <summary>
    /// Whether the node is open; opening it reads its children.
    /// </summary>
    [ObservableProperty]
    public partial bool IsExpanded { get; set; }

    /// <summary>
    /// Whether the row is the selected one of the tree. A row that is read again is selected again.
    /// </summary>
    [ObservableProperty]
    public partial bool IsSelected { get; set; }

    /// <summary>
    /// Whether the project has a manifest for the assembly of an assembly node.
    /// </summary>
    [ObservableProperty]
    public partial bool IsProjectAssembly { get; internal set; }

    /// <summary>
    /// How many hooks of the project are on the method, or on any method of the type, namespace or assembly.
    /// </summary>
    [ObservableProperty]
    public partial int HookCount { get; internal set; }

    /// <summary>
    /// Whether the node can have rows below it.
    /// </summary>
    internal bool HasChildren => Kind is CodeNodeKind.Assembly or CodeNodeKind.Namespace or CodeNodeKind.Type;

    /// <summary>
    /// How far the children are.
    /// </summary>
    internal ChildState State { get; set; }

    /// <summary>
    /// Counts how often the children were forgotten: a read that started before the last time is out of date.
    /// </summary>
    internal int Version { get; set; }

    /// <summary>
    /// Completes when the children that are being read are there.
    /// </summary>
    internal Task LoadTask { get; set; } = Task.CompletedTask;

    /// <summary>
    /// What to open below this node when its children are there again.
    /// </summary>
    internal Expansion? Pending { get; set; }

    /// <summary>
    /// What tells a child from its siblings, and the same child of a tree that was read again from others.
    /// </summary>
    internal (CodeNodeKind, string, string) Identity => (Kind, Name, Display);

    internal static CodeNodeViewModel Placeholder() => new(CodeNodeKind.Loading, string.Empty, "Loading...");

    /// <summary>
    /// What is open below this node now, or is to be opened; null when the node is closed.
    /// </summary>
    internal Expansion? Snapshot()
    {
        if (!IsExpanded)
        {
            return null;
        }

        var open = State == ChildState.Loaded || Pending is null ? new Expansion() : new Expansion(Pending);
        foreach (var child in Children)
        {
            if (child.IsSelected)
            {
                open.Selected = child.Identity;
            }

            if (child.Snapshot() is { } below)
            {
                open[child.Identity] = below;
            }
        }

        return open;
    }

    partial void OnIsExpandedChanged(bool value)
    {
        if (value)
        {
            _expanded?.Invoke(this);
        }
    }

    internal enum ChildState
    {
        NotLoaded,
        Loading,
        Loaded,
        Failed,
    }

    /// <summary>
    /// Which children of an open node are open, and so on down.
    /// </summary>
    internal sealed class Expansion : Dictionary<(CodeNodeKind, string, string), Expansion>
    {
        public Expansion()
        {
        }

        public Expansion(Expansion other)
            : base(other)
        {
            Selected = other.Selected;
        }

        /// <summary>
        /// The child that is the selected row of the tree; null when none of the children is.
        /// </summary>
        public (CodeNodeKind, string, string)? Selected { get; set; }
    }
}
