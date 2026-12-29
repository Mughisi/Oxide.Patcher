using System.Text.Json;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services.Platform;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// The recent projects list in <c>recent.json</c> in <see cref="IAppPaths.SettingsDirectory"/>: newest first, at most
/// <see cref="MaxProjects"/>, replaced atomically (a temporary file in the same folder is moved over the old one). A missing, empty or
/// corrupt file reads as an empty list and is replaced by the next write. A file that exists but cannot be read (locked, no permission) also
/// shows as an empty list from <see cref="LoadAsync"/>, but <see cref="AddAsync"/> and <see cref="RemoveAsync"/> throw instead and leave the
/// file alone, so a briefly locked list is never overwritten. Failing to write (a read-only profile, a full disk) throws
/// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/>: the caller decides whether that matters.
/// </summary>
public sealed class RecentProjectsStore : IRecentProjectsStore, IDisposable
{
    /// <summary>
    /// The most projects the list keeps; the oldest are dropped.
    /// </summary>
    public const int MaxProjects = 20;

    /// <summary>
    /// The name of the file in the settings folder.
    /// </summary>
    public const string FileName = "recent.json";

    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly IAppPaths _paths;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// Creates the store.
    /// </summary>
    /// <param name="paths">Says where the settings folder is.</param>
    public RecentProjectsStore(IAppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);

        _paths = paths;
    }

    private string FilePath => Path.Combine(_paths.SettingsDirectory, FileName);

    /// <inheritdoc />
    public async ValueTask<IReadOnlyList<RecentProject>> LoadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ReadAsync(tolerateReadErrors: true, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask AddAsync(RecentProject project, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);
        ct.ThrowIfCancellationRequested();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var list = await ReadAsync(tolerateReadErrors: false, ct).ConfigureAwait(false);
            var updated = new List<RecentProject>(MaxProjects + 1) { project };
            updated.AddRange(list.Where(existing => !SamePath(existing.Path, project.Path)));
            await WriteAsync(updated.Take(MaxProjects).ToList(), ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async ValueTask RemoveAsync(string path, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(path);
        ct.ThrowIfCancellationRequested();

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var list = await ReadAsync(tolerateReadErrors: false, ct).ConfigureAwait(false);
            var kept = list.Where(existing => !SamePath(existing.Path, path)).ToList();
            if (kept.Count != list.Count)
            {
                await WriteAsync(kept, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Releases the lock the store serialises its writes with.
    /// </summary>
    public void Dispose() => _gate.Dispose();

    private static bool SamePath(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads the file. A missing file and content that is not a valid list (corrupt, the wrong shape) are an empty list. A file that exists but
    /// cannot be read (locked, no permission) is an empty list only when <paramref name="tolerateReadErrors"/> is true; otherwise the
    /// <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> propagates, so an update never overwrites a list it could not read.
    /// </summary>
    private async Task<IReadOnlyList<RecentProject>> ReadAsync(bool tolerateReadErrors, CancellationToken ct)
    {
        try
        {
            var bytes = await File.ReadAllBytesAsync(FilePath, ct).ConfigureAwait(false);
            var file = JsonSerializer.Deserialize<RecentFile>(bytes, _json);
            if (file?.Projects is not { } entries)
            {
                return [];
            }

            var projects = new List<RecentProject>();
            foreach (var entry in entries)
            {
                if (entry is { Path: { Length: > 0 } path })
                {
                    projects.Add(new RecentProject(path, entry.Name ?? System.IO.Path.GetFileNameWithoutExtension(path), entry.LastOpened, entry.HookCount));
                }
            }

            return projects.Take(MaxProjects).ToList();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or JsonException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            // No file yet, or content that is not a list: nothing to keep.
            return [];
        }
        catch (Exception ex) when (tolerateReadErrors && ex is IOException or UnauthorizedAccessException)
        {
            // A file that exists but cannot be read (locked, no permission) is not corrupt: only the read path, which shows a list, goes on without it.
            return [];
        }
    }

    private async Task WriteAsync(List<RecentProject> projects, CancellationToken ct)
    {
        var file = new RecentFile
        {
            Projects = [.. projects.Select(project => new RecentEntry { Path = project.Path, Name = project.Name, LastOpened = project.LastOpened, HookCount = project.HookCount })],
        };

        var directory = _paths.SettingsDirectory;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $"{FileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllBytesAsync(temporary, JsonSerializer.SerializeToUtf8Bytes(file, _json), ct).ConfigureAwait(false);
            File.Move(temporary, FilePath, overwrite: true);
        }
        catch
        {
            TryDelete(temporary);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only a leftover temporary file; the original error is what matters.
        }
    }

    private sealed class RecentFile
    {
        public int Version { get; init; } = 1;

        public List<RecentEntry?>? Projects { get; init; }
    }

    private sealed class RecentEntry
    {
        public string? Path { get; init; }

        public string? Name { get; init; }

        public DateTimeOffset LastOpened { get; init; }

        public int? HookCount { get; init; }
    }
}
