using Xunit;

namespace Oxide.Patcher.Assemblies;

public sealed class DiskAssemblyStoreContractTests : AssemblySourceContract
{
    protected override (IAssemblySource Source, IAssemblySink Sink) CreateStore()
    {
        var store = new DiskAssemblyStore(Directory);

        return (store, store);
    }
}

public sealed class InMemoryAssemblyStoreContractTests : AssemblySourceContract
{
    protected override (IAssemblySource Source, IAssemblySink Sink) CreateStore()
    {
        var store = new InMemoryAssemblyStore();

        return (store, store);
    }
}

public sealed class DiskAssemblyStoreTests : IDisposable
{
    private readonly TempDirectory _directory = new();

    private sealed class DyingStream(string path) : FileStream(path, FileMode.Create, FileAccess.Write)
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            base.Write(buffer, offset, count / 2);
            throw new IOException("disk full");
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            base.Write(buffer[..(buffer.Length / 2)]);
            throw new IOException("disk full");
        }
    }

    [Fact]
    public void A_write_that_dies_midway_keeps_the_previous_file_and_leaves_no_temp_file()
    {
        var path = _directory.Combine("a.dll");
        File.WriteAllBytes(path, [1, 2, 3, 4]);
        var store = new DiskAssemblyStore(_directory.Path, temp => new DyingStream(temp));

        Assert.Throws<IOException>(() => store.Write("a.dll", new byte[200]));

        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(path));
        Assert.Equal([path], System.IO.Directory.EnumerateFiles(_directory.Path, "*", SearchOption.AllDirectories).ToArray());
    }

    [Fact]
    public void A_write_to_a_name_that_is_a_directory_fails_and_leaves_no_temp_file()
    {
        System.IO.Directory.CreateDirectory(_directory.Combine("a.dll"));
        var store = new DiskAssemblyStore(_directory.Path);

        Assert.ThrowsAny<IOException>(() => store.Write("a.dll", new byte[] { 1 }));

        Assert.False(File.Exists(_directory.Combine("a.dll.tmp")));
    }

    [Fact]
    public void Every_write_uses_a_temp_name_of_its_own_so_concurrent_runs_cannot_delete_each_others()
    {
        var temps = new List<string>();
        var store = new DiskAssemblyStore(_directory.Path, temp =>
        {
            temps.Add(temp);

            return new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        });

        store.Write("a.dll", new byte[] { 1 });
        store.Write("a.dll", new byte[] { 2 });

        Assert.Equal(2, temps.Distinct(StringComparer.Ordinal).Count());
        Assert.All(temps, t => Assert.Matches(@"a\.dll\.[0-9a-f]{32}\.tmp$", t));
        Assert.Equal([_directory.Combine("a.dll")], System.IO.Directory.EnumerateFiles(_directory.Path).ToArray());
    }

    [Fact]
    public void A_stale_temp_file_from_a_crashed_write_is_overwritten()
    {
        File.WriteAllBytes(_directory.Combine("a.dll.tmp"), [9, 9, 9, 9, 9, 9]);
        var store = new DiskAssemblyStore(_directory.Path);

        store.Write("a.dll", new byte[] { 1 });

        Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(_directory.Combine("a.dll")));
        Assert.False(File.Exists(_directory.Combine("a.dll.tmp")));
    }

    [Fact]
    public void A_missing_directory_has_no_files_and_nothing_exists()
    {
        var store = new DiskAssemblyStore(_directory.Combine("nope"));

        Assert.Empty(store.EnumerateFiles("*.dll"));
        Assert.False(store.Exists("a.dll"));
    }

    [Fact]
    public void Write_creates_the_missing_directory()
    {
        var store = new DiskAssemblyStore(_directory.Combine("new", "dir"));

        store.Write("a.dll", new byte[] { 1 });

        Assert.True(File.Exists(_directory.Combine("new", "dir", "a.dll")));
    }

    public void Dispose() => _directory.Dispose();
}

public sealed class InMemoryAssemblyStoreTests
{
    [Fact]
    public void OpenReadCount_counts_every_successful_OpenRead()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("a.dll", new byte[] { 1 });
        Assert.Equal(0, store.OpenReadCount);

        store.OpenRead("a.dll").Dispose();
        store.OpenRead("a.dll").Dispose();
        _ = store.Exists("a.dll");

        Assert.Equal(2, store.OpenReadCount);
    }

    [Fact]
    public void The_store_keeps_its_own_copy_of_written_bytes()
    {
        var store = new InMemoryAssemblyStore();
        var bytes = new byte[] { 1, 2, 3 };
        store.Write("a.dll", bytes);

        bytes[0] = 99;

        Assert.Equal(new byte[] { 1, 2, 3 }, AssemblySourceContract.ReadAll(store, "a.dll"));
    }

    [Fact]
    public void An_opened_stream_cannot_modify_the_stored_file()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("a.dll", new byte[] { 1, 2, 3 });

        using (var stream = store.OpenRead("a.dll"))
        {
            Assert.False(stream.CanWrite);
        }

        Assert.Equal(new byte[] { 1, 2, 3 }, AssemblySourceContract.ReadAll(store, "a.dll"));
    }
}
