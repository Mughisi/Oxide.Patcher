using Oxide.Patcher.App.ViewModels.Hooks;

namespace Oxide.Patcher.App.Models.Hooks;

/// <summary>
/// Which kinds of hook <see cref="HookListViewModel"/> shows: everything, or one <see cref="Editing.HookKind"/>.
/// </summary>
public enum HookKindFilter
{
    /// <summary>
    /// Every kind.
    /// </summary>
    All,

    /// <summary>
    /// Only <see cref="Oxide.Patcher.App.Models.Editing.HookKind.Simple"/> hooks.
    /// </summary>
    Simple,

    /// <summary>
    /// Only <see cref="Oxide.Patcher.App.Models.Editing.HookKind.Modify"/> hooks.
    /// </summary>
    Modify,

    /// <summary>
    /// Only <see cref="Oxide.Patcher.App.Models.Editing.HookKind.InitializeOxide"/> hooks.
    /// </summary>
    InitializeOxide,

    /// <summary>
    /// Only <see cref="Oxide.Patcher.App.Models.Editing.HookKind.CSharp"/> hooks.
    /// </summary>
    CSharp,
}
