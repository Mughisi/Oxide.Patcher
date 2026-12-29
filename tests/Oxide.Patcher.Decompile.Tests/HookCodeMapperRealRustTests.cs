using Microsoft.Extensions.Logging.Abstractions;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Decompile.Mapping;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Serialization.Legacy;
using Xunit;

namespace Oxide.Patcher.Decompile.Tests;

/// <summary>
/// The hooks of the real Rust project (<c>OXIDE_TEST_RUST_OPJ</c>) on the vanilla folder (<c>OXIDE_TEST_RUST_MANAGED</c>): how many the code view can
/// place, and that the real engine inserts every placed one where it is shown. Both are only read; the patched assemblies stay in memory.
/// </summary>
public class HookCodeMapperRealRustTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static string Variable(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        Assert.SkipWhen(string.IsNullOrEmpty(value), name + " is not set");

        return value;
    }

    [Fact]
    public async Task The_engine_inserts_every_placed_hook_of_the_real_project_where_the_code_view_shows_it()
    {
        var store = new DiskAssemblyStore(Variable("OXIDE_TEST_RUST_MANAGED"));
        var (project, _) = LegacyOpjReader.Read(await File.ReadAllBytesAsync(Variable("OXIDE_TEST_RUST_OPJ"), Token));
        Assert.SkipUnless(store.Exists("Oxide.Core.dll"), "the folder has no Oxide.Core.dll for the hooks to call");
        var resolved = new LayerMerger().Merge(project!);

        using var session = new DecompilerSession(store);
        var counts = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var shown = new List<Shown>();
        var kept = new HashSet<HookId>();
        void Count(string what) => counts[what] = counts.GetValueOrDefault(what) + 1;

        foreach (var manifest in resolved.Manifests)
        {
            var assembly = new AssemblyLoader(store, new DiagnosticList()).LoadOriginal(manifest.AssemblyName, null)!;
            var index = new AssemblyIndex(assembly);
            var methods = manifest.Hooks.Select(h => h.Hook).GroupBy(h => index.FindMethod(h.TypeName, h.Signature));
            foreach (var group in methods)
            {
                var hooks = group.ToList();
                if (group.Key is not { } method)
                {
                    hooks.ForEach(_ => Count("not placed: the method is not in this game build"));
                    continue;
                }

                var il = MethodListing.Read(method);
                var result = await session.DecompileAsync(MethodKey.Of(hooks[0]), Token);
                if (result.Method is not { } code)
                {
                    hooks.ForEach(_ => Count($"not placed: {result.Outcome}"));
                    continue;
                }

                for (var i = 0; i < hooks.Count; i++)
                {
                    var placement = HookCodeMapper.Place(hooks[i], code, il, hooks);
                    if (placement.State != PlacementState.Placed)
                    {
                        Count($"not placed: {placement.State}: {placement.Reason}");
                        continue;
                    }

                    Count(placement.Anchor == AnchorKind.Boundary ? "placed: right before the statement" : $"placed: inside a statement: {placement.Reason}");
                    shown.Add(new Shown(manifest.AssemblyName, hooks[i], placement.InstructionIndex!.Value, Describe(method.Body.Instructions)));

                    // The engine gets the shown hook with everything applied before it on its method, and nothing that comes after.
                    kept.UnionWith(hooks.Take(i + 1).Select(h => h.Id));
                }
            }
        }

        var total = resolved.Manifests.Sum(m => m.Hooks.Length);
        foreach (var (what, count) in counts)
        {
            TestContext.Current.TestOutputHelper?.WriteLine($"{count,4}  {what}");
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"{shown.Count} of {total} hooks placed");

        var part = resolved with
        {
            Manifests = [.. resolved.Manifests.Select(m => m with { Hooks = [.. m.Hooks.Where(h => kept.Contains(h.Hook.Id))] })]
        };
        var output = new InMemoryAssemblyStore();
        var engine = new PatchEngine([new SimpleHookApplier(), new ModifyHookApplier(), new InitOxideHookApplier()], new ModifierApplier(), new FieldInjector(), NullLogger<PatchEngine>.Instance);
        var report = await engine.PatchAsync(part, new PatchOptions(ApplyModifiers: false), store, output, null, Token);
        var outcomes = report.Hooks.ToDictionary(h => h.Id, h => h.Outcome);

        var wrong = new List<string>();
        foreach (var manifest in shown.GroupBy(s => s.Assembly))
        {
            using var stream = output.OpenRead(manifest.Key);
            var index = new AssemblyIndex(AssemblyDefinition.ReadAssembly(stream));
            foreach (var hook in manifest)
            {
                if (outcomes[hook.Hook.Id] != HookOutcome.Applied)
                {
                    wrong.Add($"{hook.Hook.Name}: {outcomes[hook.Hook.Id]}");
                    continue;
                }

                var patched = index.FindMethod(hook.Hook.TypeName, hook.Hook.Signature)!.Body.Instructions;
                var now = Describe(patched);
                if (!now.Take(hook.Index).SequenceEqual(hook.Original.Take(hook.Index)))
                {
                    wrong.Add($"{hook.Hook.Name}: the instructions in front of {hook.Index} changed");
                }
                else if (!StartsAt(hook, patched, now))
                {
                    wrong.Add($"{hook.Hook.Name}: instruction {hook.Index} is {now[hook.Index]}");
                }
            }
        }

        Assert.Empty(wrong);
        Assert.Equal((867, 867), (total, counts.Values.Sum()));
        Assert.Equal((650, 627), (shown.Count, counts["placed: right before the statement"]));
    }

    // One Simple hook a method, moved to an "after" place of the method: the first, the middle and the last offered place in turn. What is wrong with a hook
    // where it stands today (its arguments) is not the move's doing, and a hook that can leave the method cannot stand in a "try" block, before a line or after.
    [Fact]
    public async Task A_hook_moved_after_a_line_of_real_game_code_leaves_the_method_valid()
    {
        var store = new DiskAssemblyStore(Variable("OXIDE_TEST_RUST_MANAGED"));
        var (project, _) = LegacyOpjReader.Read(await File.ReadAllBytesAsync(Variable("OXIDE_TEST_RUST_OPJ"), Token));
        Assert.SkipUnless(store.Exists("Oxide.Core.dll"), "the folder has no Oxide.Core.dll for the hooks to call");
        var resolved = new LayerMerger().Merge(project!);

        using var session = new DecompilerSession(store);
        var places = new Dictionary<HookId, (int Own, int[] After)>();
        foreach (var manifest in resolved.Manifests)
        {
            var assembly = new AssemblyLoader(store, new DiagnosticList()).LoadOriginal(manifest.AssemblyName, null)!;
            var index = new AssemblyIndex(assembly);
            var methods = manifest.Hooks.Select(h => h.Hook).GroupBy(h => index.FindMethod(h.TypeName, h.Signature));
            foreach (var group in methods)
            {
                if (group.Key is null || group.First() is not SimpleHook { Deprecation: null, BaseHookName: null } hook
                    || (await session.DecompileAsync(MethodKey.Of(hook), Token)).Method is not { } code)
                {
                    continue;
                }

                int[] after = [.. code.Statements.Select(s => s.AfterInstruction).OfType<int>()];
                if (after.Length > 0)
                {
                    places[hook.Id] = (hook.InjectionIndex, [after[0], after[after.Length / 2], after[^1]]);
                }
            }
        }

        var engine = new PatchEngine([new SimpleHookApplier(), new ModifyHookApplier(), new InitOxideHookApplier()], new ModifierApplier(), new FieldInjector(), NullLogger<PatchEngine>.Instance);
        async Task<List<HookResult>> FailedAt(Func<HookId, int> index)
        {
            var moved = resolved with
            {
                Manifests =
                [
                    .. resolved.Manifests.Select(m => m with
                    {
                        Hooks =
                        [
                            .. m.Hooks.Where(h => places.ContainsKey(h.Hook.Id))
                                .Select(h => h with { Hook = (SimpleHook)h.Hook with { InjectionIndex = index(h.Hook.Id) } })
                        ]
                    })
                ]
            };
            var report = await engine.PatchAsync(moved, new PatchOptions(ApplyModifiers: false, Verify: true), store, new InMemoryAssemblyStore(), null, Token);
            Assert.Equal(places.Count, report.Hooks.Length);

            return [.. report.Hooks.Where(h => h.Outcome != HookOutcome.Applied)];
        }

        var asItIs = (await FailedAt(id => places[id].Own)).Select(h => h.Id).ToHashSet();
        var wrong = new List<string>();
        for (var round = 0; round < 3; round++)
        {
            var at = round;
            wrong.AddRange((await FailedAt(id => places[id].After[at]))
                .Where(h => !asItIs.Contains(h.Id) && h.Reason?.Contains("inside a try block", StringComparison.Ordinal) != true)
                .Select(h => $"round {at}: {h.Name}: {h.Reason}"));
        }

        TestContext.Current.TestOutputHelper?.WriteLine($"{places.Count} methods offer a place after a line; {asItIs.Count} of their hooks fail where they are");
        Assert.Empty(wrong);
        Assert.True(places.Count > 300, $"only {places.Count} methods offer a place");
    }

    /// <summary>
    /// Whether the hook's own code (or, for a pure removal, what follows the removed instructions) starts at its index.
    /// </summary>
    private static bool StartsAt(Shown shown, Mono.Collections.Generic.Collection<Instruction> patched, string[] now) => shown.Hook switch
    {
        SimpleHook { Deprecation: null } simple => PushesName(patched, shown.Index, simple.HookName),
        SimpleHook => patched[shown.Index].OpCode.Code == Code.Ldloca_S,
        InitOxideHook => patched[shown.Index].Operand is MethodReference { Name: "Initialize" },
        ModifyHook { Instructions.IsDefaultOrEmpty: false } modify =>
            string.Equals(Long(patched[shown.Index].OpCode.Code.ToString()), Long(modify.Instructions[0].OpCode), StringComparison.OrdinalIgnoreCase),
        ModifyHook modify => now[shown.Index] == shown.Original[shown.Index + modify.RemoveCount],
        _ => false
    };

    /// <summary>
    /// Whether a Simple hook's code starts at an index: it pushes its name there. A hook that passes the result of a call (<c>r12</c>) first stores that
    /// result in a new local and loads it again, at the same place.
    /// </summary>
    private static bool PushesName(Mono.Collections.Generic.Collection<Instruction> patched, int index, string name)
    {
        if (patched[index].OpCode.Code is Code.Stloc_S or Code.Stloc && patched[index + 1].OpCode.Code is Code.Ldloc_S or Code.Ldloc)
        {
            index += 2;
        }

        return patched[index].OpCode.Code == Code.Ldstr && (string)patched[index].Operand == name;
    }

    private static string Long(string opCode) => opCode.EndsWith("_s", StringComparison.OrdinalIgnoreCase) ? opCode[..^2] : opCode;

    /// <summary>
    /// A body as text that does not change when the engine widens a branch or moves a return out of a block.
    /// </summary>
    private static string[] Describe(IEnumerable<Instruction> instructions) =>
    [
        .. instructions.Select(i => i.OpCode.FlowControl switch
        {
            FlowControl.Branch or FlowControl.Return => "jump",
            FlowControl.Cond_Branch => "conditional jump",
            _ => $"{i.OpCode.Name} {i.Operand}"
        })
    ];

    private sealed record Shown(string Assembly, HookDefinition Hook, int Index, string[] Original);
}
