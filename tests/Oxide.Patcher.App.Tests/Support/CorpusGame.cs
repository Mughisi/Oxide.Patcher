using System.Buffers.Binary;
using System.Reflection;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Support;

/// <summary>
/// A tiny game on disk for the service tests: a folder with <c>Game.dll</c> (compiled with Roslyn), a stand-in <c>Oxide.Core.dll</c> and the
/// <c>System.Runtime.dll</c> reference assembly, and hooks for it. The Roslyn helpers come from the Core test project.
/// </summary>
internal static class CorpusGame
{
    public const string AssemblyFile = "Game.dll";

    public const string TypeName = "Game.Player";

    private const string _source = """
        namespace Game
        {
            public class Player
            {
                public int Health;
                public void Update() { Health++; }
                public int Heal(int amount) { Health += amount; return Health; }
            }
        }
        """;

    /// <summary>
    /// Writes the game into <paramref name="folder"/>; <paramref name="withOxideCore"/> false leaves Oxide.Core.dll out.
    /// </summary>
    public static void Write(string folder, bool withOxideCore = true)
    {
        Directory.CreateDirectory(folder);
        var oxideCore = FakeOxideCore.Build();
        if (withOxideCore)
        {
            File.WriteAllBytes(Path.Combine(folder, "Oxide.Core.dll"), oxideCore);
        }

        File.WriteAllBytes(Path.Combine(folder, "System.Runtime.dll"), File.ReadAllBytes(Path.Combine(ReferenceDirectory(), "System.Runtime.dll")));
        File.WriteAllBytes(Path.Combine(folder, AssemblyFile), CorpusCompiler.Compile(_source, "Game", oxideCore));
    }

    /// <summary>
    /// Replaces <c>Game.dll</c> in <paramref name="folder"/> with a newer vanilla build of the game, as a game update does; nothing else is touched.
    /// </summary>
    public static void WriteNewerBuild(string folder) =>
        File.WriteAllBytes(Path.Combine(folder, AssemblyFile), CorpusCompiler.Compile(_source.Replace("public int Health;", "public int Health; public int Armor;", StringComparison.Ordinal), "Game", FakeOxideCore.Build()));

    /// <summary>
    /// Replaces <paramref name="file"/> with a build whose <c>Update</c> and <c>Heal</c> have a statement more in front, so that everything after it moves (a
    /// game update that changes a hooked method). The write time is moved on, so that the change does not depend on the clock of the file system.
    /// </summary>
    public static void WriteUpdatedBuild(string folder, string file = AssemblyFile)
    {
        var source = _source
            .Replace("Health++;", "Health--; Health++;", StringComparison.Ordinal)
            .Replace("Health += amount;", "Health++; Health += amount;", StringComparison.Ordinal);
        Replace(Path.Combine(folder, file), CorpusCompiler.Compile(source, "Game", FakeOxideCore.Build()));
    }

    /// <summary>
    /// Replaces <c>Game.dll</c> with a build in which <c>Heal</c> is called <c>Mend</c> and is otherwise the same (a game update that renames a hooked method).
    /// </summary>
    public static void WriteRenamedBuild(string folder) =>
        Replace(
            Path.Combine(folder, AssemblyFile),
            CorpusCompiler.Compile(_source.Replace("public int Heal(", "public int Mend(", StringComparison.Ordinal), "Game", FakeOxideCore.Build()));

    /// <summary>
    /// Replaces <c>Game.dll</c> with a build whose <c>Heal</c> only returns, so that it is too short for the indexes it had.
    /// </summary>
    public static void WriteShortenedBuild(string folder) =>
        Replace(
            Path.Combine(folder, AssemblyFile),
            CorpusCompiler.Compile(_source.Replace("Health += amount; return Health;", "return 0;", StringComparison.Ordinal), "Game", FakeOxideCore.Build()));

