namespace Oxide.Patcher.App.Services.Platform;

/// <summary>
/// The clipboard of a host that has none: every copy fails. Registered by <c>AddPatcherApp</c> only when the host did not register its own.
/// </summary>
internal sealed class UnavailableClipboardService : IClipboardService
{
    /// <inheritdoc />
    public bool TrySetText(string text) => false;
}
