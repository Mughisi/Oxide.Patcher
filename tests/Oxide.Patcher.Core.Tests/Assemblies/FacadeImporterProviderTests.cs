using System.Runtime.InteropServices;
using Mono.Cecil;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Diagnostics;
using Xunit;

namespace Oxide.Patcher.Assemblies;

public sealed class FacadeImporterProviderTests
{
    private static string RuntimeDirectory => RuntimeEnvironment.GetRuntimeDirectory();

    private static AssemblyDefinition? LoadCorpusModule(out InMemoryAssemblyStore store)
    {
        store = new InMemoryAssemblyStore();
        store.Write("Corpus.dll", CorpusCompiler.Compile("public class A { public string M(string s) { return s; } }", "Corpus"));
        store.Write("System.Runtime.dll", File.ReadAllBytes(Path.Combine(RuntimeDirectory, "System.Runtime.dll")));

        return new AssemblyLoader(store, new DiagnosticList()).LoadOriginal("Corpus.dll", null);
    }

    [Fact]
    public void Imported_framework_types_keep_pointing_at_the_facade_the_module_already_references()
    {
        var module = LoadCorpusModule(out _)!.MainModule;
        Assert.Contains(module.AssemblyReferences, r => r.Name == "System.Runtime");
        var before = module.AssemblyReferences.Select(r => r.Name).Order().ToArray();
        using var coreLib = AssemblyDefinition.ReadAssembly(Path.Combine(RuntimeDirectory, "System.Private.CoreLib.dll"));

        var imported = module.ImportReference(coreLib.MainModule.GetType("System.String"));

        Assert.Equal("System.Runtime", imported.Scope.Name);
        var after = module.AssemblyReferences.Select(r => r.Name).Order().ToArray();
        Assert.DoesNotContain("mscorlib", after);
        Assert.DoesNotContain("System.Private.CoreLib", after);
        Assert.Equal(before, after);
    }

    [Fact]
    public void A_type_from_an_assembly_that_is_not_the_private_core_library_keeps_its_own_scope()
    {
        var module = LoadCorpusModule(out _)!.MainModule;
        using var oxide = AssemblyDefinition.ReadAssembly(new MemoryStream(FakeOxideCore.Build()));

        var imported = module.ImportReference(oxide.MainModule.GetType("Oxide.Core.Interface"));

        Assert.Equal("Oxide.Core", imported.Scope.Name);
    }

    [Fact]
    public void Importing_without_a_resolvable_facade_falls_back_to_the_default_scope()
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Corpus.dll", CorpusCompiler.Compile("public class A { public string M(string s) { return s; } }", "Corpus"));
        var module = new AssemblyLoader(store, new DiagnosticList()).LoadOriginal("Corpus.dll", null)!.MainModule;
        using var coreLib = AssemblyDefinition.ReadAssembly(Path.Combine(RuntimeDirectory, "System.Private.CoreLib.dll"));

        var imported = module.ImportReference(coreLib.MainModule.GetType("System.String"));

        Assert.Equal("System.Private.CoreLib", imported.Scope.Name);
    }
}
