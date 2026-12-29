using Mono.Cecil;
using Xunit;

namespace Oxide.Patcher.Corpus;

public class CorpusSmokeTests
{
    [Fact]
    public void Corpus_compiles_a_class_and_FakeOxideCore_exposes_CallHook_overloads()
    {
        var bytes = CorpusCompiler.Compile(
            "public class A { public int M(int x) { try { return x; } finally { } } }",
            "CorpusA");

        using var module = AssemblyDefinition.ReadAssembly(new MemoryStream(bytes));
        var method = module.MainModule.GetType("A").Methods.Single(m => m.Name == "M");
        Assert.False(string.IsNullOrWhiteSpace(IlAssert.Dump(method)));

        using var core = AssemblyDefinition.ReadAssembly(new MemoryStream(FakeOxideCore.Build()));
        var iface = core.MainModule.GetType("Oxide.Core.Interface");
        Assert.NotNull(iface);

        var callHooks = iface.Methods.Where(m => m.IsStatic && m.Name == "CallHook").ToList();
        var nonArray = callHooks.Where(m => !m.Parameters.Any(p => p.ParameterType.IsArray)).ToList();
        Assert.Equal(Enumerable.Range(1, 9), nonArray.Select(m => m.Parameters.Count).Order());
        Assert.Single(callHooks, m => m.Parameters.Any(p => p.ParameterType.IsArray));

        var deprecated = iface.Methods.Where(m => m.IsStatic && m.Name == "CallDeprecatedHook").ToList();
        var deprecatedNonArray = deprecated.Where(m => !m.Parameters.Any(p => p.ParameterType.IsArray)).ToList();
        Assert.Equal(Enumerable.Range(3, 9), deprecatedNonArray.Select(m => m.Parameters.Count).Order());
        Assert.Equal("System.DateTime", deprecatedNonArray[0].Parameters[2].ParameterType.FullName);
        Assert.Single(deprecated, m => m.Parameters.Any(p => p.ParameterType.IsArray));
    }

    [Fact]
    public void IlAssert_MethodIs_matches_dump_lines()
    {
        var bytes = CorpusCompiler.Compile("public class B { public int M(int x) { return x; } }", "CorpusB");
        using var module = AssemblyDefinition.ReadAssembly(new MemoryStream(bytes));
        var method = module.MainModule.GetType("B").Methods.Single(m => m.Name == "M");

        var lines = IlAssert.Dump(method).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        IlAssert.MethodIs(method, lines);
        Assert.ThrowsAny<Exception>(() => IlAssert.MethodIs(method, "nop"));
    }

    [Fact]
    public void CorpusCompiler_accepts_assembly_references()
    {
        var lib = CorpusCompiler.Compile("public class Lib { public static int Twice(int x) { return x * 2; } }", "Lib");
        var app = CorpusCompiler.Compile("public class App { public int M() { return Lib.Twice(2); } }", "App", lib);
        Assert.NotEmpty(app);
    }

    [Fact]
    public void CorpusCompiler_references_System_Runtime_not_the_implementation_assembly()
    {
        var bytes = CorpusCompiler.Compile("public class C { public object M() { return new object(); } }", "CorpusC");
        using var module = AssemblyDefinition.ReadAssembly(new MemoryStream(bytes));
        var names = module.MainModule.AssemblyReferences.Select(r => r.Name).ToList();
        Assert.Contains("System.Runtime", names);
        Assert.DoesNotContain("System.Private.CoreLib", names);
    }
}
