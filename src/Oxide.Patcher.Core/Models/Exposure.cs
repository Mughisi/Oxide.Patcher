namespace Oxide.Patcher.Models;

/// <summary>
/// Visibility or modifier flag of a member. Numeric values match the legacy file.
/// </summary>
public enum Exposure
{
    /// <summary>
    /// Private.
    /// </summary>
    Private,

    /// <summary>
    /// Protected.
    /// </summary>
    Protected,

    /// <summary>
    /// Public.
    /// </summary>
    Public,

    /// <summary>
    /// Internal.
    /// </summary>
    Internal,

    /// <summary>
    /// Static.
    /// </summary>
    Static,

    /// <summary>
    /// No exposure (matches anything).
    /// </summary>
    Null
}
