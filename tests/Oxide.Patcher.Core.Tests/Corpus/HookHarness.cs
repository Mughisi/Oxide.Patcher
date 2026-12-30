using System.Collections.Immutable;
using System.Reflection;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;

namespace Oxide.Patcher.Corpus;

/// <summary>
/// What <see cref="HookHarness.Run"/> produced.
/// </summary>
/// <param name="Assembly">The patched assembly (owned by the caller's test; it lives in memory).</param>
/// <param name="Method">The hooked method; its body holds the woven result when at least one hook was applied.</param>
/// <param name="Results">One result per hook, in the order given.</param>
/// <param name="Diagnostics">What the appliers reported.</param>
/// <param name="Weaver">The weaver the hooks were applied to (written into the method only when every hook applied).</param>
/// <param name="Store">The in-memory folder the assemblies were read from, to count reads.</param>
public sealed record HookHarnessRun(AssemblyDefinition Assembly, MethodDefinition Method, ImmutableArray<HookResult> Results, ImmutableArray<Diagnostic> Diagnostics, ILWeaver Weaver, InMemoryAssemblyStore Store);

/// <summary>
/// Applies hooks to one method of a small compiled assembly the way the engine does: one weaver per method, every hook through its applier in the order given,
/// the weaver written back once.
/// </summary>
public static class HookHarness
{
    /// <summary>
    /// Compiles <paramref name="csharpSource"/>, applies one hook to <paramref name="typeName"/>::<paramref name="methodName"/> and
    /// writes the weaver into the method body when the hook was applied.
    /// </summary>
    /// <param name="csharpSource">C# source; a stand-in Oxide.Core (<see cref="FakeOxideCore"/>) is available to the hook.</param>
    /// <param name="typeName">The Cecil full name of the declaring type.</param>
    /// <param name="methodName">The method name; it must be unique in the type.</param>
    /// <param name="hook">The hook to apply.</param>
    /// <returns>The method (its body changed only when the hook was applied) and the hook's result.</returns>
    public static (MethodDefinition Method, HookResult Result) Apply(string csharpSource, string typeName, string methodName, HookDefinition hook)
    {
        var run = Run(csharpSource, typeName, methodName, [hook]);

        return (run.Method, run.Results[0]);
    }

    /// <summary>
    /// Applies several hooks, in order, to one method through one weaver.
    /// </summary>
    /// <param name="csharpSource">C# source.</param>
    /// <param name="typeName">The Cecil full name of the declaring type.</param>
    /// <param name="methodName">The method name; it must be unique in the type.</param>
    /// <param name="hooks">The hooks, in application order.</param>
    /// <param name="withOxideCore">False leaves Oxide.Core out, as when the file is missing.</param>
    /// <param name="prepare">Changes the weaver before the first hook, as an earlier hook of another kind would.</param>
    /// <param name="oxideCoreInFolder">False keeps Oxide.Core out of the folder the loader reads, as when the project names it by a path of its own.</param>
    /// <param name="withoutInitialize">True builds Oxide.Core without <c>Interface.Initialize</c>.</param>
    /// <param name="leaveProtectedRegions">True runs the post-pass that moves early returns out of protected blocks on the written method.</param>
    /// <param name="applier">The applier for hooks of its kind; null leaves only the appliers of Core.</param>
    /// <returns>The run.</returns>
    public static HookHarnessRun Run(string csharpSource, string typeName, string methodName, IReadOnlyList<HookDefinition> hooks, bool withOxideCore = true, bool leaveProtectedRegions = false, Action<ILWeaver>? prepare = null, bool oxideCoreInFolder = true, bool withoutInitialize = false,
        IHookApplier? applier = null)
    {
        var store = new InMemoryAssemblyStore();
        store.Write("Harness.dll", CorpusCompiler.Compile(csharpSource, "Harness"));
        store.Write("System.Runtime.dll", File.ReadAllBytes(Path.Combine(ReferenceDirectory(), "System.Runtime.dll")));
        var oxideStore = oxideCoreInFolder ? store : new InMemoryAssemblyStore();
        if (withOxideCore)
        {
            oxideStore.Write("Oxide.Core.dll", FakeOxideCore.Build(withoutInitialize));
        }

        var diagnostics = new DiagnosticList();
        var loader = new AssemblyLoader(store, diagnostics);
        var assembly = loader.LoadOriginal("Harness.dll", null) ?? throw new InvalidOperationException("The harness assembly did not load.");
        var oxideCore = withOxideCore ? (oxideCoreInFolder ? loader : new AssemblyLoader(oxideStore, diagnostics)).LoadOriginal("Oxide.Core.dll", null) : null;
        var oxide = oxideCore is null ? null : OxideInterface.Load(oxideCore);

        var method = assembly.MainModule.GetType(typeName).Methods.Single(m => m.Name == methodName);
        var weaver = new ILWeaver(method.Body, method.Module);
        prepare?.Invoke(weaver);
        var byId = hooks.ToDictionary(h => h.Id);
        var appliers = new IHookApplier[] { new SimpleHookApplier(), new ModifyHookApplier(), new InitOxideHookApplier() };
        var context = new HookApplyContext(assembly, method, weaver, oxide, loader, byId, diagnostics);

        var results = ImmutableArray.CreateBuilder<HookResult>();
        foreach (var hook in hooks)
        {
            var chosen = applier?.HookType == hook.GetType() ? applier : appliers.Single(a => a.HookType == hook.GetType());
            var result = chosen.Apply(hook, context);
            results.Add(result);
            if (result.Outcome == HookOutcome.Failed)
            {
                // The engine restores the weaver of a failed hook; the harness stops at the first failure instead.
                break;
            }
        }

        if (results.Any(r => r.Outcome == HookOutcome.Applied) && results.All(r => r.Outcome != HookOutcome.Failed))
        {
            weaver.Apply(method.Body);
            if (leaveProtectedRegions)
            {
                ProtectedRegions.LeaveProtectedRegionsBeforeReturning(method, out _);
            }
        }

        return new HookHarnessRun(assembly, method, results.ToImmutable(), [.. diagnostics.Items], weaver, store);
    }

