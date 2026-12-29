using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Decompile.Browsing;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.App.Services;

public sealed class GameCodeServiceTests : IDisposable
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

    private readonly TempDirectory _temp = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static MethodKey Update => new(CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Update);

    public void Dispose() => _temp.Dispose();

    private string GameFolder(string name = "game")
    {
        var folder = _temp.Combine(name);
        CorpusGame.Write(folder);

        return folder;
    }

    /// <summary>
    /// Replaces <c>Game.dll</c> with a build whose <c>Update</c> adds <paramref name="step"/> and whose player has a field of its own.
    /// </summary>
    private static void WriteBuild(string folder, int step, string field, string file = CorpusGame.AssemblyFile)
    {
        var source = $$"""
            namespace Game
            {
                public class Player
                {
                    public int Health;
                    public int {{field}};
                    public void Update() { Health += {{step}}; }
                }
            }
            """;
        File.WriteAllBytes(Path.Combine(folder, file), CorpusCompiler.Compile(source, "Game", FakeOxideCore.Build()));
    }

    private static async Task<string> CodeOfAsync(GameCodeService service, string folder)
    {
        var result = await service.DecompileAsync(folder, Update, Token);
        Assert.Equal(DecompileOutcome.Ok, result.Outcome);

        return result.Method!.Text;
    }

    private static async Task<IEnumerable<string>> MembersOfAsync(IAssemblyBrowser browser) =>
        (await browser.MembersAsync(CorpusGame.AssemblyFile, CorpusGame.TypeName, includeCompilerGenerated: false, Token)).Select(member => member.Name);

    [Fact]
    public async Task Invalidate_tells_the_listeners_the_full_path_of_the_folder_after_forgetting_it()
    {
        var folder = GameFolder();
        using var service = new GameCodeService();
        _ = await CodeOfAsync(service, folder);
        WriteBuild(folder, 5, "Armor");
        var told = new List<string>();
        Task<DecompileResult>? readByListener = null;
        service.Invalidated += (sender, path) =>
        {
            Assert.Same(service, sender);
            told.Add(path);
            readByListener ??= service.DecompileAsync(path, Update, Token).AsTask();
        };

        service.Invalidate(folder + Path.DirectorySeparatorChar);

        Assert.Equal([folder], told);
        Assert.Contains("Health += 5", (await readByListener!).Method!.Text, StringComparison.Ordinal);

        // A folder nothing was read from yet is announced too (a listener may be about to read it); a blank path is not a folder.
        var other = _temp.Combine("never-read");
        service.Invalidate(other);
        service.Invalidate("  ");

        Assert.Equal([folder, other], told);
    }

    [Theory]
    [InlineData("decompile")]
    [InlineData("browse")]
    [InlineData("search")]
    public async Task Says_when_a_file_it_read_is_not_the_file_on_disk_any_more(string how)
    {
        var folder = GameFolder();
        var game = Path.Combine(folder, CorpusGame.AssemblyFile);
        using var service = new GameCodeService();
        async Task ReadAsync()
        {
            switch (how)
            {
                case "decompile":
                    _ = await CodeOfAsync(service, folder);
                    break;
                case "browse":
                    _ = await MembersOfAsync(service.BrowserFor(folder)!);
                    break;
                default:
                    Assert.NotEmpty(await service.BrowserFor(folder)!.SearchAsync("Update", 10, Token));
                    break;
            }
        }

        Assert.False(await service.HasChangedAsync(folder, Token));
        await ReadAsync();
        Assert.False(await service.HasChangedAsync(folder + Path.DirectorySeparatorChar, Token));

        using (new FileStream(game, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.False(await service.HasChangedAsync(folder, Token));
        }

        WriteBuild(folder, 5, "Armor");
        File.SetLastWriteTimeUtc(game, File.GetLastWriteTimeUtc(game).AddMinutes(1));
        Assert.True(await service.HasChangedAsync(folder, Token));

        // Forgetting the folder forgets what was seen of its files.
        service.Invalidate(folder);
        Assert.False(await service.HasChangedAsync(folder, Token));
        await ReadAsync();
        File.Copy(game, Path.Combine(folder, "Game_Original.dll"));
        Assert.True(await service.HasChangedAsync(folder, Token));
        service.Invalidate(folder);
        await ReadAsync();
        File.Delete(Path.Combine(folder, "Game_Original.dll"));
        Assert.True(await service.HasChangedAsync(folder, Token));
    }

    [Fact]
    public async Task Decompiles_through_a_session_per_folder_and_reuses_it()
    {
        var folder = GameFolder();
        var before = _temp.Snapshot();
        using var service = new GameCodeService();

        var first = await service.DecompileAsync(folder, Update, Token);
        var again = await service.DecompileAsync(folder + Path.DirectorySeparatorChar, Update, Token);
        var browser = service.BrowserFor(folder);

        Assert.Equal(DecompileOutcome.Ok, first.Outcome);
        Assert.Contains("Health++", first.Method!.Text, StringComparison.Ordinal);
        Assert.Same(first.Method, again.Method);
        Assert.Equal(1, service.SessionOf(folder)!.DecompileCount);
        Assert.NotNull(browser);
        Assert.Same(browser, service.BrowserFor(folder + Path.DirectorySeparatorChar));
        Assert.Contains(CorpusGame.AssemblyFile, browser.Assemblies());
        Assert.Equal(1, service.CachedFolderCount);
        Assert.Equal(before, _temp.Snapshot());
    }

    [Fact]
    public async Task Reads_the_original_copy_of_an_assembly_when_there_is_one()
    {
        var folder = GameFolder();
        WriteBuild(folder, 7, "Pristine", "Game_Original.dll");
        using var service = new GameCodeService();

        Assert.Contains("Health += 7", await CodeOfAsync(service, folder), StringComparison.Ordinal);
        Assert.Contains("Pristine", await MembersOfAsync(service.BrowserFor(folder)!));
    }

    [Fact]
    public async Task A_blank_or_missing_folder_gives_AssemblyNotFound_and_a_null_browser()
    {
        using var service = new GameCodeService();

        foreach (var folder in new[] { string.Empty, "   ", _temp.Combine("nowhere"), "bad\0folder" })
        {
            var result = await service.DecompileAsync(folder, Update, Token);

            Assert.Equal(DecompileOutcome.AssemblyNotFound, result.Outcome);
            Assert.False(string.IsNullOrWhiteSpace(result.Message));
            Assert.Null(result.Method);
            Assert.Null(service.BrowserFor(folder));
        }

        Assert.Equal(0, service.CachedFolderCount);
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await service.DecompileAsync(null!, Update, Token));
        Assert.Throws<ArgumentNullException>(() => service.BrowserFor(null!));

        // A folder that was missing is not remembered: once the game is there it is read.
        var later = GameFolder("nowhere");
        Assert.Equal(DecompileOutcome.Ok, (await service.DecompileAsync(later, Update, Token)).Outcome);
        Assert.NotNull(service.BrowserFor(later));
    }

    [Fact]
    public async Task A_folder_that_is_gone_gives_AssemblyNotFound_even_when_it_was_read_before()
    {
        var folder = GameFolder();
        using var service = new GameCodeService();
        await CodeOfAsync(service, folder);

        Directory.Delete(folder, recursive: true);

        Assert.Equal(DecompileOutcome.AssemblyNotFound, (await service.DecompileAsync(folder, Update, Token)).Outcome);
        Assert.Null(service.BrowserFor(folder));
    }

    [Theory]
    [InlineData(@"\\no-such-host.invalid\share\Managed")]
    [InlineData("//no-such-host.invalid/share/Managed")]
    public void A_network_folder_gets_a_browser_without_being_probed(string folder)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Network paths are Windows paths.");
        using var service = new GameCodeService();

        // Nothing is asked of the host: the call would take many seconds if it were.
        Assert.NotNull(service.BrowserFor(folder));
        Assert.Equal(1, service.CachedFolderCount);
    }

    [Fact]
    public async Task Invalidate_drops_the_session_and_the_browser_so_the_next_call_reads_again()
    {
        var folder = GameFolder();
        using var service = new GameCodeService();
        var browser = service.BrowserFor(folder)!;
        Assert.DoesNotContain("Armor", await MembersOfAsync(browser));
        var first = await CodeOfAsync(service, folder);

        WriteBuild(folder, 5, "Armor");

        // Until it is told, the service shows what it read.
        Assert.Equal(first, await CodeOfAsync(service, folder));
        Assert.DoesNotContain("Armor", await MembersOfAsync(browser));

        // The spelling of the folder does not matter; a folder never asked for and a blank one are ignored.
        service.Invalidate(folder + Path.DirectorySeparatorChar);
        service.Invalidate(_temp.Combine("never-opened"));
        service.Invalidate(string.Empty);

        Assert.Contains("Health += 5", await CodeOfAsync(service, folder), StringComparison.Ordinal);
        Assert.Contains("Armor", await MembersOfAsync(service.BrowserFor(folder)!));

        // A browser a view still holds does not go on showing the old files.
        Assert.Contains("Armor", await MembersOfAsync(browser));
        Assert.Equal(1, service.CachedFolderCount);
        Assert.Throws<ArgumentNullException>(() => service.Invalidate(null!));
    }

    [Fact]
    public async Task A_decompile_in_flight_when_the_folder_is_invalidated_is_not_served_again()
    {
        var folder = GameFolder();
        using var service = new GameCodeService();
        service.BrowserFor(folder);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.SessionOf(folder)!.BeforeDecompileAsync = async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        var inFlight = CodeOfAsync(service, folder);
        await entered.Task.WaitAsync(_timeout, Token);
        service.SessionOf(folder)!.BeforeDecompileAsync = null;

        WriteBuild(folder, 5, "Armor");
        service.Invalidate(folder);
        var fresh = await CodeOfAsync(service, folder).WaitAsync(_timeout, Token);
        release.SetResult();

        Assert.Contains("Health++", await inFlight.WaitAsync(_timeout, Token), StringComparison.Ordinal);
        Assert.Contains("Health += 5", fresh, StringComparison.Ordinal);
        Assert.Equal(fresh, await CodeOfAsync(service, folder));
    }

    [Fact]
    public async Task Honours_a_cancelled_token()
    {
        var folder = GameFolder();
        using var service = new GameCodeService();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await service.DecompileAsync(folder, Update, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await service.DecompileAsync(string.Empty, Update, cancelled.Token));
    }

    [Fact]
    public async Task Disposing_the_service_disposes_the_sessions()
    {
        var folder = GameFolder();
        var service = new GameCodeService();
        await CodeOfAsync(service, folder);
        var session = service.SessionOf(folder)!;
        var browser = service.BrowserFor(folder)!;

        service.Dispose();
        service.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await session.DecompileAsync(Update, Token));
        Assert.Throws<ObjectDisposedException>(() => browser.Assemblies());
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await service.DecompileAsync(folder, Update, Token));
        Assert.Throws<ObjectDisposedException>(() => service.BrowserFor(folder));
        service.Invalidate(folder);
    }

    [Fact]
    public async Task Concurrent_calls_for_two_folders_do_not_share_state()
    {
        var one = GameFolder("one");
        var two = GameFolder("two");
        WriteBuild(two, 5, "Armor");
        using var service = new GameCodeService();
        service.BrowserFor(one);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.SessionOf(one)!.BeforeDecompileAsync = async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
        };

        // The first folder's decompile is held inside its session: the second folder, same assembly and method names, is not held up by it.
        var first = CodeOfAsync(service, one);
        await entered.Task.WaitAsync(_timeout, Token);
        var second = await CodeOfAsync(service, two).WaitAsync(_timeout, Token);
        release.SetResult();

        Assert.Contains("Health++", await first.WaitAsync(_timeout, Token), StringComparison.Ordinal);
        Assert.Contains("Health += 5", second, StringComparison.Ordinal);
        Assert.NotSame(service.SessionOf(one), service.SessionOf(two));
        Assert.NotSame(service.BrowserFor(one), service.BrowserFor(two));
        Assert.DoesNotContain("Armor", await MembersOfAsync(service.BrowserFor(one)!));
        Assert.Contains("Armor", await MembersOfAsync(service.BrowserFor(two)!));
        Assert.Equal(2, service.CachedFolderCount);
    }

    [Fact]
    public async Task Every_place_that_invalidates_the_game_assembly_service_also_invalidates_the_code_service()
    {
        var game = _temp.Combine("game");
        Directory.CreateDirectory(game);
        File.WriteAllBytes(Path.Combine(game, "Oxide.Core.dll"), [0]);
        var assemblies = new FakeGameAssemblyService();
        var code = new FakeGameCodeService();
        var runner = new FakePatchRunner { Result = Wrote(game, "Assembly-CSharp.dll") };
        var session = await EditorCorpus.OpenAsync(_temp, EditorCorpus.Project() with { TargetDirectory = game, OxideCorePath = null }, ct: Token);
        using var editor = new EditorViewModel(session, new FakeDialogService(), new FakeFilePickerService(), new FakeWindowService(), assemblies, runner, code: code);

        // A patch run that wrote into the game folder.
        await editor.PatchRun.RunCommand.ExecuteAsync(null);

        Assert.Equal([game], assemblies.Invalidations);
        Assert.Equal([game], code.Invalidations);

        // The reload of the original-IL viewer of a Simple and of a Modify hook.
        foreach (var name in new[] { "OnPlayerHurt", "OnPlayerInit" })
        {
            editor.OpenHookCommand.Execute(editor.HookList.Items.Single(item => item.Name == name).Id);
            var viewer = Assert.IsAssignableFrom<HookEditorViewModel>(editor.SelectedTab!.Content).OriginalIl!;
            await viewer.ReloadCommand.ExecuteAsync(null);
        }

        Assert.Equal([game, game, game], assemblies.Invalidations);
        Assert.Equal([game, game, game], code.Invalidations);
    }

    private static PatchRunResult Wrote(string folder, params string[] files) =>
        new(new PatchReport([], []) { WrittenFiles = [.. files] }, TimeSpan.FromSeconds(1), PatchWriteMode.InPlace, folder);
}
