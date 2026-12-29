using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// Runs a <see cref="PatchEngine"/> from <see cref="PatchEngineFactory"/> over a game folder, on a thread-pool thread, with ILVerify when
/// <see cref="PatchRunRequest.Verify"/> is on. A dry run keeps its output in memory; an <see cref="PatchWriteMode.InPlace"/> run writes into the game folder, all of the
/// run or none of it.
/// <para>
/// Every run has the game folder to itself (<see cref="GameFolderLock"/>), waiting for any other run on it. Cancelling stops a run only before it writes its first file.
/// </para>
/// </summary>
public sealed class PatchRunner : IPatchRunner
{
    private readonly ILogger<PatchEngine> _logger;

    /// <summary>
    /// Creates the runner.
    /// </summary>
    /// <param name="logger">Receives the engine's log lines.</param>
    public PatchRunner(ILogger<PatchEngine> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);

        _logger = logger;
    }

    /// <inheritdoc />
    /// <exception cref="DirectoryNotFoundException">The game folder does not exist.</exception>
    public async Task<PatchRunResult> RunAsync(PatchRunRequest request, IProgress<PatchProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        if (!Directory.Exists(request.GameFolder))
        {
            throw new DirectoryNotFoundException($"The game folder '{request.GameFolder}' does not exist.");
        }

        // One path for the lock, the input, the output and the result.
        var folder = Path.GetFullPath(request.GameFolder);
        using var turn = await GameFolderLock.EnterAsync(folder, progress, ct).ConfigureAwait(false);
        var engine = PatchEngineFactory.Create(_logger);
        var inPlace = request.WriteMode == PatchWriteMode.InPlace;
        var input = GameInputSource.Create(folder, request.OxideCorePath, request.Project.Project.OxideCorePath);
        IAssemblySink output = inPlace ? new DiskAssemblyStore(folder) : new InMemoryAssemblyStore();
        var options = new PatchOptions(DryRun: !inPlace, Verify: request.Verify, RefuseStaleOriginals: inPlace) { AllowedStaleOriginals = request.AllowedStaleOriginals };
        var clock = Stopwatch.StartNew();
        var report = await engine.PatchAsync(request.Project, options, input, output, progress, ct).ConfigureAwait(false);

        return new PatchRunResult(report, clock.Elapsed, request.WriteMode, inPlace ? folder : null);
    }
}
