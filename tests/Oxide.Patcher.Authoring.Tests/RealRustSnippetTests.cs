using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Decompile;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Verification.Il;
using Oxide.Patcher.Verification.Review;
using Xunit;

namespace Oxide.Patcher.Authoring.Tests;

/// <summary>
/// Three hooks of the Rust server written in C#, on the real assembly: a patch run applies them, and the patched method decompiles to the code that was put in.
/// Skipped when <c>OXIDE_TEST_RUST_MANAGED</c> is not set; the folder is only read, and the output is kept in memory.
/// </summary>
public sealed class RealRustSnippetTests
{
    private const string _file = "Assembly-CSharp.dll";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OnItemSplit_can_return_another_item_in_front_of_a_statement()
    {
        const string source = """
            object obj = Interface.CallHook("OnItemSplit", this, split_Amount);
            if (obj is Item)
            {
                return (Item)obj;
            }
            """;

        await AssertAppliesAsync("Item", "SplitItem", "OnItemSplit", source, "amount -= split_Amount;");
    }

    [Fact]
    public async Task OnPlayerAttack_reads_a_captured_local_inside_a_try_block()
    {
        const string source = """
            if (Interface.CallHook("OnPlayerAttack", this, hitInfo) != null)
            {
                return;
            }
            """;

        await AssertAppliesAsync("BasePlayer", "OnProjectileAttack", "OnPlayerAttack", source, "if (((firedProjectile.weaponPrefab is Food", new SnippetLocal("hitInfo", 0, "HitInfo", "hitInfo"));
    }

    [Fact]
    public async Task OnCounterModeToggle_replaces_the_whole_method()
    {
        const string source = """
            bool flag = msg.read.Bit();
            if (Interface.CallHook("OnCounterModeToggle", this, msg.player, flag) == null && msg.player.CanBuild())
            {
                SetFlagLocal(Flags.Reserved3, flag);
                MarkDirty();
                SendNetworkUpdate();
            }
            """;

        await AssertAppliesAsync("PowerCounter", "ToggleDisplayMode", "OnCounterModeToggle", source, before: null);
    }

    /// <summary>
    /// Patches one method of the game with one hook. The hook applies, the method has no ILVerify error it did not have before, and it decompiles to the code in its place.
    /// </summary>
    /// <param name="type">The type of the method.</param>
    /// <param name="name">The name of the method.</param>
    /// <param name="hookName">The name of the hook.</param>
    /// <param name="source">The code.</param>
    /// <param name="before">How the statement starts that the code goes in front of; null replaces the whole body.</param>
    /// <param name="locals">The locals the code uses.</param>
    private static async Task AssertAppliesAsync(string type, string name, string hookName, string source, string? before, params SnippetLocal[] locals)
    {
        var managed = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_MANAGED");
        Assert.SkipWhen(string.IsNullOrEmpty(managed), "OXIDE_TEST_RUST_MANAGED is not set");
        Assert.SkipUnless(Directory.Exists(managed), managed + " does not exist");
        var game = new DiskAssemblyStore(managed);
        Assert.SkipUnless(game.Exists("Oxide.Core.dll"), managed + " has no Oxide.Core.dll");

        var vanilla = new AssemblyLoader(game, new DiagnosticList()).LoadOriginal(_file, null) ?? throw new InvalidOperationException(_file + " did not load.");
        var method = Method(vanilla, type, name);
        var signature = MethodSignatures.Of(method);
        var hook = new CSharpHook(HookId.From(_file, type, signature, hookName), hookName, hookName, null, null, _file, type, signature, MethodHasher.Hash(method), false, null, null, 0, null)
        {
            InjectionIndex = before is null ? 0 : EntryOf(await DecompileAsync(game, type, signature), before),
            Mode = before is null ? CSharpHookMode.ReplaceBody : CSharpHookMode.Insert,
            Source = [.. source.Split('\n')],
            Usings = ["Oxide.Core"],
            Locals = [.. locals],
        };

        var output = new InMemoryAssemblyStore();
        var engine = PatchEngineFixture.Engine(null, new CSharpHookApplier());
        var report = await engine.PatchAsync(PatchEngineFixture.Project(PatchEngineFixture.Manifest(_file, [hook])), new PatchOptions(Verify: true), game, output, null, Token);

        var result = Assert.Single(report.Hooks);
        Assert.True(result.Outcome == HookOutcome.Applied, result.Reason);
        Assert.Empty(report.Diagnostics);

        var patchedGame = new PatchedGame(game, output);
        using var resolver = new SourceAssemblyResolver(patchedGame);
        using var patched = AssemblyDefinition.ReadAssembly(output.OpenRead(_file), new ReaderParameters { AssemblyResolver = resolver });
        var known = new IlVerifier(game).Verify(vanilla, [method], Token).Select(error => error.Message);
        var errors = new IlVerifier(patchedGame).Verify(patched, [Method(patched, type, name)], Token).Select(error => error.Message);
        Assert.Empty(errors.Except(known));

        var code = await DecompileAsync(patchedGame, type, signature);
        Assert.Contains(WithoutIndent(source + "\n" + (before ?? "}")), WithoutIndent(code.Text), StringComparison.Ordinal);
    }

    private static MethodDefinition Method(AssemblyDefinition assembly, string type, string name) =>
        assembly.MainModule.GetType(type).Methods.Single(method => method.Name == name);

    private static async Task<DecompiledMethod> DecompileAsync(IAssemblySource source, string type, MethodSignature signature)
    {
        using var session = new DecompilerSession(source);
        var result = await session.DecompileAsync(new MethodKey(_file, type, signature), Token);
        Assert.True(result.Outcome == DecompileOutcome.Ok, result.Message);

        return result.Method!;
    }

    private static string WithoutIndent(string code) => string.Join('\n', code.Split('\n').Select(line => line.Trim()));

    private static int EntryOf(DecompiledMethod code, string start)
    {
        var lines = code.Text.Split('\n');
        var statement = Assert.Single(code.Statements, statement => lines[statement.StartLine - 1].Trim().StartsWith(start, StringComparison.Ordinal));
        Assert.NotNull(statement.EntryInstruction);

        return statement.EntryInstruction.Value;
    }

    /// <summary>
    /// The game folder with the patched assembly in place of the shipped one.
    /// </summary>
    private sealed class PatchedGame(IAssemblySource game, IAssemblySource output) : IAssemblySource
    {
        public bool Exists(string relativePath) => For(relativePath).Exists(relativePath) && !IsPristineCopy(relativePath);

        public Stream OpenRead(string relativePath) => For(relativePath).OpenRead(relativePath);

        public IEnumerable<string> EnumerateFiles(string searchPattern) => game.EnumerateFiles(searchPattern).Where(path => !IsPristineCopy(path));

        private static bool IsPristineCopy(string path) => string.Equals(path, "Assembly-CSharp_Original.dll", StringComparison.OrdinalIgnoreCase);

        private IAssemblySource For(string path) => string.Equals(path, _file, StringComparison.OrdinalIgnoreCase) ? output : game;
    }
}
