using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;
using Xunit;
using static Oxide.Patcher.Patching.PatchEngineFixture;

namespace Oxide.Patcher.Verification;

/// <summary>
/// A corpus assembly is patched by the engine with verification on (hooks of every kind, modifiers and a new field), then loaded and run, and its behaviour is checked
/// against one expected transcript. CoreCLR runs it in process through a collectible <see cref="AssemblyLoadContext"/>; Mono runs a small program through the
/// executable named by <c>OXIDE_TEST_MONO</c>.
/// </summary>
public sealed class ExecutionTests
{
    private const string _gameDll = "Game.dll";

    private const string _game = """
        public class Game
        {
            public int Counter;
            private int secret = 7;
            public int Add(int a, int b) { return a + b; }
            public void Touch(string who) { Counter++; }
            public int Five() { return 5; }
            public void Boot() { Counter = 100; }
            private int Hidden() { return secret; }
        }
        """;

    /// <summary>
    /// What both runtimes must print, step by step (see <see cref="RunInProcess"/> and <see cref="_runner"/>).
    /// </summary>
    private static readonly string[] _expected =
    [
        "Add(2,3)=5",
        "call OnAdd(Game,2,3)",
        "Add(2,3) with hook result 42=42",
        "Touch: Counter=1",
        "call OnTouch(x)",
        "Touch blocked: Counter=1",
        "call OnTouch(x)",
        "Five=7",
        "Boot: Counter=100",
        "call Initialize()",
        "Hidden()=7",
        "secret=7",
        "Extra=5",
    ];

    /// <summary>
    /// Uses what the modifiers and the new field added, from compiled C# (not reflection), so the runtime's own access checks see them: the
    /// caller is compiled against the PATCHED game, and loading it fails with a MethodAccessException or FieldAccessException if a modifier did not
    /// reach the output.
    /// </summary>
    private const string _modifierCaller = """
        public static class ModifierCaller
        {
            public static string[] Run(Game game)
            {
                game.Extra = 5;
                return new[] { "Hidden()=" + game.Hidden(), "secret=" + game.secret, "Extra=" + game.Extra };
            }
        }
        """;

    /// <summary>
    /// The same steps as <see cref="RunInProcess"/>, as a program for Mono (compiled against Mono's or Unity's mscorlib).
    /// </summary>
    private const string _runner = """
        using System;
        using Oxide.Core;
        public static class Program
        {
            static string Format(object o) { return o == null ? "null" : o is Game ? "Game" : Convert.ToString(o, System.Globalization.CultureInfo.InvariantCulture); }
            static void Calls()
            {
                foreach (var call in Interface.Calls)
                {
                    var args = new string[call.Length - 1];
                    for (var i = 1; i < call.Length; i++) args[i - 1] = Format(call[i]);
                    Console.WriteLine("call " + call[0] + "(" + string.Join(",", args) + ")");
                }
                Interface.Calls.Clear();
            }
            public static int Main()
            {
                Console.WriteLine("runtime=" + (Type.GetType("Mono.Runtime") != null ? "Mono" : "other"));
                var game = new Game();
                Interface.Result = null;
                Console.WriteLine("Add(2,3)=" + game.Add(2, 3));
                Calls();
                Interface.Result = 42;
                Console.WriteLine("Add(2,3) with hook result 42=" + game.Add(2, 3));
                Interface.Calls.Clear();
                Interface.Result = null;
                game.Touch("x");
                Console.WriteLine("Touch: Counter=" + game.Counter);
                Calls();
                Interface.Result = "stop";
                game.Touch("x");
                Console.WriteLine("Touch blocked: Counter=" + game.Counter);
                Calls();
                Interface.Result = null;
                Console.WriteLine("Five=" + game.Five());
                game.Boot();
                Console.WriteLine("Boot: Counter=" + game.Counter);
                Calls();
                foreach (var line in ModifierCaller.Run(game)) Console.WriteLine(line);
                return 0;
            }
        }
        """;

