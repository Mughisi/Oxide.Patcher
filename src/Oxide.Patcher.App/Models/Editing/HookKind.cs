using Oxide.Patcher.App.Editing;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Models.Editing;

/// <summary>
/// The kind of a hook as the editor presents it; <see cref="HookEdits.KindOf(HookDefinition)"/> maps a hook to it.
/// </summary>
public enum HookKind
{
    /// <summary>
    /// A <see cref="SimpleHook"/>: calls an Oxide hook with chosen arguments.
    /// </summary>
    Simple,

    /// <summary>
    /// A <see cref="ModifyHook"/>: inserts a hand-written IL instruction list.
    /// </summary>
    Modify,

    /// <summary>
    /// An <see cref="InitOxideHook"/>: the hook that starts Oxide; it cannot be converted.
    /// </summary>
    InitializeOxide,

    /// <summary>
    /// A <see cref="CSharpHook"/>: adds C# code to the method, or replaces a part of it; it cannot be converted.
    /// </summary>
    CSharp,
}
