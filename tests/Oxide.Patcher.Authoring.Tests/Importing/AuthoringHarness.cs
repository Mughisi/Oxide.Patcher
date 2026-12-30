using System.Collections.Immutable;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Authoring.Compiling;
using Oxide.Patcher.Authoring.Importing;
using Oxide.Patcher.Authoring.References;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;
using Oxide.Patcher.Verification.Il;
using Oxide.Patcher.Verification.Models;
using Xunit;

namespace Oxide.Patcher.Authoring.Tests.Importing;

/// <summary>
/// A small game assembly that C# code is put into the way the engine does it: compile against the publicized copy, weave, write back once, move the
/// returns out of protected blocks.
/// </summary>
/// <remarks>
/// The store holds the game, every reference assembly it was compiled against and a stand-in Oxide.Core that records its calls.
/// </remarks>
internal sealed class AuthoringHarness
{
    private const string _gameFile = "Game.dll";

    private static readonly Dictionary<string, byte[]> _libraries = ReadLibraries();
    private static readonly byte[] _oxideCore = FakeOxideCore.Build(recording: true);

    private readonly InMemoryAssemblyStore _store = new();
    private readonly Lazy<SnippetCompiler> _compiler;

    /// <summary>
    /// Compiles the game.
    /// </summary>
    /// <param name="source">The C# source of the game.</param>
    /// <param name="optimize">True compiles it as a released game is; false keeps every local and statement apart.</param>
    public AuthoringHarness(string source, bool optimize = false)
    {
        foreach (var (name, image) in _libraries)
        {
            _store.Write(name, image);
        }

        var game = Compile(source, optimize);
        _store.Write("Oxide.Core.dll", _oxideCore);
        _store.Write(_gameFile, game);
        _compiler = new Lazy<SnippetCompiler>(() => new SnippetCompiler(SnippetReferences.Create(AssemblyPublicizer.Publicize(game, []), [.. _libraries.Values, _oxideCore])));
    }

    /// <summary>
    /// Reads the game anew, to be changed by one test.
    /// </summary>
    public AssemblyDefinition Load() =>
        new AssemblyLoader(_store, new DiagnosticList()).LoadOriginal(_gameFile, null) ?? throw new InvalidOperationException("The game did not load.");

    /// <summary>
    /// The one method with a name in a type.
    /// </summary>
    public static MethodDefinition Method(AssemblyDefinition game, string type, string method) =>
        game.MainModule.GetType(type).Methods.Single(m => m.Name == method);

    /// <summary>
    /// The position of the statement that logs a text: the instruction that loads it.
    /// </summary>
    public static int At(MethodDefinition method, string text) =>
        method.Body.Instructions.IndexOf(method.Body.Instructions.Single(i => i.Operand is string value && value == text));

    /// <summary>
    /// Compiles code for a method; the test fails when it has errors.
    /// </summary>
    public CompiledSnippet Compile(MethodDefinition method, string source, params SnippetLocal[] locals) => Compile(method, CSharpHookMode.Insert, source, locals);

    /// <summary>
    /// Compiles code for a method and a place; the test fails when it has errors.
    /// </summary>
    public CompiledSnippet Compile(MethodDefinition method, CSharpHookMode mode, string source, params SnippetLocal[] locals)
    {
        var compiled = _compiler.Value.Compile(new SnippetRequest(method, mode, [.. source.Split('\n')], ["System", "System.Collections.Generic"], [.. locals]));
        Assert.True(compiled.Body is not null, string.Join('\n', compiled.Diagnostics));

        return compiled;
    }

    /// <summary>
    /// Compiles code and imports it in front of an instruction.
    /// </summary>
    public ImportResult Import(ILWeaver weaver, MethodDefinition method, int at, string source, params SnippetLocal[] locals)
    {
        using var compiled = Compile(method, source, locals);
        weaver.Pointer = at;

        return SnippetImporter.Import(weaver, method, compiled, [.. locals]);
    }

    /// <summary>
    /// Compiles code and puts it in place of a number of instructions.
    /// </summary>
    public ImportResult Replace(ILWeaver weaver, MethodDefinition method, int at, int count, string source, params SnippetLocal[] locals)
    {
        using var compiled = Compile(method, CSharpHookMode.Replace, source, locals);
        weaver.Pointer = at;

        return SnippetImporter.Replace(weaver, method, compiled, [.. locals], count);
    }