    /// <summary>
    /// The project: hooks of every kind, two modifiers and a new field, all on <c>Game</c>.
    /// </summary>
    /// <param name="int32">How the field type is written: the assembly that defines <c>System.Int32</c> differs per system library.</param>
    private static ProjectShape ProjectFor(string int32)
    {
        static MethodSignature Sig(string name, string returns = "System.Void", params string[] parameters) => Signature(name, MethodExposure.Public, returns, parameters);
        var add = Sig("Add", "System.Int32", "System.Int32", "System.Int32");
        var touch = Sig("Touch", "System.Void", "System.String");
        var five = Sig("Five", "System.Int32");
        var boot = Sig("Boot");

        return new(
        [
            Simple(_gameDll, "Game", add, "OnAdd") with { ArgumentBehavior = ArgumentBehavior.All, ReturnBehavior = ReturnBehavior.ExitWhenValidType },
            Simple(_gameDll, "Game", touch, "OnTouch") with { ArgumentBehavior = ArgumentBehavior.JustParams, ReturnBehavior = ReturnBehavior.ExitWhenNonNull },
            // Debug build of Five: nop, ldc.i4.5, stloc.0, br.s, ldloc.0, ret: the constant becomes 7.
            Modify(_gameDll, "Game", five, "ModifyFive", 1, [new InstructionData("ldc_i4_7", OpType.None, null, false)]) with { RemoveCount = 1 },
            new InitOxideHook(HookId.From(_gameDll, "Game", boot, "InitOxide"), "InitOxide", "InitOxide", null, null, _gameDll, "Game", boot, "hash", false, null, null, 0, null) { InjectionIndex = 0 },
        ],
        [
            Modifier(_gameDll, ModifierType.Method, "Game", "Hidden", Exposure.Private, Exposure.Public),
            Modifier(_gameDll, ModifierType.Field, "Game", "secret", Exposure.Private, Exposure.Public),
        ],
        [Field(_gameDll, "Game", "Extra", int32)]);
    }

    private sealed record ProjectShape(IReadOnlyList<HookDefinition> Hooks, IReadOnlyList<ModifierDefinition> Modifiers, IReadOnlyList<NewField> Fields);

    private static async Task<EngineStore> PatchAsync(EngineStore store, string int32)
    {
        var shape = ProjectFor(int32);
        var project = Project(Manifest(_gameDll, shape.Hooks, shape.Modifiers, shape.Fields));

        var report = await Run(Engine(), project, store, new PatchOptions(Verify: true));

        Assert.Empty(report.Hooks.Where(h => h.Outcome != HookOutcome.Applied).Select(h => $"{h.Name}: {h.Reason}"));
        Assert.All(report.Modifiers, m => Assert.Equal(HookOutcome.Applied, m.Outcome));
        Assert.Equal(HookOutcome.Applied, Assert.Single(report.Fields).Outcome);
        Assert.Equal(0, report.Problems);
        Assert.Empty(report.Diagnostics);

        return store;
    }

    // ---- CoreCLR ----

