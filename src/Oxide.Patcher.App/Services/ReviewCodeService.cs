using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Text;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Decompile;
using Oxide.Patcher.Decompile.Models;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// Takes the new code from <see cref="IGameCodeService"/> and decompiles the old build with a <see cref="DecompilerSession"/> of its own
/// (<see cref="OldBuildSource"/>), so that neither build is ever served as the other. That session is kept per old file, as reading a big
/// assembly takes seconds and a review goes through many of its methods; it is dropped when <see cref="IGameCodeService.Invalidated"/> names
/// its game folder. Thread-safe.
/// </summary>
public sealed class ReviewCodeService : IReviewCodeService, IDisposable
{
    private const string _noOldBuild = "The old build is not available, so what changed cannot be shown.";
    private const string _insideStatement = "The position is inside this statement.";

    // No compiler writes a type of this name.
    private const string _noSuchType = "<no such type>";

    private readonly IGameCodeService _code;

    // Guards the sessions.
    private readonly Lock _gate = new();
    private readonly Dictionary<OldBuild, DecompilerSession> _sessions = [];
    private volatile bool _disposed;

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="code">Decompiles the new build and says when the files of a game folder are to be read again.</param>
    public ReviewCodeService(IGameCodeService code)
    {
        ArgumentNullException.ThrowIfNull(code);

        _code = code;
        code.Invalidated += OnInvalidated;
    }

    /// <summary>
    /// The sessions kept for old builds; for tests.
    /// </summary>
    internal IReadOnlyList<DecompilerSession> OldSessions
    {
        get
        {
            lock (_gate)
            {
                return [.. _sessions.Values];
            }
        }
    }

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">The service was disposed.</exception>
    public async ValueTask<ReviewCode> LoadAsync(string gameFolder, string? oldOriginalPath, MethodKey key, int? proposedIndex, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(gameFolder);
        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        var current = await _code.DecompileAsync(gameFolder, key, ct).ConfigureAwait(false);
        if (current.Method is not { } now)
        {
            return await WithoutNewCodeAsync(current, gameFolder, oldOriginalPath, key, ct).ConfigureAwait(false);
        }

        var (before, note) = await DecompileOldAsync(gameFolder, oldOriginalPath, key, ct).ConfigureAwait(false);
        var lines = LinesOf(now);
        int? proposedLine = null;
        if (proposedIndex is { } index && now.MapInstruction(index) is { Statement: { } statement } mapping)
        {
            proposedLine = statement.StartLine;
            if (!mapping.IsEntry)
            {
                note = note is null ? _insideStatement : $"{note} {_insideStatement}";
            }
        }

        // Without the old code every line reads as it did.
        return new ReviewCode(LineDiff.Compare(before is null ? lines : LinesOf(before), lines), proposedLine, note);
    }

    /// <summary>
    /// Stops following the code service and drops what was read of the old builds. Calling it again does nothing.
    /// </summary>
    public void Dispose()
    {
        _disposed = true;
        _code.Invalidated -= OnInvalidated;
        lock (_gate)
        {
            _sessions.Clear();
        }
    }

    // A line break at the end does not start a line of its own.
    private static string[] LinesOf(DecompiledMethod code) => code.Text.TrimEnd('\n').Split('\n');

    // A method that is gone is still shown as it was; any other failure leaves nothing to show.
    private async ValueTask<ReviewCode> WithoutNewCodeAsync(DecompileResult current, string gameFolder, string? oldOriginalPath, MethodKey key, CancellationToken ct)
    {
        if (current.Outcome == DecompileOutcome.MethodNotFound
            && (await DecompileOldAsync(gameFolder, oldOriginalPath, key, ct).ConfigureAwait(false)).Code is { } before)
        {
            return new ReviewCode(LineDiff.Compare(LinesOf(before), []), null, $"The new build has no such method. {current.Message}");
        }

        return new ReviewCode([], null, current.Message);
    }

    private async ValueTask<(DecompiledMethod? Code, string? Note)> DecompileOldAsync(string gameFolder, string? path, MethodKey key, CancellationToken ct)
    {
        if (path is null || !await Task.Run(() => File.Exists(path), ct).WaitAsync(ct).ConfigureAwait(false))
        {
            return (null, _noOldBuild);
        }

        var build = new OldBuild(gameFolder, path, key.AssemblyName);
        var session = SessionFor(build);
        var result = await session.DecompileAsync(key, ct).ConfigureAwait(false);
        if (result.Method is { } method)
        {
            return (method, null);
        }

        if (result.Outcome is not (DecompileOutcome.Failed or DecompileOutcome.AssemblyNotFound))
        {
            return (null, $"There is no old code to compare with: {result.Message}");
        }

        if (result.Outcome == DecompileOutcome.Failed && await CanReadAsync(session, key, ct).ConfigureAwait(false))
        {
            return (null, $"This method of the old build could not be shown: {result.Message}");
        }

        // A file that is in use or damaged is read again the next time.
        lock (_gate)
        {
            _sessions.Remove(build);
        }

        return (null, $"The old build is not available ('{Path.GetFileName(path)}'): {result.Message}");
    }

    // A failure is one of the whole assembly or of the one method. Only in an assembly that was read is a type that cannot exist reported as missing.
    private static async ValueTask<bool> CanReadAsync(DecompilerSession session, MethodKey key, CancellationToken ct)
    {
        var probe = await session.DecompileAsync(key with { TypeName = _noSuchType }, ct).ConfigureAwait(false);

        return probe.Outcome == DecompileOutcome.MethodNotFound;
    }

    private DecompilerSession SessionFor(OldBuild build)
    {
        lock (_gate)
        {
            if (!_sessions.TryGetValue(build, out var session))
            {
                session = new DecompilerSession(new OldBuildSource(new DiskAssemblyStore(build.GameFolder), build.AssemblyName, build.Path));
                _sessions.Add(build, session);
            }

            return session;
        }
    }

    // A session is only let go, not disposed: a request that has it finishes, and it holds nothing but memory.
    private void OnInvalidated(object? sender, string gameFolder)
    {
        lock (_gate)
        {
            foreach (var build in _sessions.Keys.Where(build => GameFolderLock.IsSameFolder(build.GameFolder, gameFolder)).ToList())
            {
                _sessions.Remove(build);
            }
        }
    }

    private readonly record struct OldBuild(string GameFolder, string Path, string AssemblyName);

    /// <summary>
    /// The game folder with the old file answering for its assembly, under the assembly's name and under that of its <c>_Original</c> copy, which
    /// a decompiler asks for first. Everything else, the references included, is the game folder's.
    /// </summary>
    private sealed class OldBuildSource(IAssemblySource game, string assemblyName, string path) : IAssemblySource
    {
        private readonly string _original = Path.ChangeExtension(assemblyName, null) + "_Original" + Path.GetExtension(assemblyName);

        public bool Exists(string relativePath) => IsOld(relativePath) ? File.Exists(path) : game.Exists(relativePath);

        public Stream OpenRead(string relativePath) =>
            IsOld(relativePath) ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete) : game.OpenRead(relativePath);

        public IEnumerable<string> EnumerateFiles(string searchPattern) => game.EnumerateFiles(searchPattern);

        private bool IsOld(string relativePath) =>
            string.Equals(relativePath, assemblyName, StringComparison.OrdinalIgnoreCase) || string.Equals(relativePath, _original, StringComparison.OrdinalIgnoreCase);
    }
}
