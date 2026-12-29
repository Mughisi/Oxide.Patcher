using System.Collections.Immutable;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Mono.Cecil;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Verification.Models;
using Oxide.Patcher.Verification.Review;
using Xunit;

namespace Oxide.Patcher.App.Services;

public sealed class UpdateCheckServiceTests : IDisposable
{
    private const string _original = "Game_Original.dll";

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_game_folder_is_looked_for_off_the_callers_thread()
    {
        using var probe = new ManualResetEventSlim();
        Thread? asked = null;
        var service = new UpdateCheckService(folder =>
        {
            asked = Thread.CurrentThread;

            // Bounded, so that a caller that is made to wait fails the test instead of hanging it.
            _ = probe.Wait(TimeSpan.FromSeconds(10), CancellationToken.None);

            return false;
        });
        var request = new UpdateCheckRequest(new LayerMerger().Merge(EditorCorpus.Project()), _temp.Combine("game"), null);

        // A thread of its own calls: a pool thread, freed by the awaits below, could be the one that then runs the lookup.
        Task<UpdateCheckResult>? check = null;
        var caller = new Thread(() => check = service.CheckAsync(request, null, Token));
        caller.Start();
        caller.Join();

        Assert.False(check!.IsCompleted);
        probe.Set();
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => check);
        Assert.NotSame(caller, asked);
    }

    [Fact]
    public async Task An_unchanged_game_gives_only_unchanged_hooks_and_stamps_them()
    {
        var folder = GameFolder(withOxideCore: false);
        var oxideCore = CorpusGame.WriteOxideCore(_temp.Combine("oxide"));
        var project = Project(folder);

        var result = await new UpdateCheckService().CheckAsync(new UpdateCheckRequest(project, folder, oxideCore), null, Token);

        Assert.Equal([ReviewStatus.Unchanged, ReviewStatus.Unchanged], result.Review.Hooks.Select(hook => hook.Status));
        Assert.Empty(result.Review.StaleOriginals);
        Assert.DoesNotContain(result.Review.Diagnostics, d => d.Code == DiagnosticCodes.OxideCoreUnavailable);
        Assert.Empty(result.OtherItems);
        Assert.Equal(HookIds(project), result.Stamps.Select(stamp => stamp.Id));
        Assert.All(result.Stamps, stamp => Assert.NotEmpty(stamp.Fingerprint));
    }

    [Fact]
    public async Task A_changed_method_is_reported_with_a_proposal()
    {
        var folder = GameFolder();

        // Before "return Health", which the update moves down by the instructions it adds in front.
        var hook = Hook(folder, "OnHeal", CorpusGame.Heal, InstructionCount(folder, CorpusGame.Heal) - 3);
        var project = CorpusGame.Project(null, hook);
        var before = await new UpdateCheckService().CheckAsync(new UpdateCheckRequest(project, folder, null), null, Token);
        var contexts = new HookContexts();
        contexts.Record(project.Project, before.Stamps);
        var stamped = new LayerMerger().Merge(contexts.Apply(project.Project));
        CorpusGame.WriteUpdatedBuild(folder);

        var result = await new UpdateCheckService().CheckAsync(new UpdateCheckRequest(stamped, folder, null), null, Token);

        var review = Assert.Single(result.Review.Hooks);
        Assert.Equal(ReviewStatus.Moved, review.Status);
        Assert.Equal(InstructionCount(folder, CorpusGame.Heal) - 3, review.Proposals[0].InjectionIndex);
        Assert.NotNull(review.Fingerprint);
        Assert.Empty(result.Stamps);
    }

    [Fact]
    public async Task A_new_file_beside_an_old_original_is_refused_and_listed_as_stale()
    {
        var folder = GameFolder();
        var project = Project(folder);
        UpdateBesideTheOldOriginal(folder);

        var result = await new UpdateCheckService().CheckAsync(new UpdateCheckRequest(project, folder, null), null, Token);

        Assert.Equal([CorpusGame.AssemblyFile], result.Review.StaleOriginals);
        Assert.All(result.Review.Hooks, hook => Assert.Equal(ReviewStatus.NotReviewed, hook.Status));
        Assert.Contains(result.Review.Diagnostics, d => d.Code == DiagnosticCodes.ReviewRefusedStaleOriginal);

        // The old copy is still the build the hooks were made for, so their contexts can be recorded before it is replaced.
        Assert.Equal(HookIds(project), result.Stamps.Select(stamp => stamp.Id));
    }

    [Fact]
    public async Task A_refused_file_is_said_to_be_unprepared_and_how_to_prepare_it()
    {
        var folder = GameFolder();
        var project = Project(folder);
        UpdateBesideTheOldOriginal(folder);

        var result = await new UpdateCheckService().CheckAsync(new UpdateCheckRequest(project, folder, null), null, Token);

        var refusal = Assert.Single(result.Review.Diagnostics, d => d.Code == DiagnosticCodes.ReviewRefusedStaleOriginal);
        Assert.Equal(
            $"'{CorpusGame.AssemblyFile}' has not been prepared for the new game build, so its hooks were not reviewed. Use \"Prepare the new build\".",
            refusal.Message);
        Assert.All(result.Review.Hooks, hook => Assert.Equal($"Not reviewed: '{CorpusGame.AssemblyFile}' has not been prepared for the new game build.", hook.Reason));
    }

    [Fact]
    public async Task Modifiers_and_fields_that_no_longer_match_are_listed_and_hooks_are_not()
    {
        var folder = GameFolder();
        var gone = CorpusGame.Simple("OnJump", new MethodSignature(MethodExposure.Public, "System.Void", "Jump", []));
        var project = ProjectOf([gone], [GoneModifier()], [TakenField()]);

        var result = await new UpdateCheckService().CheckAsync(new UpdateCheckRequest(project, folder, null), null, Token);

        Assert.Equal([FlaggedItemKinds.Modifier, FlaggedItemKinds.Field], result.OtherItems.Select(item => item.ItemKind));
        Assert.Equal(ReviewStatus.MethodMissing, Assert.Single(result.Review.Hooks).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_patched_file_of_the_same_build_without_Oxide_calls_is_not_stale_and_is_checked_against_the_original(bool modifyHook)
    {
        var folder = GameFolder();
        CorpusGame.SetBuildStamp(folder, 0x5EED0001);
        var project = modifyHook
            ? CorpusGame.Project(null, Nop(folder))
            : ProjectOf([], [], [new NewField("Armor", CorpusGame.AssemblyFile, CorpusGame.TypeName, "System.Runtime|System.Int32", false, null)]);
        var patch = await new PatchRunner(NullLogger<PatchEngine>.Instance).RunAsync(
            new PatchRunRequest(project, folder, null, Verify: true, PatchWriteMode.InPlace), null, Token);
        Assert.Equal(0, patch.Report.Problems);
        Assert.NotEqual(File.ReadAllBytes(Path.Combine(folder, _original)), File.ReadAllBytes(Path.Combine(folder, CorpusGame.AssemblyFile)));
        Assert.Equal(0x5EED0001u, CorpusGame.BuildStamp(folder));
        var before = Hashes(folder);

        var result = await new UpdateCheckService().CheckAsync(new UpdateCheckRequest(project, folder, null), null, Token);

        Assert.Empty(result.Review.StaleOriginals);
        Assert.DoesNotContain(result.Review.Diagnostics, d => d.Code == DiagnosticCodes.OriginalMayBeStale);
        Assert.All(result.Review.Hooks, hook => Assert.Equal(ReviewStatus.Unchanged, hook.Status));
        Assert.Empty(result.OtherItems);
        Assert.Equal(HookIds(project), result.Stamps.Select(stamp => stamp.Id));
        Assert.Equal(before, Hashes(folder));
    }

    [Theory]
    [InlineData(1u, false)]
    [InlineData(2u, true)]
    public async Task An_assembly_with_only_modifiers_and_fields_is_stale_only_when_its_file_is_of_another_build(uint currentStamp, bool stale)
    {
        var folder = GameFolder();
        UpdateBesideTheOldOriginal(folder, currentStamp);
        var project = ProjectOf([], [GoneModifier()], [TakenField()]);

        var result = await new UpdateCheckService().CheckAsync(new UpdateCheckRequest(project, folder, null), null, Token);

        Assert.Equal(stale ? [CorpusGame.AssemblyFile] : [], result.Review.StaleOriginals);

        // Items of a stale assembly were judged against the old build.
        Assert.Equal(stale ? [] : [FlaggedItemKinds.Modifier, FlaggedItemKinds.Field], result.OtherItems.Select(item => item.ItemKind));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task A_patched_file_of_another_build_is_not_checked_and_not_listed_as_stale(bool calls, bool withHook)
    {
        var folder = GameFolder();
        var project = withHook ? ProjectWithEverything(folder) : ProjectOf([], [GoneModifier()], [TakenField()]);
        PatchedBesideTheOldOriginal(folder, calls);

        var result = await CheckAsync(project, folder);

        Assert.Empty(result.Review.StaleOriginals);
        AssertNotReviewed(result, withHook ? 2 : 0, DiagnosticCodes.AssemblyAlreadyPatched);
        Assert.DoesNotContain(result.Review.Diagnostics, d => d.Code is DiagnosticCodes.OriginalMayBeStale or DiagnosticCodes.ReviewRefusedStaleOriginal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_patched_file_without_a_build_stamp_is_left_to_the_review(bool calls)
    {
        var folder = GameFolder();
        var project = Project(folder);
        PatchedBesideTheOldOriginal(folder, calls, currentStamp: 0);

        var result = await CheckAsync(project, folder);

        // Never offered as the new original, whatever the review makes of it.
        Assert.Empty(result.Review.StaleOriginals);
        Assert.DoesNotContain(result.Review.Diagnostics, d => d.Code == DiagnosticCodes.AssemblyAlreadyPatched);
        Assert.All(result.Review.Hooks, hook => Assert.Equal(calls ? ReviewStatus.Unchanged : ReviewStatus.NotReviewed, hook.Status));
    }

    [Theory]
    [InlineData("missing", true)]
    [InlineData("missing", false)]
    [InlineData("not an assembly", true)]
    [InlineData("not an assembly", false)]
    [InlineData("cut off", true)]
    [InlineData("locked", true)]
    [InlineData("locked", false)]
    public async Task A_current_file_that_cannot_be_read_beside_an_original_is_not_checked(string state, bool withHook)
    {
        Assert.SkipUnless(state != "locked" || OperatingSystem.IsWindows(), "Only Windows refuses to read a file another program holds.");
        var folder = GameFolder();
        var project = withHook ? ProjectWithEverything(folder) : ProjectOf([], [GoneModifier()], [TakenField()]);
        var current = Path.Combine(folder, CorpusGame.AssemblyFile);
        CorpusGame.SetBuildStamp(folder, 1);
        File.Copy(current, Path.Combine(folder, _original));
        FileStream? held = null;
        switch (state)
        {
            case "missing":
                File.Delete(current);
                break;
            case "not an assembly":
                File.WriteAllText(current, "not an assembly");
                break;
            case "cut off":
                // The header, with its build stamp, is whole.
                File.WriteAllBytes(current, File.ReadAllBytes(current)[..0x200]);
                break;
            default:
                held = new FileStream(current, FileMode.Open, FileAccess.Read, FileShare.None);
                break;
        }

        using (held)
        {
            var result = await CheckAsync(project, folder);

            Assert.Empty(result.Review.StaleOriginals);
            AssertNotReviewed(result, withHook ? 2 : 0, state == "missing" ? DiagnosticCodes.AssemblyMissing : DiagnosticCodes.AssemblyUnreadable);
        }
    }

    [Theory]
    [InlineData(1u)]
    [InlineData(2u)]
    public async Task An_assembly_in_a_subfolder_is_compared_with_the_copy_beside_it(uint currentStamp)
    {
        const string assembly = "sub/Game.dll";
        var folder = GameFolder();
        var project = ProjectOf([Hook(folder, "OnUpdate", CorpusGame.Update, 0) with { AssemblyName = assembly }], [], [], assembly);
        CorpusGame.SetBuildStamp(folder, 1);
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        File.Copy(Path.Combine(folder, CorpusGame.AssemblyFile), Path.Combine(folder, "sub", CorpusGame.AssemblyFile));
        File.Move(Path.Combine(folder, CorpusGame.AssemblyFile), Path.Combine(folder, "sub", _original));
        CorpusGame.WriteUpdatedBuild(folder, assembly);
        CorpusGame.SetBuildStamp(folder, currentStamp, assembly);

        var result = await CheckAsync(project, folder);

        Assert.Equal(currentStamp == 1 ? [] : [assembly], result.Review.StaleOriginals);
        Assert.Equal(currentStamp == 1 ? ReviewStatus.Unchanged : ReviewStatus.NotReviewed, Assert.Single(result.Review.Hooks).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_patched_file_of_another_build_leaves_no_assembly_to_prepare(bool hooksInBoth)
    {
        const string other = "Other.dll";
        var folder = GameFolder();
        var onUpdate = Hook(folder, "OnUpdate", CorpusGame.Update, 0);
        var otherHook = Hook(folder, "OnHeal", CorpusGame.Heal, 1) with { AssemblyName = other };

        // Other.dll looks like a plain update: a new file beside the copy of the old build. Game.dll is patched, and not for this build.
        File.Copy(Path.Combine(folder, CorpusGame.AssemblyFile), Path.Combine(folder, other));
        CorpusGame.SetBuildStamp(folder, 1, other);
        File.Copy(Path.Combine(folder, other), Path.Combine(folder, "Other_Original.dll"));
        CorpusGame.WriteUpdatedBuild(folder, other);
        CorpusGame.SetBuildStamp(folder, 2, other);
        PatchedBesideTheOldOriginal(folder, calls: false);
        var project = new LayerMerger().Merge(new Project("Test", "unused", null,
            [
                new Layer("base", LayerRole.Base, false, null,
                    [
                        new Manifest(CorpusGame.AssemblyFile, [onUpdate], [], []),
                        new Manifest(other, hooksInBoth ? [otherHook] : [], [], []),
                    ]),
            ]));

        var result = await CheckAsync(project, folder);

        Assert.Empty(result.Review.StaleOriginals);
        Assert.All(result.Review.Hooks, hook =>
        {
            Assert.Equal(ReviewStatus.NotReviewed, hook.Status);
            Assert.Contains("verify the game files", hook.Reason, StringComparison.Ordinal);
        });
        var errors = result.Review.Diagnostics.Where(d => d.Severity == Severity.Error).ToList();
        Assert.Equal([CorpusGame.AssemblyFile, other], errors.Select(d => d.Assembly).Order(StringComparer.Ordinal));
        Assert.All(errors, error => Assert.Contains("verify the game files", error.Message, StringComparison.Ordinal));
        Assert.Contains(CorpusGame.AssemblyFile, errors.Single(d => d.Assembly == other).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Names_that_differ_only_in_letter_case_are_one_assembly(bool patched)
    {
        var folder = GameFolder();
        var hook = Hook(folder, "OnUpdate", CorpusGame.Update, 0) with { AssemblyName = "game.dll" };
        var project = new LayerMerger().Merge(new Project("Test", "unused", null,
            [
                new Layer("base", LayerRole.Base, false, null, [new Manifest(CorpusGame.AssemblyFile, [], [GoneModifier()], [])]),
                new Layer("top", LayerRole.Custom, false, null, [new Manifest("game.dll", [hook], [], [TakenField() with { AssemblyName = "game.dll" }])]),
            ]));
        if (patched)
        {
            PatchedBesideTheOldOriginal(folder, calls: true);
        }
        else
        {
            UpdateBesideTheOldOriginal(folder);
        }

        var result = await CheckAsync(project, folder);

        Assert.Equal(patched ? [] : [CorpusGame.AssemblyFile], result.Review.StaleOriginals);
        Assert.Equal(ReviewStatus.NotReviewed, Assert.Single(result.Review.Hooks).Status);
        Assert.Empty(result.OtherItems);
    }

    [Fact]
    public async Task One_file_named_in_two_spellings_does_not_fail_the_check()
    {
        var folder = GameFolder();
        var project = new LayerMerger().Merge(new Project("Test", "unused", null,
            [
                new Layer("base", LayerRole.Base, false, null,
                [
                    new Manifest(CorpusGame.AssemblyFile, [], [GoneModifier()], []),
                    new Manifest("./Game.dll", [], [], [TakenField() with { AssemblyName = "./Game.dll" }]),
                ]),
            ]));
        CorpusGame.SetBuildStamp(folder, 1);
        File.Copy(Path.Combine(folder, CorpusGame.AssemblyFile), Path.Combine(folder, _original));
        CorpusGame.WriteReferencingBuild(folder);
        CorpusGame.SetBuildStamp(folder, 1);

        var result = await CheckAsync(project, folder);

        Assert.Empty(result.Review.StaleOriginals);
        Assert.Equal(2, result.OtherItems.Length);
    }

    [Fact]
    public async Task A_token_that_is_already_cancelled_checks_nothing()
    {
        var folder = GameFolder();
        var request = new UpdateCheckRequest(Project(folder), folder, null);
        var stages = new List<string>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new UpdateCheckService().CheckAsync(request, new SynchronousProgress(value => stages.Add(value.Stage)), new CancellationToken(canceled: true)));

        Assert.Empty(stages);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_cancelled_check_gives_the_game_folder_back(bool whileWaiting)
    {
        var folder = GameFolder();
        var request = new UpdateCheckRequest(Project(folder), folder, null);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);

        // Cancelled at the first report: the wait for the folder, or the review.
        var progress = new SynchronousProgress(_ => cancel.Cancel());
        using (whileWaiting ? await GameFolderLock.EnterAsync(folder, null, Token) : null)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new UpdateCheckService().CheckAsync(request, progress, cancel.Token));
        }

        var next = GameFolderLock.EnterAsync(folder, null, Token);

        Assert.True(next.IsCompletedSuccessfully);
        (await next).Dispose();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_without_a_build_stamp_is_left_to_the_review(bool withHook)
    {
        var folder = GameFolder();
        var project = withHook ? Project(folder) : ProjectOf([], [GoneModifier()], []);
        UpdateBesideTheOldOriginal(folder, currentStamp: 0);

        var result = await new UpdateCheckService().CheckAsync(new UpdateCheckRequest(project, folder, null), null, Token);

        // The review looks only at assemblies with hooks.
        Assert.Equal(withHook ? [CorpusGame.AssemblyFile] : [], result.Review.StaleOriginals);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_assembly_that_cannot_be_read_is_reported_once(bool withHook)
    {
        var folder = GameFolder();
        var project = ProjectOf(withHook ? [CorpusGame.Simple("OnUpdate", CorpusGame.Update)] : [], [GoneModifier()], []);
        File.WriteAllText(Path.Combine(folder, CorpusGame.AssemblyFile), "not an assembly");

        var result = await new UpdateCheckService().CheckAsync(new UpdateCheckRequest(project, folder, null), null, Token);

        Assert.Single(result.Review.Diagnostics, d => d.Code == DiagnosticCodes.AssemblyUnreadable);
    }

    [Fact]
    public async Task Nothing_is_written_to_the_game_folder()
    {
        var folder = GameFolder();
        var project = Project(folder);
        var request = new UpdateCheckRequest(project, folder, CorpusGame.WriteOxideCore(_temp.Combine("oxide")));
        var before = Hashes(folder);

        await new UpdateCheckService().CheckAsync(request, null, Token);

        Assert.Equal(before, Hashes(folder));

        UpdateBesideTheOldOriginal(folder);
        before = Hashes(folder);

        await new UpdateCheckService().CheckAsync(request, null, Token);

        Assert.Equal(before, Hashes(folder));
    }

    [Fact]
    public async Task Waits_until_no_run_has_the_game_folder()
    {
        var folder = GameFolder();
        var request = new UpdateCheckRequest(Project(folder), folder, null);
        var stages = new List<string>();
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var progress = new SynchronousProgress(value =>
        {
            stages.Add(value.Stage);
            reported.TrySetResult();
        });
        Task<UpdateCheckResult> check;

        using (await GameFolderLock.EnterAsync(folder, null, Token))
        {
            check = new UpdateCheckService().CheckAsync(request, progress, Token);
            await reported.Task.WaitAsync(TimeSpan.FromSeconds(10), Token);

            Assert.False(check.IsCompleted);
            Assert.Equal([GameFolderLock.WaitingStage], stages);
        }

        await check;

        Assert.Contains(GameUpdateReview.ReviewStage, stages);
        Assert.Contains(ProjectVerifier.VerifyStage, stages);
    }

    [Fact]
    public async Task A_missing_game_folder_throws_DirectoryNotFoundException()
    {
        var request = new UpdateCheckRequest(CorpusGame.Project(null), _temp.Combine("nowhere"), null);

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => new UpdateCheckService().CheckAsync(request, null, Token));
    }

    private string GameFolder(bool withOxideCore = true)
    {
        var folder = _temp.Combine("game");
        CorpusGame.Write(folder, withOxideCore);

        return folder;
    }

    private static Task<UpdateCheckResult> CheckAsync(ResolvedProject project, string folder) =>
        new UpdateCheckService().CheckAsync(new UpdateCheckRequest(project, folder, null), null, Token);

    // Nothing of the assembly was checked: its hooks say so, its modifiers and fields are left out, and one error says what to do.
    private static void AssertNotReviewed(UpdateCheckResult result, int hooks, string code)
    {
        Assert.Equal(hooks, result.Review.Hooks.Length);
        Assert.All(result.Review.Hooks, hook =>
        {
            Assert.Equal(ReviewStatus.NotReviewed, hook.Status);
            Assert.Contains("verify the game files", hook.Reason, StringComparison.Ordinal);
            Assert.Null(hook.CurrentHash);
        });
        Assert.Empty(result.OtherItems);
        var error = Assert.Single(result.Review.Diagnostics, d => d.Severity == Severity.Error);
        Assert.Equal(code, error.Code);
        Assert.Equal(CorpusGame.AssemblyFile, error.Assembly);
        Assert.Contains("verify the game files", error.Message, StringComparison.Ordinal);
    }

    // A file that is patched already, of another build than the pristine copy beside it: copied over from elsewhere, for example.
    private static void PatchedBesideTheOldOriginal(string folder, bool calls, uint currentStamp = 2)
    {
        CorpusGame.SetBuildStamp(folder, 1);
        File.Copy(Path.Combine(folder, CorpusGame.AssemblyFile), Path.Combine(folder, _original));
        if (calls)
        {
            CorpusGame.WritePatchedBuild(folder);
        }
        else
        {
            CorpusGame.WriteReferencingBuild(folder);
        }

        CorpusGame.SetBuildStamp(folder, currentStamp);
    }

    private static ResolvedProject ProjectWithEverything(string folder) =>
        ProjectOf([Hook(folder, "OnUpdate", CorpusGame.Update, 0), Hook(folder, "OnHeal", CorpusGame.Heal, 1)], [GoneModifier()], [TakenField()]);

    // What a game update leaves behind after the game was patched: the new vanilla file beside the pristine copy of the old build.
    private static void UpdateBesideTheOldOriginal(string folder, uint currentStamp = 2)
    {
        CorpusGame.SetBuildStamp(folder, 1);
        File.Copy(Path.Combine(folder, CorpusGame.AssemblyFile), Path.Combine(folder, _original));
        CorpusGame.WriteUpdatedBuild(folder);
        CorpusGame.SetBuildStamp(folder, currentStamp);
    }

    private static ResolvedProject ProjectOf(ImmutableArray<HookDefinition> hooks, ImmutableArray<ModifierDefinition> modifiers, ImmutableArray<NewField> fields,
        string assembly = CorpusGame.AssemblyFile) =>
        new LayerMerger().Merge(new Project("Test", "unused", null,
            [new Layer("base", LayerRole.Base, false, null, [new Manifest(assembly, hooks, modifiers, fields)])]));

    // A modifier for a method the game does not have.
    private static ModifierDefinition GoneModifier() =>
        new("Game.Player::Jump", CorpusGame.AssemblyFile, CorpusGame.TypeName, ModifierType.Method, [Exposure.Public],
            new ModifierSignature([Exposure.Public], "Jump", "System.Void", []), "hash", false, null);

    // A new field whose name the type already has.
    private static NewField TakenField() => new("Health", CorpusGame.AssemblyFile, CorpusGame.TypeName, "System.Runtime|System.Int32", false, null);

    // A Modify hook that leaves the patched file without any call into Oxide.
    private static ModifyHook Nop(string folder) =>
        new(HookId.From(CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Update, "Nop"), "Nop", "Nop", null, null, CorpusGame.AssemblyFile, CorpusGame.TypeName,
            CorpusGame.Update, WithMethod(folder, CorpusGame.Update, MethodHasher.Hash), false, null, null, 0, null)
        {
            InjectionIndex = 0,
            Instructions = [new InstructionData("nop", OpType.None, null, false)],
        };

    private static ResolvedProject Project(string folder) =>
        CorpusGame.Project(null, Hook(folder, "OnUpdate", CorpusGame.Update, 0), Hook(folder, "OnHeal", CorpusGame.Heal, 1));

    // A hook made for the build the folder has now.
    private static SimpleHook Hook(string folder, string name, MethodSignature signature, int index) =>
        CorpusGame.Simple(name, signature, index) with { MsilHash = WithMethod(folder, signature, MethodHasher.Hash) };

    private static int InstructionCount(string folder, MethodSignature signature) => WithMethod(folder, signature, static method => method.Body.Instructions.Count);

    private static T WithMethod<T>(string folder, MethodSignature signature, Func<MethodDefinition, T> read)
    {
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(File.ReadAllBytes(Path.Combine(folder, CorpusGame.AssemblyFile))));

        return read(assembly.MainModule.GetType(CorpusGame.TypeName).Methods.Single(method => method.Name == signature.Name));
    }

    private static IEnumerable<HookId> HookIds(ResolvedProject project) => project.Manifests.SelectMany(manifest => manifest.Hooks).Select(resolved => resolved.Hook.Id);

    private static ImmutableArray<string> Hashes(string folder) =>
    [
        .. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(file => $"{file}|{Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))}"),
    ];

    private sealed class SynchronousProgress(Action<PatchProgress> handler) : IProgress<PatchProgress>
    {
        public void Report(PatchProgress value) => handler(value);
    }
}
