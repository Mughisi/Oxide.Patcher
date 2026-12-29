using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Support;
using Xunit;

namespace Oxide.Patcher.App.Services;

public sealed class RecentProjectsStoreTests : IDisposable
{
    private static readonly DateTimeOffset _start = new(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

    private readonly TempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    private RecentProjectsStore Store(string? directory = null) => new(new FakeAppPaths(directory ?? _temp.Path));

    private static RecentProject Project(string path, int minutes = 0, string? name = null, int? hooks = 10) =>
        new(path, name ?? System.IO.Path.GetFileNameWithoutExtension(path.Replace('\\', '/')), _start.AddMinutes(minutes), hooks);

    [Fact]
    public async Task Adds_newest_first_and_deduplicates_by_path_ignoring_case()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Store();
        await store.AddAsync(Project(@"C:\Games\Rust.opproj", 0), ct);
        await store.AddAsync(Project(@"C:\Games\Valheim.opproj", 1), ct);
        await store.AddAsync(Project(@"c:\games\RUST.opproj", 2, name: "Rust renamed", hooks: null), ct);

        var loaded = await store.LoadAsync(ct);

        Assert.Equal(
            [Project(@"c:\games\RUST.opproj", 2, name: "Rust renamed", hooks: null), Project(@"C:\Games\Valheim.opproj", 1)],
            loaded);

        // A fresh store over the same folder reads the same list.
        Assert.Equal(loaded, await Store().LoadAsync(ct));
    }

    [Fact]
    public async Task Keeps_at_most_20()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Store();
        for (var i = 0; i < 25; i++)
        {
            await store.AddAsync(Project($@"C:\Games\Project{i}.opproj", i), ct);
        }

        var loaded = await store.LoadAsync(ct);

        Assert.Equal(20, loaded.Count);
        Assert.Equal(Enumerable.Range(5, 20).Reverse().Select(i => $@"C:\Games\Project{i}.opproj"), loaded.Select(p => p.Path));
    }

    [Fact]
    public async Task A_corrupt_file_gives_an_empty_list()
    {
        var ct = TestContext.Current.CancellationToken;
        var file = System.IO.Path.Combine(_temp.Path, "recent.json");
        var store = Store();

        foreach (var content in new[] { "{ this is not json", "", "[]", "{\"projects\": 7}", "{\"projects\": [null, {\"path\": \"\"}]}", "null" })
        {
            await File.WriteAllTextAsync(file, content, ct);
            Assert.Empty(await store.LoadAsync(ct));
        }

        await File.WriteAllBytesAsync(file, [0xFF, 0xFE, 0x00, 0x42], ct);
        Assert.Empty(await store.LoadAsync(ct));

        // A corrupt file does not stop the next add, which replaces it.
        await File.WriteAllTextAsync(file, "{ broken", ct);
        await store.AddAsync(Project(@"C:\Games\Rust.opproj"), ct);
        Assert.Equal([Project(@"C:\Games\Rust.opproj")], await store.LoadAsync(ct));
    }

    [Fact]
    public async Task A_missing_file_or_folder_gives_an_empty_list()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Empty(await Store(_temp.Combine("not", "there")).LoadAsync(ct));
        Assert.Empty(await Store().LoadAsync(ct));
    }

    [Fact]
    public async Task Writes_atomically_and_survives_a_missing_directory()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = _temp.Combine("profile", "Oxide Patcher");
        var store = Store(directory);

        await store.AddAsync(Project(@"C:\Games\A.opproj", 0), ct);
        await store.AddAsync(Project(@"C:\Games\B.opproj", 1), ct);
        await store.RemoveAsync(@"c:\games\a.OPPROJ", ct);

        // The folder was created, the file is the only thing in it (no leftover temporary file) and it is the JSON of the list.
        var files = Directory.GetFileSystemEntries(directory);
        Assert.Equal([System.IO.Path.Combine(directory, "recent.json")], files);
        var json = await File.ReadAllTextAsync(files[0], ct);
        Assert.Contains("B.opproj", json, StringComparison.Ordinal);
        Assert.DoesNotContain("A.opproj", json, StringComparison.Ordinal);
        Assert.Equal([Project(@"C:\Games\B.opproj", 1)], await store.LoadAsync(ct));
    }

    [Fact]
    public async Task Concurrent_adds_are_all_kept()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Store();

        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => Task.Run(async () => await store.AddAsync(Project($@"C:\Games\P{i}.opproj", i), ct), ct)));

        var loaded = await store.LoadAsync(ct);
        Assert.Equal(12, loaded.Count);
        Assert.Equal(12, loaded.Select(p => p.Path).Distinct().Count());
        Assert.Equal([System.IO.Path.Combine(_temp.Path, "recent.json")], Directory.GetFileSystemEntries(_temp.Path));
    }

    [Fact]
    public async Task Remove_ignores_a_path_that_is_not_listed()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Store();
        await store.AddAsync(Project(@"C:\Games\A.opproj"), ct);

        await store.RemoveAsync(@"C:\Games\Other.opproj", ct);

        Assert.Equal([Project(@"C:\Games\A.opproj")], await store.LoadAsync(ct));
    }

    private static async Task AssertFileErrorAsync(Func<Task> action)
    {
        var error = await Record.ExceptionAsync(action);
        Assert.True(error is IOException or UnauthorizedAccessException, error?.GetType().Name ?? "no exception");
    }

    [Fact]
    public async Task A_locked_file_is_not_treated_as_corrupt_Add_and_Remove_fail_and_leave_the_list_alone()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = Store();
        await store.AddAsync(Project(@"C:\Games\A.opproj", 0), ct);
        await store.AddAsync(Project(@"C:\Games\B.opproj", 1), ct);
        var file = System.IO.Path.Combine(_temp.Path, "recent.json");
        var original = await File.ReadAllBytesAsync(file, ct);

        // Another process (antivirus, a backup, a second instance) holds the file exclusively.
        await using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // The launcher's read still works and just shows nothing; it never throws.
            Assert.Empty(await store.LoadAsync(ct));

            // A write would replace the user's list with one entry, so these refuse instead.
            await AssertFileErrorAsync(async () => await store.AddAsync(Project(@"C:\Games\C.opproj", 2), ct));
            await AssertFileErrorAsync(async () => await store.RemoveAsync(@"C:\Games\A.opproj", ct));
        }

        // Nothing was written, no temporary file was left, and the list is as it was.
        Assert.Equal(original, await File.ReadAllBytesAsync(file, ct));
        Assert.Equal([file], Directory.GetFileSystemEntries(_temp.Path));
        Assert.Equal([Project(@"C:\Games\B.opproj", 1), Project(@"C:\Games\A.opproj", 0)], await store.LoadAsync(ct));

        // Once the lock is gone the store works again.
        await store.AddAsync(Project(@"C:\Games\C.opproj", 2), ct);
        Assert.Equal(["C", "B", "A"], (await store.LoadAsync(ct)).Select(p => p.Name));
    }

    [Fact]
    public async Task Honours_cancellation()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var store = Store();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await store.AddAsync(Project(@"C:\Games\A.opproj"), cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await store.LoadAsync(cancelled.Token));
    }
}
