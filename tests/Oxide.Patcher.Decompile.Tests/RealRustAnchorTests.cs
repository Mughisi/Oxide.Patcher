using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.OutputVisitor;
using ICSharpCode.Decompiler.Metadata;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.Legacy;
using Xunit;

namespace Oxide.Patcher.Decompile.Tests;

/// <summary>
/// The statement map on the real Rust server assembly, against known figures for it.
/// Skipped when <c>OXIDE_TEST_RUST_MANAGED</c> (and for the survey <c>OXIDE_TEST_RUST_OPJ</c>) is not set; the files are only read.
/// </summary>
public class RealRustAnchorTests
{
    private const string _file = "Assembly-CSharp.dll";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Managed()
    {
        var managed = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_MANAGED");
        Assert.SkipWhen(string.IsNullOrEmpty(managed), "OXIDE_TEST_RUST_MANAGED is not set");
        Assert.SkipUnless(Directory.Exists(managed), managed + " does not exist");

        return managed;
    }

    private static AssemblyIndex Index(DiskAssemblyStore store) =>
        new(new AssemblyLoader(store, new DiagnosticList()).LoadOriginal(_file, null) ?? throw new InvalidOperationException("Assembly-CSharp did not load."));

    private static async Task<(DecompiledMethod Code, MethodDefinition Method)> LoadAsync(string type, string name)
    {
        var store = new DiskAssemblyStore(Managed());
        var method = Index(store).FindType(type)!.Methods.Single(m => m.Name == name);
        using var session = new DecompilerSession(store);
        var result = await session.DecompileAsync(new MethodKey(_file, type, MethodSignatures.Of(method)), Token);
        Assert.True(result.Outcome == DecompileOutcome.Ok, result.Message);

        return (result.Method!, method);
    }

    private static string LineOf(DecompiledMethod code, StatementSpan statement) => code.Text.Split('\n')[statement.StartLine - 1].Trim();

    [Fact]
    public async Task Item_SplitItem_maps_the_hook_position_to_its_statement()
    {
        var (code, method) = await LoadAsync("Item", "SplitItem");

        var boundary = code.MapAnchor(0x1f);
        var inside = code.MapAnchor(0x20);

        Assert.Equal(AnchorKind.Boundary, boundary.Kind);
        Assert.True(boundary.IsEntry);
        Assert.StartsWith("amount -= split_Amount;", LineOf(code, boundary.Statement!), StringComparison.Ordinal);
        Assert.Equal(0x1f, method.Body.Instructions[boundary.Statement!.InstructionStart].Offset);
        Assert.Equal(AnchorKind.InsideStatement, inside.Kind);
        Assert.False(inside.IsEntry);
        Assert.Same(boundary.Statement, inside.Statement);
    }

    [Fact]
    public async Task BasePlayer_OnProjectileAttack_maps_the_hook_position_to_its_statement()
    {
        var (code, method) = await LoadAsync("BasePlayer", "OnProjectileAttack");

        var mapping = code.MapAnchor(0x15ef);

        Assert.Equal(AnchorKind.Boundary, mapping.Kind);
        Assert.True(mapping.IsEntry);
        Assert.StartsWith("if (((firedProjectile.weaponPrefab is Food", LineOf(code, mapping.Statement!), StringComparison.Ordinal);
        Assert.Equal(0x15ef, method.Body.Instructions[mapping.Statement!.EntryInstruction!.Value].Offset);
    }

    [Fact]
    public async Task Boundary_share_of_the_single_hook_methods_matches_the_spike()
    {
        // Expected figures for the single-hook methods of Rust.opj: 544 hooks, 3 of them in compiler-generated types; of the other 541,
        // 417 start a statement, 64 + 18 are inside one and 24 + 18 are covered by none.
        const int spikeHooks = 544;
        const int spikeExamined = 541;
        const int spikeBoundary = 417;
        const int spikeInside = 64 + 18;
        const int spikeUnmapped = 24 + 18;

        // Where the map differs from taking the longest list of sequence points for the method's own: that is wrong where a lambda is longer than the method
        // (two hooks, inside -> boundary) and for an iterator, whose offsets belong to MoveNext (one hook, boundary -> unmapped).
        string[] corrected =
        [
            "BasePlayer::SendRespawnOptions InsideStatement -> Boundary",
            "BoomBox::ServerTogglePlay InsideStatement -> Boundary",
            "SaveRestore::DoAutomatedSave Boundary -> Unmapped"
        ];

        var managed = Managed();
        var single = await SingleHooksAsync();
        var store = new DiskAssemblyStore(managed);
        var index = Index(store);
        using var session = new DecompilerSession(store);
        var spike = SpikeDecompiler(managed);

        var before = new List<AnchorKind>();
        var now = new List<AnchorKind>();
        var differences = new List<string>();
        var spans = new List<StatementSpan>();
        foreach (var hook in single)
        {
            var method = index.FindMethod(hook.TypeName, hook.Signature)!;
            if (IsCompilerGenerated(method))
            {
                continue;
            }

            var position = hook is SimpleHook simple ? simple.InjectionIndex : ((ModifyHook)hook).InjectionIndex;
            var result = await session.DecompileAsync(MethodKey.Of(hook), Token);
            Assert.True(result.Outcome == DecompileOutcome.Ok, result.Message);
            before.Add(AsTheSpikeDid(spike, method, method.Body.Instructions[position].Offset));
            now.Add(result.Method!.MapInstruction(position).Kind);
            spans.AddRange(result.Method.Statements);
            if (before[^1] != now[^1])
            {
                differences.Add($"{hook.TypeName}::{hook.Signature.Name} {before[^1]} -> {now[^1]}");
            }
        }

        TestContext.Current.SendDiagnosticMessage($"{spans.Count} statements, {spans.Count(s => s.EntryInstruction is null)} without a certain first instruction");
        Assert.Equal(spikeHooks, single.Length);
        Assert.Equal(spikeExamined, now.Count);
        Assert.Equal((spikeBoundary, spikeInside, spikeUnmapped), Counts(before));
        Assert.Equal(corrected, differences.Order(StringComparer.Ordinal));
        Assert.Equal((spikeBoundary + 2 - 1, spikeInside - 2, spikeUnmapped + 1), Counts(now));
    }

