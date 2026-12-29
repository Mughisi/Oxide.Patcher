using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Models;
using Oxide.Patcher.Verification.Review;
using static Oxide.Patcher.Patching.PatchEngineFixture;

namespace Oxide.Patcher.Verification;

/// <summary>
/// The synthetic "game update" corpus of the re-anchoring tests: a class <c>Game</c> whose method <c>Run</c> calls static marker methods, compiled
/// before and after an update. The hook's anchor is the <c>call Game::Anchor()</c> instruction, so where it must land in the new body is known exactly.
/// </summary>
internal static class ReanchorFixture
{
    public const string Assembly = "Game.dll";

    /// <summary>
    /// The class with the markers and <c>Run</c> holding <paramref name="run"/>; <paramref name="members"/> adds members.
    /// </summary>
    public static string Game(string run, string members = "") => $$"""
        public class Game
        {
            public static bool Flag;
            public static void A() { }
            public static void B() { }
            public static void C() { }
            public static void D() { }
            public static void E() { }
            public static void F() { }
            public static void X() { }
            public static void Y() { }
            public static void Anchor() { }
            public static void Use(int n) { }
            public static int K() { return 3; }
            {{members}}
            public void Run() { {{run}} }
        }
        """;

    /// <summary>
    /// Compiles <paramref name="source"/> and returns its method <paramref name="type"/>::<paramref name="name"/>; the assembly stays open in memory.
    /// </summary>
    public static MethodDefinition Method(string source, string name = "Run", string type = "Game")
    {
        var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(CorpusCompiler.Compile(source, "Game")));

        return assembly.MainModule.GetType(type).Methods.Single(m => m.Name == name);
    }

    /// <summary>
    /// The index of the <paramref name="occurrence"/>th call to <c>Game::<paramref name="callee"/></c> in <paramref name="instructions"/>.
    /// </summary>
    public static int IndexOfCall(IReadOnlyList<Instruction> instructions, string callee, int occurrence = 0)
    {
        var seen = 0;
        for (var i = 0; i < instructions.Count; i++)
        {
            if (instructions[i].OpCode.Code == Code.Call && instructions[i].Operand is MethodReference { Name: var name, DeclaringType.Name: "Game" } && name == callee && seen++ == occurrence)
            {
                return i;
            }
        }

        throw new InvalidOperationException($"No call {occurrence} to {callee}.");
    }

    public static int IndexOfCall(MethodDefinition method, string callee, int occurrence = 0) => IndexOfCall([.. method.Body.Instructions], callee, occurrence);

    /// <summary>
    /// A Simple hook on <c>Game::Run</c> at <paramref name="index"/> with the context fingerprint of <paramref name="old"/> at that index.
    /// </summary>
    public static SimpleHook HookAt(MethodDefinition old, int index, string name = "OnAnchor") =>
        Simple(Assembly, "Game", Signature("Run"), name, index) with { ContextFingerprint = ContextFingerprint.Compute(old, index), MsilHash = MethodHasher.Hash(old) };
}
