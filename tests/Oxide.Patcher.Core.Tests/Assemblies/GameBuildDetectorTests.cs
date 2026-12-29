using Mono.Cecil;
using Oxide.Patcher.Corpus;
using Xunit;

namespace Oxide.Patcher.Assemblies;

public sealed class GameBuildDetectorTests
{
    private static AssemblyDefinition Read(string source) =>
        AssemblyDefinition.ReadAssembly(new MemoryStream(CorpusCompiler.Compile(source, "Game")));

    [Fact]
    public void GameBuildDetector_returns_the_assembly_version_and_the_BuildId_attribute_when_present()
    {
        using var versionOnly = Read("[assembly: System.Reflection.AssemblyVersion(\"1.2.3.4\")] public class A { }");
        using var withBuildId = Read("""
            [assembly: System.Reflection.AssemblyVersion("1.2.3.4")]
            [assembly: BuildId("98765")]
            public sealed class BuildIdAttribute : System.Attribute { public BuildIdAttribute(string value) { } }
            """);

        Assert.Equal("1.2.3.4", GameBuildDetector.Detect(versionOnly));
        Assert.Equal("1.2.3.4+98765", GameBuildDetector.Detect(withBuildId));
    }

    [Fact]
    public void An_assembly_without_a_version_and_without_a_BuildId_has_no_build()
    {
        using var assembly = Read("public class A { }");

        Assert.Null(GameBuildDetector.Detect(assembly));
    }

    [Fact]
    public void A_BuildId_alone_is_returned_when_the_version_is_zero()
    {
        using var assembly = Read("""
            [assembly: BuildId("42")]
            public sealed class BuildIdAttribute : System.Attribute { public BuildIdAttribute(string value) { } }
            """);

        Assert.Equal("0.0.0.0+42", GameBuildDetector.Detect(assembly));
    }

    [Fact]
    public void A_blank_BuildId_is_ignored()
    {
        using var assembly = Read("""
            [assembly: System.Reflection.AssemblyVersion("2.0.0.0")]
            [assembly: BuildId("  ")]
            public sealed class BuildIdAttribute : System.Attribute { public BuildIdAttribute(string value) { } }
            """);

        Assert.Equal("2.0.0.0", GameBuildDetector.Detect(assembly));
    }
}
