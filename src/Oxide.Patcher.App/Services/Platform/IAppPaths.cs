namespace Oxide.Patcher.App.Services.Platform;

/// <summary>
/// Where the application keeps its own files; tests give it a temporary folder.
/// </summary>
public interface IAppPaths
{
    /// <summary>
    /// The folder of the user's settings (the profile folder). It may not exist yet.
    /// </summary>
    string SettingsDirectory { get; }
}
