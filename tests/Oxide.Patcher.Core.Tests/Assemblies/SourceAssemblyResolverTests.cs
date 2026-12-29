using Mono.Cecil;
using Oxide.Patcher.Corpus;
using Xunit;

namespace Oxide.Patcher.Assemblies;

public sealed class SourceAssemblyResolverTests
{
    private static AssemblyNameReference Name(string name) => new(name, new Version(1, 0, 0, 0));

    private static byte[] Lib(string name, string marker) => CorpusCompiler.Compile($"public class {marker} {{ }}", name);

    [Fact]
    public void Resolver_finds_references_in_the_target_directory_and_in_a_shipped_NETCore_shared_folder()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Game.Core.dll", Lib("Game.Core", "InRoot"));
        store.Write("shared/Microsoft.NETCore.App/8.0.0/Shipped.dll", Lib("Shipped", "InShared"));
        store.Write("linux-x64/shared/Microsoft.NETCore.App/8.0.0/PerPlatform.dll", Lib("PerPlatform", "InPlatform"));
        using var resolver = new SourceAssemblyResolver(store);

        Assert.NotNull(resolver.Resolve(Name("Game.Core")).MainModule.GetType("InRoot"));
        Assert.NotNull(resolver.Resolve(Name("Shipped")).MainModule.GetType("InShared"));
        Assert.NotNull(resolver.Resolve(Name("PerPlatform")).MainModule.GetType("InPlatform"));
    }

    [Fact]
    public void The_target_directory_wins_over_a_shipped_runtime_folder()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Dup.dll", Lib("Dup", "FromRoot"));
        store.Write("shared/Microsoft.NETCore.App/8.0.0/Dup.dll", Lib("Dup", "FromShared"));
        using var resolver = new SourceAssemblyResolver(store);

        Assert.NotNull(resolver.Resolve(Name("Dup")).MainModule.GetType("FromRoot"));
    }

    [Fact]
    public void A_newer_runtime_version_wins_over_an_older_one()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("shared/Microsoft.NETCore.App/8.0.0/Dup.dll", Lib("Dup", "V8"));
        store.Write("shared/Microsoft.NETCore.App/10.0.1/Dup.dll", Lib("Dup", "V10"));
        using var resolver = new SourceAssemblyResolver(store);

        Assert.NotNull(resolver.Resolve(Name("Dup")).MainModule.GetType("V10"));
    }

    [Fact]
    public void An_exe_is_found_too()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Tool.exe", Lib("Tool", "InExe"));
        using var resolver = new SourceAssemblyResolver(store);

        Assert.NotNull(resolver.Resolve(Name("Tool")).MainModule.GetType("InExe"));
    }

    [Fact]
    public void An_unknown_or_corrupt_assembly_throws_the_Cecil_resolution_exception()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Bad.dll", new byte[] { 1, 2, 3 });
        using var resolver = new SourceAssemblyResolver(store);

        Assert.Throws<AssemblyResolutionException>(() => resolver.Resolve(Name("Nope")));
        Assert.Throws<AssemblyResolutionException>(() => resolver.Resolve(Name("Bad")));
    }

    [Fact]
    public void A_resolved_assembly_is_cached_and_read_once()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Lib.dll", Lib("Lib", "T"));
        using var resolver = new SourceAssemblyResolver(store);

        var first = resolver.Resolve(Name("Lib"));
        var reads = store.OpenReadCount;
        var second = resolver.Resolve(new AssemblyNameReference("LIB", new Version(9, 9)));

        Assert.Same(first, second);
        Assert.Equal(reads, store.OpenReadCount);
    }

    [Fact]
    public void A_registered_assembly_is_returned_instead_of_the_file()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Lib.dll", Lib("Lib", "OnDisk"));
        using var resolver = new SourceAssemblyResolver(store);
        using var pristine = AssemblyDefinition.ReadAssembly(new MemoryStream(Lib("Lib", "Pristine")));

        resolver.Register(pristine);

        Assert.Same(pristine, resolver.Resolve(Name("Lib")));
        Assert.Equal(0, store.OpenReadCount);
    }

    [Fact]
    public void Disposing_the_resolver_does_not_break_assemblies_that_use_it()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Lib.dll", Lib("Lib", "T"));
        var resolver = new SourceAssemblyResolver(store);
        var first = resolver.Resolve(Name("Lib"));

        resolver.Dispose();

        Assert.Same(first, resolver.Resolve(Name("Lib")));
    }
}
