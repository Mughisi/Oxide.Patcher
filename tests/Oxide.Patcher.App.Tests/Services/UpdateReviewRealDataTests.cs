using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Review;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Verification.Models;
using Xunit;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// A simulated game update of the real Rust server, reviewed and decided through the editor with the services of the application. The game is a temp copy of
/// the Managed folder; the real inputs are only read.
/// <para>
/// The project is patched into the copy and checked, then <c>Assembly-CSharp.dll</c> is replaced by another build of itself in which three hooked methods
/// differ: one has instructions before the hook's position, one has lost the statement the hook is at and one has another name.
/// </para>
/// </summary>
public sealed class UpdateReviewRealDataTests : IDisposable
{
    private const string _game = "Assembly-CSharp.dll";
    private const string _original = "Assembly-CSharp_Original.dll";
    private const string _coreName = "Oxide.Core.dll";

    // Instructions are put in front of the hooked statement of BaseVehicle.RPC_WantsPush.
    private const string _movedHook = "OnVehiclePush";

    // The statement the hook is at, a SendMessage call of CH47HelicopterAIController.DropCrate, is taken out.
    private const string _lostHook = "OnHelicopterDropCrate";

    // DestroyOnGroundMissing.OnGroundMissing, which nothing in the assembly calls, gets another name.
    private const string _renamedHook = "OnEntityGroundMissing";

    private const string _newName = "OnGroundLost";

    private readonly TempDirectory _temp = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly TimedChecks _checks = new(new UpdateCheckService());
    private readonly RecordingRunner _runs = new(new PatchRunner(NullLogger<PatchEngine>.Instance));

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string Game => _temp.Combine("game");

    public void Dispose() => _temp.Dispose();

    [Fact]
    public Task A_simulated_update_of_real_Rust_is_reviewed_decided_and_patched() => UiThread.RunAsync(async () =>
    {
        var inputs = Inputs.FromEnvironment();
        var sources = inputs.Snapshot();
        var project = await SetUpAsync(inputs);

        var before = await PatchAndCheckAsync(inputs, project);
        UpdateTheGame();
        await ReviewTheUpdateAsync(project, before);
        await CheckAndDryRunAsync(project, before);

        Assert.Equal(sources, inputs.Snapshot());
    });

    // A game folder with the dlls of the vanilla server and Oxide.Core, and the project saved in the new format with that folder as its game folder.
    private async Task<string> SetUpAsync(Inputs inputs)
    {
        Directory.CreateDirectory(Game);
        foreach (var file in Directory.EnumerateFiles(inputs.Managed, "*.dll"))
        {
            File.Copy(file, Path.Combine(Game, Path.GetFileName(file)));
        }

        File.Copy(inputs.OxideCore, Path.Combine(Game, _coreName), overwrite: true);

        var folder = _temp.Combine("project");
        Directory.CreateDirectory(Path.Combine(folder, "saved"));
        File.Copy(inputs.Opj, Path.Combine(folder, "Rust.opj"));
        var session = await ProjectSession.OpenAsync(Path.Combine(folder, "Rust.opj"), Token);
        session.Apply("Set the game folder", current => current with { TargetDirectory = Game });
        var saved = Path.Combine(folder, "saved", "Rust.opproj");
        await session.SaveAsAsync(saved, cancellationToken: Token);

        return saved;
    }

    // The game as it is before the update: checked, patched in place (which makes the _Original copies), checked again and saved.
    private async Task<Baseline> PatchAndCheckAsync(Inputs inputs, string project)
    {
        using var app = await LaunchAsync(project);
        var editor = app.Editor;
        var review = editor.Review;
        Assert.Equal(ReviewState.Ready, review.State);
        var vanilla = Statuses();
        LogCheck("Unchanged game, first check");

        await review.CheckCommand.ExecuteAsync(null);
        LogCheck("Unchanged game, second check");
        Assert.Equal(vanilla, Statuses());

        await editor.PatchRun.RunCommand.ExecuteAsync(null);
        Assert.Null(editor.PatchRun.ErrorMessage);
        Assert.True(editor.PatchRun.WroteFiles);
        var outcomes = Outcomes();
        Assert.Equal(Hash(Path.Combine(inputs.Managed, _game)), Hash(Path.Combine(Game, _original)));
        Assert.NotEqual(Hash(Path.Combine(Game, _original)), Hash(Path.Combine(Game, _game)));

        await review.CheckCommand.ExecuteAsync(null);
        LogCheck("Patched game");
        Assert.Equal(ReviewState.Ready, review.State);
        Assert.Empty(_checks.Latest.Review.StaleOriginals);
        Assert.Equal(vanilla, Statuses());
        foreach (var name in new[] { _movedHook, _lostHook, _renamedHook })
        {
            Assert.Equal(ReviewStatus.Unchanged, vanilla[(_game, name)]);
            Assert.Equal(HookOutcome.Applied, outcomes[(_game, name)]);
        }

        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Null(editor.Error);

        return new Baseline(vanilla, outcomes, Hooks(editor.Session.Project), [.. review.Rows.Select(static row => row.Name)]);
    }