    [Fact]
    public async Task Patched_corpus_method_runs_under_CoreCLR_and_calls_the_hook()
    {
        var store = PatchEngineFixture.Store();
        store.Seed("Oxide.Core.dll", FakeOxideCore.Build(recording: true));
        store.Seed(_gameDll, CorpusCompiler.Compile(_game, "Game"));
        await PatchAsync(store, "System.Runtime|System.Int32");

        var caller = CorpusCompiler.Compile(_modifierCaller, "ModifierCaller", store.Read(_gameDll), store.Read("Oxide.Core.dll"));
        var transcript = RunInProcess(store.Read(_gameDll), store.Read("Oxide.Core.dll"), caller, out var unloaded);

        Assert.Equal(_expected, transcript);
        for (var i = 0; i < 10 && unloaded.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.False(unloaded.IsAlive, "the collectible load context was not unloaded");
    }

    /// <summary>
    /// Loads the patched game, the recording Oxide.Core and the compiled modifier caller into a collectible context, runs the steps (the hook
    /// steps by reflection, the modifier steps through the caller) and unloads it.
    /// </summary>
    private static List<string> RunInProcess(byte[] game, byte[] oxideCore, byte[] caller, out WeakReference unloaded)
    {
        var context = new PatchedContext(new Dictionary<string, byte[]> { ["Game"] = game, ["Oxide.Core"] = oxideCore, ["ModifierCaller"] = caller });
        unloaded = new WeakReference(context);
        try
        {
            return Steps(
                context.LoadFromAssemblyName(new AssemblyName("Game")),
                context.LoadFromAssemblyName(new AssemblyName("Oxide.Core")),
                context.LoadFromAssemblyName(new AssemblyName("ModifierCaller")));
        }
        finally
        {
            context.Unload();
        }
    }

    private static List<string> Steps(Assembly gameAssembly, Assembly oxideAssembly, Assembly callerAssembly)
    {
        var type = gameAssembly.GetType("Game", throwOnError: true)!;
        var oxide = oxideAssembly.GetType("Oxide.Core.Interface", throwOnError: true)!;
        var calls = (List<object[]>)oxide.GetField("Calls")!.GetValue(null)!;
        var result = oxide.GetField("Result")!;
        var game = Activator.CreateInstance(type)!;
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        object? Call(string method, params object[] arguments) => type.GetMethod(method, any)!.Invoke(game, arguments);
        int Counter() => (int)type.GetField("Counter")!.GetValue(game)!;
        string Format(object? o) => o is null ? "null" : o.GetType() == type ? "Game" : Convert.ToString(o, CultureInfo.InvariantCulture)!;
        var lines = new List<string>();
        void Calls()
        {
            lines.AddRange(calls.Select(c => $"call {c[0]}({string.Join(",", c.Skip(1).Select(Format))})"));
            calls.Clear();
        }

        result.SetValue(null, null);
        lines.Add($"Add(2,3)={Call("Add", 2, 3)}");
        Calls();
        result.SetValue(null, 42);
        lines.Add($"Add(2,3) with hook result 42={Call("Add", 2, 3)}");
        calls.Clear();
        result.SetValue(null, null);
        Call("Touch", "x");
        lines.Add($"Touch: Counter={Counter()}");
        Calls();
        result.SetValue(null, "stop");
        Call("Touch", "x");
        lines.Add($"Touch blocked: Counter={Counter()}");
        Calls();
        result.SetValue(null, null);
        lines.Add($"Five={Call("Five")}");
        Call("Boot");
        lines.Add($"Boot: Counter={Counter()}");
        Calls();
        lines.AddRange((string[])callerAssembly.GetType("ModifierCaller", throwOnError: true)!.GetMethod("Run")!.Invoke(null, [game])!);

        return lines;
    }

    /// <summary>
    /// A collectible context that loads the patched game and Oxide.Core from bytes; everything else comes from the default context.
    /// </summary>
    private sealed class PatchedContext(Dictionary<string, byte[]> images) : AssemblyLoadContext("patched corpus", isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName assemblyName) =>
            assemblyName.Name is { } name && images.TryGetValue(name, out var image) ? LoadFromStream(new MemoryStream(image)) : null;
    }

    // ---- Mono ----

    [Fact]
    public async Task Patched_corpus_method_runs_under_Mono_when_OXIDE_TEST_MONO_is_set()
    {
        var mono = MonoRuntime.FromEnvironment();
        var mscorlib = File.ReadAllBytes(mono.Mscorlib);

        // The game, the recording Oxide.Core and the program are compiled against Mono's own system library, so Mono runs them as they are.
        var oxideCore = CorpusCompiler.CompileAgainst([FakeOxideCore.Source(recording: true)], "Oxide.Core", [mscorlib], OutputKind.DynamicallyLinkedLibrary);
        var game = CorpusCompiler.CompileAgainst([_game], "Game", [mscorlib], OutputKind.DynamicallyLinkedLibrary, oxideCore);
        var store = new EngineStore();
        store.Seed("mscorlib.dll", mscorlib);
        store.Seed("Oxide.Core.dll", oxideCore);
        store.Seed(_gameDll, game);
        await PatchAsync(store, "mscorlib|System.Int32");
        // The runner is compiled against the PATCHED game: it calls the members the modifiers made public directly.
        var runner = CorpusCompiler.CompileAgainst([_runner, _modifierCaller], "Runner", [mscorlib], OutputKind.ConsoleApplication, store.Read(_gameDll), oxideCore);

        using var folder = new TempDirectory();
        File.WriteAllBytes(Path.Combine(folder.Path, _gameDll), store.Read(_gameDll));
        File.WriteAllBytes(Path.Combine(folder.Path, "Oxide.Core.dll"), oxideCore);
        File.WriteAllBytes(Path.Combine(folder.Path, "Runner.exe"), runner);

        var (exitCode, output, errors) = await mono.RunAsync(Path.Combine(folder.Path, "Runner.exe"), TestContext.Current.CancellationToken);

        Assert.True(exitCode == 0, $"Mono exited with {exitCode}: {errors}");
        Assert.Equal(["runtime=Mono", .. _expected], output);
    }

