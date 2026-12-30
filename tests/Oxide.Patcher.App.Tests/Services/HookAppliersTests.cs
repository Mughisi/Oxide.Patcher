using Mono.Cecil;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Verification.Models;
using Oxide.Patcher.Verification.Review;
using Xunit;

namespace Oxide.Patcher.App.Services;

public sealed class HookAppliersTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task The_preview_and_the_update_check_know_csharp_hooks()
    {
        var folder = _temp.Combine("game");
        CorpusGame.Write(folder);
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(await File.ReadAllBytesAsync(Path.Combine(folder, CorpusGame.AssemblyFile), Token)));
        var heal = assembly.MainModule.GetType(CorpusGame.TypeName).Methods.Single(method => method.Name == CorpusGame.Heal.Name);
        var hash = MethodHasher.Hash(heal);
        var first = EditorCorpus.CSharp("OnHeal", CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal, "Interface.CallHook(\"OnHeal\", this, amount);") with { MsilHash = hash };

        // Only the code of the first hook makes the method this long.
        var second = CorpusGame.Simple("OnLate", CorpusGame.Heal, heal.Body.Instructions.Count) with { Order = 1, MsilHash = hash };
        var project = new Project("CSharp", folder, null, [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [first, second], [], [])])]);
        var session = await EditorCorpus.OpenAsync(_temp, project, "project", Token);
        using var code = new GameCodeService();
        using var previews = new MethodPreviewService(code);

        var previewed = await previews.PreviewAsync(session, folder, new MethodKey(CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal), null, Token);

        Assert.All(previewed.Preview!.Earlier, hook => Assert.True(hook.Outcome == HookOutcome.Applied, hook.Reason));
        Assert.Contains("CallHook(\"OnHeal\"", previewed.Code!.Text, StringComparison.Ordinal);

        var check = await new UpdateCheckService().CheckAsync(new UpdateCheckRequest(new LayerMerger().Merge(project), folder, null), null, Token);

        Assert.Equal([ReviewStatus.Unchanged, ReviewStatus.Unchanged], check.Review.Hooks.Select(hook => hook.Status));
        Assert.Equal([first.Id, second.Id], check.Stamps.Select(stamp => stamp.Id));
    }

    [Fact]
    public async Task Code_that_replaces_a_changed_method_is_only_accepted_by_a_person_and_then_quiet()
    {
        var folder = _temp.Combine("game");
        CorpusGame.Write(folder);
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(await File.ReadAllBytesAsync(Path.Combine(folder, CorpusGame.AssemblyFile), Token)));
        var hash = MethodHasher.Hash(assembly.MainModule.GetType(CorpusGame.TypeName).Methods.Single(method => method.Name == CorpusGame.Heal.Name));
        var hook = EditorCorpus.CSharp("OnHeal", CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal, "return 5;") with { Mode = CSharpHookMode.ReplaceBody, MsilHash = hash };
        var project = new Project("CSharp", folder, null, [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [hook], [], [])])]);
        project = Recorded(project, await CheckAsync());
        CorpusGame.WriteUpdatedBuild(folder);

        var changed = (await CheckAsync()).Review;

        Assert.Same(project, UpdateDecisions.AcceptConfident(project, changed));
        var review = Assert.Single(changed.Hooks);
        Assert.Equal(ReviewStatus.LowConfidence, review.Status);

        project = UpdateDecisions.Accept(UpdateDecisions.FlagUnresolved(project, changed), changed, review, review.StoredIndex!.Value);
        var accepted = await CheckAsync();
        project = Recorded(project, accepted);

        Assert.Equal(ReviewStatus.Unchanged, Assert.Single(accepted.Review.Hooks).Status);
        Assert.Equal(ReviewStatus.Unchanged, Assert.Single((await CheckAsync()).Review.Hooks).Status);
        Assert.False(HookEdits.Find(project, hook.Id)!.Value.Hook.Flagged);

        Task<UpdateCheckResult> CheckAsync() => new UpdateCheckService().CheckAsync(new UpdateCheckRequest(new LayerMerger().Merge(project), folder, null), null, Token);
    }

    [Fact]
    public async Task Code_that_reads_a_local_of_a_changed_method_is_only_accepted_by_a_person_and_then_quiet()
    {
        var signature = new MethodSignature(MethodExposure.Public, "System.Void", "Check", ["System.Int32"]);
        var folder = _temp.Combine("game");
        CorpusGame.Write(folder);
        WriteGame(string.Empty);
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(await File.ReadAllBytesAsync(Path.Combine(folder, CorpusGame.AssemblyFile), Token)));
        var method = assembly.MainModule.GetType(CorpusGame.TypeName).Methods.Single(each => each.Name == signature.Name);
        var hook = EditorCorpus.CSharp("OnCheck", CorpusGame.AssemblyFile, CorpusGame.TypeName, signature, "Interface.CallHook(\"OnCheck\", alive);") with
        {
            MsilHash = MethodHasher.Hash(method),
            InjectionIndex = method.Body.Instructions.IndexOf(method.Body.Instructions.First(instruction => instruction.Operand is MethodReference { Name: "Heal" })) - 2,
            Locals = [new SnippetLocal("alive", 0, "System.Boolean")],
        };
        var project = new Project("CSharp", folder, null, [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [hook], [], [])])]);
        project = Recorded(project, await CheckAsync());

        // The hook's local 0 is now another variable of the same type.
        WriteGame("bool crouched = amount > 5; ");

        var check = await CheckAsync();
        AssertUndecided(check);
        Assert.Same(project, UpdateDecisions.AcceptConfident(project, check.Review));

        // Saving an undecided project does not take the new method for the one the code was written for.
        project = (await EditorCorpus.OpenAsync(_temp, Recorded(UpdateDecisions.FlagUnresolved(project, check.Review), check), "project", Token)).Project;
        Assert.Equal(hook.MsilHash, HookEdits.Find(project, hook.Id)!.Value.Hook.MsilHash);
        check = await CheckAsync();
        AssertUndecided(check);
        Assert.Same(project, UpdateDecisions.AcceptConfident(project, check.Review));

        var review = check.Review.Hooks[0];
        project = UpdateDecisions.Accept(project, check.Review, review, review.Proposals[0].InjectionIndex);
        check = await CheckAsync();
        Assert.Equal(ReviewStatus.Unchanged, Assert.Single(check.Review.Hooks).Status);
        project = Recorded(project, check);
        Assert.Equal(ReviewStatus.Unchanged, Assert.Single((await CheckAsync()).Review.Hooks).Status);

        void WriteGame(string added) => File.WriteAllBytes(Path.Combine(folder, CorpusGame.AssemblyFile), CorpusCompiler.Compile($$"""
            namespace Game
            {
                public class Player
                {
                    public int Health;
                    public void Update() { Health++; }
                    public int Heal(int amount) { Health += amount; return Health; }
                    public void Check(int amount) { {{added}}bool alive = amount > 0; Update(); Heal(amount); Update(); if (alive) { Update(); } }
                }
            }
            """, "Game"));

        Task<UpdateCheckResult> CheckAsync() => new UpdateCheckService().CheckAsync(new UpdateCheckRequest(new LayerMerger().Merge(project), folder, null), null, Token);

        static void AssertUndecided(UpdateCheckResult check)
        {
            var review = Assert.Single(check.Review.Hooks);
            Assert.Equal(ReviewStatus.LowConfidence, review.Status);
            Assert.Contains("alive (local 0)", review.Reason, StringComparison.Ordinal);
            Assert.NotEmpty(review.Proposals);
        }
    }

    private static Project Recorded(Project project, UpdateCheckResult check)
    {
        var contexts = new HookContexts();
        contexts.Record(project, check.Stamps);

        return contexts.Apply(project);
    }
}
