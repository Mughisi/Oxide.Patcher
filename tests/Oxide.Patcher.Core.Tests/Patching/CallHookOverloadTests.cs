using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.Patching;

/// <summary>
/// An argument count that no <c>CallHook</c> overload takes is a clear failure of that hook, not an exception.
/// </summary>
public sealed class CallHookOverloadTests
{
    private const string _source = "public class C { public void Two(int a, string b) { } }";

    // An Oxide.Core whose Interface stops at one argument and has no params overload.
    private const string _smallOxideCore = """
        namespace Oxide.Core
        {
            public static class Interface
            {
                public static object CallHook(string hook) { return null; }
                public static object CallHook(string hook, object a) { return null; }
            }
        }
        """;

    private static (HookResult Result, DiagnosticList Diagnostics, int Instructions) Apply(SimpleHook hook, string oxideCoreSource)
    {
        var run = HookHarness.Run(_source, "C", "Two", []);
        using var oxideCore = AssemblyDefinition.ReadAssembly(new MemoryStream(CorpusCompiler.Compile(oxideCoreSource, "Oxide.Core")));
        var oxide = OxideInterface.Load(oxideCore);
        Assert.NotNull(oxide);
        var diagnostics = new DiagnosticList();
        var context = new HookApplyContext(run.Assembly, run.Method, run.Weaver, oxide, new AssemblyLoader(run.Store, diagnostics), new Dictionary<HookId, HookDefinition> { [hook.Id] = hook }, diagnostics);

        var result = new SimpleHookApplier().Apply(hook, context);

        return (result, diagnostics, run.Weaver.Instructions.Count);
    }

    private static SimpleHook TwoArgumentHook()
    {
        var signature = new MethodSignature(MethodExposure.Public, "System.Void", "Two", ["System.Int32", "System.String"]);

        return new SimpleHook(HookId.From("Harness.dll", "C", signature, "OnTwo"), "OnTwo", "OnTwo", null, null, "Harness.dll", "C", signature, "hash", false, null, null, 0, null)
        {
            InjectionIndex = 0,
            ArgumentBehavior = ArgumentBehavior.JustParams,
        };
    }

    [Fact]
    public void More_arguments_than_any_overload_takes_and_no_params_overload_fails_the_hook_with_a_clear_diagnostic_and_changes_nothing()
    {
        var hook = TwoArgumentHook();

        var (result, diagnostics, instructions) = Apply(hook, _smallOxideCore);

        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.Contains("2 arguments", result.Reason, StringComparison.Ordinal);
        var diagnostic = Assert.Single(diagnostics.Items, d => d.Code == DiagnosticCodes.CallHookOverloadMissing);
        Assert.Equal(Severity.Error, diagnostic.Severity);
        Assert.Equal(hook.Id, diagnostic.Hook);
        Assert.Equal(2, instructions); // nop; ret: the weaver was not touched
    }

    [Fact]
    public void The_same_hook_applies_when_Oxide_Core_has_a_params_overload()
    {
        var (result, diagnostics, _) = Apply(TwoArgumentHook(), FakeOxideCore.Source(recording: false));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        Assert.DoesNotContain(diagnostics.Items, d => d.Code == DiagnosticCodes.CallHookOverloadMissing);
    }
}