    /// <summary>
    /// Compiles code and puts it in place of the whole body.
    /// </summary>
    public ImportResult ReplaceBody(ILWeaver weaver, MethodDefinition method, string source, params SnippetLocal[] locals)
    {
        using var compiled = Compile(method, CSharpHookMode.ReplaceBody, source, locals);

        return SnippetImporter.ReplaceBody(weaver, method, compiled, [.. locals]);
    }

    /// <summary>
    /// Applies a hook of another kind to a method, as the engine does after a C# hook.
    /// </summary>
    public HookResult Apply(AssemblyDefinition game, MethodDefinition method, ILWeaver weaver, HookDefinition hook)
    {
        var diagnostics = new DiagnosticList();
        var loader = new AssemblyLoader(_store, diagnostics);
        var oxide = OxideInterface.Load(loader.LoadOriginal("Oxide.Core.dll", null)!);
        var context = new HookApplyContext(game, method, weaver, oxide, loader, new Dictionary<HookId, HookDefinition> { [hook.Id] = hook }, diagnostics);
        IHookApplier applier = hook is ModifyHook ? new ModifyHookApplier() : new SimpleHookApplier();

        return applier.Apply(hook, context);
    }

    /// <summary>
    /// Puts code in front of the statement that logs <paramref name="before"/>; the test fails when it cannot go there or makes the method invalid.
    /// </summary>
    public WovenGame Weave(string type, string method, string before, string source, params SnippetLocal[] locals)
    {
        var game = Load();
        var target = Method(game, type, method);
        var weaver = new ILWeaver(target.Body, target.Module);
        var result = Import(weaver, target, At(target, before), source, locals);
        Assert.Null(result.Problem);

        return Finish(game, target, weaver);
    }

    /// <summary>
    /// Writes a weaver back as the engine does; the test fails when the method has errors it did not have before.
    /// </summary>
    public WovenGame Finish(AssemblyDefinition game, MethodDefinition method, ILWeaver weaver)
    {
        var known = Verify(game, method).Select(error => error.Code).ToList();
        weaver.Apply(method.Body);
        ProtectedRegions.LeaveProtectedRegionsBeforeReturning(method, out var unmovable);
        var errors = Verify(game, method).Where(error => !known.Contains(error.Code)).ToList();
        Assert.True(errors.Count == 0, string.Join('\n', errors.Select(error => error.Message)) + "\n" + IlAssert.DumpFull(method));
        Assert.Equal(0, unmovable);

        using var image = new MemoryStream();
        game.Write(image, new WriterParameters { DeterministicMvid = true });

        return new WovenGame(method, image.ToArray(), _oxideCore);
    }

    /// <summary>
    /// The game as it was compiled, to compare with.
    /// </summary>
    public WovenGame Unchanged(string type, string method)
    {
        var game = Load();
        var target = Method(game, type, method);

        return Finish(game, target, new ILWeaver(target.Body, target.Module));
    }

    private ImmutableArray<VerifierError> Verify(AssemblyDefinition game, MethodDefinition method) => new IlVerifier(_store).Verify(game, [method]);

    private static byte[] Compile(string source, bool optimize)
    {
        var compilation = CSharpCompilation.Create(
            "Game",
            [CSharpSyntaxTree.ParseText(source)],
            [.. _libraries.Values.Select(image => MetadataReference.CreateFromImage(image))],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: optimize ? OptimizationLevel.Release : OptimizationLevel.Debug, allowUnsafe: true, deterministic: true));
        using var output = new MemoryStream();
        var result = compilation.Emit(output);

        return result.Success ? output.ToArray() : throw new InvalidOperationException(string.Join(Environment.NewLine, result.Diagnostics));
    }

    private static Dictionary<string, byte[]> ReadLibraries()
    {
        var directory = typeof(CorpusCompiler).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "CorpusReferenceDirectory").Value!;

        return Directory.EnumerateFiles(directory, "*.dll").Order(StringComparer.Ordinal).ToDictionary(file => Path.GetFileName(file), File.ReadAllBytes, StringComparer.Ordinal);
    }
}
