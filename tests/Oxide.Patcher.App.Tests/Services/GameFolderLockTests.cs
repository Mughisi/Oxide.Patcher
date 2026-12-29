using Oxide.Patcher.App.Support;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// The lock every run takes on its game folder.
/// </summary>
public sealed class GameFolderLockTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task The_second_run_on_a_folder_waits_says_so_and_goes_on_when_the_first_is_done()
    {
        var folder = _temp.Combine("game");
        var stages = new List<string>();
        var progress = new Stages(stages);

        var first = await GameFolderLock.EnterAsync(folder, progress, Token);
        Assert.Empty(stages);
        var second = GameFolderLock.EnterAsync(folder, progress, Token);
        Assert.False(second.IsCompleted);
        Assert.Equal([GameFolderLock.WaitingStage], stages);

        first.Dispose();
        first.Dispose(); // Giving it back twice must not let two runs in.
        var turn = await second.WaitAsync(Token);
        Assert.Equal([GameFolderLock.WaitingStage, GameFolderLock.StartingStage], stages);
        var third = GameFolderLock.EnterAsync(folder, null, Token);
        Assert.False(third.IsCompleted);
        turn.Dispose();
        (await third.WaitAsync(Token)).Dispose();
    }

    [Fact]
    public async Task Spellings_of_one_folder_share_the_lock_and_other_folders_do_not_wait()
    {
        var folder = _temp.Combine("game");
        using var held = await GameFolderLock.EnterAsync(folder, null, Token);

        var spellings = new List<string> { folder + Path.DirectorySeparatorChar, Path.Combine(folder, "sub", "..") };
        if (OperatingSystem.IsWindows())
        {
            spellings.Add(folder.ToUpperInvariant());
            spellings.Add(folder.Replace('\\', '/'));
        }

        foreach (var spelling in spellings)
        {
            Assert.True(GameFolderLock.IsSameFolder(folder, spelling), spelling);
            using var stop = new CancellationTokenSource();
            var waiting = GameFolderLock.EnterAsync(spelling, null, stop.Token);
            Assert.False(waiting.IsCompleted, spelling);
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        }

        Assert.False(GameFolderLock.IsSameFolder(folder, _temp.Combine("game2")));
        (await GameFolderLock.EnterAsync(_temp.Combine("game2"), null, Token)).Dispose();
    }

    [Fact]
    public async Task A_cancelled_wait_takes_nothing()
    {
        var folder = _temp.Combine("game");
        var held = await GameFolderLock.EnterAsync(folder, null, Token);
        using var stop = new CancellationTokenSource();
        var waiting = GameFolderLock.EnterAsync(folder, null, stop.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        held.Dispose();

        (await GameFolderLock.EnterAsync(folder, null, Token).WaitAsync(TimeSpan.FromSeconds(10), Token)).Dispose();
    }

    private sealed class Stages(List<string> stages) : IProgress<PatchProgress>
    {
        public void Report(PatchProgress value) => stages.Add(value.Stage);
    }
}
