namespace Oxide.Patcher.Models;

/// <summary>
/// What a simple hook does with the value returned by the injected call. Numeric values match the legacy file.
/// </summary>
public enum ReturnBehavior
{
    /// <summary>
    /// Ignore the result and continue.
    /// </summary>
    Continue,

    /// <summary>
    /// Return from the method when the result has the method's return type.
    /// </summary>
    ExitWhenValidType,

    /// <summary>
    /// Retired: the importer reports it as a diagnostic and the hook is skipped.
    /// </summary>
    ModifyRefArg,

    /// <summary>
    /// Behaviour given by the hook's argument string.
    /// </summary>
    UseArgumentString,

    /// <summary>
    /// Return from the method when the result is not null.
    /// </summary>
    ExitWhenNonNull
}
