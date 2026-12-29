using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.TypeSystem;
using Oxide.Patcher.Corpus;
using Xunit;

namespace Oxide.Patcher.Decompile.Tests;

public class ScaffoldTests
{
    [Fact]
    public void The_decompiler_package_loads_and_decompiles_one_method()
    {
        var bytes = CorpusCompiler.Compile(
            "public class A { public int Add(int a, int b) { return a + b; } }",
            "ScaffoldA");

        using var peFile = new PEFile("ScaffoldA.dll", new MemoryStream(bytes));
        var resolver = new UniversalAssemblyResolver(null, false, peFile.DetectTargetFrameworkId());
        var decompiler = new CSharpDecompiler(peFile, resolver, new DecompilerSettings());

        var text = decompiler.DecompileTypeAsString(new FullTypeName("A"));

        Assert.Contains("return a + b;", text);
    }
}
