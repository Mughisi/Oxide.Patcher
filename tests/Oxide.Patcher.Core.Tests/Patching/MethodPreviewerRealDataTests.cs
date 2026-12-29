using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Golden;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Preview;
using Oxide.Patcher.Serialization.Legacy;
using Xunit;

namespace Oxide.Patcher.Patching;

/// <summary>
/// The preview of every hooked method of the real Rust project (<c>OXIDE_TEST_RUST_OPJ</c>) against one run of the engine over the vanilla folder
/// (<c>OXIDE_TEST_RUST_MANAGED</c>) with the Oxide.Core of the patched folder (<c>OXIDE_TEST_RUST_PATCHED</c>). The folders are only read.
/// </summary>
public sealed class MethodPreviewerRealDataTests
{
    private static readonly IHookApplier[] _appliers = [new SimpleHookApplier(), new ModifyHookApplier(), new InitOxideHookApplier()];

    private static string Variable(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        Assert.SkipWhen(string.IsNullOrEmpty(value), name + " is not set");

        return value;
    }

    [Fact]
    public async Task For_every_hooked_method_of_the_project_the_preview_plus_the_own_hook_equals_the_patched_body()
    {
        var managed = Variable("OXIDE_TEST_RUST_MANAGED");
        var opj = Variable("OXIDE_TEST_RUST_OPJ");
        var patched = Variable("OXIDE_TEST_RUST_PATCHED");
        var ct = TestContext.Current.CancellationToken;
        var (project, _) = LegacyOpjReader.Read(await File.ReadAllBytesAsync(opj, ct));
        var resolved = new LayerMerger().Merge(project!);
        var input = new PatchEngineRealDataTests.OverlaySource(new DiskAssemblyStore(managed), ("Oxide.Core.dll", new DiskAssemblyStore(patched)));
        var output = new InMemoryAssemblyStore();
        var log = new CapturingLogger<PatchEngine>();
        var engine = new PatchEngine(_appliers, new ModifierApplier(), new FieldInjector(), log);
        var report = await engine.PatchAsync(resolved, new PatchOptions(Verify: false), input, output, null, ct);
        Assert.Equal(0, report.Problems);
        var moved = ReturnRelocation.Reported(log.Lines.Select(l => l.Message)).ToHashSet(StringComparer.Ordinal);

        var previewer = new MethodPreviewer(_appliers, new FieldInjector(), NullLogger<PatchEngine>.Instance);
        var methods = new List<Hooked>();
        var resolver = new SourceAssemblyResolver(input);
        foreach (var manifest in resolved.Manifests.Where(m => m.Hooks.Length > 0))
        {
            var assembly = AssemblyReading.TryRead(PatchEngineRealDataTests.Read(output, manifest.AssemblyName), resolver, out var error);
            Assert.True(assembly is not null, error);
            var index = new AssemblyIndex(assembly);
            foreach (var group in manifest.Hooks.Select(h => h.Hook).GroupBy(h => index.FindMethodByNameAndParameters(h.TypeName, h.Signature).Single()))
            {
                methods.Add(new Hooked(manifest.AssemblyName, group.Key, MethodListing.Read(group.Key), [.. group]));
            }
        }

        Assert.Equal(695, methods.Count);
        Assert.Contains(methods, m => m.Hooks.Length > 2);

        var different = new ConcurrentBag<string>();
        var relocated = 0;
        await Parallel.ForEachAsync(methods, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Min(8, Environment.ProcessorCount) }, async (method, token) =>
        {
            var own = method.Hooks[^1];
            var before = await Preview(previewer, resolved, input, method, own.Id, false, token);
            var body = method.Patched;
            if (moved.Contains(ReturnRelocation.Label(method.Method)))
            {
                // The run moved returns out of a block after the last hook. The preview of all hooks is the body before that: the same step makes it the patched one.
                var all = await Preview(previewer, resolved, input, method, null, true, token);
                using var image = AssemblyDefinition.ReadAssembly(new MemoryStream(all.Image!));
                var shown = new AssemblyIndex(image).FindMethodByNameAndParameters(own.TypeName, own.Signature).Single();
                Assert.Equal(all.Rows.Select(r => r.Instruction.OpCode), shown.Body.Instructions.Select(i => i.OpCode.Name));
                Assert.True(ReturnRelocation.Apply(shown));
                if (IlAssert.DumpFull(shown) != IlAssert.DumpFull(method.Method))
                {
                    different.Add(method.Label + ": differs after the returns are moved");
                }

                body = [.. all.Rows.Select(r => r.Instruction)];
                Interlocked.Increment(ref relocated);
            }

            if (Difference(before, own, body) is { } difference)
            {
                different.Add($"{method.Label}: {difference}");
            }
        });

        Assert.True(different.IsEmpty, string.Join(Environment.NewLine, different));
        Assert.Equal(moved.Count, relocated);