    // What the update leaves behind: a new unpatched Assembly-CSharp.dll of another build beside the _Original copy of the old one.
    private void UpdateTheGame()
    {
        using (var resolver = new DefaultAssemblyResolver())
        {
            resolver.AddSearchDirectory(Game);
            using var module = ModuleDefinition.ReadModule(Path.Combine(Game, _original), new ReaderParameters { InMemory = true, AssemblyResolver = resolver });

            var push = Method(module, "BaseVehicle", "RPC_WantsPush");
            var il = push.Body.GetILProcessor();
            var first = push.Body.Instructions[0];
            il.InsertBefore(first, il.Create(OpCodes.Ldstr, "simulated update"));
            il.InsertBefore(first, il.Create(OpCodes.Pop));

            var drop = Method(module, "CH47HelicopterAIController", "DropCrate");
            var body = drop.Body.Instructions;
            var text = body.IndexOf(body.Single(static instruction => instruction.Operand is "SetWasDropped"));
            var statement = body.Skip(text - 1).Take(3).ToList();
            Assert.Equal("SendMessage", Assert.IsType<MethodReference>(statement[2].Operand, exactMatch: false).Name);
            Assert.DoesNotContain(body, instruction => instruction.Operand is Instruction target && statement.Contains(target));
            var dropIl = drop.Body.GetILProcessor();
            foreach (var instruction in statement)
            {
                dropIl.Remove(instruction);
            }

            var ground = Method(module, "DestroyOnGroundMissing", "OnGroundMissing");
            Assert.DoesNotContain(module.GetTypes().SelectMany(static type => type.Methods).Where(static method => method.HasBody),
                method => method.Body.Instructions.Any(instruction => instruction.Operand == ground));
            ground.Name = _newName;

            module.Write(Path.Combine(Game, _game));
        }

        // A compiler gives every build its own time stamp; Cecil keeps the one of the assembly it read.
        CorpusGame.SetBuildStamp(Game, CorpusGame.BuildStamp(Game, _original) ^ 1, _game);
    }

