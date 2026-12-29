using System.Collections.Immutable;
using System.Text;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services.Exceptions;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.Corpus;
using Xunit;

namespace Oxide.Patcher.App.Services;

public sealed class OriginalsRefresherTests : IDisposable
{
    // What every file written here starts with, so that it reads as an assembly; the text after it tells the files apart.
    private static readonly byte[] _assembly = CorpusCompiler.Compile("public class Build { }", "Build");

    private readonly TempDirectory _temp = new();
    private readonly FakeClock _clock = new(new DateTimeOffset(2026, 12, 29, 10, 20, 30, TimeSpan.Zero));

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task The_old_copy_is_kept_as_a_backup_and_the_new_file_becomes_the_original()
    {
        Write("A.dll", "new A");
        Write("A_Original.dll", "old A");
        Write("sub/B.dll", "new B");
        Write("sub/B_Original.dll", "old B");

        var refreshed = await RefreshAsync("A.dll", "sub/B.dll");

        Assert.Equal(
            [
                new RefreshedOriginal("A.dll", _temp.Combine("A_Original.20261229-102030.bak")),
                new RefreshedOriginal("sub/B.dll", _temp.Combine("sub", "B_Original.20261229-102030.bak"))
            ],
            refreshed);
        AssertFiles(
            ("A.dll", "new A"),
            ("A_Original.20261229-102030.bak", "old A"),
            ("A_Original.dll", "new A"),
            ("sub/B.dll", "new B"),
            ("sub/B_Original.20261229-102030.bak", "old B"),
            ("sub/B_Original.dll", "new B"));
    }

    [Theory]
    [InlineData("A.dll")]
    [InlineData("A_Original.dll")]
    public async Task A_locked_file_leaves_the_old_copy_in_place_and_throws_IOException(string locked)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to read or replace a file another program holds.");
        Write("A.dll", "new A");
        Write("A_Original.dll", "old A");

        // The new file cannot be read at all; the old copy can be read but not replaced.
        var share = locked == "A.dll" ? FileShare.None : FileShare.Read;
        using (new FileStream(_temp.Combine(locked), FileMode.Open, FileAccess.Read, share))
        {
            var error = await Assert.ThrowsAnyAsync<IOException>(() => RefreshAsync("A.dll"));

            var refresh = Assert.IsType<OriginalsRefreshException>(error);
            Assert.Equal("A.dll", refresh.Assembly);
            Assert.Empty(refresh.Refreshed);
        }