    // ---- Returns inside try blocks (mscorlib assemblies, the Mono build of Rust) ----

    private const string _guardedGame = """
        public class Holder
        {
            public int Counter;
            public int Guarded(int x) { try { Counter += 10; } finally { Counter++; } return x; }
        }
        """;

    private const string _guardedRunner = """
        using System;
        public static class Program
        {
            public static int Main()
            {
                var holder = new Holder();
                var result = holder.Guarded(5);
                Console.WriteLine("Guarded(5)=" + result);
                Console.WriteLine("Counter=" + holder.Counter);
                return 0;
            }
        }
        """;

    /// <summary>
    /// A ret inside a try is invalid IL: CoreCLR rejects it; Mono runs it but skips the enclosing finally blocks. The engine's relocation makes
    /// the finally block run (the C#-correct behaviour, Counter = 11).
    /// </summary>
    [Fact]
    public async Task A_hooked_method_that_returns_from_a_try_block_runs_its_finally_once_under_Mono_when_OXIDE_TEST_MONO_is_set()
    {
        var mono = MonoRuntime.FromEnvironment();
        var mscorlib = File.ReadAllBytes(mono.Mscorlib);
        var (store, hook) = GuardedGame(mscorlib);

        var report = await Run(Engine(), Project(Manifest(_gameDll, [hook])), store, new PatchOptions(Verify: true));

        Assert.Equal(HookOutcome.Applied, Assert.Single(report.Hooks).Outcome);
        Assert.Equal(0, report.Problems);

        var output = await RunGuardedOnMonoAsync(mono, mscorlib, store.Read(_gameDll), _gameDll);

        // The hook's value is returned and the finally block ran once, as it does for the unpatched method (which returns 5 and counts 11).
        Assert.Equal(["Guarded(5)=99", "Counter=11"], output);
    }

    /// <summary>
    /// The same hook without the relocation (the shape the legacy tool shipped in 18 Rust methods): Mono skips the enclosing finally for a ret in a
    /// try, so Counter stays 10, next to Counter = 11 of the engine's output. Also the unpatched baseline.
    /// </summary>
    [Fact]
    public async Task Mono_skips_the_enclosing_finally_for_a_ret_in_a_try_so_the_relocation_changes_what_runs_when_OXIDE_TEST_MONO_is_set()
    {
        var mono = MonoRuntime.FromEnvironment();
        var mscorlib = File.ReadAllBytes(mono.Mscorlib);
        var (store, hook) = GuardedGame(mscorlib);

        // The baseline: the unpatched method returns 5 and runs its finally (Counter = 10 + 1).
        Assert.Equal(["Guarded(5)=5", "Counter=11"], await RunGuardedOnMonoAsync(mono, mscorlib, store.Read(_gameDll), _gameDll));

        // The hook applied as the legacy tool left it, with the relocation skipped (the same hook the engine test above runs through the engine).
        var legacyShape = HookHarness.Run(_guardedGame, "Holder", "Guarded", [hook], leaveProtectedRegions: false);
        Assert.Equal(HookOutcome.Applied, Assert.Single(legacyShape.Results).Outcome);
        Assert.Contains(legacyShape.Method.Body.Instructions, i => i.OpCode == Mono.Cecil.Cil.OpCodes.Ret && IsInsideAnyTry(legacyShape.Method, i));
        var legacyImage = LegacyShapeForMono(legacyShape.Assembly, mscorlib);

        // Mono skips the enclosing finally block for the ret inside the try: Counter stays 10. The engine's output (above) gives 11.
        Assert.Equal(["Guarded(5)=99", "Counter=10"], await RunGuardedOnMonoAsync(mono, mscorlib, legacyImage, "Harness.dll"));
    }

