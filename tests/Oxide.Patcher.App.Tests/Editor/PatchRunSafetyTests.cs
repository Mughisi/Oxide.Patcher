using System.ComponentModel;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Patching;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Patching;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// What keeps Patch from destroying files of the user: the question about a file that may be a newer game build, the confirmation per folder, the full path of a relative folder, what is said about a
/// write another run took over from, and closing during a write.
/// </summary>
public sealed class PatchRunSafetyTests : IDisposable
{
    private const string _coreName = "Oxide.Core.dll";
    private const string _waiting = "Waiting for the previous patch to finish writing...";
    private const string _main = "Assembly-CSharp.dll";
    private const string _other = "Rust.Global.dll";

    private readonly TempDirectory _temp = new();
    private readonly FakePatchRunner _runner = new();
    private readonly FakeDialogService _dialogs = new();
    private readonly FakeGameAssemblyService _assemblies = new();
    private readonly FakeWindowService _windows = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    private string GameFolder(string name = "game")
    {
        var folder = _temp.Combine(name);
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, _coreName), [0]);

        return folder;
    }

    private async Task<ProjectSession> OpenAsync(string folder) =>
        await EditorCorpus.OpenAsync(_temp, EditorCorpus.Project() with { TargetDirectory = folder, OxideCorePath = null }, ct: Token);

    private PatchRunViewModel Create(ProjectSession session, IPatchRunner? runner = null) =>
        new(session, runner ?? _runner, _dialogs, _assemblies, static handler => new SynchronousProgress(handler));

    private EditorViewModel CreateEditor(ProjectSession session) => new(session, _dialogs, new FakeFilePickerService(), _windows, _assemblies, _runner);

    private static StaleOriginal Suspect(string name, string hash = "AA") => new(name, Path.GetFileNameWithoutExtension(name) + "_Original.dll", hash);

    private static PatchRunResult Refused(params StaleOriginal[] suspects) =>
        new(
            new PatchReport(
                [],
                [
                    .. suspects.Select(static s => new Diagnostic(DiagnosticCodes.OriginalMayBeStale, Severity.Warning, $"'{s.AssemblyName}' differs.", null, s.AssemblyName)),
                    new Diagnostic(DiagnosticCodes.StaleOriginalWriteRefused, Severity.Error, "Nothing was written."),
                ])
            {
                StaleOriginals = [.. suspects],
                WriteRefused = true,
                OtherProblems = 1,
            },
            TimeSpan.FromSeconds(1),
            PatchWriteMode.InPlace);

    private static PatchRunResult Wrote(params string[] written) =>
        new(new PatchReport([], []) { WrittenFiles = [.. written] }, TimeSpan.FromSeconds(1), PatchWriteMode.InPlace);

    private static PatchRunResult DryResult() => new(new PatchReport([], []), TimeSpan.FromSeconds(1));

    private static TaskCompletionSource NewGate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static Dictionary<string, string> Hashes(string folder) =>
        Directory.EnumerateFiles(folder).ToDictionary(static file => Path.GetFileName(file), static file => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))));

    // ------------------------------------------------------------------------------------------------------------------------ the stale question

    [Fact]
    public async Task A_file_that_may_be_a_newer_build_is_asked_about_by_name_with_Cancel_as_the_default_and_every_time()
    {
        var folder = GameFolder();
        using var vm = Create(await OpenAsync(folder));
        _runner.OnRun = static (request, _, _) => Task.FromResult(request.AllowedStaleOriginals.IsEmpty ? Refused(Suspect(_main)) : Wrote(_main));

        await vm.RunCommand.ExecuteAsync(null);

        Assert.Equal(2, _dialogs.Confirmations.Count);
        Assert.Equal([ConfirmDefault.Accept, ConfirmDefault.Cancel], _dialogs.ConfirmDefaults);
        var (title, message, accept, cancel) = _dialogs.Confirmations[1];
        Assert.Equal("The game may have been updated", title);
        Assert.Equal("Patch anyway", accept);
        Assert.Equal("Cancel", cancel);
        Assert.Equal(
            "Assembly-CSharp.dll has no Oxide calls and differs from Assembly-CSharp_Original.dll, the copy this patch starts from. It may be a newer game build.\n\n"
            + "Patching replaces it with a patched copy of the old build. The current file is not kept anywhere.\n\n"
            + $"If the game was updated: choose Cancel, let the game's own file verification restore the game files (Steam: \"Verify integrity of game files\"; a server: validate it with SteamCMD), then delete Assembly-CSharp_Original.dll in {folder}, and patch again.\n\n"
            + "If the game was not updated and only the project changed since your last patch, the file is probably that patch's output and can be replaced.",
            message);
        Assert.Equal(2, _runner.Requests.Count);
        Assert.Empty(_runner.Requests[0].AllowedStaleOriginals);
        Assert.Equal([Suspect(_main)], _runner.Requests[1].AllowedStaleOriginals);
        Assert.Equal(PatchRunState.Completed, vm.State);
        Assert.True(vm.WroteFiles);

        // Never remembered: the next patch starts with nothing allowed and asks again (only this question, the folder is confirmed).
        await vm.RunCommand.ExecuteAsync(null);
        Assert.Equal(3, _dialogs.Confirmations.Count);
        Assert.Equal("The game may have been updated", _dialogs.Confirmations[2].Title);
        Assert.Empty(_runner.Requests[2].AllowedStaleOriginals);
    }

    [Fact]
    public async Task Two_files_are_both_named_and_a_new_suspect_after_Patch_anyway_is_asked_about_again()
    {
        using var vm = Create(await OpenAsync(GameFolder()));
        _runner.OnRun = static (request, _, _) => Task.FromResult(request.AllowedStaleOriginals.Length switch
        {
            0 => Refused(Suspect(_main)),
            1 => Refused(Suspect(_main), Suspect(_other)),
            _ => Wrote(_main, _other),
        });

        await vm.RunCommand.ExecuteAsync(null);

        Assert.Equal(3, _dialogs.Confirmations.Count);
        var message = _dialogs.Confirmations[2].Message;
        Assert.Contains("Assembly-CSharp.dll, Rust.Global.dll have no Oxide calls and differ from Assembly-CSharp_Original.dll, Rust.Global_Original.dll", message, StringComparison.Ordinal);
        Assert.Contains("The current files are not kept anywhere.", message, StringComparison.Ordinal);
        Assert.Contains("restore the game files (Steam: \"Verify integrity of game files\"; a server: validate it with SteamCMD), then delete Assembly-CSharp_Original.dll, Rust.Global_Original.dll in", message, StringComparison.Ordinal);
        Assert.Equal([0, 1, 2], _runner.Requests.Select(static request => request.AllowedStaleOriginals.Length));
        Assert.Equal(PatchRunState.Completed, vm.State);
    }

    [Fact]
    public async Task Declining_writes_nothing_and_the_summary_and_the_log_say_so_and_why()
    {
        using var vm = Create(await OpenAsync(GameFolder()));
        _runner.Result = Refused(Suspect(_main));
        _dialogs.OnConfirm = static message => Task.FromResult(message.StartsWith("Write the patched", StringComparison.Ordinal));

        await vm.RunCommand.ExecuteAsync(null);

        Assert.Single(_runner.Requests);
        Assert.Equal(PatchRunState.Cancelled, vm.State);
        Assert.False(vm.IsRunning);
        Assert.False(vm.WroteFiles);
        Assert.Empty(vm.WrittenFiles);
        Assert.Null(vm.ErrorMessage);
        const string summary = "Nothing was written: Assembly-CSharp.dll may be a newer game build, and you chose not to replace it";
        Assert.Equal(summary, vm.ResultSummary);
        Assert.Contains(summary, vm.Log.Split('\n'));
        Assert.Contains("[warning] OXP2202 'Assembly-CSharp.dll' differs.", vm.Log, StringComparison.Ordinal);
        Assert.DoesNotContain("Written:", vm.Log, StringComparison.Ordinal);
        Assert.Empty(_assemblies.Invalidations);
    }

    [Fact]
    public async Task A_dry_run_never_asks_about_a_newer_build_but_shows_the_warning()
    {
        using var vm = Create(await OpenAsync(GameFolder()));
        _runner.Result = new PatchRunResult(
            new PatchReport([], [new Diagnostic(DiagnosticCodes.OriginalMayBeStale, Severity.Warning, "'Assembly-CSharp.dll' differs.", null, _main)]) { StaleOriginals = [Suspect(_main)] },
            TimeSpan.Zero);

        await vm.VerifyCommand.ExecuteAsync(null);

        Assert.Empty(_dialogs.Confirmations);
        Assert.Equal(PatchRunState.Completed, vm.State);
        Assert.Equal(DiagnosticCodes.OriginalMayBeStale, Assert.Single(vm.Diagnostics).Code);
        Assert.Contains("OXP2202", vm.Log, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_run_cancelled_or_disposed_while_the_question_is_open_writes_nothing_even_when_the_answer_is_yes()
    {
        foreach (var dispose in new[] { false, true })
        {
            _runner.Requests.Clear();
            using var vm = Create(await OpenAsync(GameFolder()));
            var answer = new TaskCompletionSource<bool>();
            var asked = NewGate();
            _runner.Result = Refused(Suspect(_main));
            _dialogs.OnConfirm = message =>
            {
                if (message.StartsWith("Write the patched", StringComparison.Ordinal))
                {
                    return Task.FromResult(true);
                }

                asked.SetResult();

                return answer.Task;
            };
            var run = vm.RunCommand.ExecuteAsync(null);
            await asked.Task.WaitAsync(Token);
            Assert.True(vm.HasInPlaceRun);
            Assert.True(vm.IsRunning);

            if (dispose)
            {
                vm.Dispose();
            }
            else
            {
                vm.CancelCommand.Execute(null);
            }

            answer.SetResult(true);
            await run;
            Assert.Single(_runner.Requests);
            Assert.False(vm.HasInPlaceRun);
        }
    }

    [Fact]
    public async Task With_the_real_runner_declining_leaves_the_folder_byte_identical_and_accepting_writes()
    {
        var folder = _temp.Combine("real");
        CorpusGame.Write(folder);
        var hook = CorpusGame.Simple("OnUpdate", CorpusGame.Update);
        var project = new Project("Real", folder, null, [new Layer("base", LayerRole.Base, false, "b", [new Manifest(CorpusGame.AssemblyFile, [hook], [], [])])]);
        using var vm = Create(await EditorCorpus.OpenAsync(_temp, project, ct: Token), new PatchRunner(NullLogger<PatchEngine>.Instance));
        await vm.RunCommand.ExecuteAsync(null);
        Assert.Equal(PatchRunState.Completed, vm.State);
        await vm.RunCommand.ExecuteAsync(null);
        Assert.Single(_dialogs.Confirmations);

        // The game update: a newer Game.dll beside the old pristine copy.
        CorpusGame.WriteNewerBuild(folder);
        var before = Hashes(folder);
        _dialogs.ConfirmAnswer = false;
        await vm.RunCommand.ExecuteAsync(null);

        Assert.Equal(2, _dialogs.Confirmations.Count);
        Assert.Equal(before, Hashes(folder));
        Assert.StartsWith("Nothing was written: Game.dll may be a newer game build", vm.ResultSummary, StringComparison.Ordinal);

        _dialogs.ConfirmAnswer = true;
        await vm.RunCommand.ExecuteAsync(null);

        Assert.Equal(3, _dialogs.Confirmations.Count);
        Assert.Equal(PatchRunState.Completed, vm.State);
        Assert.Equal([CorpusGame.AssemblyFile], vm.WrittenFiles);
        var after = Hashes(folder);
        Assert.NotEqual(before[CorpusGame.AssemblyFile], after[CorpusGame.AssemblyFile]);
        Assert.Equal(before["Game_Original.dll"], after["Game_Original.dll"]);
    }

    // ------------------------------------------------------------------------------------------------------------------------ the folder

    [Fact]
    public async Task Another_game_folder_is_confirmed_again_and_declining_writes_nothing()
    {
        var first = GameFolder("test-copy");
        var live = GameFolder("live");
        var session = await OpenAsync(first);
        using var vm = Create(session);
        _runner.Result = Wrote(_main);
        await vm.RunCommand.ExecuteAsync(null);

        session.Apply("folder", project => project with { TargetDirectory = live });
        _dialogs.ConfirmAnswer = false;
        await vm.RunCommand.ExecuteAsync(null);

        Assert.Equal(2, _dialogs.Confirmations.Count);
        Assert.Contains(live, _dialogs.Confirmations[1].Message, StringComparison.Ordinal);
        Assert.Single(_runner.Requests);

        // Back to the confirmed folder, in another spelling: the same folder, no question.
        session.Apply("folder", project => project with { TargetDirectory = (OperatingSystem.IsWindows() ? first.ToUpperInvariant() : first) + Path.DirectorySeparatorChar });
        await vm.RunCommand.ExecuteAsync(null);
        Assert.Equal(2, _dialogs.Confirmations.Count);
        Assert.Equal(2, _runner.Requests.Count);
    }

    [Fact]
    public async Task A_relative_game_folder_is_the_one_next_to_the_project_file_for_the_question_the_run_and_the_docs()
    {
        // The project file is in <temp>/project; loading resolves the folder against it, so a folder typed in the session means the same.
        var full = GameFolder("game");
        var session = await OpenAsync(full);
        var relative = Path.Combine("..", "game");
        session.Apply("folder", project => project with { TargetDirectory = relative });
        var docs = new FakeDocsRunner();
        var picker = new FakeFilePickerService();
        using var editor = new EditorViewModel(session, _dialogs, picker, _windows, _assemblies, _runner, docsRunner: docs);
        Assert.Null(editor.PatchRun.DisabledReason);
        _runner.Result = Wrote(_main);

        await editor.PatchRun.RunCommand.ExecuteAsync(null);

        Assert.Contains($"into {full}?", Assert.Single(_dialogs.Confirmations).Message, StringComparison.Ordinal);
        Assert.Equal(full, Assert.Single(_runner.Requests).GameFolder);
        Assert.Equal(full, editor.PatchRun.OutputFolder);
        Assert.Equal([full], _assemblies.Invalidations);

        picker.Answer(_temp.Combine("docs", "docs.json"));
        await editor.GenerateDocsCommand.ExecuteAsync(null);
        Assert.Equal(full, Assert.Single(docs.Requests).GameFolder);

        // The settings look at the same folder, and so does the original-IL viewer.
        editor.Settings.GameFolder = Path.Combine("..", "missing");
        Assert.False(editor.Settings.Commit());
        Directory.CreateDirectory(_temp.Combine("game2"));
        editor.Settings.GameFolder = Path.Combine("..", "game2");
        Assert.True(editor.Settings.Commit());
        editor.OpenHookCommand.Execute(EditorCorpus.PlayerHurt.Id);
        Assert.Equal(_temp.Combine("game2"), Assert.Single(_assemblies.Lookups).GameFolder);
    }

    // ------------------------------------------------------------------------------------------------------------------------ waiting and superseding

    [Fact]
    public async Task The_wait_of_the_runner_for_the_folder_is_shown_as_the_stage()
    {
        using var vm = Create(await OpenAsync(GameFolder()));
        var gate = NewGate();
        _runner.OnRun = async (_, progress, ct) =>
        {
            progress!.Report(new PatchProgress(GameFolderLock.WaitingStage, 0, 0));
            await gate.Task.WaitAsync(ct);

            return DryResult();
        };

        var run = vm.VerifyCommand.ExecuteAsync(null);

        Assert.Equal("Waiting for another run on this game folder to finish...", vm.Stage);
        vm.CancelCommand.Execute(null);
        await run;
        Assert.Equal(PatchRunState.Cancelled, vm.State);
    }

    [Fact]
    public async Task A_run_that_took_over_from_a_write_says_what_that_write_had_written()
    {
        var folder = GameFolder();
        using var vm = Create(await OpenAsync(folder));
        var writing = NewGate();
        _runner.OnRun = async (_, _, _) =>
        {
            await writing.Task;

            return Wrote(_main, _other);
        };
        var first = vm.RunCommand.ExecuteAsync(null);
        _runner.OnRun = null;
        _runner.Result = DryResult();
        var second = vm.VerifyCommand.ExecuteAsync(null);
        writing.SetResult();
        await first;
        await second;

        var earlier = $"The previous patch had already written 2 files to {folder}";
        Assert.Equal("Verify done, nothing written. " + earlier, vm.ResultSummary);
        Assert.Contains(earlier, vm.Log.Split('\n'));
        Assert.Equal(2, vm.EarlierPatchedFileCount);
        Assert.Equal(0, vm.PatchedFileCount);
        Assert.False(vm.WroteFiles);

        // Said once: the next run has nothing to do with it.
        await vm.VerifyCommand.ExecuteAsync(null);
        Assert.Equal("Verify done, nothing written", vm.ResultSummary);
        Assert.DoesNotContain("previous patch", vm.Log, StringComparison.Ordinal);
        Assert.Equal(0, vm.EarlierPatchedFileCount);
    }

    [Fact]
    public async Task Cancelling_disposing_or_starting_a_third_run_while_waiting_never_starts_the_waiting_one()
    {
        // Cancel: the waiting run ends without the engine, and still says what the write before it did.
        using (var vm = Create(await OpenAsync(GameFolder())))
        {
            var (first, writing) = await StartWrite(vm);
            var second = vm.VerifyCommand.ExecuteAsync(null);
            Assert.Equal(_waiting, vm.Stage);
            vm.CancelCommand.Execute(null);
            Assert.Equal("Cancelling...", vm.Stage);
            writing.SetResult();
            await first;
            await second;
            Assert.Single(_runner.Requests);
            Assert.Equal(PatchRunState.Cancelled, vm.State);
            Assert.StartsWith("The previous patch had already written 1 file", vm.ResultSummary, StringComparison.Ordinal);
        }

        // A third run: the second never starts, the third does, and it carries the line.
        _runner.Requests.Clear();
        using (var vm = Create(await OpenAsync(GameFolder())))
        {
            var (first, writing) = await StartWrite(vm);
            _runner.OnRun = null;
            _runner.Result = DryResult();
            var second = vm.VerifyCommand.ExecuteAsync(null);
            var third = vm.VerifyCommand.ExecuteAsync(null);
            writing.SetResult();
            await first;
            await second;
            await third;
            Assert.Equal(2, _runner.Requests.Count);
            Assert.Equal(PatchRunState.Completed, vm.State);
            Assert.Contains("The previous patch had already written 1 file", vm.ResultSummary, StringComparison.Ordinal);
        }

        // Dispose: nothing starts any more.
        _runner.Requests.Clear();
        var closed = Create(await OpenAsync(GameFolder()));
        var (write, gate) = await StartWrite(closed);
        var waiting = closed.VerifyCommand.ExecuteAsync(null);
        closed.Dispose();
        gate.SetResult();
        await write;
        await waiting;
        Assert.Single(_runner.Requests);
    }

    /// <summary>
    /// Starts a write that lasts until the test completes <c>Writing</c>, and returns once the view-model shows that it is writing.
    /// </summary>
    private async Task<(Task Run, TaskCompletionSource Writing)> StartWrite(PatchRunViewModel vm)
    {
        var writing = NewGate();
        _runner.OnRun = async (_, progress, _) =>
        {
            progress!.Report(new PatchProgress(PatchEngine.WritingStage, 1, 1));
            await writing.Task; // The engine does not stop once it writes.

            return Wrote(_main);
        };
        var shown = NewGate();
        void OnChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(PatchRunViewModel.Stage) && vm.Stage == PatchEngine.WritingStage)
            {
                shown.TrySetResult();
            }
        }

        vm.PropertyChanged += OnChanged;
        var run = vm.RunCommand.ExecuteAsync(null);
        await shown.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);
        vm.PropertyChanged -= OnChanged;

        return (run, writing);
    }

    // ------------------------------------------------------------------------------------------------------------------------ closing

    [Fact]
    public async Task Closing_during_a_write_cancels_waits_for_the_engine_and_only_then_closes()
    {
        var session = await OpenAsync(GameFolder());
        using var editor = CreateEditor(session);
        var (run, writing) = await StartWrite(editor.PatchRun);
        Assert.True(editor.PatchRun.HasInPlaceRun);

        var close = editor.CloseCommand.ExecuteAsync(null);

        Assert.False(close.IsCompleted);
        Assert.Empty(_windows.Closed);
        Assert.StartsWith("Cancelling...", editor.PatchRun.Stage, StringComparison.Ordinal);

        // A second close, a new run and docs do nothing during the wait.
        await editor.CloseCommand.ExecuteAsync(null);
        await editor.PatchRun.RunCommand.ExecuteAsync(null);
        await editor.PatchRun.VerifyCommand.ExecuteAsync(null);
        Assert.False(editor.GenerateDocsCommand.CanExecute(null));
        Assert.Empty(_windows.Closed);
        Assert.Single(_runner.Requests);

        writing.SetResult();
        await close;
        await run;
        Assert.Equal([session], _windows.Closed);
        Assert.False(editor.PatchRun.HasInPlaceRun);
        Assert.Empty(_dialogs.Errors);
        Assert.Single(_runner.Requests);
    }

    [Fact]
    public async Task Closing_waits_for_a_superseded_write_too_and_does_not_start_the_run_that_waits_for_it()
    {
        var session = await OpenAsync(GameFolder());
        using var editor = CreateEditor(session);
        var (run, writing) = await StartWrite(editor.PatchRun);
        var dry = editor.PatchRun.VerifyCommand.ExecuteAsync(null);
        Assert.True(editor.PatchRun.HasInPlaceRun);

        var close = editor.CloseCommand.ExecuteAsync(null);
        Assert.Empty(_windows.Closed);
        writing.SetResult();
        await close;
        await run;
        await dry;

        Assert.Equal([session], _windows.Closed);
        Assert.Single(_runner.Requests);
    }

    [Fact]
    public async Task Keeping_the_editor_open_at_the_unsaved_changes_question_does_not_cancel_the_patch()
    {
        var session = await OpenAsync(GameFolder());
        using var editor = CreateEditor(session);
        session.Apply("rename", static project => project with { Name = "Renamed" });
        var (run, writing) = await StartWrite(editor.PatchRun);
        _dialogs.SaveAnswer = SaveChoice.Cancel;

        await editor.CloseCommand.ExecuteAsync(null);

        Assert.Empty(_windows.Closed);
        Assert.Equal(PatchEngine.WritingStage, editor.PatchRun.Stage);
        writing.SetResult();
        await run;
        Assert.Equal(PatchRunState.Completed, editor.PatchRun.State);
    }

    [Fact]
    public async Task A_write_that_failed_part_way_during_the_close_is_told_before_the_window_goes()
    {
        var folder = GameFolder();
        var session = await OpenAsync(folder);
        using var editor = CreateEditor(session);
        var writing = NewGate();
        _runner.OnRun = async (_, _, _) =>
        {
            await writing.Task;

            return new PatchRunResult(
                new PatchReport([], [new Diagnostic(DiagnosticCodes.OutputWriteFailed, Severity.Error, "'Rust.Global.dll' could not be written.")]) { WrittenFiles = [_main] },
                TimeSpan.Zero,
                PatchWriteMode.InPlace);
        };
        var run = editor.PatchRun.RunCommand.ExecuteAsync(null);

        var close = editor.CloseCommand.ExecuteAsync(null);
        writing.SetResult();
        await close;
        await run;

        Assert.Equal($"The write failed part-way and could not be fully undone: 1 patched assembly remains in {folder} (Assembly-CSharp.dll)", Assert.Single(_dialogs.Errors).Message);
        Assert.Equal([session], _windows.Closed);
    }

    [Fact]
    public async Task Closing_with_a_dry_run_or_a_runner_that_fails_does_not_hang()
    {
        var session = await OpenAsync(GameFolder());
        using var editor = CreateEditor(session);
        var gate = NewGate();
        _runner.OnRun = async (_, _, _) =>
        {
            await gate.Task;
            throw new IOException("Disk gone.");
        };
        var run = editor.PatchRun.RunCommand.ExecuteAsync(null);
        var close = editor.CloseCommand.ExecuteAsync(null);
        gate.SetResult();
        await close;
        await run;
        Assert.Equal([session], _windows.Closed);

        // A dry run writes nothing: the close does not wait for it.
        _runner.OnRun = static async (_, _, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);

            return DryResult();
        };
        var dry = editor.PatchRun.VerifyCommand.ExecuteAsync(null);
        Assert.False(editor.PatchRun.HasInPlaceRun);
        await editor.CloseCommand.ExecuteAsync(null);
        Assert.Equal(2, _windows.Closed.Count);
        editor.Dispose();
        await dry;
    }

    [Theory]
    [InlineData(false, "A patch is running. Closing the project cancels it.")]
    [InlineData(true, "A verify run is going. Closing the project cancels it.")]
    public async Task Closing_a_clean_project_during_a_run_asks_first_and_declining_leaves_the_run_going(bool verify, string message)
    {
        var session = await OpenAsync(GameFolder());
        using var editor = CreateEditor(session);
        var gate = NewGate();
        var token = CancellationToken.None;
        _runner.OnRun = async (_, _, ct) =>
        {
            token = ct;
            await gate.Task;

            return DryResult();
        };
        var run = (verify ? editor.PatchRun.VerifyCommand : editor.PatchRun.RunCommand).ExecuteAsync(null);
        Assert.False(session.IsDirty);
        _dialogs.ConfirmAnswer = false;

        await editor.CloseCommand.ExecuteAsync(null);

        Assert.Empty(_windows.Closed);
        Assert.True(editor.PatchRun.IsRunning);
        Assert.False(token.IsCancellationRequested);
        Assert.Equal(("Close project", message, "Close project", "Keep open"), _dialogs.Confirmations[^1]);
        Assert.Equal(ConfirmDefault.Cancel, _dialogs.ConfirmDefaults[^1]);
        Assert.Empty(_dialogs.SaveQuestions);

        _dialogs.ConfirmAnswer = true;
        var close = editor.CloseCommand.ExecuteAsync(null);
        gate.SetResult();
        await close;
        await run;
        Assert.Equal([session], _windows.Closed);
    }

    [Fact]
    public async Task Closing_a_clean_project_with_nothing_running_asks_nothing()
    {
        var session = await OpenAsync(GameFolder());
        using var editor = CreateEditor(session);
        await editor.PatchRun.VerifyCommand.ExecuteAsync(null);

        await editor.CloseCommand.ExecuteAsync(null);

        Assert.Empty(_dialogs.Confirmations);
        Assert.Equal([session], _windows.Closed);
    }

    /// <summary>
    /// An <see cref="IProgress{T}"/> that runs the handler at once on the reporting thread.
    /// </summary>
    private sealed class SynchronousProgress(Action<PatchProgress> handler) : IProgress<PatchProgress>
    {
        public void Report(PatchProgress value) => handler(value);
    }
}
