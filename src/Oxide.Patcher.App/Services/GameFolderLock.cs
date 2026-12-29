using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// One run at a time per game folder in this process: two editors can point at the same folder, and a run must neither write while another writes nor read a folder that is half written. The
/// folders are told apart by their full path (without a trailing separator, ignoring letter case on Windows).
/// </summary>
internal static class GameFolderLock
{
    /// <summary>
    /// The progress stage a run reports while it waits for the folder.
    /// </summary>
    public const string WaitingStage = "Waiting for another run on this game folder to finish...";

    /// <summary>
    /// The progress stage a run reports when its wait is over, until the engine reports its own.
    /// </summary>
    public const string StartingStage = "Starting...";

    private static readonly StringComparer _comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly Dictionary<string, Entry> _entries = new(_comparer);
    private static readonly Lock _gate = new();

    /// <summary>
    /// Whether two paths name the same folder.
    /// </summary>
    /// <param name="first">A path.</param>
    /// <param name="second">Another path.</param>
    /// <returns>True when their full paths are equal.</returns>
    public static bool IsSameFolder(string first, string second) => _comparer.Equals(KeyOf(first), KeyOf(second));

    /// <summary>
    /// Waits until no other run has the folder, then takes it.
    /// </summary>
    /// <param name="folder">The game folder.</param>
    /// <param name="progress">Receives <see cref="WaitingStage"/> when the folder is taken, and <see cref="StartingStage"/> after the wait; may be null.</param>
    /// <param name="ct">Ends the wait.</param>
    /// <returns>Gives the folder back when it is disposed.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled during the wait; the folder was not taken.</exception>
    public static async Task<IDisposable> EnterAsync(string folder, IProgress<PatchProgress>? progress, CancellationToken ct)
    {
        var key = KeyOf(folder);
        Entry? entry;
        lock (_gate)
        {
            if (!_entries.TryGetValue(key, out entry))
            {
                entry = new Entry();
                _entries.Add(key, entry);
            }

            entry.Users++;
        }

        try
        {
            var turn = entry.Turn.WaitAsync(ct);
            if (!turn.IsCompleted)
            {
                progress?.Report(new PatchProgress(WaitingStage, 0, 0));
                await turn.ConfigureAwait(false);
                progress?.Report(new PatchProgress(StartingStage, 0, 0));
            }
            else
            {
                await turn.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            Leave(key, entry);
            throw;
        }

        return new Holder(key, entry);
    }

    private static string KeyOf(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    private static void Leave(string key, Entry entry)
    {
        lock (_gate)
        {
            if (--entry.Users == 0)
            {
                _entries.Remove(key);
            }
        }
    }

    /// <summary>
    /// The turn of one folder and how many runs have it or wait for it; removed with the last one.
    /// </summary>
    private sealed class Entry
    {
        public SemaphoreSlim Turn { get; } = new(1, 1);

        public int Users { get; set; }
    }

    private sealed class Holder(string key, Entry entry) : IDisposable
    {
        private bool _left;

        public void Dispose()
        {
            if (!_left)
            {
                _left = true;
                entry.Turn.Release();
                Leave(key, entry);
            }
        }
    }
}