    /// <summary>
    /// The game of <see cref="_guardedGame"/> compiled against Mono's mscorlib, in a store, and the hook that returns 99 from inside its try block.
    /// </summary>
    private static (EngineStore Store, ModifyHook Hook) GuardedGame(byte[] mscorlib)
    {
        var game = CorpusCompiler.CompileAgainst([_guardedGame], "Game", [mscorlib], OutputKind.DynamicallyLinkedLibrary);
        var store = new EngineStore();
        store.Seed("mscorlib.dll", mscorlib);
        store.Seed(_gameDll, game);
        var guarded = Signature("Guarded", MethodExposure.Public, "System.Int32", "System.Int32");
        var method = store.Assembly(_gameDll).MainModule.GetType("Holder").Methods.Single(m => m.Name == "Guarded");
        // The `leave` that ends the try block: the hook's `ret` is inserted in front of it, inside the block.
        var insideTry = method.Body.Instructions.IndexOf(Assert.Single(method.Body.ExceptionHandlers).TryEnd) - 1;
        var hook = Modify(_gameDll, "Holder", guarded, "ReturnFromTry", insideTry, [new InstructionData("ldc_i4_s", OpType.SByte, "99", false), new InstructionData("ret", OpType.None, null, false)]);

        return (store, hook);
    }

    /// <summary>
    /// Whether the instruction lies inside any try block of the method (the end of a block is exclusive).
    /// </summary>
    private static bool IsInsideAnyTry(Mono.Cecil.MethodDefinition method, Mono.Cecil.Cil.Instruction instruction)
    {
        var instructions = method.Body.Instructions;
        var at = instructions.IndexOf(instruction);

        return method.Body.ExceptionHandlers.Any(handler =>
            at >= instructions.IndexOf(handler.TryStart) && at < (handler.TryEnd is null ? instructions.Count : instructions.IndexOf(handler.TryEnd)));
    }

    /// <summary>
    /// The harness compiles against System.Runtime; Mono needs the same IL against its own mscorlib: the core library reference is pointed at
    /// Mono's mscorlib (name, version and key), the IL is not touched.
    /// </summary>
    private static byte[] LegacyShapeForMono(Mono.Cecil.AssemblyDefinition assembly, byte[] mscorlib)
    {
        using var corlib = Mono.Cecil.AssemblyDefinition.ReadAssembly(new MemoryStream(mscorlib));
        var reference = assembly.MainModule.AssemblyReferences.Single(r => r.Name == "System.Runtime");
        reference.Name = corlib.Name.Name;
        reference.Version = corlib.Name.Version;
        reference.PublicKeyToken = corlib.Name.PublicKeyToken;
        using var output = new MemoryStream();
        assembly.Write(output);

        return output.ToArray();
    }

    /// <summary>
    /// Runs <c>new Holder().Guarded(5)</c> of the given game assembly under Mono (bounded by the runtime's timeout) and returns what it printed.
    /// </summary>
    private static async Task<IReadOnlyList<string>> RunGuardedOnMonoAsync(MonoRuntime mono, byte[] mscorlib, byte[] gameImage, string gameFile)
    {
        var runner = CorpusCompiler.CompileAgainst([_guardedRunner], "Runner", [mscorlib], OutputKind.ConsoleApplication, gameImage);
        using var folder = new TempDirectory();
        File.WriteAllBytes(Path.Combine(folder.Path, gameFile), gameImage);
        File.WriteAllBytes(Path.Combine(folder.Path, "Runner.exe"), runner);

        var (exitCode, output, errors) = await mono.RunAsync(Path.Combine(folder.Path, "Runner.exe"), TestContext.Current.CancellationToken);

        Assert.True(exitCode == 0, $"Mono exited with {exitCode}: {errors}");

        return output;
    }
}