    // The first launch after the update: the check refuses, the new build is prepared and the three hooks are decided.
    private async Task ReviewTheUpdateAsync(string project, Baseline before)
    {
        using var app = await LaunchAsync(project);
        var editor = app.Editor;
        var review = editor.Review;
        var session = editor.Session;

        // ---- The contexts of the old build came with the project, and the stale pristine copy stops the review.
        Assert.All([_movedHook, _lostHook, _renamedHook], name => Assert.NotNull(Hooks(session.Project)[(_game, name)].ContextFingerprint));
        LogCheck("Updated game, new build not prepared");
        Assert.Equal(ReviewState.NeedsNewFiles, review.State);
        Assert.Equal([_game], _checks.Latest.Review.StaleOriginals);
        Assert.All(_checks.Latest.Review.Hooks.Where(static hook => hook.AssemblyName == _game), static hook => Assert.Equal(ReviewStatus.NotReviewed, hook.Status));
        Assert.False(review.AcceptCommand.CanExecute(null));
        Assert.False(review.AcceptConfidentCommand.CanExecute(null));
        Assert.False(session.IsDirty);
        foreach (var error in review.Errors)
        {
            Log("  error shown: " + error);
        }

        // ---- Preparing replaces the one stale copy, keeps the old one and checks the new build.
        var oldBuild = Hash(Path.Combine(Game, _original));
        var asked = _dialogs.Confirmations.Count;
        await review.PrepareNewFilesCommand.ExecuteAsync(null);
        Assert.Contains(_game, Assert.Single(_dialogs.Confirmations.Skip(asked)).Message, StringComparison.Ordinal);
        Assert.Empty(_dialogs.Errors);
        Assert.Equal(Hash(Path.Combine(Game, _game)), Hash(Path.Combine(Game, _original)));
        Assert.Equal(oldBuild, Hash(Assert.Single(Directory.GetFiles(Game, "*.bak"))));
        LogCheck("Updated game, new build prepared");
        Assert.Equal(ReviewState.Ready, review.State);

        var statuses = Statuses();
        Assert.Equal(ReviewStatus.Moved, statuses[(_game, _movedHook)]);
        Assert.Contains(statuses[(_game, _lostHook)], new[] { ReviewStatus.NotFound, ReviewStatus.LowConfidence });
        Assert.Equal(ReviewStatus.MethodMissing, statuses[(_game, _renamedHook)]);
        AssertOthersAsBefore(before, statuses);

        // Nothing but the flags changed: no hook has been moved without a decision.
        Assert.All([_movedHook, _lostHook, _renamedHook], name =>
        {
            var hook = Hooks(session.Project)[(_game, name)];
            var was = before.Hooks[(_game, name)];
            Assert.True(hook.Flagged);
            Assert.Equal((was.Signature, Index(was), was.MsilHash), (hook.Signature, Index(hook), hook.MsilHash));
        });

        var moved = Row(review, _movedHook);
        Assert.Equal(Index(before.Hooks[(_game, _movedHook)]) + 2, moved.Proposals[0].Index);
        var code = await CodeAsync(review, moved);
        Assert.Null(code.Note);
        Assert.Contains("Subtract(", Assert.Single(code.Lines, line => line.Line is not null && line.Line == code.ProposedLine).Text, StringComparison.Ordinal);

        var lost = Row(review, _lostHook);
        LogRow(lost);
        code = await CodeAsync(review, lost);
        Assert.Contains(code.Lines, static line => line.Kind == DiffKind.Removed && line.Text.Contains("SetWasDropped", StringComparison.Ordinal));

        var renamed = Row(review, _renamedHook);
        LogRow(renamed);
        Assert.Equal($"DestroyOnGroundMissing::{_newName}()", renamed.Candidates[0].Method);
        code = await CodeAsync(review, renamed);
        Assert.Contains("The new build has no such method.", code.Note, StringComparison.Ordinal);

        // ---- The moved hook is the one that is sure enough to be accepted with all the others.
        Assert.Equal(1, review.ConfidentCount);
        await review.AcceptConfidentCommand.ExecuteAsync(null);
        Assert.DoesNotContain(review.Rows, static row => row.Name == _movedHook);

        // ---- The hook that lost its statement stays where it was, which is now in front of the statement that followed.
        review.SelectedRow = Row(review, _lostHook);
        await review.KeepPositionCommand.ExecuteAsync(null);
        Assert.DoesNotContain(review.Rows, static row => row.Name == _lostHook);

        // ---- The hook of the renamed method is put on it, found there by the next check, and accepted.
        renamed = Row(review, _renamedHook);
        review.SelectedRow = renamed;
        renamed.SelectedCandidate = renamed.Candidates[0];
        await review.RetargetCommand.ExecuteAsync(null);
        var retargeted = Row(review, _renamedHook);
        LogRow(retargeted);
        Assert.Equal(ReviewStatus.Confirmed, retargeted.Status);
        review.SelectedRow = retargeted;
        await review.AcceptCommand.ExecuteAsync(null);
        Assert.DoesNotContain(review.Rows, static row => row.Name == _renamedHook);

        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Null(editor.Error);
    }

