using Mono.Cecil;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Diagnostics;
using Xunit;

namespace Oxide.Patcher.Assemblies;

public sealed class AssemblyLoaderTests
{
    private const string _plainSource = "public class Vanilla { public void Run() { } }";
    private const string _patchedSource = "public class Vanilla { public void Run() { Oxide.Core.Interface.CallHook(\"OnRun\"); } }";

    private static byte[] Plain(string name = "Plain") => CorpusCompiler.Compile(_plainSource, name);

    private static byte[] Patched(string name = "Patched") => CorpusCompiler.Compile(_patchedSource, name, FakeOxideCore.Build());

    [Fact]
    public void LoadOriginal_creates_X_Original_on_first_use_and_prefers_it_afterwards()
    {
        var store = new InMemoryAssemblyStore();
        var bytes = Plain();
        store.Write("Plain.dll", bytes);
        var diagnostics = new DiagnosticList();

        var first = new AssemblyLoader(store, diagnostics).LoadOriginal("Plain.dll", store);

        Assert.NotNull(first);
        Assert.Empty(diagnostics.Items);
        Assert.True(store.Exists("Plain_Original.dll"));
        Assert.Equal(bytes, AssemblySourceContract.ReadAll(store, "Plain_Original.dll"));

        // The patched file now replaces Plain.dll; the next run must read the pristine copy.
        var other = CorpusCompiler.Compile("public class Changed { void M() { Oxide.Core.Interface.CallHook(\"x\"); } }", "Plain", FakeOxideCore.Build());
        store.Write("Plain.dll", other);
        var second = new AssemblyLoader(store, diagnostics).LoadOriginal("Plain.dll", store);

        Assert.NotNull(second);
        Assert.NotNull(second.MainModule.GetType("Vanilla"));
        Assert.Null(second.MainModule.GetType("Changed"));
        Assert.Equal(bytes, AssemblySourceContract.ReadAll(store, "Plain_Original.dll"));
        Assert.Empty(diagnostics.Items);
    }

    [Fact]
    public void LoadOriginal_without_a_sink_reads_the_file_and_writes_nothing()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Plain.dll", Plain());

        var assembly = new AssemblyLoader(store, new DiagnosticList()).LoadOriginal("Plain.dll", null);

