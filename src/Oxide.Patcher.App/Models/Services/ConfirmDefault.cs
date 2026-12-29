namespace Oxide.Patcher.App.Models.Services;

/// <summary>
/// Which button of a yes/no question the Enter key chooses.
/// </summary>
public enum ConfirmDefault
{
    /// <summary>
    /// The button that says yes.
    /// </summary>
    Accept,

    /// <summary>
    /// The button that says no: for a question whose yes cannot be undone.
    /// </summary>
    Cancel,
}
