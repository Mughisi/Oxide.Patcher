using System.Globalization;
using Oxide.Patcher.App.Models.Services;

namespace Oxide.Patcher.App.ViewModels.Launcher;

/// <summary>
/// One project card of the launcher: facts about a recent project (name, path, when it was opened, how many hooks it had) and nothing
/// about whether its hooks match any game. The texts are computed when read, against the injected clock.
/// </summary>
public sealed class ProjectCardViewModel
{
    private const int _maxRelativeDays = 30;

    private readonly TimeProvider _time;
    private readonly Lazy<bool> _folderExists;

    /// <summary>
    /// Creates the card.
    /// </summary>
    /// <param name="project">The recent project the card shows.</param>
    /// <param name="timeProvider">The clock <see cref="LastOpenedText"/> is relative to.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public ProjectCardViewModel(RecentProject project, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(timeProvider);

        Project = project;
        _time = timeProvider;
        _folderExists = new Lazy<bool>(ProbeFolder, LazyThreadSafetyMode.None);
    }

    /// <summary>
    /// The recent-list entry the card shows.
    /// </summary>
    public RecentProject Project { get; }

    /// <summary>
    /// The project's name.
    /// </summary>
    public string Name => Project.Name;

    /// <summary>
    /// The full path of the project file.
    /// </summary>
    public string Path => Project.Path;

    /// <summary>
    /// When the project was last opened, relative to the clock: <c>opened just now</c> (under a minute, or a time in the future),
    /// <c>opened 3 minutes ago</c>, <c>opened 2 hours ago</c>, <c>opened 1 day ago</c> (up to 30 days), then <c>opened on 2026-11-02</c>
    /// (the date in the clock's local time zone).
    /// </summary>
    public string LastOpenedText
    {
        get
        {
            var elapsed = _time.GetUtcNow() - Project.LastOpened;
            if (elapsed < TimeSpan.FromMinutes(1))
            {
                return "opened just now";
            }

            if (elapsed < TimeSpan.FromHours(1))
            {
                return "opened " + Count((int)elapsed.TotalMinutes, "minute") + " ago";
            }

            if (elapsed < TimeSpan.FromDays(1))
            {
                return "opened " + Count((int)elapsed.TotalHours, "hour") + " ago";
            }

            if (elapsed < TimeSpan.FromDays(_maxRelativeDays + 1))
            {
                return "opened " + Count((int)elapsed.TotalDays, "day") + " ago";
            }

            var local = TimeZoneInfo.ConvertTime(Project.LastOpened, _time.LocalTimeZone);

            return "opened on " + local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
    }

    /// <summary>
    /// How many hooks the project had when it was last opened (<c>867 hooks</c>); empty when that was not recorded.
    /// </summary>
    public string HookCountText => Project.HookCount is { } count ? Count(count, "hook") : string.Empty;

    /// <summary>
    /// Whether the folder of the project file exists. Checked on first read and then kept (a card is rebuilt when the list is loaded again).
    /// A network or device path (<c>\\server\share</c>, <c>\\?\</c>) is never probed, since that can hang for a long time: its answer
    /// is "unknown", reported as true.
    /// </summary>
    public bool FolderExists => _folderExists.Value;

    private static string Count(int count, string unit) =>
        count.ToString(CultureInfo.InvariantCulture) + " " + unit + (count == 1 ? string.Empty : "s");

    private bool ProbeFolder()
    {
        var path = Project.Path;
        if (IsNetworkOrDevicePath(path))
        {
            return true;
        }

        try
        {
            var folder = System.IO.Path.GetDirectoryName(path);

            return !string.IsNullOrEmpty(folder) && Directory.Exists(folder);
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    // The rule of the project loader for layer paths (ProjectFile keeps it private): \\host\share, //host/share, \\?\, \\.\ and \??\ .
    internal static bool IsNetworkOrDevicePath(string path)
    {
        var normalised = path.Replace('/', '\\');

        return normalised.StartsWith(@"\\", StringComparison.Ordinal) || normalised.StartsWith(@"\??\", StringComparison.Ordinal);
    }
}
