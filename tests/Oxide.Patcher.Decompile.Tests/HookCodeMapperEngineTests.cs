using System.Collections.Immutable;
using Microsoft.Extensions.Logging.Abstractions;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Decompile.Mapping;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.Decompile.Tests;

/// <summary>
/// Where the mapper shows a hook with an index of <see cref="IndexBase.Modified"/>, against where the real patch engine inserts it. The hooks are
/// merged from layers and applied by the engine; the mapper gets them in the merged order.
/// </summary>
public class HookCodeMapperEngineTests
{
    private const string _game = """
        public class Game
        {
            private static int _v;
            public static void Use(int x) { _v += x; }
            public static void Run(int a) { Use(a); Use(2); if (a > 1) { Use(3); } Use(4); }
        }
        """;

    private const string _core = """
        namespace Oxide.Core
        {
            public static class Interface
            {
                public static object CallHook(string name) { return null; }
                public static void Initialize() { }
            }
        }
        """;

    private static readonly byte[] _gameImage = TestGame.CompileOptimized(_game, "Game");
    private static readonly byte[] _coreImage = CorpusCompiler.Compile(_core, "Oxide.Core");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static MethodDefinition Run(byte[] image) =>
        AssemblyDefinition.ReadAssembly(new MemoryStream(image)).MainModule.GetType("Game").Methods.Single(m => m.Name == "Run");

    private static MethodSignature Signature => MethodSignatures.Of(Run(_gameImage));

    private static SimpleHook Simple(string name, int index, int order, IndexBase indexBase = IndexBase.Modified) =>
        new(HookId.From("Game.dll", "Game", Signature, name), name, name, null, null, "Game.dll", "Game", Signature, "hash", false, null, null, order, null)
        {
            InjectionIndex = index,
            IndexBase = indexBase,
        };

    private static ModifyHook Modify(string name, int index, int order, params string[] opCodes) =>
        new(HookId.From("Game.dll", "Game", Signature, name), name, name, null, null, "Game.dll", "Game", Signature, "hash", false, null, null, order, null)
        {
            InjectionIndex = index,
            Instructions = [.. opCodes.Select(o => new InstructionData(o, OpType.None, null, false))],
        };

    private static InitOxideHook Init(string name, int index, int order) =>
        new(HookId.From("Game.dll", "Game", Signature, name), name, name, null, null, "Game.dll", "Game", Signature, "hash", false, null, null, order, null)
        {
            InjectionIndex = index,
        };

    private static int EntryOf(DecompiledMethod code, string statement)
    {
        var line = Array.FindIndex(code.Text.Split('\n'), l => l.Trim() == statement) + 1;

        return code.StatementAtLine(line)!.EntryInstruction!.Value;
    }

    private static async Task<(DecompiledMethod Code, ImmutableArray<ListedInstruction> Il)> DecompileAsync()
    {
        using var session = new DecompilerSession(Folder());
        var result = await session.DecompileAsync(TestGame.KeyOf(_gameImage, "Game.dll", "Game", "Run"), Token);
        Assert.True(result.Outcome == DecompileOutcome.Ok, result.Message);

        return (result.Method!, MethodListing.Read(Run(_gameImage)));
    }

    private static InMemoryAssemblyStore Folder() => TestGame.Folder(("Game.dll", _gameImage), ("Oxide.Core.dll", _coreImage));

    private static async Task<(ImmutableArray<HookDefinition> Applied, ImmutableArray<HookResult> Results, Instruction[] Patched)> PatchAsync(params Layer[] layers)
    {
        var resolved = new LayerMerger().Merge(new Project("Test", "unused", null, [.. layers]));
        var store = Folder();
        var engine = new PatchEngine([new SimpleHookApplier(), new ModifyHookApplier(), new InitOxideHookApplier()], new ModifierApplier(), new FieldInjector(), NullLogger<PatchEngine>.Instance);
        var report = await engine.PatchAsync(resolved, new PatchOptions(), store, store, null, Token);
        using var image = new MemoryStream();
        using (var stream = store.OpenRead("Game.dll"))
        {
            stream.CopyTo(image);
        }

        return ([.. resolved.Manifests.Single().Hooks.Select(h => h.Hook)], [.. report.Hooks], [.. Run(image.ToArray()).Body.Instructions]);
    }