        // One at a time, the largest hooked method of the largest assembly.
        var large = methods.Where(m => m.AssemblyName == "Assembly-CSharp.dll").MaxBy(m => m.Patched.Length)!;
        foreach (var withImage in new[] { false, true })
        {
            var clock = Stopwatch.StartNew();
            await Preview(previewer, resolved, input, large, null, withImage, ct);
            TestContext.Current.TestOutputHelper?.WriteLine(string.Create(
                CultureInfo.InvariantCulture, $"One preview of {large.Label} {(withImage ? "with" : "without")} an image: {clock.Elapsed.TotalMilliseconds:F0} ms."));
        }
    }

    private static async Task<MethodPreview> Preview(MethodPreviewer previewer, ResolvedProject project, IAssemblySource input, Hooked method, HookId? before, bool withImage, CancellationToken ct)
    {
        var (preview, problem) = await previewer.PreviewAsync(new PreviewRequest(project, method.AssemblyName, method.Hooks[0].TypeName, method.Hooks[0].Signature, before, withImage), input, ct);
        Assert.True(problem is null, $"{method.Label}: {problem}");
        var earlier = method.Hooks.TakeWhile(h => h.Id != before).Select(h => (h.Id, HookOutcome.Applied));
        Assert.Equal(earlier, preview!.Earlier.Select(h => (h.Id, h.Outcome)));

        return preview;
    }

    /// <summary>
    /// Puts what the own hook inserts into the rows and compares with the patched body: the inserted instructions are where they say, and the others are the rows in
    /// order, less the ones the hook removes at its place. A branch goes to the same row, when
    /// it went to the hook's place or to a removed row, to the inserted instruction in its stead (the hook's place when there is none).
    /// </summary>
    private static string? Difference(MethodPreview preview, HookDefinition own, ImmutableArray<ListedInstruction> patched)
    {
        if (preview.Own is not { Outcome: HookOutcome.Applied } result)
        {
            return $"the own hook is {preview.Own?.Outcome}: {preview.Own?.Reason}";
        }

        foreach (var inserted in result.Inserted)
        {
            if (Text(inserted) != Text(patched[inserted.Index]))
            {
                return $"inserted {inserted.Index}: [{Text(inserted)}] patched [{Text(patched[inserted.Index])}]";
            }
        }

        // Where each row is in the patched body; -1 when the own hook removed it.
        var insertedAt = result.Inserted.Select(i => i.Index).ToHashSet();
        var kept = Enumerable.Range(0, patched.Length).Where(i => !insertedAt.Contains(i)).ToList();
        var removed = preview.Rows.Length - kept.Count;
        var expectedRemoved = own is ModifyHook modify ? modify.RemoveCount : 0;
        if (removed != expectedRemoved)
        {
            return $"{removed} rows removed, not {expectedRemoved}";
        }

        Assert.True(HookOrdering.TryGetPosition(own, out var at, out var indexBase));
        Assert.Equal(IndexBase.Modified, indexBase);
        var now = new int[preview.Rows.Length];
        for (var i = 0; i < now.Length; i++)
        {
            now[i] = i < at ? kept[i] : i < at + removed ? -1 : kept[i - removed];
        }

        for (var i = 0; i < now.Length; i++)
        {
            if (now[i] < 0)
            {
                continue;
            }

            var row = preview.Rows[i].Instruction;
            var actual = patched[now[i]];
            // An insertion can make a short branch long.
            if (Long(row.OpCode) != Long(actual.OpCode) || !SameOperand(row.Operand, actual.Operand))
            {
                return $"row {i}: [{Text(row)}] patched {now[i]} [{Text(actual)}]";
            }
        }

        return null;

        bool SameOperand(string shown, string actual)
        {
            if (!shown.StartsWith("-> ", StringComparison.Ordinal) || !actual.StartsWith("-> ", StringComparison.Ordinal))
            {
                return shown == actual;
            }

            var from = Targets(shown);
            var to = Targets(actual);

            return from.Length == to.Length && from.Zip(to).All(pair => pair.Second == now[pair.First] || ((pair.First == at || now[pair.First] < 0) && pair.Second == (pair.First - at < result.Inserted.Length ? pair.First : at)));
        }

        static int[] Targets(string operand) => [.. operand[3..].Split(", ").Select(t => int.Parse(t, CultureInfo.InvariantCulture))];

        static string Long(string opCode) => opCode.StartsWith('b') || opCode.StartsWith("leave", StringComparison.Ordinal) ? opCode.Replace(".s", string.Empty, StringComparison.Ordinal) : opCode;
    }

    private static string Text(ListedInstruction instruction) => instruction.OpCode + " " + instruction.Operand;

    private sealed record Hooked(string AssemblyName, MethodDefinition Method, ImmutableArray<ListedInstruction> Patched, ImmutableArray<HookDefinition> Hooks)
    {
        public string Label => ReturnRelocation.Label(Method);
    }
}