    // The saved decisions, checked by a new launch and applied by a dry run.
    private async Task CheckAndDryRunAsync(string project, Baseline before)
    {
        using var app = await LaunchAsync(project);
        var editor = app.Editor;
        var review = editor.Review;

        LogCheck("Updated game, decisions saved");
        Assert.Equal(ReviewState.Ready, review.State);
        var statuses = Statuses();
        Assert.All([_movedHook, _lostHook, _renamedHook], name => Assert.Equal(ReviewStatus.Unchanged, statuses[(_game, name)]));
        AssertOthersAsBefore(before, statuses);
        Assert.Equal(before.Rows, review.Rows.Select(static row => row.Name));

        // Apart from the contexts, the decisions changed these three hooks and no other.
        var hooks = Hooks(editor.Session.Project);
        Assert.Equal(before.Hooks.Count, hooks.Count);
        Assert.Equal(
            new[] { _movedHook, _lostHook, _renamedHook }.Order(StringComparer.Ordinal),
            hooks.Where(pair => !(pair.Value with { ContextFingerprint = null }).Equals(before.Hooks[pair.Key] with { ContextFingerprint = null }))
                .Select(static pair => pair.Key.Name)
                .Order(StringComparer.Ordinal));
        Assert.All([_movedHook, _lostHook, _renamedHook], name => Assert.False(hooks[(_game, name)].Flagged));
        Assert.Equal(_newName, hooks[(_game, _renamedHook)].Signature.Name);

        var files = Directory.GetFiles(Game).ToDictionary(static file => file, Hash);
        await editor.PatchRun.VerifyCommand.ExecuteAsync(null);
        Assert.Null(editor.PatchRun.ErrorMessage);
        Assert.Equal(PatchWriteMode.DryRun, editor.PatchRun.WriteMode);
        Assert.False(editor.PatchRun.WroteFiles);
        var outcomes = Outcomes();
        Assert.All([_movedHook, _lostHook, _renamedHook], name => Assert.Equal(HookOutcome.Applied, outcomes[(_game, name)]));
        Assert.Equal(before.Outcomes.OrderBy(static pair => pair.Key), outcomes.OrderBy(static pair => pair.Key));
        Assert.Equal(files, Directory.GetFiles(Game).ToDictionary(static file => file, Hash));
        Log($"Dry run: {string.Join(", ", outcomes.Values.GroupBy(static outcome => outcome).Select(static group => $"{group.Key}={group.Count()}"))}");
    }

    // A new start of the application on the project: its own services, and the check that runs once the project is open.
    private async Task<App> LaunchAsync(string project)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IAppPaths>(new FakeAppPaths(_temp.Combine("settings")));
        services.AddSingleton<IDialogService>(_dialogs);
        services.AddSingleton<IFilePickerService>(new FakeFilePickerService());
        services.AddSingleton<IWindowService>(new FakeWindowService());
        services.AddSingleton<IUpdateCheckService>(_checks);
        services.AddSingleton<IPatchRunner>(_runs);
        services.AddPatcherApp();
        var provider = services.BuildServiceProvider();
        var session = await ProjectSession.OpenAsync(project, Token);
        var editor = provider.GetRequiredService<IEditorViewModelFactory>().Create(session);
        await editor.StartupCheck;

