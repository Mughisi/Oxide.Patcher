using Xunit;

namespace Oxide.Patcher.Assemblies;

/// <summary>
/// Behaviour every <see cref="IAssemblySource"/>/<see cref="IAssemblySink"/> pair must have. Derive and implement <see cref="CreateStore"/>.
/// </summary>
public abstract class AssemblySourceContract : IDisposable
{
    private readonly TempDirectory _directory = new();

    /// <summary>
    /// A scratch directory the derived class can place its store in.
    /// </summary>
    protected string Directory => _directory.Path;

    /// <summary>
    /// Creates an empty store that is both the source and the sink.
    /// </summary>
    protected abstract (IAssemblySource Source, IAssemblySink Sink) CreateStore();

    [Fact]
    public void Exists_and_OpenRead_agree()
    {
        var (source, sink) = CreateStore();
        sink.Write("a.dll", new byte[] { 1, 2, 3 });

        Assert.True(source.Exists("a.dll"));
        Assert.False(source.Exists("b.dll"));
        Assert.False(source.Exists("sub/a.dll"));
        using var stream = source.OpenRead("a.dll");
        Assert.True(stream.CanRead);
        Assert.Throws<FileNotFoundException>(() => source.OpenRead("b.dll"));
    }

    [Fact]
    public void Write_then_read_returns_the_same_bytes()
    {
        var (source, sink) = CreateStore();
        var content = Enumerable.Range(0, 5000).Select(i => (byte)(i * 7)).ToArray();

        sink.Write("sub/dir/x.dll", content);

        Assert.Equal(content, ReadAll(source, "sub/dir/x.dll"));
        Assert.True(source.Exists("sub\\dir\\x.dll"), "a backslash separator is accepted for the same file");
    }

    [Fact]
    public void Write_replaces_an_existing_file()
    {
        var (source, sink) = CreateStore();
        sink.Write("a.dll", new byte[] { 1, 2, 3, 4 });

        sink.Write("a.dll", new byte[] { 9 });

        Assert.Equal(new byte[] { 9 }, ReadAll(source, "a.dll"));
    }

    [Fact]
    public void Write_is_atomic_a_failed_write_leaves_no_partial_file()
    {
        var (source, sink) = CreateStore();
        sink.Write("a.dll", new byte[] { 1, 2, 3 });

        Assert.Throws<ArgumentException>(() => sink.Write("../escape.dll", new byte[] { 7 }));
        Assert.Throws<ArgumentException>(() => sink.Write("/rooted.dll", new byte[] { 7 }));
        Assert.Throws<ArgumentException>(() => sink.Write("", new byte[] { 7 }));

        Assert.Equal(new byte[] { 1, 2, 3 }, ReadAll(source, "a.dll"));
        Assert.Equal(["a.dll"], source.EnumerateFiles("*").ToArray());
        Assert.False(source.Exists("../escape.dll"));
    }

    [Fact]
    public void EnumerateFiles_matches_a_pattern_in_subfolders()
    {
        var (source, sink) = CreateStore();
        sink.Write("b.dll", new byte[] { 1 });
        sink.Write("a.dll", new byte[] { 1 });
        sink.Write("a.txt", new byte[] { 1 });
        sink.Write("shared/Microsoft.NETCore.App/8.0.0/c.dll", new byte[] { 1 });
        sink.Write("shared/d.DLL", new byte[] { 1 });

        var dlls = source.EnumerateFiles("*.dll").ToArray();

        string[] expected = ["a.dll", "b.dll", "shared/d.DLL", "shared/Microsoft.NETCore.App/8.0.0/c.dll"];
        Assert.Equal(expected.Order(StringComparer.Ordinal).ToArray(), dlls.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(["a.txt"], source.EnumerateFiles("*.txt").ToArray());
        Assert.Empty(source.EnumerateFiles("*.exe"));
    }

    [Fact]
    public void Exists_is_false_and_OpenRead_throws_for_a_path_that_leaves_the_store()
    {
        var (source, _) = CreateStore();

        Assert.False(source.Exists("../a.dll"));
        Assert.Throws<ArgumentException>(() => source.OpenRead("../a.dll"));
    }

    [Fact]
    public void Delete_removes_an_existing_file_and_leaves_the_others()
    {
        var (source, sink) = CreateStore();
        sink.Write("a.dll", new byte[] { 1 });
        sink.Write("sub/b.dll", new byte[] { 2 });

        sink.Delete("sub\\b.dll");

        Assert.False(source.Exists("sub/b.dll"));
        Assert.Equal(["a.dll"], source.EnumerateFiles("*").ToArray());
    }

    [Fact]
    public void Delete_of_a_missing_file_does_nothing()
    {
        var (source, sink) = CreateStore();
        sink.Write("a.dll", new byte[] { 1 });

        sink.Delete("missing.dll");
        sink.Delete("nowhere/missing.dll");

        Assert.Equal(["a.dll"], source.EnumerateFiles("*").ToArray());
    }

    [Fact]
    public void Delete_rejects_a_path_that_leaves_the_store()
    {
        var (source, sink) = CreateStore();
        sink.Write("a.dll", new byte[] { 1 });

        Assert.Throws<ArgumentException>(() => sink.Delete("../a.dll"));
        Assert.Throws<ArgumentException>(() => sink.Delete("/a.dll"));
        Assert.Throws<ArgumentException>(() => sink.Delete(""));
        Assert.True(source.Exists("a.dll"));
    }

    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Releases the scratch directory.
    /// </summary>
    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            _directory.Dispose();
        }
    }

    internal static byte[] ReadAll(IAssemblySource source, string path)
    {
        using var stream = source.OpenRead(path);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);

        return copy.ToArray();
    }
}
