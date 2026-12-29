namespace Oxide.Patcher.Models;

/// <summary>
/// Visibility of a method. Numeric values match the legacy file (stored as numbers in <c>.opj</c>).
/// </summary>
public enum MethodExposure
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
    Internal
}
