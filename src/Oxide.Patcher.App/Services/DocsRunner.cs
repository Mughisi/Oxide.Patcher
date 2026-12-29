using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Docs;
using Oxide.Patcher.Docs.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// Runs <see cref="IDocsGenerator"/> over a game folder (the same read-only input as <see cref="PatchRunner"/>, <see cref="GameInputSource"/>) and writes <c>docs.json</c>. The engine is built
/// by <see cref="PatchEngineFactory"/> for every run; the generator names locals after their type and nothing is verified. The game folder is never written. The file is written to a unique
/// temporary file next to the target and then moved over it, so a failure or a cancel leaves an existing file as it was and no temporary file behind.
/// </summary>
public sealed class DocsRunner : IDocsRunner
{
    private readonly ILogger<PatchEngine> _logger;
    private readonly Func<PatchEngine, IDocsGenerator> _generatorFactory;

    /// <summary>
    /// Creates the runner.
    /// </summary>
    /// <param name="logger">Receives the engine's log lines.</param>
    public DocsRunner(ILogger<PatchEngine> logger)
        : this(logger, static engine => new DocsGenerator(engine))
    {
    }

    /// <summary>
    /// Creates the runner with another generator (tests).
    /// </summary>
    internal DocsRunner(ILogger<PatchEngine> logger, Func<PatchEngine, IDocsGenerator> generatorFactory)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(generatorFactory);

        _logger = logger;
        _generatorFactory = generatorFactory;
    }

    /// <inheritdoc />
    public async Task<DocsRunResult> RunAsync(DocsRunRequest request, IProgress<PatchProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        ct.ThrowIfCancellationRequested();

        if (!Directory.Exists(request.GameFolder))
        {
            throw new DirectoryNotFoundException($"The game folder '{request.GameFolder}' does not exist.");
        }

        var output = Path.GetFullPath(request.OutputPath);
        var folder = Path.GetDirectoryName(output) ?? throw new DirectoryNotFoundException($"The folder of '{request.OutputPath}' does not exist.");
        if (!Directory.Exists(folder))
        {
            throw new DirectoryNotFoundException($"The folder '{folder}' does not exist. Choose a folder that exists for the docs file.");
        }

        var clock = Stopwatch.StartNew();
        var diagnostics = new DiagnosticList();
        var generator = _generatorFactory(PatchEngineFactory.Create(_logger));
        var input = GameInputSource.Create(request.GameFolder, request.OxideCorePath, request.Project.Project.OxideCorePath);
        DocsData data;

        // Not while a patch run writes the folder: the docs would be of a mix of two states.
        using (await GameFolderLock.EnterAsync(request.GameFolder, progress, ct).ConfigureAwait(false))
        {
            data = await generator.GenerateAsync(request.Project, input, diagnostics, progress, ct).ConfigureAwait(false);
        }

        var bytes = DocsJson.Serialize(data);
        ct.ThrowIfCancellationRequested();

        await WriteAtomicallyAsync(output, bytes).ConfigureAwait(false);
        var withErrors = data.Hooks.Count(static hook => hook.Error is not null);
        var problems = diagnostics.Items.Count(static d => d.Severity == Severity.Error);

        return new DocsRunResult(output, data.Hooks.Length, withErrors, problems, clock.Elapsed);
    }

    /// <summary>
    /// Writes <paramref name="bytes"/> to a temporary file in the folder of <paramref name="path"/>, flushes it to the disk and moves it over <paramref name="path"/>; the temporary file is deleted on any failure.
    /// </summary>
    private static async Task WriteAtomicallyAsync(string path, byte[] bytes)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            await using (stream.ConfigureAwait(false))
            {
                await stream.WriteAsync(bytes, CancellationToken.None).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(temp);
            throw new IOException($"Could not write '{path}': {ex.Message}", ex);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (IOException)
        {
            // Best effort: the original failure is the one to report.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
