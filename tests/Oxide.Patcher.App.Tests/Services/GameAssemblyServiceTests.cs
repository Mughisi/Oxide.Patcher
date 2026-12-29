using Oxide.Patcher.App.Support;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Services;

public sealed class GameAssemblyServiceTests : IDisposable
{
    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private string GameFolder()
    {
        var folder = _temp.Combine("game");
        CorpusGame.Write(folder);

        return folder;
    }

    [Fact]
    public async Task Finds_a_corpus_hook_method_and_caches_the_loader()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = GameFolder();
        using var service = new GameAssemblyService();

        var update = await service.FindMethodAsync(folder, CorpusGame.Simple("OnUpdate", CorpusGame.Update), ct);
        var heal = await service.FindMethodAsync(folder, CorpusGame.Simple("OnHeal", CorpusGame.Heal), ct);
        var updateAgain = await service.FindMethodAsync(folder, CorpusGame.Simple("OnUpdate2", CorpusGame.Update), ct);

        Assert.NotNull(update);
        Assert.Equal("Update", update.Name);
        Assert.Equal("Game.Player", update.DeclaringType.FullName);
        Assert.NotNull(heal);
        Assert.Equal("Heal", heal.Name);
        Assert.True(heal.HasBody);

        // One loader per folder: the same assembly (the same method instance) comes back for the same method, however the folder is spelled.
        Assert.Same(update, updateAgain);
        Assert.Same(update, await service.FindMethodAsync(folder + System.IO.Path.DirectorySeparatorChar, CorpusGame.Simple("OnUpdate", CorpusGame.Update), ct));
        Assert.Same(update.Module, heal.Module);
        Assert.Equal(1, service.CachedFolderCount);
    }

    [Fact]
    public async Task Returns_null_for_a_missing_folder_or_method()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = GameFolder();
        using var service = new GameAssemblyService();
        var update = CorpusGame.Simple("OnUpdate", CorpusGame.Update);

        // No folder, an empty folder, a blank path, an assembly the folder does not have, a type and a method the assembly does not have, an
        // exposure that does not match, and a file that is not an assembly: all null, none throws.
        Assert.Null(await service.FindMethodAsync(_temp.Combine("nowhere"), update, ct));
        Directory.CreateDirectory(_temp.Combine("empty"));
        Assert.Null(await service.FindMethodAsync(_temp.Combine("empty"), update, ct));
        Assert.Null(await service.FindMethodAsync("", update, ct));
        Assert.Null(await service.FindMethodAsync(folder, update with { AssemblyName = "Other.dll" }, ct));
        Assert.Null(await service.FindMethodAsync(folder, update with { TypeName = "Game.Nothing" }, ct));
        Assert.Null(await service.FindMethodAsync(folder, update with { Signature = CorpusGame.Update with { Name = "Missing" } }, ct));
        Assert.Null(await service.FindMethodAsync(folder, update with { Signature = CorpusGame.Update with { Exposure = MethodExposure.Private } }, ct));
        File.WriteAllText(System.IO.Path.Combine(folder, "Broken.dll"), "not an assembly");
        Assert.Null(await service.FindMethodAsync(folder, update with { AssemblyName = "Broken.dll" }, ct));

        // The folders that do not exist are not cached; the real one still works.
        Assert.NotNull(await service.FindMethodAsync(folder, update, ct));
    }

    [Fact]
    public async Task Says_when_a_file_it_read_is_not_the_file_on_disk_any_more_without_opening_it()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = GameFolder();
        var game = System.IO.Path.Combine(folder, CorpusGame.AssemblyFile);
        var original = System.IO.Path.Combine(folder, "Game_Original.dll");
        var update = CorpusGame.Simple("OnUpdate", CorpusGame.Update);
        using var service = new GameAssemblyService();
        async Task ReadAgainAsync()
        {
            service.Invalidate(folder);
            Assert.False(await service.HasChangedAsync(folder, ct));
            Assert.NotNull(await service.FindMethodAsync(folder, update, ct));
            Assert.False(await service.HasChangedAsync(folder, ct));
        }

        // Nothing was read: nothing can have changed, and asking reads nothing.
        Assert.False(await service.HasChangedAsync(folder, ct));
        Assert.False(await service.HasChangedAsync(string.Empty, ct));
        Assert.Equal(0, service.CachedFolderCount);
        await ReadAgainAsync();

        // The check does not open the file: it may be locked (and asking again costs one look at it).
        using (new FileStream(game, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.False(await service.HasChangedAsync(folder, ct));
        }

        // Another write time, another size.
        File.SetLastWriteTimeUtc(game, File.GetLastWriteTimeUtc(game).AddMinutes(1));
        Assert.True(await service.HasChangedAsync(folder, ct));
        await ReadAgainAsync();
        var written = File.GetLastWriteTimeUtc(game);
        using (var stream = new FileStream(game, FileMode.Append))
        {
            stream.WriteByte(0);
        }

        File.SetLastWriteTimeUtc(game, written);
        Assert.True(await service.HasChangedAsync(folder, ct));

        // An _Original copy that appears, or that is deleted, changes which file is read.
        await ReadAgainAsync();
        File.Copy(game, original);
        Assert.True(await service.HasChangedAsync(folder, ct));
        await ReadAgainAsync();
        File.Delete(original);
        Assert.True(await service.HasChangedAsync(folder, ct));
    }

    [Fact]
    public async Task Never_writes_into_the_game_folder()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = GameFolder();
        var before = _temp.Snapshot();
        using var service = new GameAssemblyService();

        Assert.NotNull(await service.FindMethodAsync(folder, CorpusGame.Simple("OnUpdate", CorpusGame.Update), ct));

        Assert.Equal(before, _temp.Snapshot());
    }

    [Fact]
    public async Task Invalidate_makes_the_next_lookup_read_the_folder_again_and_leaves_earlier_methods_usable()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = GameFolder();
        var other = _temp.Combine("other");
        CorpusGame.Write(other);
        var update = CorpusGame.Simple("OnUpdate", CorpusGame.Update);
        using var service = new GameAssemblyService();
        var first = (await service.FindMethodAsync(folder, update, ct))!;
        var untouched = (await service.FindMethodAsync(other, update, ct))!;

        // The spelling of the folder does not matter, a folder that was never opened is ignored, and a blank path is too.
        service.Invalidate(folder + System.IO.Path.DirectorySeparatorChar);
        service.Invalidate(_temp.Combine("never-opened"));
        service.Invalidate(string.Empty);

        var second = (await service.FindMethodAsync(folder, update, ct))!;
        Assert.NotSame(first, second);
        Assert.NotSame(first.Module, second.Module);
        Assert.Same(untouched, await service.FindMethodAsync(other, update, ct));

        // The method a viewer got before is still readable: its assembly is kept until the service is disposed.
        Assert.True(first.Body.Instructions.Count > 0);
        Assert.Equal(first.Body.Instructions.Count, second.Body.Instructions.Count);
        Assert.Equal(2, service.CachedFolderCount);
        service.Dispose();
        Assert.Throws<ArgumentNullException>(() => service.Invalidate(null!));
    }

    [Fact]
    public async Task Repeated_invalidations_keep_at_most_one_retired_set_alive_and_dispose_the_older_ones()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = GameFolder();
        var update = CorpusGame.Simple("OnUpdate", CorpusGame.Update);
        using var service = new GameAssemblyService();
        Assert.NotNull(await service.FindMethodAsync(folder, update, ct));
        Assert.Equal(0, service.RetiredEntryCount);

        for (var cycle = 1; cycle <= 5; cycle++)
        {
            service.Invalidate(folder);
            Assert.NotNull(await service.FindMethodAsync(folder, update, ct));
            Assert.True(service.RetiredEntryCount <= 1, $"cycle {cycle}: {service.RetiredEntryCount} retired sets are alive");
        }

        // Six sets were made (the first and one per cycle): the current one, one retired, and the four before that are disposed.
        Assert.Equal(1, service.RetiredEntryCount);
        Assert.Equal(4, service.DisposedEntryCount);
        Assert.Equal(1, service.CachedFolderCount);
    }

    [Fact]
    public async Task A_retired_set_is_not_disposed_while_a_lookup_is_in_flight_but_when_it_is_over()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = GameFolder();
        var update = CorpusGame.Simple("OnUpdate", CorpusGame.Update);
        using var service = new GameAssemblyService();
        Assert.NotNull(await service.FindMethodAsync(folder, update, ct));
        service.Invalidate(folder);
        Assert.NotNull(await service.FindMethodAsync(folder, update, ct));
        Assert.Equal(1, service.RetiredEntryCount);
        Assert.Equal(0, service.DisposedEntryCount);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.HoldLookupForTests = async () =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        var inFlight = service.FindMethodAsync(folder, update, ct).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
        service.HoldLookupForTests = null;

        // The set that is one generation old would go now, but a lookup is running: it waits.
        service.Invalidate(folder);
        Assert.Equal(1, service.RetiredEntryCount);
        Assert.Equal(0, service.DisposedEntryCount);

        release.SetResult();
        Assert.NotNull(await inFlight.WaitAsync(TimeSpan.FromSeconds(10), ct));
        Assert.Equal(1, service.DisposedEntryCount);
        Assert.Equal(1, service.RetiredEntryCount);
    }

    [Fact]
    public async Task Dispose_disposes_the_current_and_the_retired_sets()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = GameFolder();
        var update = CorpusGame.Simple("OnUpdate", CorpusGame.Update);
        var service = new GameAssemblyService();
        Assert.NotNull(await service.FindMethodAsync(folder, update, ct));
        service.Invalidate(folder);
        Assert.NotNull(await service.FindMethodAsync(folder, update, ct));
        Assert.Equal(1, service.RetiredEntryCount);
        Assert.Equal(0, service.DisposedEntryCount);

        service.Dispose();

        Assert.Equal(2, service.DisposedEntryCount);
        Assert.Equal(0, service.RetiredEntryCount);
        service.Dispose();
        Assert.Equal(2, service.DisposedEntryCount);
    }

    [Fact]
    public async Task Invalidate_forgets_a_file_that_could_not_be_read_so_a_repaired_file_is_found()
    {
        var ct = TestContext.Current.CancellationToken;
        var folder = GameFolder();
        var good = await File.ReadAllBytesAsync(System.IO.Path.Combine(folder, "Game.dll"), ct);
        var broken = System.IO.Path.Combine(folder, "Fixed.dll");
        File.WriteAllText(broken, "not an assembly");
        var hook = CorpusGame.Simple("OnUpdate", CorpusGame.Update) with { AssemblyName = "Fixed.dll" };
        using var service = new GameAssemblyService();
        Assert.Null(await service.FindMethodAsync(folder, hook, ct));

        await File.WriteAllBytesAsync(broken, good, ct);
        Assert.Null(await service.FindMethodAsync(folder, hook, ct));

        service.Invalidate(folder);
        Assert.NotNull(await service.FindMethodAsync(folder, hook, ct));
    }

    [Fact]
    public async Task Honours_a_cancelled_token_and_refuses_use_after_dispose()
    {
        var folder = GameFolder();
        var update = CorpusGame.Simple("OnUpdate", CorpusGame.Update);
        var service = new GameAssemblyService();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await service.FindMethodAsync(folder, update, cancelled.Token));

        service.Dispose();
        service.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await service.FindMethodAsync(folder, update, TestContext.Current.CancellationToken));
    }
}
