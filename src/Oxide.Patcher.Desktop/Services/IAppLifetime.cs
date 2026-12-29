namespace Oxide.Patcher.Desktop.Services;

/// <summary>
/// Ends the application; the window service asks for it when the last window is gone. A seam so that tests do not shut the test process' WPF down.
/// </summary>
internal interface IAppLifetime
{
    /// <summary>
    /// Ends the application.
    /// </summary>
    void Exit();
}
