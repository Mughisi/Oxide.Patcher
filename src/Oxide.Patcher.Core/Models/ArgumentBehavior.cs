namespace Oxide.Patcher.Models;

/// <summary>
/// Which arguments a simple hook passes to the injected call. Numeric values match the legacy file.
/// </summary>
public enum ArgumentBehavior
{
    /// <summary>
    /// No arguments.
    /// </summary>
    None,

    /// <summary>
    /// Only <c>this</c>.
    /// </summary>
    JustThis,

    /// <summary>
    /// Only the method parameters.
    /// </summary>
    JustParams,

    /// <summary>
    /// <c>this</c> and the method parameters.
    /// </summary>
    All,

    /// <summary>
    /// Arguments given by the hook's argument string.
    /// </summary>
    UseArgumentString
}
