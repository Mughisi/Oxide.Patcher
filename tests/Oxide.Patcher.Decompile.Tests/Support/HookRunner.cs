using System.Reflection;
using System.Runtime.Loader;
using Microsoft.Extensions.Logging.Abstractions;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.Decompile.Tests;

/// <summary>
/// Puts a Simple hook into a small game assembly with the real patch engine and runs the patched method. The game calls <c>Use(n)</c>, which logs
/// the number; the hook logs 999. The log says when the hook ran, whatever the map claims.
/// </summary>
internal sealed class HookRunner
{
    // A separate assembly: the engine refuses a game that already calls Oxide.
    private const string _log = """
        public static class HookLog
        {
            public static string Text = "";
            public static void Write(int value) { Text += (Text.Length == 0 ? "" : " ") + value.ToString(); }
        }
        """;

    private const string _core = """
        namespace Oxide.Core
        {
            public static class Interface
            {
                public static object CallHook(string name) { HookLog.Write(999); return null; }
            }
        }
        """;

    private static readonly Lazy<byte[]> _logImage = new(() => CorpusCompiler.Compile(_log, "HookLog"));
    private static readonly Lazy<byte[]> _coreImage = new(() => CorpusCompiler.Compile(_core, "Oxide.Core", _logImage.Value));

    private readonly byte[] _image;

    /// <summary>
    /// Compiles the game.
    /// </summary>
    /// <param name="members">The static members of the class <c>Game</c>; they can call <c>Use</c>.</param>
    /// <param name="optimized">Whether to compile like a shipped game.</param>
    public HookRunner(string members, bool optimized)
    {
        var source = $"using System; using System.Collections.Generic; public class Game {{ public static void Use(int x) {{ HookLog.Write(x); }} {members} }}";
        _image = optimized ? TestGame.CompileOptimized(source, "Game", _logImage.Value) : TestGame.Compile(source, "Game", _logImage.Value);
    }

    /// <summary>
    /// The method as Cecil reads it.
    /// </summary>
    public MethodDefinition Method(string name) =>
        AssemblyDefinition.ReadAssembly(new MemoryStream(_image)).MainModule.GetType("Game").Methods.Single(m => m.Name == name);

    /// <summary>
    /// Decompiles a method.
    /// </summary>
    public async Task<DecompiledMethod> DecompileAsync(string name, CancellationToken ct)
    {
        using var session = new DecompilerSession(Folder());
        var result = await session.DecompileAsync(TestGame.KeyOf(_image, "Game.dll", "Game", name), ct);

        return result.Method ?? throw new InvalidOperationException(result.Message);
    }

    /// <summary>
    /// Injects the hook at an index of the original body (none for null), runs the method and returns the log; the name of the exception ends it when the
    /// method throws or the runtime rejects it.
    /// </summary>
    public async Task<string> RunAsync(string name, int? index, object?[] arguments, CancellationToken ct)
    {
        var store = Folder();
        if (index is { } position)
        {
            var signature = MethodSignatures.Of(Method(name));
            var hook = new SimpleHook(HookId.From("Game.dll", "Game", signature, "Test"), "Test", "Test", null, null, "Game.dll", "Game", signature, "hash", false, null, null, 0, null)
            {
                InjectionIndex = position,
                IndexBase = IndexBase.Original,
            };
            var project = new LayerMerger().Merge(new Project("Test", "unused", null, [new Layer("base", LayerRole.Base, false, null, [new Manifest("Game.dll", [hook], [], [])])]));
            var engine = new PatchEngine([new SimpleHookApplier()], new ModifierApplier(), new FieldInjector(), NullLogger<PatchEngine>.Instance);
            var report = await engine.PatchAsync(project, new PatchOptions(), store, store, null, ct);
            if (report.Hooks.Single() is { Outcome: not HookOutcome.Applied } failed)
            {
                throw new InvalidOperationException(failed.Reason);
            }
        }

        var context = new AssemblyLoadContext(null, isCollectible: true);
        try
        {
            var hookLog = context.LoadFromStream(store.OpenRead("HookLog.dll"));
            context.LoadFromStream(store.OpenRead("Oxide.Core.dll"));
            var game = context.LoadFromStream(store.OpenRead("Game.dll"));
            string? thrown = null;
            try
            {
                game.GetType("Game")!.GetMethod(name)!.Invoke(null, arguments);
            }
            catch (TargetInvocationException ex)
            {
                thrown = ex.InnerException!.GetType().Name;
            }

            var log = (string)hookLog.GetType("HookLog")!.GetField("Text")!.GetValue(null)!;

            return thrown is null ? log : $"{log} {thrown}".Trim();
        }
        finally
        {
            context.Unload();
        }
    }

    private InMemoryAssemblyStore Folder() =>
        TestGame.Folder(("Game.dll", _image), ("Oxide.Core.dll", _coreImage.Value), ("HookLog.dll", _logImage.Value), ("System.Collections.dll", TestGame.Reference("System.Collections.dll")));
}
