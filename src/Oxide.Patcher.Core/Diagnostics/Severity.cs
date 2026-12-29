namespace Oxide.Patcher.Diagnostics;

/// <summary>
/// How serious a <c>Diagnostic</c> is.
/// </summary>
public enum Severity
{
    /// <summary>
    /// Informational; nothing needs to be done.
    /// </summary>
    Info,

    /// <summary>
    /// Something is off but the operation continued.
    /// </summary>
    Warning,

    /// <summary>
    /// The operation could not do what was asked.
    /// </summary>
    Error
}
