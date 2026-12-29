using System.Windows;

namespace Oxide.Patcher.Desktop.Services;

/// <summary>
/// The real thing: <see cref="Application.Shutdown()"/>.
/// </summary>
internal sealed class WpfAppLifetime : IAppLifetime
{
    /// <inheritdoc />
    public void Exit() => Application.Current?.Shutdown();
}
