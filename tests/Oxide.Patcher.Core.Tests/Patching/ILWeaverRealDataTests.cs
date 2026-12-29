using System.Security.Cryptography;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Patching.Weaving;
using Oxide.Patcher.Serialization.Legacy;
using Xunit;

namespace Oxide.Patcher.Patching;

/// <summary>
/// The weaver over the vanilla Rust assemblies named by <c>OXIDE_TEST_RUST_MANAGED</c> (read only: output goes to memory).
/// </summary>
public sealed class ILWeaverRealDataTests
{
    private static AssemblyDefinition LoadAssemblyCSharp()
    {
        var managed = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_MANAGED");
        Assert.SkipWhen(string.IsNullOrEmpty(managed), "OXIDE_TEST_RUST_MANAGED is not set");
        var assembly = new AssemblyLoader(new DiskAssemblyStore(managed), new DiagnosticList()).LoadOriginal("Assembly-CSharp.dll", null);
        Assert.NotNull(assembly);

        return assembly;
    }

    /// <summary>
    /// Opcodes, operands (instruction operands as indexes) and handler boundaries as indexes.
    /// </summary>
    private static (OpCode[] OpCodes, object?[] Operands, int[] Handlers) Shape(MethodBody body)
    {
        var instructions = body.Instructions;
        var index = new Dictionary<Instruction, int>(instructions.Count);
        for (var i = 0; i < instructions.Count; i++)
        {
            index[instructions[i]] = i;
        }

        int At(Instruction? i) => i is null ? -1 : index[i];
        var operands = instructions.Select(i => i.Operand switch
        {
            Instruction target => At(target),
            Instruction[] table => string.Join(",", table.Select(At)),
            var other => other,
        }).ToArray();
        var handlers = body.ExceptionHandlers
            .SelectMany(h => new[] { (int)h.HandlerType, At(h.TryStart), At(h.TryEnd), At(h.FilterStart), At(h.HandlerStart), At(h.HandlerEnd) })
            .ToArray();

        return (instructions.Select(i => i.OpCode).ToArray(), operands, handlers);
    }

    private static AssemblyDefinition WriteAndRead(AssemblyDefinition assembly)
    {
        var stream = new MemoryStream();
        assembly.Write(stream);
        stream.Position = 0;

        return AssemblyDefinition.ReadAssembly(stream);
    }

    [Fact]
    public void Every_method_of_the_vanilla_Assembly_CSharp_round_trips_through_the_weaver_unchanged()
    {
        using var assembly = LoadAssemblyCSharp();
        var methods = assembly.MainModule.GetTypes().SelectMany(t => t.Methods).Where(m => m.HasBody).ToArray();

        var changed = new List<string>();
        foreach (var method in methods)
        {
            var before = Shape(method.Body);
            new ILWeaver(method.Body, method.Module).Apply(method.Body);
            var after = Shape(method.Body);
            if (!before.OpCodes.SequenceEqual(after.OpCodes) || !before.Operands.SequenceEqual(after.Operands) || !before.Handlers.SequenceEqual(after.Handlers))
            {
                changed.Add(method.FullName);
            }
        }

        Assert.True(methods.Length > 40_000, $"expected the whole assembly, found {methods.Length} methods");
        Assert.Empty(changed);
        using var reread = WriteAndRead(assembly);
        Assert.Equal(assembly.MainModule.Types.Count, reread.MainModule.Types.Count);
    }

