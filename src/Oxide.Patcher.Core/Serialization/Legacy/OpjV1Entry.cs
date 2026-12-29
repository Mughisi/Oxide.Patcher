using Oxide.Patcher.Models;

namespace Oxide.Patcher.Serialization.Legacy;

/// <summary>
/// A hook of a legacy file: the hook of the project, and as it is written (perhaps without the link to its base hook).
/// </summary>
/// <param name="Source">The hook of the project.</param>
/// <param name="Written">The hook the file holds.</param>
internal sealed record OpjV1Entry(HookDefinition Source, HookDefinition Written)
{
    /// <summary>
    /// True when the file does not say that the hook is a clone.
    /// </summary>
    public bool Unlinked => Source.BaseHookName is not null && Written.BaseHookName is null;
}