    /// <summary>
    /// Replaces <c>Game.dll</c> with a build that calls into Oxide already, as a patched file does.
    /// </summary>
    public static void WritePatchedBuild(string folder) =>
        Replace(
            Path.Combine(folder, AssemblyFile),
            CorpusCompiler.Compile(_source.Replace("Health++;", "Oxide.Core.Interface.CallHook(\"OnUpdate\"); Health++;", StringComparison.Ordinal), "Game", FakeOxideCore.Build()));

    /// <summary>
    /// Replaces <c>Game.dll</c> with a build that references Oxide.Core without calling into it.
    /// </summary>
    public static void WriteReferencingBuild(string folder) =>
        Replace(
            Path.Combine(folder, AssemblyFile),
            CorpusCompiler.Compile(_source.Replace("public int Health;", "public int Health; public System.Type Hooks() => typeof(Oxide.Core.Interface);", StringComparison.Ordinal), "Game", FakeOxideCore.Build()));

    /// <summary>
    /// Writes <paramref name="stamp"/> into the PE header of <paramref name="file"/> as its <c>TimeDateStamp</c>, which tells one build from another.
    /// </summary>
    public static void SetBuildStamp(string folder, uint stamp, string file = AssemblyFile)
    {
        var path = Path.Combine(folder, file);
        var image = File.ReadAllBytes(path);
        BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan(StampOffset(image)), stamp);
        File.WriteAllBytes(path, image);
    }

    /// <summary>
    /// The <c>TimeDateStamp</c> in the PE header of <paramref name="file"/>.
    /// </summary>
    public static uint BuildStamp(string folder, string file = AssemblyFile)
    {
        var image = File.ReadAllBytes(Path.Combine(folder, file));

        return BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(StampOffset(image)));
    }

    // Eight bytes into the PE header, whose offset is at 0x3C.
    private static int StampOffset(byte[] image) => BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(0x3C)) + 8;

    private static void Replace(string path, byte[] content)
    {
        var written = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.UtcNow;
        File.WriteAllBytes(path, content);
        File.SetLastWriteTimeUtc(path, written.AddMinutes(1));
    }

    /// <summary>
    /// Builds a stand-in Oxide.Core.dll file in <paramref name="folder"/> (not the game folder), for the overlay tests.
    /// </summary>
    public static string WriteOxideCore(string folder)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "Oxide.Core.dll");
        File.WriteAllBytes(path, FakeOxideCore.Build());

        return path;
    }

    public static MethodSignature Update { get; } = new(MethodExposure.Public, "System.Void", "Update", []);

    public static MethodSignature Heal { get; } = new(MethodExposure.Public, "System.Int32", "Heal", ["System.Int32"]);

    public static SimpleHook Simple(string name, MethodSignature signature, int index = 0) =>
        new(HookId.From(AssemblyFile, TypeName, signature, name), name, name, null, null, AssemblyFile, TypeName, signature, "hash", false, null, null, 0, null)
        {
            InjectionIndex = index,
            ReturnBehavior = ReturnBehavior.Continue,
        };

    /// <summary>
    /// A Modify hook that inserts a <c>pop</c> into a method with an empty stack: invalid IL that ILVerify rejects.
    /// </summary>
    public static ModifyHook InvalidModify(string name, MethodSignature signature) =>
        new(HookId.From(AssemblyFile, TypeName, signature, name), name, name, null, null, AssemblyFile, TypeName, signature, "hash", false, null, null, 0, null)
        {
            InjectionIndex = 0,
            Instructions = [new InstructionData("pop", OpType.None, null, false)],
        };

    public static ResolvedProject Project(string? oxideCorePath, params HookDefinition[] hooks) =>
        new LayerMerger().Merge(new Project("Test", "unused", oxideCorePath, [new Layer("base", LayerRole.Base, false, null, [new Manifest(AssemblyFile, [.. hooks], [], [])])]));

    /// <summary>
    /// The folder of the reference assemblies the Roslyn helpers compile against (the Core test assembly records it).
    /// </summary>
    private static string ReferenceDirectory() =>
        typeof(CorpusCompiler).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == "CorpusReferenceDirectory").Value!;
}
