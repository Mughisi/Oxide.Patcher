using System.Collections.Immutable;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Serialization.Legacy;
using Xunit;

namespace Oxide.Patcher.Golden;

/// <summary>
/// The real Rust project patched once by each tool, shared by the real-data golden tests.
/// </summary>
/// <param name="Managed">The vanilla folder (<c>OXIDE_TEST_RUST_MANAGED</c>, read only).</param>
/// <param name="Patched">The folder the legacy tool shipped (<c>OXIDE_TEST_RUST_PATCHED</c>, read only; its Oxide.Core is used).</param>
/// <param name="LegacyFolder">A copy of the vanilla folder (with that Oxide.Core) the legacy tool patched in place.</param>
/// <param name="Project">The project of <c>OXIDE_TEST_RUST_OPJ</c>, merged.</param>
/// <param name="Output">What the new engine wrote, patching the vanilla folder with verification off.</param>
/// <param name="Assemblies">The assemblies the project patches.</param>
/// <param name="Relocated">The methods the engine reported moving returns out of a protected block in (its log), as <see cref="ReturnRelocation.Label"/>.</param>
internal sealed record RustRun(string Managed, string Patched, string LegacyFolder, ResolvedProject Project, InMemoryAssemblyStore Output, ImmutableArray<string> Assemblies,
    ImmutableArray<string> Relocated);

/// <summary>
/// Runs the legacy tool and the new engine on the real Rust project once per test class (Windows only, skipped when a variable is unset).
/// Nothing is written to the real folders: the legacy tool patches a copy in a temporary folder, the engine writes to memory.
/// </summary>
public sealed class LegacyRustRun : IDisposable
{
    private readonly TempDirectory _scratch = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private RustRun? _run;
    private Exception? _failure;

    /// <summary>
    /// The run; skips the calling test when a variable is unset or the platform is not Windows. A failed run is not repeated: every later
    /// caller fails with the first failure as the inner exception.
    /// </summary>
    internal async Task<RustRun> GetAsync()
    {
        var managed = Variable("OXIDE_TEST_RUST_MANAGED");
        var opj = Variable("OXIDE_TEST_RUST_OPJ");
        var patched = Variable("OXIDE_TEST_RUST_PATCHED");
        LegacyRunner.Build();
        await _gate.WaitAsync(TestContext.Current.CancellationToken);
        try
        {
            if (_failure is not null)
            {
                throw new InvalidOperationException("The shared real Rust run failed in an earlier test: " + _failure.Message, _failure);
            }

            try
            {
                return _run ??= await RunAsync(managed, opj, patched);
            }
            catch (Exception failure)
            {
                _failure = failure;
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<RustRun> RunAsync(string managed, string opj, string patched)
    {
        var oxideCore = Path.Combine(patched, "Oxide.Core.dll");

        // The legacy tool needs Oxide.Core in the target folder too, for the field types it reads from there.
        var legacyFolder = _scratch.Combine("managed");
        LegacyRunner.CopyDirectory(managed, legacyFolder);
        File.Copy(oxideCore, Path.Combine(legacyFolder, "Oxide.Core.dll"), overwrite: true);
        var legacy = LegacyRunner.Execute(opj, legacyFolder, oxideCore);
        Assert.True(legacy.ExitCode == 0, "legacy tool failed:\n" + legacy.Output);

        var (project, _) = LegacyOpjReader.Read(File.ReadAllBytes(opj));
        Assert.NotNull(project);
        var resolved = new LayerMerger().Merge(project);
        var input = new OverlaySource(new DiskAssemblyStore(managed), "Oxide.Core.dll", new DiskAssemblyStore(patched));
        var output = new InMemoryAssemblyStore();
        var log = new CapturingLogger<PatchEngine>();
        // Verify is explicit: legacy-vs-new comparisons are about the patch itself, not verification.
        var report = await PatchEngineFixture.Engine(log).PatchAsync(resolved, new PatchOptions(Verify: false), input, output, null, TestContext.Current.CancellationToken);
        Assert.Equal(0, report.Problems);

        return new RustRun(managed, patched, legacyFolder, resolved, output, [.. resolved.Manifests.Select(m => m.AssemblyName)], ReturnRelocation.Reported(log.Lines.Select(l => l.Message)));
    }

    private static string Variable(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        Assert.SkipWhen(string.IsNullOrEmpty(value), name + " is not set");

        return value;
    }

    /// <summary>
    /// Deletes the temporary folder.
    /// </summary>
    public void Dispose()
    {
        _scratch.Dispose();
        _gate.Dispose();
    }
}

/// <summary>
/// A folder with one file taken from another folder.
/// </summary>
internal sealed class OverlaySource(IAssemblySource primary, string file, IAssemblySource secondary) : IAssemblySource
{
    private IAssemblySource For(string path) => string.Equals(path, file, StringComparison.OrdinalIgnoreCase) ? secondary : primary;

    public bool Exists(string relativePath) => For(relativePath).Exists(relativePath);

    public Stream OpenRead(string relativePath) => For(relativePath).OpenRead(relativePath);

    public IEnumerable<string> EnumerateFiles(string searchPattern) => primary.EnumerateFiles(searchPattern);
}