    /// <summary>
    /// The reference assemblies the corpus is compiled against (System.Runtime and friends); the harness gives the loaded assembly one to resolve its references.
    /// </summary>
    private static string ReferenceDirectory() =>
        typeof(HookHarness).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().First(a => a.Key == "CorpusReferenceDirectory").Value!;

    /// <summary>
    /// Builds a Simple hook for the method <paramref name="typeName"/>::<paramref name="methodName"/> with the options a test cares about.
    /// </summary>
    /// <param name="injectionIndex">Instruction index to inject at.</param>
    /// <param name="argumentBehavior">Which arguments to pass.</param>
    /// <param name="returnBehavior">What to do with the result.</param>
    /// <param name="argumentString">The argument string.</param>
    /// <param name="deprecation">The deprecation notice, if any.</param>
    /// <param name="hookName">The Oxide hook name; also the unique name.</param>
    /// <param name="indexBase">What the index counts against.</param>
    /// <returns>The hook.</returns>
    public static SimpleHook Simple(
        int injectionIndex = 0,
        ArgumentBehavior argumentBehavior = ArgumentBehavior.None,
        ReturnBehavior returnBehavior = ReturnBehavior.Continue,
        string? argumentString = null,
        Deprecation? deprecation = null,
        string hookName = "OnTest",
        IndexBase indexBase = IndexBase.Modified)
    {
        var signature = new MethodSignature(MethodExposure.Public, "System.Void", "M", []);

        return new SimpleHook(HookId.From("Harness.dll", "T", signature, hookName), hookName, hookName, null, null, "Harness.dll", "T", signature, "hash", false, null, null, 0, null)
        {
            InjectionIndex = injectionIndex,
            IndexBase = indexBase,
            ArgumentBehavior = argumentBehavior,
            ReturnBehavior = returnBehavior,
            ArgumentString = argumentString,
            Deprecation = deprecation,
        };
    }

    /// <summary>
    /// Builds a Modify hook for a method of the harness assembly.
    /// </summary>
    /// <param name="injectionIndex">Instruction index to modify at.</param>
    /// <param name="instructions">The instructions to insert.</param>
    /// <param name="removeCount">How many instructions to remove at the index first.</param>
    /// <param name="indexBase">What the index counts against.</param>
    /// <param name="argumentOverride">Documentation text; it does not change the patched code.</param>
    /// <param name="typeName">The Cecil full name of the type of the hooked method (a field operand of that type is read from the method's own type).</param>
    /// <param name="name">The unique hook name.</param>
    /// <returns>The hook.</returns>
    public static ModifyHook Modify(int injectionIndex, IEnumerable<InstructionData> instructions, int removeCount = 0, IndexBase indexBase = IndexBase.Modified, string? argumentOverride = null, string typeName = "C", string name = "OnModify")
    {
        var signature = new MethodSignature(MethodExposure.Public, "System.Void", "M", []);

        return new ModifyHook(HookId.From("Harness.dll", typeName, signature, name), name, name, null, null, "Harness.dll", typeName, signature, "hash", false, null, null, 0, null)
        {
            InjectionIndex = injectionIndex,
            IndexBase = indexBase,
            RemoveCount = removeCount,
            Instructions = [.. instructions],
            ArgumentOverride = argumentOverride,
        };
    }

    /// <summary>
    /// Builds an Initialize Oxide hook for a method of the harness assembly.
    /// </summary>
    /// <param name="injectionIndex">Instruction index to inject at.</param>
    /// <param name="indexBase">What the index counts against.</param>
    /// <param name="name">The unique hook name.</param>
    /// <returns>The hook.</returns>
    public static InitOxideHook InitOxide(int injectionIndex, IndexBase indexBase = IndexBase.Modified, string name = "InitOxide")
    {
        var signature = new MethodSignature(MethodExposure.Public, "System.Void", "M", []);

        return new InitOxideHook(HookId.From("Harness.dll", "C", signature, name), name, name, null, null, "Harness.dll", "C", signature, "hash", false, null, null, 0, null)
        {
            InjectionIndex = injectionIndex,
            IndexBase = indexBase,
        };
    }
}