    // A hook at an entry runs before the statement only if no path gets past the entry into the statement. This needs nothing of the mapper's
    // own reasoning: it takes every jump of the body and looks where it starts and lands.
    [Fact]
    public async Task No_jump_of_a_survey_method_goes_around_the_entry_of_a_statement()
    {
        var managed = Managed();
        var single = await SingleHooksAsync();
        var store = new DiskAssemblyStore(managed);
        var index = Index(store);
        using var session = new DecompilerSession(store);
        var around = new List<string>();
        var entries = 0;
        var examined = 0;
        foreach (var hook in single)
        {
            var method = index.FindMethod(hook.TypeName, hook.Signature)!;
            if (IsCompilerGenerated(method))
            {
                continue;
            }

            var result = await session.DecompileAsync(MethodKey.Of(hook), Token);
            Assert.True(result.Outcome == DecompileOutcome.Ok, result.Message);
            examined++;
            var il = method.Body.Instructions;
            var positions = il.Select((instruction, position) => (instruction, position)).ToDictionary(p => p.instruction, p => p.position);
            var jumps = il.SelectMany((instruction, from) => instruction.Operand switch
            {
                Instruction target => [(From: from, To: positions[target])],
                Instruction[] table => table.Select(target => (From: from, To: positions[target])),
                _ => []
            }).ToArray();
            foreach (var statement in result.Method!.Statements)
            {
                if (statement.EntryInstruction is not { } entry)
                {
                    continue;
                }

                entries++;
                around.AddRange(jumps
                    .Where(j => j.To > entry && j.To < statement.InstructionEnd && (j.From < entry || j.From >= statement.InstructionEnd))
                    .Select(j => $"{hook.TypeName}::{hook.Signature.Name} entry {entry}: {j.From} jumps to {j.To}"));
            }
        }

        TestContext.Current.SendDiagnosticMessage($"{examined} methods, {entries} entries");
        Assert.True(entries > 0);
        Assert.Empty(around);
    }

    private static async Task<HookDefinition[]> SingleHooksAsync()
    {
        var opj = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_OPJ");
        Assert.SkipWhen(string.IsNullOrEmpty(opj), "OXIDE_TEST_RUST_OPJ is not set");
        var (project, _) = LegacyOpjReader.Read(await File.ReadAllBytesAsync(opj, Token));

        return
        [
            .. project!.Layers.SelectMany(l => l.Manifests).SelectMany(m => m.Hooks)
                .Where(h => h.AssemblyName == _file && h is not InitOxideHook)
                .GroupBy(h => (h.TypeName, h.Signature))
                .Where(g => g.Count() == 1)
                .Select(g => g.Single())
        ];
    }

    private static bool IsCompilerGenerated(MethodDefinition method) =>
        method.DeclaringType.FullName.Contains('<') || method.DeclaringType.CustomAttributes.Any(a => a.AttributeType.Name == "CompilerGeneratedAttribute");

    private static (int Boundary, int Inside, int Unmapped) Counts(List<AnchorKind> kinds) =>
        (kinds.Count(k => k == AnchorKind.Boundary), kinds.Count(k => k == AnchorKind.InsideStatement), kinds.Count(k => k == AnchorKind.Unmapped));

    private static CSharpDecompiler SpikeDecompiler(string managed)
    {
        var path = Path.Combine(managed, _file);
        var resolver = new UniversalAssemblyResolver(path, false, null);
        resolver.AddSearchDirectory(managed);

        return new CSharpDecompiler(new PEFile(path, new MemoryStream(File.ReadAllBytes(path)), PEStreamOptions.PrefetchEntireImage), resolver, new DecompilerSettings());
    }

    /// <summary>
    /// Classifies an offset by taking the longest list of sequence points for the method's own.
    /// </summary>
    private static AnchorKind AsTheSpikeDid(CSharpDecompiler decompiler, MethodDefinition method, int offset)
    {
        var tree = decompiler.Decompile(MetadataTokens.MethodDefinitionHandle((int)method.MetadataToken.RID));
        tree.AcceptVisitor(new CSharpOutputVisitor(TokenWriter.CreateWriterThatSetsLocationsInAST(new StringWriter(), "    "), FormattingOptionsFactory.CreateAllman()));
        var visible = decompiler.CreateSequencePoints(tree).Values.MaxBy(points => points.Count)?.Where(p => !p.IsHidden).ToArray() ?? [];

        return visible.Any(p => p.Offset == offset) ? AnchorKind.Boundary
            : visible.Any(p => p.Offset <= offset && offset < p.EndOffset) ? AnchorKind.InsideStatement
            : AnchorKind.Unmapped;
    }
}
