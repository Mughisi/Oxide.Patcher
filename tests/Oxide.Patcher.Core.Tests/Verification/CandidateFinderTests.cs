using Mono.Cecil;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Models;
using Oxide.Patcher.Verification.Review;
using Xunit;
using static Oxide.Patcher.Patching.PatchEngineFixture;
using static Oxide.Patcher.Verification.ReanchorFixture;

namespace Oxide.Patcher.Verification;

/// <summary>
/// Candidates for a hook whose method is gone: moved to another type, renamed, exposure changed, similar body.
/// </summary>
public sealed class CandidateFinderTests
{
    private const string _oldGame = """
        public class Game
        {
            public static void A() { }
            public static void B() { }
            public static void Anchor() { }
            public void Spawn(int count) { A(); B(); Anchor(); A(); B(); }
            public void Unrelated() { }
        }
        """;

    private static AssemblyDefinition Compile(string source) => AssemblyDefinition.ReadAssembly(new MemoryStream(CorpusCompiler.Compile(source, "Game")));

    private static SimpleHook SpawnHook()
    {
        var old = Compile(_oldGame).MainModule.GetType("Game").Methods.Single(m => m.Name == "Spawn");
        var index = IndexOfCall(old, "Anchor");

        return Simple(Assembly, "Game", Signature("Spawn", parameters: "System.Int32"), "OnSpawn", index) with
        {
            MsilHash = MethodHasher.Hash(old),
            ContextFingerprint = ContextFingerprint.Compute(old, index),
        };
    }

    [Fact]
    public void Candidates_find_the_same_signature_in_another_type()
    {
        var updated = Compile("""
            public class Game { public static void A() { } public static void B() { } public static void Anchor() { } public void Unrelated() { } }
            public class Spawner { public void Spawn(int count) { Game.B(); } }
            """);

        var candidates = new CandidateFinder().Find(SpawnHook(), updated);

        var top = candidates[0];
        Assert.Equal("Spawner", top.TypeName);
        Assert.Equal(new MethodSignature(MethodExposure.Public, "System.Void", "Spawn", ["System.Int32"]), top.Signature);
        Assert.InRange(top.Confidence, 0.5, 0.95);
        Assert.False(string.IsNullOrEmpty(top.Reason));
        Assert.DoesNotContain(candidates, c => c.Signature.Name == "Unrelated");
    }

    [Fact]
    public void Candidates_find_a_renamed_method_with_an_identical_fingerprint()
    {
        var updated = Compile("""
            public class Game
            {
                public static void A() { }
                public static void B() { }
                public static void Anchor() { }
                public void SpawnEntities(int count) { A(); B(); Anchor(); A(); B(); }
                public void Unrelated() { }
            }
            """);

        var candidates = new CandidateFinder().Find(SpawnHook(), updated);

        var top = candidates[0];
        Assert.Equal("Game", top.TypeName);
        Assert.Equal("SpawnEntities", top.Signature.Name);
        Assert.True(top.Confidence >= 0.9);
        Assert.Contains("identical", top.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Candidates_find_a_renamed_method_with_a_similar_body()
    {
        var updated = Compile("""
            public class Game
            {
                public static void A() { }
                public static void B() { }
                public static void Anchor() { }
                public void SpawnMany(int count) { B(); B(); A(); B(); A(); B(); Anchor(); A(); B(); }
                public void Unrelated() { }
            }
            """);

        var candidates = new CandidateFinder().Find(SpawnHook(), updated);

        var top = Assert.Single(candidates);
        Assert.Equal("SpawnMany", top.Signature.Name);
        Assert.InRange(top.Confidence, 0.1, 0.8);
        Assert.Contains("context", top.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Candidates_find_the_method_when_only_its_exposure_or_parameters_changed()
    {
        var updated = Compile("""
            public class Game
            {
                public static void A() { }
                public static void B() { }
                public static void Anchor() { }
                internal void Spawn(int count) { B(); }
                public void Spawn(long count) { A(); }
            }
            """);

        var candidates = new CandidateFinder().Find(SpawnHook(), updated);

        Assert.Equal(2, candidates.Length);
        Assert.Equal(MethodExposure.Internal, candidates[0].Signature.Exposure);
        Assert.Equal(["System.Int64"], candidates[1].Signature.Parameters);
        Assert.True(candidates[0].Confidence > candidates[1].Confidence);
    }

    [Fact]
    public void Candidates_are_empty_when_nothing_resembles_the_method_and_in_a_stable_order_otherwise()
    {
        var nothing = Compile("public class Game { public void Other() { } }");
        var several = """
            public class Game { public static void A() { } public static void B() { } public static void Anchor() { } }
            public class Zed { public void Spawn(int count) { } }
            public class Alpha { public void Spawn(int count) { } }
            """;

        Assert.Empty(new CandidateFinder().Find(SpawnHook(), nothing));
        var first = new CandidateFinder().Find(SpawnHook(), Compile(several));
        var second = new CandidateFinder().Find(SpawnHook(), Compile(several));
        Assert.Equal(["Alpha", "Zed"], first.Select(c => c.TypeName));
        Assert.Equal(first, second);
    }
}