        return new App(provider, editor);
    }

    private Dictionary<(string Assembly, string Name), ReviewStatus> Statuses() =>
        _checks.Latest.Review.Hooks.ToDictionary(static hook => (hook.AssemblyName, hook.Name), static hook => hook.Status);

    private Dictionary<(string Assembly, string Name), HookOutcome> Outcomes() =>
        _runs.Results[^1].Report.Hooks.ToDictionary(static hook => (hook.AssemblyName!, hook.Name), static hook => hook.Outcome);

    private static Dictionary<(string Assembly, string Name), HookDefinition> Hooks(Project project) =>
        project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks)
            .ToDictionary(static hook => (hook.AssemblyName, hook.Name));

    private static void AssertOthersAsBefore(Baseline before, Dictionary<(string Assembly, string Name), ReviewStatus> statuses)
    {
        Assert.Equal(before.Statuses.Count, statuses.Count);
        Assert.All(
            statuses.Where(static pair => pair.Key.Name is not (_movedHook or _lostHook or _renamedHook)),
            pair => Assert.Equal((pair.Key, before.Statuses[pair.Key]), (pair.Key, pair.Value)));
    }

    private static UpdateReviewRowViewModel Row(UpdateReviewViewModel review, string name) => Assert.Single(review.Rows, row => row.Name == name);

    private static async Task<ReviewCode> CodeAsync(UpdateReviewViewModel review, UpdateReviewRowViewModel row)
    {
        review.SelectedRow = row;
        await review.CodeLoad;

        return Assert.IsType<ReviewCode>(review.Code);
    }

    private static int Index(HookDefinition hook) => Assert.IsType<SimpleHook>(hook).InjectionIndex;

    private static MethodDefinition Method(ModuleDefinition module, string type, string name) =>
        module.GetType(type).Methods.Single(method => method.Name == name);

    private void LogCheck(string label)
    {
        var result = _checks.Latest;
        var counts = result.Review.Hooks.GroupBy(static hook => hook.Status).OrderBy(static group => group.Key).Select(static group => $"{group.Key}={group.Count()}");
        Log(string.Create(CultureInfo.InvariantCulture,
            $"{label}: {_checks.Seconds:F1} s; {string.Join(", ", counts)}; {result.OtherItems.Length} modifiers or fields flagged"));
    }

    private static void LogRow(UpdateReviewRowViewModel row) =>
        Log($"  {row.Name}: {row.Status} {row.ConfidenceText}, {row.Reason} Candidates: {string.Join("; ", row.Candidates.Select(static each => $"{each.Method} {each.ConfidenceText}"))}");

    private static void Log(string text) => TestContext.Current.TestOutputHelper?.WriteLine(text);

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);

        return Convert.ToHexString(SHA256.HashData(stream));
    }

    /// <summary>
    /// What was so before the update: the status of every hook, what the patch run did with each, the hooks of the saved project and the hooks listed for review.
    /// </summary>
    private sealed record Baseline(
        Dictionary<(string Assembly, string Name), ReviewStatus> Statuses,
        Dictionary<(string Assembly, string Name), HookOutcome> Outcomes,
        Dictionary<(string Assembly, string Name), HookDefinition> Hooks,
        List<string> Rows);

    /// <summary>
    /// One start of the application: its services and the editor of the project.
    /// </summary>
    private sealed record App(ServiceProvider Provider, EditorViewModel Editor) : IDisposable
    {
        public void Dispose()
        {
            Editor.Dispose();
            Provider.Dispose();
        }
    }

    /// <summary>
    /// The real check, keeping the last result and how long it took.
    /// </summary>
    private sealed class TimedChecks(IUpdateCheckService inner) : IUpdateCheckService
    {
        private UpdateCheckResult? _latest;

        public UpdateCheckResult Latest => _latest ?? throw new InvalidOperationException("Nothing has been checked.");

        public double Seconds { get; private set; }

        public async Task<UpdateCheckResult> CheckAsync(UpdateCheckRequest request, IProgress<PatchProgress>? progress, CancellationToken ct)
        {
            var clock = Stopwatch.StartNew();
            var result = await inner.CheckAsync(request, progress, ct);
            Seconds = clock.Elapsed.TotalSeconds;
            _latest = result;

            return result;
        }
    }

    /// <summary>
    /// The real runner, keeping every result.
    /// </summary>
    private sealed class RecordingRunner(IPatchRunner inner) : IPatchRunner
    {
        public List<PatchRunResult> Results { get; } = [];

        public async Task<PatchRunResult> RunAsync(PatchRunRequest request, IProgress<PatchProgress>? progress, CancellationToken ct)
        {
            var result = await inner.RunAsync(request, progress, ct);
            Results.Add(result);

            return result;
        }
    }

    /// <summary>
    /// The real inputs, all read-only.
    /// </summary>
    private sealed record Inputs(string Managed, string Opj, string OxideCore)
    {
        /// <summary>
        /// Reads the variables; skips the calling test when the game folder or the project is not named, or there is no Oxide.Core. Oxide.Core is taken from
        /// the folder of <c>OXIDE_TEST_RUST_PATCHED</c>, or else from the game folder itself.
        /// </summary>
        public static Inputs FromEnvironment()
        {
            var managed = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_MANAGED");
            var opj = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_OPJ");
            var patched = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_PATCHED");
            Assert.SkipUnless(Directory.Exists(managed), "OXIDE_TEST_RUST_MANAGED is not set");
            Assert.SkipUnless(File.Exists(opj), "OXIDE_TEST_RUST_OPJ is not set");
            var core = Path.Combine(string.IsNullOrEmpty(patched) ? managed! : patched, _coreName);
            Assert.SkipUnless(File.Exists(core), $"There is no {_coreName} in OXIDE_TEST_RUST_PATCHED or in the Managed folder.");

            return new Inputs(managed!, opj!, core);
        }

        /// <summary>
        /// Name, length, write time and hash of every file of the game folder, of Oxide.Core and of the project file.
        /// </summary>
        public string Snapshot() =>
            string.Join('\n', Directory.EnumerateFiles(Managed, "*", SearchOption.AllDirectories).Append(OxideCore).Append(Opj)
                .Order(StringComparer.Ordinal)
                .Select(static file => $"{file}|{new FileInfo(file).Length}|{File.GetLastWriteTimeUtc(file):O}|{Hash(file)}"));
    }
}