    private static Layer Base(params HookDefinition[] hooks) => new("base", LayerRole.Base, false, null, [new Manifest("Game.dll", [.. hooks], [], [])]);

    private static Layer Custom(params HookDefinition[] hooks) => new("custom", LayerRole.Custom, false, null, [new Manifest("Game.dll", [.. hooks], [], [])]);

    private static bool Injects(Instruction instruction, HookDefinition hook) => hook switch
    {
        SimpleHook => instruction.OpCode.Code == Code.Ldstr && (string)instruction.Operand == hook.HookName,
        InitOxideHook => instruction.Operand is MethodReference { Name: "Initialize" },
        ModifyHook modify => instruction.OpCode.Code.ToString().Equals(modify.Instructions[0].OpCode, StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    /// <summary>
    /// The instructions in front of an index, as text that does not change when the engine widens a branch or moves a return.
    /// </summary>
    private static IEnumerable<string> Prefix(IEnumerable<Instruction> instructions, int count) => instructions.Take(count).Select(i =>
        i.OpCode.FlowControl is FlowControl.Branch or FlowControl.Return or FlowControl.Cond_Branch
            ? i.OpCode.FlowControl.ToString()
            : $"{i.OpCode.Name} {i.Operand}");

    private static void AssertInsertedThere(HookDefinition hook, HookPlacement placement, Instruction[] patched)
    {
        var index = placement.InstructionIndex!.Value;
        Assert.Equal(Prefix(Run(_gameImage).Body.Instructions, index), Prefix(patched, index));
        Assert.True(Injects(patched[index], hook), $"{hook.Name}: instruction {index} of the patched method is {patched[index]}");
    }

    [Theory]
    [InlineData("Simple")]
    [InlineData("Init")]
    [InlineData("Modify")]
    public async Task A_Modified_hook_alone_on_its_method_is_inserted_where_it_is_shown(string kind)
    {
        var (code, il) = await DecompileAsync();
        var entry = EntryOf(code, "Use(4);");
        HookDefinition hook = kind switch { "Simple" => Simple("OnOne", entry, 0), "Init" => Init("OnOne", entry, 0), _ => Modify("OnOne", entry, 0, "nop") };

        var (applied, results, patched) = await PatchAsync(Base(hook));

        Assert.Equal(HookOutcome.Applied, results.Single().Outcome);
        var placement = HookCodeMapper.Place(hook, code, il, applied);
        Assert.Equal((PlacementState.Placed, entry, AnchorKind.Boundary), (placement.State, placement.InstructionIndex, placement.Anchor));
        AssertInsertedThere(hook, placement, patched);
    }

    [Fact]
    public async Task A_Modified_hook_behind_skipped_disabled_and_empty_hooks_is_inserted_where_it_is_shown()
    {
        var (code, il) = await DecompileAsync();
        var entry = EntryOf(code, "Use(4);");
        var hook = Simple("OnTarget", entry, 9);

        var (applied, results, patched) = await PatchAsync(Base(
            Simple("OnFlagged", 0, 0) with { Flagged = true },
            Simple("OnClone", 0, 1) with { BaseHookName = "OnFlagged" },
            Simple("OnDisabled", 0, 2) with { Disabled = true },
            Modify("OnEmpty", 1, 3),
            hook));

        Assert.Equal(
            ["OnFlagged Skipped", "OnClone Skipped", "OnEmpty Applied", "OnTarget Applied"],
            results.Select(r => $"{r.Name} {r.Outcome}"));
        var placement = HookCodeMapper.Place(hook, code, il, applied);
        Assert.Equal((PlacementState.Placed, entry), (placement.State, placement.InstructionIndex));
        AssertInsertedThere(hook, placement, patched);
    }

    [Fact]
    public async Task A_Modified_hook_behind_an_inserting_hook_is_inserted_elsewhere_and_gets_no_place()
    {
        var (code, il) = await DecompileAsync();
        var first = Simple("OnFirst", EntryOf(code, "Use(2);"), 0);
        var index = EntryOf(code, "Use(4);");
        var second = Simple("OnSecond", index, 1);

        var (applied, results, patched) = await PatchAsync(Base(second, first));

        Assert.All(results, r => Assert.Equal(HookOutcome.Applied, r.Outcome));
        // It lands at that position of the changed body, so in front of other code than the same position of the original names.
        Assert.True(Injects(patched[index], second));
        Assert.NotEqual(Prefix(Run(_gameImage).Body.Instructions, index), Prefix(patched, index));
        Assert.Equal(PlacementState.NotMappable, HookCodeMapper.Place(second, code, il, applied).State);
        var placement = HookCodeMapper.Place(first, code, il, applied);
        Assert.Equal(PlacementState.Placed, placement.State);
        AssertInsertedThere(first, placement, patched);
    }

    // The custom layer's hook has the lower Order and is listed first, but the engine applies the base layer before it.
    [Fact]
    public async Task The_base_layer_is_applied_first_whatever_the_Order_says()
    {
        var (code, il) = await DecompileAsync();
        var custom = Simple("OnCustom", EntryOf(code, "Use(4);"), 0);
        var baseHook = Simple("OnBase", EntryOf(code, "Use(2);"), 9);

        var (applied, _, patched) = await PatchAsync(Base(baseHook), Custom(custom));

        Assert.Equal(PlacementState.NotMappable, HookCodeMapper.Place(custom, code, il, applied).State);
        AssertInsertedThere(baseHook, HookCodeMapper.Place(baseHook, code, il, applied), patched);
        Assert.Equal("OnBase", Assert.Single(HookCodeMapper.MarkersFor(applied, code, il)).HookName);
    }

    // A disabled hook takes part in the ordering of the listing an editor shows, so the enabled hooks change places there: the disabled clone of
    // "OnEarlier" pulls it behind "OnLater", and the disabled "OnLater" of the base layer keeps its slot when the custom layer enables it again.
    [Theory]
    [InlineData("DisabledClone")]
    [InlineData("EnabledAgain")]
    public async Task The_merged_order_followed_by_the_disabled_hooks_gives_the_line_the_engine_inserts_at(string kind)
    {
        var (code, il) = await DecompileAsync();
        var earlier = Simple("OnEarlier", EntryOf(code, "Use(2);"), kind == "DisabledClone" ? 0 : 1);
        var later = Simple("OnLater", EntryOf(code, "Use(4);"), kind == "DisabledClone" ? 1 : 0);
        var clone = Simple("OnClone", 0, 2) with { BaseHookName = "OnEarlier", Disabled = true };
        Layer[] layers = kind == "DisabledClone" ? [Base(earlier, later, clone)] : [Base(later with { Disabled = true }, earlier), Custom(later)];
        var project = new Project("Test", "unused", null, [.. layers]);
        var listing = new LayerMerger().MergeIncludingDisabled(project).Manifests.Single().Hooks.Select(h => h.Hook).ToList();

        var (merged, results, patched) = await PatchAsync(layers);
        HookDefinition[] hooks = [.. merged, .. listing.Where(h => h.Disabled)];

        Assert.All(results, r => Assert.Equal(HookOutcome.Applied, r.Outcome));
        Assert.Equal(["OnEarlier", "OnLater"], merged.Select(h => h.Name));
        Assert.Equal(["OnLater", "OnEarlier"], listing.Where(h => !h.Disabled).Select(h => h.Name));
        var marker = HookCodeMapper.MarkersFor(hooks, code, il).Single(m => m.HookName != "OnClone");
        Assert.Equal(("OnEarlier", code.LineOfIlOffset(il[earlier.InjectionIndex].Offset)), (marker.HookName, marker.Line));
        AssertInsertedThere(earlier, marker.Placement, patched);
        Assert.Equal(PlacementState.NotMappable, HookCodeMapper.Place(later, code, il, hooks).State);
    }

    // A clone chain is applied base first, where the clone is listed: here the base has the higher Order and still comes first.
    [Fact]
    public async Task The_base_of_a_clone_is_applied_before_the_clone_whatever_the_Order_says()
    {
        var (code, il) = await DecompileAsync();
        var clone = Simple("OnClone", EntryOf(code, "Use(4);"), 0) with { BaseHookName = "OnOrigin" };
        var origin = Simple("OnOrigin", EntryOf(code, "Use(2);"), 5);

        var (applied, results, patched) = await PatchAsync(Base(clone, origin));

        Assert.All(results, r => Assert.Equal(HookOutcome.Applied, r.Outcome));
        Assert.Equal(PlacementState.NotMappable, HookCodeMapper.Place(clone, code, il, applied).State);
        AssertInsertedThere(origin, HookCodeMapper.Place(origin, code, il, applied), patched);
    }
}
