using Oxide.Patcher.App.Services.Platform;

namespace Oxide.Patcher.Desktop.Services;

/// <summary>
/// Where the desktop application keeps its files on Windows: the settings under <c>%APPDATA%\Oxide.Patcher</c> and the logs under <c>%LOCALAPPDATA%\Oxide.Patcher\logs</c>.
/// The environment variables <see cref="SettingsVariable"/> and <see cref="LogsVariable"/> move them.
/// </summary>
public sealed class WindowsAppPaths : IAppPaths
{
    /// <summary>
    /// The environment variable that replaces the settings folder.
    /// </summary>
    public const string SettingsVariable = "OXIDE_PATCHER_SETTINGS";

    /// <summary>
    /// The environment variable that replaces the logs folder.
    /// </summary>
    public const string LogsVariable = "OXIDE_PATCHER_LOGS";

    private const string _folderName = "Oxide.Patcher";

    /// <summary>
    /// Works out the folders from the process' environment variables and the user's profile folders.
    /// </summary>
    public WindowsAppPaths()
        : this(Environment.GetEnvironmentVariable, Environment.GetFolderPath)
    {
    }

    /// <summary>
    /// Works out the folders from the given sources (a test passes its own).
    /// </summary>
    /// <param name="getVariable">Reads an environment variable; null or empty when it is not set.</param>
    /// <param name="getFolder">Returns a special folder of the user (<c>ApplicationData</c> and <c>LocalApplicationData</c> are used).</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public WindowsAppPaths(Func<string, string?> getVariable, Func<Environment.SpecialFolder, string> getFolder)
    {
        ArgumentNullException.ThrowIfNull(getVariable);
        ArgumentNullException.ThrowIfNull(getFolder);

        SettingsDirectory = Override(getVariable(SettingsVariable)) ?? Path.Combine(getFolder(Environment.SpecialFolder.ApplicationData), _folderName);
        LogsDirectory = Override(getVariable(LogsVariable)) ?? Path.Combine(getFolder(Environment.SpecialFolder.LocalApplicationData), _folderName, "logs");
    }

    /// <summary>
    /// The folder of the user's settings (<c>%APPDATA%\Oxide.Patcher</c>). It may not exist yet.
    /// </summary>
    public string SettingsDirectory { get; }

    /// <summary>
    /// The folder of the log files (<c>%LOCALAPPDATA%\Oxide.Patcher\logs</c>). It may not exist yet.
    /// </summary>
    public string LogsDirectory { get; }

    private static string? Override(string? value) => string.IsNullOrWhiteSpace(value) ? null : Path.GetFullPath(value.Trim());
}