        Assert.NotNull(assembly);
        Assert.False(store.Exists("Plain_Original.dll"));
    }

    [Fact]
    public void LoadOriginal_is_cached_by_file_name_and_reads_the_file_once()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Plain.dll", Plain());
        var loader = new AssemblyLoader(store, new DiagnosticList());

        var first = loader.LoadOriginal("Plain.dll", store);
        var readsAfterFirst = store.OpenReadCount;
        var second = loader.LoadOriginal("Plain.dll", store);
        var third = loader.LoadOriginal("plain.dll", null);

        Assert.Same(first, second);
        Assert.Same(first, third);
        Assert.Equal(readsAfterFirst, store.OpenReadCount);
    }

    [Fact]
    public void Missing_assembly_returns_null_and_reports_AssemblyMissing()
    {
        var store = new InMemoryAssemblyStore();
        var diagnostics = new DiagnosticList();
        var loader = new AssemblyLoader(store, diagnostics);

        Assert.Null(loader.LoadOriginal("Nope.dll", store));
        Assert.Null(loader.LoadOriginal("Nope.dll", store));

        var diagnostic = Assert.Single(diagnostics.Items);
        Assert.Equal(DiagnosticCodes.AssemblyMissing, diagnostic.Code);
        Assert.Equal(Severity.Error, diagnostic.Severity);
        Assert.Equal("Nope.dll", diagnostic.Assembly);
        Assert.False(loader.IsSuspect("Nope.dll"));
        Assert.False(store.Exists("Nope_Original.dll"));
    }

    [Theory]
    [InlineData("../Plain.dll")]
    [InlineData("/Plain.dll")]
    [InlineData("")]
    public void An_assembly_name_that_leaves_the_store_is_reported_as_missing(string name)
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Plain.dll", Plain());
        var diagnostics = new DiagnosticList();

        Assert.Null(new AssemblyLoader(store, diagnostics).LoadOriginal(name, store));

        Assert.Equal(DiagnosticCodes.AssemblyMissing, Assert.Single(diagnostics.Items).Code);
    }

    [Fact]
    public void A_corrupt_image_returns_null_and_reports_AssemblyUnreadable()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Bad.dll", new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
        store.Write("Empty.dll", Array.Empty<byte>());
        var truncated = Plain();
        store.Write("Cut.dll", truncated.AsSpan(0, truncated.Length / 2).ToArray());
        var diagnostics = new DiagnosticList();
        var loader = new AssemblyLoader(store, diagnostics);

        Assert.Null(loader.LoadOriginal("Bad.dll", store));
        Assert.Null(loader.LoadOriginal("Empty.dll", store));
        Assert.Null(loader.LoadOriginal("Cut.dll", store));

        Assert.Equal(3, diagnostics.Items.Count);
        Assert.All(diagnostics.Items, d =>
        {
            Assert.Equal(DiagnosticCodes.AssemblyUnreadable, d.Code);
            Assert.Equal(Severity.Error, d.Severity);
        });
        Assert.False(store.Exists("Bad_Original.dll"), "a corrupt image must not become the pristine copy");
        Assert.False(store.Exists("Cut_Original.dll"));
    }

    [Fact]
    public void A_corrupt_original_copy_is_reported_and_not_replaced_by_the_main_file()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Plain.dll", Plain());
        store.Write("Plain_Original.dll", new byte[] { 1, 2, 3 });
        var diagnostics = new DiagnosticList();

        Assert.Null(new AssemblyLoader(store, diagnostics).LoadOriginal("Plain.dll", store));

        var diagnostic = Assert.Single(diagnostics.Items);
        Assert.Equal(DiagnosticCodes.AssemblyUnreadable, diagnostic.Code);
        Assert.Equal("Plain_Original.dll", diagnostic.Assembly);
    }

    private sealed class RefusingSink : IAssemblySink
    {
        public void Write(string relativePath, ReadOnlyMemory<byte> content) => throw new IOException("disk full");

        public void Delete(string relativePath) => throw new IOException("disk full");
    }

    [Fact]
    public void A_failed_copy_of_the_original_is_reported_and_the_assembly_is_not_used()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Plain.dll", Plain());
        var diagnostics = new DiagnosticList();

        Assert.Null(new AssemblyLoader(store, diagnostics).LoadOriginal("Plain.dll", new RefusingSink()));

        var diagnostic = Assert.Single(diagnostics.Items);
        Assert.Equal(DiagnosticCodes.OriginalCopyFailed, diagnostic.Code);
        Assert.Equal(Severity.Error, diagnostic.Severity);
        Assert.Contains("disk full", diagnostic.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Patched_dll_without_an_original_copy_warns_and_does_not_use_it_as_pristine()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Patched.dll", Patched());
        store.Write("Oxide.Core.dll", FakeOxideCore.Build());
        var diagnostics = new DiagnosticList();
        var loader = new AssemblyLoader(store, diagnostics);

        var assembly = loader.LoadOriginal("Patched.dll", store);

        Assert.Null(assembly);
        var diagnostic = Assert.Single(diagnostics.Items);
        Assert.Equal(DiagnosticCodes.AssemblyAlreadyPatched, diagnostic.Code);
        Assert.Equal("OXP2201", diagnostic.Code);
        Assert.Equal(Severity.Warning, diagnostic.Severity);
        Assert.Equal("Patched.dll", diagnostic.Assembly);
        Assert.True(loader.IsSuspect("Patched.dll"));
        Assert.False(store.Exists("Patched_Original.dll"), "a patched file must not be copied as the original");

        // Asking again neither reads the file again nor repeats the warning.
        var reads = store.OpenReadCount;
        Assert.Null(loader.LoadOriginal("Patched.dll", store));
        Assert.Equal(reads, store.OpenReadCount);
        Assert.Single(diagnostics.Items);
    }

    [Fact]
    public void Patched_dll_with_an_original_copy_is_not_suspect_and_the_original_is_used()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Patched.dll", Patched());
        store.Write("Patched_Original.dll", Plain("Patched"));
        var diagnostics = new DiagnosticList();
        var loader = new AssemblyLoader(store, diagnostics);

        var assembly = loader.LoadOriginal("Patched.dll", store);

        Assert.NotNull(assembly);
        Assert.Empty(diagnostics.Items);
        Assert.False(loader.IsSuspect("Patched.dll"));
    }

    [Fact]
    public void A_vanilla_dll_is_not_suspect()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Plain.dll", Plain());
        var loader = new AssemblyLoader(store, new DiagnosticList());

        Assert.NotNull(loader.LoadOriginal("Plain.dll", store));

        Assert.False(loader.IsSuspect("Plain.dll"));
        Assert.False(loader.IsSuspect("NeverAsked.dll"));
    }

    [Fact]
    public void Assemblies_are_read_fully_into_memory_and_the_file_is_not_locked()
    {
        using var directory = new TempDirectory();
        var path = directory.Combine("Plain.dll");
        File.WriteAllBytes(path, Plain());
        var store = new DiskAssemblyStore(directory.Path);

        var assembly = new AssemblyLoader(store, new DiagnosticList()).LoadOriginal("Plain.dll", store);
        Assert.NotNull(assembly);

        File.Delete(path);
        File.Delete(directory.Combine("Plain_Original.dll"));

        var method = assembly.MainModule.GetType("Vanilla").Methods.Single(m => m.Name == "Run");
        Assert.NotEmpty(method.Body.Instructions);
    }

    [Fact]
    public void A_loaded_assembly_resolves_its_references_through_the_source()
    {
        var library = CorpusCompiler.Compile("namespace Lib { public class T { public static int V() { return 1; } } }", "GameLib");
        var store = new InMemoryAssemblyStore();
        store.Write("GameLib.dll", library);
        store.Write("Main.dll", CorpusCompiler.Compile("public class Vanilla { public int Run() { return Lib.T.V(); } }", "Main", library));
        var loader = new AssemblyLoader(store, new DiagnosticList());

        var assembly = loader.LoadOriginal("Main.dll", store);

        var call = assembly!.MainModule.GetType("Vanilla").Methods.Single(m => m.Name == "Run")
            .Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().Single(m => m.Name == "V");
        var resolved = call.Resolve();
        Assert.NotNull(resolved);
        Assert.Equal("GameLib", resolved.Module.Assembly.Name.Name);
    }

    [Fact]
    public void An_original_copy_that_already_references_Oxide_is_reported_and_not_used()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Plain.dll", Plain());
        store.Write("Plain_Original.dll", Patched("Plain"));
        store.Write("Oxide.Core.dll", FakeOxideCore.Build());
        var diagnostics = new DiagnosticList();
        var loader = new AssemblyLoader(store, diagnostics);

        Assert.Null(loader.LoadOriginal("Plain.dll", store));

        var diagnostic = Assert.Single(diagnostics.Items);
        Assert.Equal(DiagnosticCodes.AssemblyAlreadyPatched, diagnostic.Code);
        Assert.Equal(Severity.Warning, diagnostic.Severity);
        Assert.Equal("Plain_Original.dll", diagnostic.Assembly);
        Assert.True(loader.IsSuspect("Plain.dll"));
        Assert.Null(loader.LoadOriginal("Plain.dll", store));
        Assert.Single(diagnostics.Items);
    }

    [Fact]
    public void A_vanilla_X_dll_that_differs_from_X_Original_warns_that_the_original_may_be_stale_and_still_uses_the_original()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Plain.dll", CorpusCompiler.Compile("public class Vanilla { public void Run() { } public void Added() { } }", "Plain"));
        store.Write("Plain_Original.dll", Plain());
        var diagnostics = new DiagnosticList();
        var loader = new AssemblyLoader(store, diagnostics);

        var assembly = loader.LoadOriginal("Plain.dll", store);

        Assert.NotNull(assembly);
        Assert.DoesNotContain(assembly.MainModule.GetType("Vanilla").Methods, m => m.Name == "Added");
        var diagnostic = Assert.Single(diagnostics.Items);
        Assert.Equal(DiagnosticCodes.OriginalMayBeStale, diagnostic.Code);
        Assert.Equal("OXP2202", diagnostic.Code);
        Assert.Equal(Severity.Warning, diagnostic.Severity);
        Assert.Equal("Plain.dll", diagnostic.Assembly);
        Assert.False(loader.IsSuspect("Plain.dll"));

        // Reported once: a second call is a cache hit.
        Assert.Same(assembly, loader.LoadOriginal("Plain.dll", store));
        Assert.Single(diagnostics.Items);
    }

    [Fact]
    public void An_X_dll_with_the_same_bytes_as_X_Original_does_not_warn()
    {
        var store = new InMemoryAssemblyStore();
        var bytes = Plain();
        store.Write("Plain.dll", bytes);
        store.Write("Plain_Original.dll", bytes);
        var diagnostics = new DiagnosticList();

        Assert.NotNull(new AssemblyLoader(store, diagnostics).LoadOriginal("Plain.dll", store));

        Assert.Empty(diagnostics.Items);
    }

    [Fact]
    public void A_patched_X_dll_next_to_its_original_does_not_warn()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Plain.dll", Patched("Plain"));
        store.Write("Plain_Original.dll", Plain());
        store.Write("Oxide.Core.dll", FakeOxideCore.Build());
        var diagnostics = new DiagnosticList();

        Assert.NotNull(new AssemblyLoader(store, diagnostics).LoadOriginal("Plain.dll", store));

        Assert.Empty(diagnostics.Items);
    }

    [Fact]
    public void An_original_without_an_X_dll_next_to_it_does_not_warn()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Plain_Original.dll", Plain());
        var diagnostics = new DiagnosticList();

        Assert.NotNull(new AssemblyLoader(store, diagnostics).LoadOriginal("Plain.dll", store));

        Assert.Empty(diagnostics.Items);
    }

    [Fact]
    public void An_unreadable_X_dll_next_to_a_good_original_does_not_stop_the_original_from_loading()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Plain.dll", new byte[] { 1, 2, 3 });
        store.Write("Plain_Original.dll", Plain());
        var diagnostics = new DiagnosticList();

        Assert.NotNull(new AssemblyLoader(store, diagnostics).LoadOriginal("Plain.dll", store));

        Assert.Empty(diagnostics.Items);
    }

    [Theory]
    [InlineData("./Plain.dll")]
    [InlineData("sub/../Plain.dll")]
    [InlineData("PLAIN.DLL")]
    public void Different_spellings_of_one_name_share_one_cache_entry(string spelling)
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Plain.dll", Plain());
        var loader = new AssemblyLoader(store, new DiagnosticList());

        var first = loader.LoadOriginal("Plain.dll", store);
        var reads = store.OpenReadCount;
        var second = loader.LoadOriginal(spelling, store);

        Assert.Same(first, second);
        Assert.Equal(reads, store.OpenReadCount);
    }

    [Fact]
    public void Slash_and_backslash_spellings_of_a_subfolder_name_share_one_cache_entry_and_one_suspect_entry()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("sub/Plain.dll", Plain());
        store.Write("sub/Patched.dll", Patched());
        store.Write("sub/Oxide.Core.dll", FakeOxideCore.Build());
        var diagnostics = new DiagnosticList();
        var loader = new AssemblyLoader(store, diagnostics);

        var first = loader.LoadOriginal("sub\\Plain.dll", store);
        var second = loader.LoadOriginal("sub/Plain.dll", store);
        Assert.Null(loader.LoadOriginal("sub\\Patched.dll", store));
        Assert.Null(loader.LoadOriginal("./sub/Patched.dll", store));

        Assert.NotNull(first);
        Assert.Same(first, second);
        Assert.True(store.Exists("sub/Plain_Original.dll"));
        Assert.True(loader.IsSuspect("sub/Patched.dll"));
        Assert.True(loader.IsSuspect("sub\\Patched.dll"));
        Assert.True(loader.IsSuspect("./sub/Patched.dll"));
        Assert.Single(diagnostics.Items);
    }

    [Fact]
    public void Loading_an_original_by_its_own_name_does_not_make_an_original_of_the_original()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Plain_Original.dll", Plain());
        var diagnostics = new DiagnosticList();
        var loader = new AssemblyLoader(store, diagnostics);

        Assert.NotNull(loader.LoadOriginal("Plain_Original.dll", store));

        Assert.False(store.Exists("Plain_Original_Original.dll"));
        Assert.Equal(["Plain_Original.dll"], store.EnumerateFiles("*").ToArray());
        Assert.Empty(diagnostics.Items);
    }

    [Fact]
    public void Loading_an_X_Original_name_that_is_missing_reports_it_missing_without_creating_anything()
    {
        var store = new InMemoryAssemblyStore();
        var diagnostics = new DiagnosticList();

        Assert.Null(new AssemblyLoader(store, diagnostics).LoadOriginal("Plain_Original.dll", store));

        Assert.Equal(DiagnosticCodes.AssemblyMissing, Assert.Single(diagnostics.Items).Code);
        Assert.Empty(store.EnumerateFiles("*"));
    }

    [Fact]
    public void The_loader_resolver_is_internal_API()
    {
        Assert.Null(typeof(AssemblyLoader).GetProperty("Resolver"));
        Assert.Null(typeof(SourceAssemblyResolver).GetMethod("Register"));
    }
}
