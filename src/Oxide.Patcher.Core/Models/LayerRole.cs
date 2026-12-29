namespace Oxide.Patcher.Models;

/// <summary>
/// What an older file said a layer is for. Nothing depends on it, see <see cref="Layer.Role"/>.
/// </summary>
public enum LayerRole
{
    /// <summary>
    /// The shared base set of hooks.
    /// </summary>
    Base,

    /// <summary>
    /// A custom layer applied on top of the base.
    /// </summary>
    Custom
}
