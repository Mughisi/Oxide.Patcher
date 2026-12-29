using Oxide.Patcher.App.Services.Platform;

namespace Oxide.Patcher.App.Fakes;

/// <summary>
/// An <see cref="IAppPaths"/> over a given folder (tests pass a temporary one).
/// </summary>
internal sealed class FakeAppPaths(string settingsDirectory) : IAppPaths
{
    public string SettingsDirectory { get; } = settingsDirectory;
}
