using System.Collections.Immutable;
using System.Globalization;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services.Exceptions;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// Replaces the <c>_Original</c> copies of a game folder, under <see cref="GameFolderLock"/>. The old copy is on disk at every moment, under its own name or the backup name: the new file is
/// first copied to a temporary file next to it, which then takes its place in one replace that renames the old copy to the backup.
/// <para>
/// A new file that references Oxide.Core is patched already, and one that cannot be read as an assembly may be; nothing is replaced then.
/// </para>
/// </summary>
public sealed class OriginalsRefresher : IOriginalsRefresher
{
    private const string _originalSuffix = "_Original";

    private readonly TimeProvider _time;
    private readonly Action<string, string, string> _replace;

    /// <summary>
    /// Creates the refresher.
    /// </summary>
    /// <param name="time">The clock that dates the backups.</param>
    public OriginalsRefresher(TimeProvider time)
        : this(time, static (source, destination, backup) => File.Replace(source, destination, backup))
    {
    }

    /// <summary>
    /// Creates the refresher with another replace, which gets the new file, the file it replaces and the backup name (tests).
    /// </summary>
    internal OriginalsRefresher(TimeProvider time, Action<string, string, string> replace)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(replace);

        _time = time;
        _replace = replace;
    }

    /// <inheritdoc />
    public async Task<ImmutableArray<RefreshedOriginal>> RefreshAsync(string gameFolder, ImmutableArray<string> assemblies, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gameFolder);

        if (assemblies.IsDefault)
        {
            throw new ArgumentException("The list of assemblies is not set.", nameof(assemblies));
        }

        var folder = Path.GetFullPath(gameFolder);
        var targets = assemblies.Distinct(StringComparer.OrdinalIgnoreCase).Select(assembly => TargetOf(folder, assembly)).ToList();
        ct.ThrowIfCancellationRequested();

        if (!Directory.Exists(folder))
        {
            throw new DirectoryNotFoundException($"The game folder '{gameFolder}' does not exist.");
        }

        using (await GameFolderLock.EnterAsync(folder, progress: null, ct).ConfigureAwait(false))
        {
            return await ReplaceAsync(targets, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Copies every new file, then puts the copies in place one by one.
    /// </summary>
    private async Task<ImmutableArray<RefreshedOriginal>> ReplaceAsync(List<Target> targets, CancellationToken ct)
    {
        var refreshed = ImmutableArray.CreateBuilder<RefreshedOriginal>(targets.Count);
        var copies = new List<(Target Target, string Temp)>(targets.Count);
        var assembly = string.Empty;
        try
        {
            foreach (var target in targets)
            {
                assembly = target.Assembly;
                RequireFile(target.Current);
                RequireFile(target.Original);
            }

            foreach (var target in targets)
            {
                assembly = target.Assembly;
                var temp = $"{target.Original}.{Guid.NewGuid():N}.tmp";
                copies.Add((target, temp));
                await CopyAsync(target.Current, temp, ct).ConfigureAwait(false);
            }

            // The copies are what would be put in place. A patched file must never become the original: what it was made from would be lost.
            foreach (var (target, temp) in copies)
            {
                assembly = target.Assembly;
                var patched = OxideCoreReference.Of(await File.ReadAllBytesAsync(temp, ct).ConfigureAwait(false));
                if (patched != false)
                {
                    var found = patched == true
                        ? "It references Oxide.Core, so it is patched already."
                        : "It cannot be read as an assembly, so it cannot be told whether it is patched already.";

                    throw new IOException($"{found} Restore or verify the game files, then check again.");
                }
            }

            // The last moment to cancel: from here on a stop would leave some assemblies refreshed and some not.
            ct.ThrowIfCancellationRequested();

            var stamp = _time.GetLocalNow().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            foreach (var (target, temp) in copies)
            {
                assembly = target.Assembly;
                refreshed.Add(new RefreshedOriginal(assembly, Replace(temp, target.Original, stamp)));
            }

            return refreshed.ToImmutable();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var done = refreshed.ToImmutable();
            var already = done.IsEmpty
                ? "No assembly was changed."
                : "Already prepared: " + string.Join(", ", done.Select(static item => $"{item.Assembly} (old copy in '{item.BackupPath}')")) + ".";

            throw new OriginalsRefreshException($"The new game file of '{assembly}' could not be prepared: {ex.Message} {already}", assembly, done, ex);
        }
        finally
        {
            foreach (var (_, temp) in copies)
            {
                TryDelete(temp);
            }
        }
    }

    /// <summary>
    /// Moves <paramref name="temp"/> over <paramref name="original"/>, which is kept under a backup name that is returned.
    /// </summary>
    private string Replace(string temp, string original, string stamp)
    {
        var backup = ReserveBackupPath(original, stamp);
        try
        {
            _replace(temp, original, backup);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A replace can fail after it has renamed the old copy to the backup name: put it back under its own name.
            if (!TryRestore(backup, original))
            {
                throw new IOException($"{ex.Message} The old copy is kept as '{backup}'.", ex);
            }

            throw;
        }

        return backup;
    }

    /// <summary>
    /// False when the old copy is left under the backup name only.
    /// </summary>
    private static bool TryRestore(string backup, string original)
    {
        // Still empty: the old copy was not moved there, so only the name that was reserved is given up.
        if (File.Exists(backup) && new FileInfo(backup).Length == 0)
        {
            TryDelete(backup);

            return true;
        }

        if (File.Exists(original) || !File.Exists(backup))
        {
            return true;
        }

        try
        {
            File.Move(backup, original);

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // A replace deletes a file that already has the backup name, so the name must be one nobody else has: it is taken with an empty file, which fails when the name
    // is in use, so that another instance of the application cannot take it between now and the replace.
    private static string ReserveBackupPath(string original, string stamp)
    {
        var stem = $"{Path.ChangeExtension(original, null)}.{stamp}";
        var path = stem + ".bak";
        for (var number = 2; ; number++)
        {
            try
            {
                new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None).Dispose();

                return path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && Path.Exists(path))
            {
                path = $"{stem}-{number.ToString(CultureInfo.InvariantCulture)}.bak";
            }
        }
    }

    private static Target TargetOf(string folder, string assembly)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(assembly, nameof(assembly));

        if (Path.IsPathRooted(assembly) || assembly.Contains(':', StringComparison.Ordinal) || assembly.Split('/', '\\').Contains(".."))
        {
            throw new ArgumentException($"'{assembly}' is not a file inside the game folder.", nameof(assembly));
        }

        var extension = Path.GetExtension(assembly);
        var stem = assembly[..^extension.Length];
        if (stem.EndsWith(_originalSuffix, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"'{assembly}' is itself an {_originalSuffix} copy.", nameof(assembly));
        }

        // The full path has the separators of the system, also for a name with a folder in it.
        return new Target(assembly, Path.GetFullPath(assembly, folder), Path.GetFullPath(stem + _originalSuffix + extension, folder));
    }

    private static void RequireFile(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"The file '{path}' does not exist.", path);
        }
    }

    // Read with no writer allowed, so a file that is being written is not copied half.
    private static async Task CopyAsync(string source, string temp, CancellationToken ct)
    {
        var from = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (from.ConfigureAwait(false))
        {
            var to = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
            await using (to.ConfigureAwait(false))
            {
                await from.CopyToAsync(to, ct).ConfigureAwait(false);
                to.Flush(flushToDisk: true);
            }
        }
    }

    // For a file that holds nothing that is only there: a temporary copy of the new file, or an empty backup.
    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: the original failure is the one to report.
        }
    }

    /// <summary>
    /// One assembly to refresh: the name as asked for, its current file and its pristine copy.
    /// </summary>
    private sealed record Target(string Assembly, string Current, string Original);
}
