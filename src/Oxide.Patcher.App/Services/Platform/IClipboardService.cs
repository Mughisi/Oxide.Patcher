namespace Oxide.Patcher.App.Services.Platform;

/// <summary>
/// Puts text on the system clipboard; implemented by the host (the WPF application) and by fakes in tests.
/// </summary>
public interface IClipboardService
{
    /// <summary>
    /// Replaces the contents of the clipboard with <paramref name="text"/>.
    /// </summary>
    /// <param name="text">The text to copy.</param>
    /// <returns>True when the text is on the clipboard; false when it could not be copied (another application holds the clipboard, there is no clipboard). Never throws for that.</returns>
    bool TrySetText(string text);
}
