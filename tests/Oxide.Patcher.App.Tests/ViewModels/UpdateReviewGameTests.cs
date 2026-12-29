using Mono.Cecil;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Review;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Verification.Models;
using Oxide.Patcher.Verification.Review;
using Xunit;

namespace Oxide.Patcher.App.ViewModels;

/// <summary>
/// The review with the real check, on a small game that is updated on disk.
/// </summary>
public sealed class UpdateReviewGameTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly FakeDialogService _dialogs = new();
    private ProjectSession _session = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private string Game => _temp.Combine("game");

    public void Dispose() => _temp.Dispose();

    // Two hooks on Heal that count the body as it is when they are applied: "First" goes in at the start, so "Second" counts the instructions First adds.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_hook_accepted_before_an_earlier_one_joins_its_method_is_reviewed_again(bool contextsSaved)
    {
        CorpusGame.Write(Game);
        var hash = HashOf("Heal");
        var first = CorpusGame.Simple("First", CorpusGame.Heal) with { MsilHash = hash, IndexBase = IndexBase.Modified };
        var second = CorpusGame.Simple("Second", CorpusGame.Heal, _secondIndex) with { MsilHash = hash, IndexBase = IndexBase.Modified, Order = 1 };
        using var vm = await CreateAsync(first, second);
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.Empty(vm.Rows);
        if (contextsSaved)
        {
            await _session.SaveAsync(Token);
        }

        CorpusGame.WriteRenamedBuild(Game);
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.All(vm.Rows, static row => Assert.Equal(ReviewStatus.MethodMissing, row.Status));

        // The later hook is moved and accepted first: its method holds no other hook yet.
        await RetargetAsync(vm, second.Id);
        await AcceptAsync(vm, second.Id);
        Assert.False(Current(second.Id).Flagged);

        // The earlier hook joins it, ahead of it.
        await RetargetAsync(vm, first.Id);

        Assert.True(Current(second.Id).Flagged);
        Assert.StartsWith("Game update: ", Current(second.Id).FlagReason, StringComparison.Ordinal);
        var waiting = Row(vm, second.Id);
        Assert.NotEqual(ReviewStatus.Unchanged, waiting.Status);
        vm.SelectedRow = waiting;
        Assert.False(vm.AcceptCommand.CanExecute(null));

        await AcceptAsync(vm, first.Id);
        await AcceptAsync(vm, second.Id);

        // The same body under another name: the hook belongs where it was, behind what the earlier one adds.
        Assert.Equal(_secondIndex, ((SimpleHook)Current(second.Id)).InjectionIndex);
        Assert.False(Current(second.Id).Flagged);
        Assert.Empty(vm.Rows);
    }

    // Without an _Original copy, the only place the old body is known from is the context of each hook, which a project that was not saved since its check only holds.
    [Fact]
    public async Task The_contexts_of_a_check_find_the_hooks_after_an_update_without_being_saved()
    {
        CorpusGame.Write(Game);
        var hook = CorpusGame.Simple("Second", CorpusGame.Heal, 6) with { MsilHash = HashOf("Heal"), IndexBase = IndexBase.Modified };
        using var vm = await CreateAsync(hook);
        await vm.CheckCommand.ExecuteAsync(null);
        Assert.False(_session.IsDirty);

        CorpusGame.WriteUpdatedBuild(Game);
        await vm.CheckCommand.ExecuteAsync(null);

        var row = Row(vm, hook.Id);
        Assert.NotEqual(ReviewStatus.NoFingerprint, row.Status);
        Assert.NotEmpty(row.Proposals);
    }

    [Fact]
    public async Task An_index_outside_the_new_body_cannot_be_kept()
    {
        CorpusGame.Write(Game);
        var hook = CorpusGame.Simple("Second", CorpusGame.Heal, 8) with { MsilHash = HashOf("Heal"), IndexBase = IndexBase.Modified };
        using var vm = await CreateAsync(hook);
        await vm.CheckCommand.ExecuteAsync(null);
        CorpusGame.WriteShortenedBuild(Game);
        await vm.CheckCommand.ExecuteAsync(null);
        vm.SelectedRow = Row(vm, hook.Id);

        await vm.KeepPositionCommand.ExecuteAsync(null);

        Assert.StartsWith("Second cannot be applied at index 8, so nothing was changed. ", vm.Message, StringComparison.Ordinal);
        Assert.True(Current(hook.Id).Flagged);
        Assert.Equal(hook.MsilHash, Current(hook.Id).MsilHash);
    }

    // The instruction of Heal that loads the field to return, counted after the three instructions a hook without arguments adds.
    private const int _secondIndex = 9;

    private async Task<UpdateReviewViewModel> CreateAsync(params HookDefinition[] hooks)
    {
        var project = new Project("Test", Game, null,
            [new Layer("base", LayerRole.Base, false, null, [new Manifest(CorpusGame.AssemblyFile, [.. hooks], [], [])])]);
        _session = await EditorCorpus.OpenAsync(_temp, project, ct: Token);

        return new UpdateReviewViewModel(_session, new UpdateCheckService(), new FakeOriginalsRefresher(), new FakeReviewCodeService(), new FakeMethodPreviewService(),
            new FakeGameAssemblyService(), new FakeGameCodeService(), _dialogs, Apply, static _ => { }, static handler => new Progress<PatchProgress>(handler));
    }

    private bool Apply(string description, Func<Project, Project> edit)
    {
        var next = edit(_session.Project);
        if (ReferenceEquals(next, _session.Project) || next.Equals(_session.Project))
        {
            return false;
        }

        _session.Apply(description, _ => next);

        return true;
    }

    private string HashOf(string method)
    {
        using var module = ModuleDefinition.ReadModule(Path.Combine(Game, CorpusGame.AssemblyFile), new ReaderParameters { InMemory = true });

        return MethodHasher.Hash(module.GetType(CorpusGame.TypeName).Methods.Single(each => each.Name == method));
    }

    private HookDefinition Current(HookId id) => HookEdits.Find(_session.Project, id)!.Value.Hook;

    private static UpdateReviewRowViewModel Row(UpdateReviewViewModel vm, HookId id) => Assert.Single(vm.Rows, row => row.Id == id);

    private static async Task RetargetAsync(UpdateReviewViewModel vm, HookId id)
    {
        var row = Row(vm, id);
        vm.SelectedRow = row;
        row.SelectedCandidate = row.Candidates[0];
        Assert.True(vm.RetargetCommand.CanExecute(null));
        await vm.RetargetCommand.ExecuteAsync(null);
    }

    private static async Task AcceptAsync(UpdateReviewViewModel vm, HookId id)
    {
        vm.SelectedRow = Row(vm, id);
        Assert.True(vm.AcceptCommand.CanExecute(null), $"'{vm.SelectedRow.Name}' cannot be accepted: {vm.SelectedRow.Status}, {vm.SelectedRow.Reason}");
        await vm.AcceptCommand.ExecuteAsync(null);
    }
}
