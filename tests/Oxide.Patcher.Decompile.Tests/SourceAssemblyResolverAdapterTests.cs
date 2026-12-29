using ICSharpCode.Decompiler.Metadata;
using Oxide.Patcher.Assemblies;
using Xunit;

namespace Oxide.Patcher.Decompile.Tests;

public class SourceAssemblyResolverAdapterTests
{
    private static readonly byte[] _lib = TestGame.Compile("public class L { }", "Lib");

    private static SourceAssemblyResolverAdapter Adapter(params (string Path, byte[] Image)[] files)
    {
        var store = new InMemoryAssemblyStore();
        foreach (var (path, image) in files)
        {
            store.Write(path, image);
        }

        return new SourceAssemblyResolverAdapter(store);
    }

    [Fact]
    public void An_assembly_in_the_root_wins_over_the_same_name_in_a_runtime_folder()
    {
        var adapter = Adapter(("shared/Microsoft.NETCore.App/9.0.0/Lib.dll", _lib), ("Lib.dll", _lib));

        var found = adapter.Resolve(new Reference("Lib"));

        Assert.Equal("Lib.dll", found!.FileName);
    }

    [Fact]
    public void The_dll_is_tried_before_the_exe_and_the_exe_is_used_when_it_is_alone()
    {
        var both = Adapter(("Lib.exe", _lib), ("Lib.dll", _lib));
        var exeOnly = Adapter(("Lib.exe", _lib));

        Assert.Equal("Lib.dll", both.Resolve(new Reference("Lib"))!.FileName);
        Assert.Equal("Lib.exe", exeOnly.Resolve(new Reference("Lib"))!.FileName);
    }

    [Fact]
    public void The_newest_runtime_folder_wins_and_versions_compare_as_numbers()
    {
        var adapter = Adapter(
            ("shared/Microsoft.NETCore.App/9.0.0/Lib.dll", _lib),
            ("shared/Microsoft.NETCore.App/10.0.1/Lib.dll", _lib),
            ("shared/Microsoft.NETCore.App/8.0.4/Lib.dll", _lib));

        var found = adapter.Resolve(new Reference("Lib"));

        Assert.Equal("shared/Microsoft.NETCore.App/10.0.1/Lib.dll", found!.FileName);
    }

    [Fact]
    public void A_runtime_folder_below_one_platform_folder_is_searched_too()
    {
        var adapter = Adapter(("win-x64/shared/Microsoft.NETCore.App/9.0.0/Lib.dll", _lib));

        Assert.Equal("win-x64/shared/Microsoft.NETCore.App/9.0.0/Lib.dll", adapter.Resolve(new Reference("Lib"))!.FileName);
    }

    [Fact]
    public void A_name_that_is_missing_or_not_an_assembly_resolves_to_null()
    {
        var adapter = Adapter(("Broken.dll", [1, 2, 3]));

        Assert.Null(adapter.Resolve(new Reference("Nope")));
        Assert.Null(adapter.Resolve(new Reference("Broken")));
    }

    [Fact]
    public void Each_file_is_read_once_and_the_cache_ignores_case()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Lib.dll", _lib);
        var adapter = new SourceAssemblyResolverAdapter(store);

        var first = adapter.Resolve(new Reference("Lib"));
        var second = adapter.Resolve(new Reference("LIB"));

        Assert.NotNull(first);
        Assert.Same(first, second);
        Assert.Equal(1, store.OpenReadCount);
    }

    private sealed class Reference(string name) : IAssemblyReference
    {
        public string Name => name;

        public string FullName => name;

        public Version? Version => null;

        public string? Culture => null;

        public byte[]? PublicKeyToken => null;

        public bool IsWindowsRuntime => false;

        public bool IsRetargetable => false;
    }
}