        AssertFiles(("A.dll", "new A"), ("A_Original.dll", "old A"));
    }

    [Fact]
    public Task A_missing_new_file_changes_nothing() => AssertThatAMissingFileChangesNothingAsync("B.dll");

    [Fact]
    public Task A_missing_old_copy_changes_nothing() => AssertThatAMissingFileChangesNothingAsync("B_Original.dll");

    private async Task AssertThatAMissingFileChangesNothingAsync(string missing)
    {
        Write("A.dll", "new A");
        Write("A_Original.dll", "old A");
        Write("B.dll", "new B");
        Write("B_Original.dll", "old B");
        File.Delete(_temp.Combine(missing));
        var before = _temp.Snapshot();

        var error = await Assert.ThrowsAsync<OriginalsRefreshException>(() => RefreshAsync("A.dll", "B.dll"));

        Assert.Equal("B.dll", error.Assembly);
        Assert.Empty(error.Refreshed);
        Assert.IsType<FileNotFoundException>(error.InnerException);
        Assert.Equal(before, _temp.Snapshot());
    }

    [Fact]
    public async Task A_new_file_that_cannot_be_read_stops_the_refresh_before_any_copy_is_replaced()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to read a file another program holds.");
        Write("A.dll", "new A");
        Write("A_Original.dll", "old A");
        Write("B.dll", "new B");
        Write("B_Original.dll", "old B");

        using (new FileStream(_temp.Combine("B.dll"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var error = await Assert.ThrowsAsync<OriginalsRefreshException>(() => RefreshAsync("A.dll", "B.dll"));

            Assert.Equal("B.dll", error.Assembly);
            Assert.Empty(error.Refreshed);
        }

        AssertFiles(("A.dll", "new A"), ("A_Original.dll", "old A"), ("B.dll", "new B"), ("B_Original.dll", "old B"));
    }

    [Fact]
    public async Task A_later_failure_says_which_assemblies_were_already_refreshed()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Only Windows refuses to replace a file another program holds.");
        foreach (var name in new[] { "A", "B", "C" })
        {
            Write(name + ".dll", "new " + name);
            Write(name + "_Original.dll", "old " + name);
        }

        using (new FileStream(_temp.Combine("B_Original.dll"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = await Assert.ThrowsAsync<OriginalsRefreshException>(() => RefreshAsync("A.dll", "B.dll", "C.dll"));

            Assert.Equal("B.dll", error.Assembly);
            Assert.Equal([new RefreshedOriginal("A.dll", _temp.Combine("A_Original.20261229-102030.bak"))], error.Refreshed);
            Assert.Contains("A.dll", error.Message, StringComparison.Ordinal);
        }

        AssertFiles(
            ("A.dll", "new A"),
            ("A_Original.20261229-102030.bak", "old A"),
            ("A_Original.dll", "new A"),
            ("B.dll", "new B"),
            ("B_Original.dll", "old B"),
            ("C.dll", "new C"),
            ("C_Original.dll", "old C"));
    }

    [Fact]
    public async Task A_replace_that_fails_after_moving_the_old_copy_puts_it_back()
    {
        Write("A.dll", "new A");
        Write("A_Original.dll", "old A");
        var refresher = new OriginalsRefresher(_clock, static (_, original, backup) =>
        {
            File.Move(original, backup, overwrite: true);
            throw new IOException("The replacement file could not be moved.");
        });

        await Assert.ThrowsAsync<OriginalsRefreshException>(() => refresher.RefreshAsync(_temp.Path, ["A.dll"], TestContext.Current.CancellationToken));

        AssertFiles(("A.dll", "new A"), ("A_Original.dll", "old A"));
    }

    [Fact]
    public async Task An_old_copy_that_cannot_be_put_back_stays_as_the_backup_and_the_error_names_it()
    {
        Write("A.dll", "new A");
        Write("A_Original.dll", "old A");
        var refresher = new OriginalsRefresher(_clock, static (_, original, backup) =>
        {
            File.Move(original, backup, overwrite: true);
            // A folder of that name keeps the old copy from being moved back.
            Directory.CreateDirectory(original);
            throw new IOException("The replacement file could not be moved.");
        });

        var error = await Assert.ThrowsAsync<OriginalsRefreshException>(() => refresher.RefreshAsync(_temp.Path, ["A.dll"], TestContext.Current.CancellationToken));

        var backup = _temp.Combine("A_Original.20261229-102030.bak");
        Assert.Contains(backup, error.Message, StringComparison.Ordinal);
        Assert.Equal("old A", Read(backup));
    }

    [Fact]
    public async Task Two_refreshes_keep_two_backups()
    {
        Write("A.dll", "build 2");
        Write("A_Original.dll", "build 1");
        await RefreshAsync("A.dll");
        Write("A.dll", "build 3");
        _clock.Advance(TimeSpan.FromMinutes(1));

        await RefreshAsync("A.dll");

        AssertFiles(
            ("A.dll", "build 3"),
            ("A_Original.20261229-102030.bak", "build 1"),
            ("A_Original.20261229-102130.bak", "build 2"),
            ("A_Original.dll", "build 3"));
    }

    [Fact]
    public async Task A_backup_that_exists_is_never_overwritten()
    {
        Write("A.dll", "build 2");
        Write("A_Original.dll", "build 1");
        await RefreshAsync("A.dll");
        Write("A.dll", "build 3");
        await RefreshAsync("A.dll");
        Write("A.dll", "build 4");

        var refreshed = await RefreshAsync("A.dll");

        Assert.Equal(_temp.Combine("A_Original.20261229-102030-3.bak"), Assert.Single(refreshed).BackupPath);
        AssertFiles(
            ("A.dll", "build 4"),
            ("A_Original.20261229-102030-2.bak", "build 2"),
            ("A_Original.20261229-102030-3.bak", "build 3"),
            ("A_Original.20261229-102030.bak", "build 1"),
            ("A_Original.dll", "build 4"));
    }

    [Fact]
    public async Task The_backup_name_is_taken_before_the_old_copy_is_moved_there()
    {
        Write("A.dll", "new A");
        Write("A_Original.dll", "old A");
        var refresher = new OriginalsRefresher(_clock, static (source, original, backup) =>
        {
            // What another instance of the application that picked the same name would do.
            Assert.Throws<IOException>(() => new FileStream(backup, FileMode.CreateNew).Dispose());
            File.Replace(source, original, backup);
        });

        await refresher.RefreshAsync(_temp.Path, ["A.dll"], TestContext.Current.CancellationToken);

        AssertFiles(("A.dll", "new A"), ("A_Original.20261229-102030.bak", "old A"), ("A_Original.dll", "new A"));
    }

    [Fact]
    public async Task An_assembly_named_twice_is_refreshed_once()
    {
        Write("A.dll", "new A");
        Write("A_Original.dll", "old A");

        var refreshed = await RefreshAsync("A.dll", "A.dll");

        Assert.Single(refreshed);
        AssertFiles(("A.dll", "new A"), ("A_Original.20261229-102030.bak", "old A"), ("A_Original.dll", "new A"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_file_that_is_patched_already_is_refused_and_nothing_is_replaced(bool calls)
    {
        Write("A.dll", "new A");
        Write("A_Original.dll", "old A");
        CorpusGame.Write(_temp.Path);
        File.Copy(_temp.Combine("Game.dll"), _temp.Combine("Game_Original.dll"));
        if (calls)
        {
            CorpusGame.WritePatchedBuild(_temp.Path);
        }
        else
        {
            CorpusGame.WriteReferencingBuild(_temp.Path);
        }

        var before = _temp.Snapshot();

        var error = await Assert.ThrowsAsync<OriginalsRefreshException>(() => RefreshAsync("A.dll", "Game.dll"));

        Assert.Equal("Game.dll", error.Assembly);
        Assert.Empty(error.Refreshed);
        Assert.Contains("verify the game files", error.Message, StringComparison.Ordinal);
        Assert.Equal(before, _temp.Snapshot());
    }

    [Theory]
    [InlineData("")]
    [InlineData("MZ, and nothing an assembly reader can use")]
    public async Task A_new_file_that_cannot_be_read_as_an_assembly_is_refused_and_nothing_is_replaced(string content)
    {
        Write("A.dll", "new A");
        Write("A_Original.dll", "old A");
        Write("B_Original.dll", "old B");
        await File.WriteAllTextAsync(_temp.Combine("B.dll"), content, TestContext.Current.CancellationToken);
        var before = _temp.Snapshot();

        var error = await Assert.ThrowsAsync<OriginalsRefreshException>(() => RefreshAsync("A.dll", "B.dll"));

        Assert.Equal("B.dll", error.Assembly);
        Assert.Empty(error.Refreshed);
        Assert.Contains("verify the game files", error.Message, StringComparison.Ordinal);
        Assert.Equal(before, _temp.Snapshot());
    }

    [Fact]
    public async Task A_cancelled_refresh_changes_nothing()
    {
        Write("A.dll", "new A");
        Write("A_Original.dll", "old A");
        var before = _temp.Snapshot();
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new OriginalsRefresher(_clock).RefreshAsync(_temp.Path, ["A.dll"], cancel.Token));

        Assert.Equal(before, _temp.Snapshot());
    }

    [Fact]
    public async Task The_refresh_waits_for_the_game_folder()
    {
        Write("A.dll", "new A");
        Write("A_Original.dll", "old A");
        Task<ImmutableArray<RefreshedOriginal>> run;

        using (await GameFolderLock.EnterAsync(_temp.Path, progress: null, TestContext.Current.CancellationToken))
        {
            run = RefreshAsync("A.dll");

            Assert.False(run.IsCompleted);
            AssertFiles(("A.dll", "new A"), ("A_Original.dll", "old A"));
        }

        Assert.Single(await run);
    }

    [Fact]
    public async Task A_refresh_cancelled_while_it_waits_for_the_game_folder_changes_nothing()
    {
        Write("A.dll", "new A");
        Write("A_Original.dll", "old A");
        var before = _temp.Snapshot();
        using var cancel = new CancellationTokenSource();

        using (await GameFolderLock.EnterAsync(_temp.Path, progress: null, TestContext.Current.CancellationToken))
        {
            var run = new OriginalsRefresher(_clock).RefreshAsync(_temp.Path, ["A.dll"], cancel.Token);
            await cancel.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        }

        Assert.Equal(before, _temp.Snapshot());
    }

    [Theory]
    [InlineData("")]
    [InlineData("../A.dll")]
    [InlineData("sub/../../A.dll")]
    [InlineData("C:/A.dll")]
    [InlineData("/A.dll")]
    [InlineData("A_Original.dll")]
    public async Task A_name_that_is_not_a_game_assembly_of_the_folder_is_refused(string name)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => RefreshAsync(name));
    }

    [Fact]
    public async Task A_missing_game_folder_is_refused()
    {
        var refresher = new OriginalsRefresher(_clock);

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() => refresher.RefreshAsync(_temp.Combine("none"), ["A.dll"], TestContext.Current.CancellationToken));
    }

    private Task<ImmutableArray<RefreshedOriginal>> RefreshAsync(params string[] assemblies) =>
        new OriginalsRefresher(_clock).RefreshAsync(_temp.Path, [.. assemblies], TestContext.Current.CancellationToken);

    private void Write(string name, string content)
    {
        var path = _temp.Combine(name.Split('/'));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [.. _assembly, .. Encoding.UTF8.GetBytes(content)]);
    }

    private static string Read(string path)
    {
        var bytes = File.ReadAllBytes(path);

        return Encoding.UTF8.GetString(bytes.AsSpan().StartsWith(_assembly) ? bytes.AsSpan(_assembly.Length) : bytes);
    }

    // Every file of the folder with its content: a backup or temporary file too many fails as much as a lost one.
    private void AssertFiles(params (string Name, string Content)[] expected)
    {
        var actual = Directory.EnumerateFiles(_temp.Path, "*", SearchOption.AllDirectories)
            .Select(file => (Name: Path.GetRelativePath(_temp.Path, file).Replace('\\', '/'), Content: Read(file)))
            .OrderBy(static file => file.Name, StringComparer.Ordinal);

        Assert.Equal(expected.OrderBy(static file => file.Name, StringComparer.Ordinal), actual);
    }
}
