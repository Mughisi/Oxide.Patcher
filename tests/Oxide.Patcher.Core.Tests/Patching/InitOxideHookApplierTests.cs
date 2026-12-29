using System.Globalization;
using System.Text.RegularExpressions;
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
/// The Initialize Oxide applier against the legacy algorithm (<c>legacy/src/OpjData/Hooks/InitOxide.cs</c>).
/// </summary>
public sealed partial class InitOxideHookApplierTests
{
    private const string _source = """
        public class C
        {
            public int Field;
            public void Iv() { }
            public int Branch(int x) { if (x == 0) { return 1; } return 2; }
            public int Sw(int x) { switch (x) { case 0: return 10; case 1: return 20; case 2: return 30; default: return 0; } }
        }
        """;

    private const string _call = "call System.Void Oxide.Core.Interface::Initialize()";

    private static string[] Lines(MethodDefinition method) =>
        IlAssert.Dump(method).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    private static string[] Original(string method)
    {
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(CorpusCompiler.Compile(_source, "Original")));

        return Lines(assembly.MainModule.GetType("C").Methods.Single(m => m.Name == method));
    }

    [GeneratedRegex(@"^brfalse(\.s)? \d+$")]
    private static partial Regex ConditionalBranch();

    [Fact]
    public void InitOxide_inserts_the_bootstrap_call_at_the_index_and_returns_Applied()
    {
        var (method, result) = HookHarness.Apply(_source, "C", "Iv", HookHarness.InitOxide(1));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        Assert.Null(result.Reason);
        IlAssert.MethodIs(method, "nop", _call, "ret");
    }

    [Fact]
    public void InitOxide_at_index_zero_puts_the_call_first()
    {
        var (method, result) = HookHarness.Apply(_source, "C", "Iv", HookHarness.InitOxide(0));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        IlAssert.MethodIs(method, _call, "nop", "ret");
    }

    [Theory]
    [InlineData(2)]
    [InlineData(99)]
    [InlineData(-1)]
    public void InitOxide_index_out_of_range_returns_Failed(int index)
    {
        var run = HookHarness.Run(_source, "C", "Iv", [HookHarness.InitOxide(index)]);

        var result = Assert.Single(run.Results);
        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.NotNull(result.Reason);
        Assert.Equal(2, run.Weaver.Instructions.Count);
        Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.InjectionIndexOutOfRange && d.Hook == result.Id);
    }

    [Fact]
    public void A_branch_to_the_injection_point_is_redirected_to_the_bootstrap_call()
    {
        var original = Original("Branch");
        var branch = original.Select((line, i) => (line, i)).First(x => ConditionalBranch().IsMatch(x.line));
        var target = int.Parse(branch.line[(branch.line.IndexOf(' ', StringComparison.Ordinal) + 1)..], CultureInfo.InvariantCulture);

        var (method, result) = HookHarness.Apply(_source, "C", "Branch", HookHarness.InitOxide(target));

        Assert.Equal(HookOutcome.Applied, result.Outcome);
        var lines = Lines(method);
        Assert.Equal(branch.line, lines[branch.i]);
        Assert.Equal(_call, lines[target]);
        Assert.Equal(original[target], lines[target + 1]);
    }

    [Fact]
    public void A_switch_case_that_jumps_to_the_injection_point_is_not_redirected_and_a_warning_says_so()
    {
        var table = Original("Sw").First(line => line.StartsWith("switch [", StringComparison.Ordinal));
        var target = int.Parse(table["switch [".Length..].Split(',')[0], CultureInfo.InvariantCulture);

        var run = HookHarness.Run(_source, "C", "Sw", [HookHarness.InitOxide(target)]);

        Assert.Equal(HookOutcome.Applied, Assert.Single(run.Results).Outcome);
        var warning = Assert.Single(run.Diagnostics, d => d.Code == DiagnosticCodes.InjectionAtJumpTarget);
        Assert.Equal(Severity.Warning, warning.Severity);
    }

    [Fact]
    public void IndexBase_Original_counts_the_vanilla_instructions()
    {
        var run = HookHarness.Run(_source, "C", "Iv", [HookHarness.Simple(), HookHarness.InitOxide(1, IndexBase.Original)]);

        Assert.All(run.Results, r => Assert.Equal(HookOutcome.Applied, r.Outcome));
        IlAssert.MethodIs(run.Method, "ldstr \"OnTest\"", "call System.Object Oxide.Core.Interface::CallHook(System.String)", "pop", "nop", _call, "ret");
    }

    [Fact]
    public void Without_Oxide_Core_the_hook_fails_with_a_reason()
    {
        var run = HookHarness.Run(_source, "C", "Iv", [HookHarness.InitOxide(0)], withOxideCore: false);

        var result = Assert.Single(run.Results);
        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.Contains("Initialize", result.Reason, StringComparison.Ordinal);
        Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.OxideCoreUnavailable && d.Hook == result.Id);
        Assert.Equal(2, run.Weaver.Instructions.Count);
    }

    [Fact]
    public void Without_an_Initialize_method_in_Oxide_Core_the_hook_fails_with_a_reason()
    {
        var run = HookHarness.Run(_source, "C", "Iv", [HookHarness.InitOxide(0)], withoutInitialize: true);

        var result = Assert.Single(run.Results);
        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.Contains(run.Diagnostics, d => d.Code == DiagnosticCodes.OxideCoreUnavailable);
    }

    [Fact]
    public void The_applier_refuses_a_hook_of_another_kind()
    {
        var applier = new InitOxideHookApplier();
        var run = HookHarness.Run(_source, "C", "Iv", [HookHarness.InitOxide(0)]);
        var context = new HookApplyContext(run.Assembly, run.Method, run.Weaver, null, new AssemblyLoader(run.Store, new DiagnosticList()), new Dictionary<HookId, HookDefinition>(), new DiagnosticList());

        var result = applier.Apply(HookHarness.Simple(), context);

        Assert.Equal(HookOutcome.Failed, result.Outcome);
        Assert.Equal(typeof(InitOxideHook), applier.HookType);
    }

    [Fact]
    public void The_call_is_imported_into_the_patched_module()
    {
        var (method, _) = HookHarness.Apply(_source, "C", "Iv", HookHarness.InitOxide(0));

        var reference = Assert.IsAssignableFrom<MethodReference>(method.Body.Instructions[0].Operand);
        Assert.Same(method.Module, reference.Module);
        Assert.Equal("Oxide.Core", reference.DeclaringType.Scope.Name);
    }
}
