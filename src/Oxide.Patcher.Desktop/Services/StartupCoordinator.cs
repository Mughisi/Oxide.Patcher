using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.ViewModels.Launcher;

namespace Oxide.Patcher.Desktop.Services;

/// <summary>
/// What the application does when it starts: shows the launcher and, when the first command-line argument is a project path, opens that project the way a card of the launcher does
/// (so the application can be the program of a file association). A project that cannot be opened leaves the launcher open and tells the user which file it was.
/// </summary>
/// <param name="windows">Shows the launcher; the launcher view-model opens the editor through it.</param>
/// <param name="launcher">Opens the project (its own instance: the one the launcher window shows is the window's).</param>
/// <param name="dialogs">Tells the user that the project could not be opened.</param>
internal sealed class StartupCoordinator(IWindowService windows, LauncherViewModel launcher, IDialogService dialogs)
{
    /// <summary>
    /// Runs the start. Never throws for a file that cannot be opened.
    /// </summary>
    /// <param name="args">The command-line arguments; the first one, when not blank, is a <c>.opproj</c> or <c>.opj</c> path.</param>
    /// <returns>A task that completes when the project is open, or when the error was shown.</returns>
    public async Task RunAsync(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);

        // The launcher first: it is the window the user sees while a large project loads, and it closes itself when the editor opens.
        windows.ShowLauncher();
        if (args.Count == 0 || string.IsNullOrWhiteSpace(args[0]))
        {
            return;
        }

        var path = args[0];
        string? failure;
        try
        {
            failure = await launcher.OpenProjectAsync(path) ? null : launcher.Error ?? "The file could not be opened.";
        }
#pragma warning disable CA1031 // Any failure to open the file is reported to the user; the launcher stays open.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            failure = ex.Message;
        }

        if (failure is not null)
        {
            windows.ShowLauncher();
            await dialogs.ShowErrorAsync("Could not open the project", $"Oxide Patcher could not open {FullPathOrAsGiven(path)}.{Environment.NewLine}{Environment.NewLine}{failure}");
        }
    }

    private static string FullPathOrAsGiven(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }
}