    [Fact]
    public void The_listing_of_the_vanilla_methods_hashes_to_the_legacy_MsilHash_of_855_of_the_867_Rust_hooks()
    {
        var managed = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_MANAGED");
        var opj = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_OPJ");
        Assert.SkipWhen(string.IsNullOrEmpty(managed), "OXIDE_TEST_RUST_MANAGED is not set");
        Assert.SkipWhen(string.IsNullOrEmpty(opj), "OXIDE_TEST_RUST_OPJ is not set");
        var (project, _) = LegacyOpjReader.Read(File.ReadAllBytes(opj));
        var loader = new AssemblyLoader(new DiskAssemblyStore(managed), new DiagnosticList());

        var hooks = 0;
        var matched = 0;
        var mismatchedMethods = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var manifest in project!.Layers.Single().Manifests.Where(m => m.Hooks.Length > 0))
        {
            var assembly = loader.LoadOriginal(manifest.AssemblyName, null);
            Assert.NotNull(assembly);
            var index = new AssemblyIndex(assembly);
            foreach (var hook in manifest.Hooks)
            {
                hooks++;
                var method = index.FindMethod(hook.TypeName, hook.Signature)!;
                var listing = new ILWeaver(method.Body, method.Module).ToString();
                if (Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(listing))) == hook.MsilHash)
                {
                    matched++;
                }
                else
                {
                    mismatchedMethods.Add($"{hook.TypeName}::{method.Name}");
                }
            }
        }

        // The other 12 hooks sit on 7 methods the game has changed since the project was hashed (AutoTurret::SetTarget,
        // BaseBoat::GenerateOceanPatrolPath, BasePlayer::Hurt, PlayerMetabolism::RunMetabolism, Recycler::RecycleThink,
        // Rust.Ai.Gen2.LivestockAnimal::AddFamiliarity, TreeEntity::DidHitMarker). A different count means either a weaver
        // regression or a new vanilla build: compare the methods listed in the message.
        Assert.True(
            hooks == 867 && matched == 855,
            $"{matched} of {hooks} hashes match; mismatched methods: {string.Join(", ", mismatchedMethods)}");
    }

    [Fact]
    public void Weaving_at_every_hook_index_of_the_Rust_project_produces_a_module_that_writes_and_reads_back()
    {
        var opj = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_OPJ");
        Assert.SkipWhen(string.IsNullOrEmpty(opj), "OXIDE_TEST_RUST_OPJ is not set");
        using var assembly = LoadAssemblyCSharp();
        var (project, _) = LegacyOpjReader.Read(File.ReadAllBytes(opj));
        var index = new AssemblyIndex(assembly);
        var hooks = project!.Layers.Single().Manifests
            .Where(m => m.AssemblyName == "Assembly-CSharp.dll")
            .SelectMany(m => m.Hooks)
            .Select(h => (Hook: h, Method: index.FindMethod(h.TypeName, h.Signature)!))
            .ToArray();

        // One weaver per method, hooks in project order (R4); each stand-in hook loads and drops its name at its index.
        var expectedCounts = new Dictionary<MethodDefinition, int>();
        var total = 0;
        foreach (var group in hooks.GroupBy(h => h.Method))
        {
            var method = group.Key;
            var weaver = new ILWeaver(method.Body, method.Module);
            var woven = 0;
            foreach (var (hook, _) in group)
            {
                var injectionIndex = hook switch
                {
                    Oxide.Patcher.Models.SimpleHook simple => simple.InjectionIndex,
                    Oxide.Patcher.Models.ModifyHook modify => modify.InjectionIndex,
                    Oxide.Patcher.Models.InitOxideHook init => init.InjectionIndex,
                    _ => -1,
                };
                if (injectionIndex < 0 || injectionIndex >= weaver.Instructions.Count)
                {
                    continue;
                }

                weaver.Pointer = injectionIndex;
                weaver.OriginalPointer = injectionIndex;
                weaver.Add(Instruction.Create(OpCodes.Ldstr, hook.HookName));
                weaver.Add(Instruction.Create(OpCodes.Pop));
                woven++;
            }

            weaver.Apply(method.Body);
            Assert.Equal(0, ProtectedRegions.LeaveProtectedRegionsBeforeReturning(method, out var unfixable));
            Assert.Equal(0, unfixable);
            expectedCounts[method] = method.Body.Instructions.Count;
            total += woven;
        }

        // Stand-ins insert fewer instructions than real hooks, so some later indexes of a method fall past its end (774 of 850 land on the 2026-12 build).
        Assert.True(total > 700, $"expected most of the 850 hooks to be woven, wove {total}");
        using var reread = WriteAndRead(assembly);
        var rereadIndex = new AssemblyIndex(reread);
        foreach (var (method, count) in expectedCounts)
        {
            var again = rereadIndex.FindMethod(method.DeclaringType.FullName, MethodSignatures.Of(method));
            Assert.Equal(count, again!.Body.Instructions.Count);
        }
    }
}
