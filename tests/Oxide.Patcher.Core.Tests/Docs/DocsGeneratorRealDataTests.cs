using System.Diagnostics;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Docs.Models;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.Legacy;
using Xunit;
using static Oxide.Patcher.Patching.PatchEngineFixture;

namespace Oxide.Patcher.Docs;

/// <summary>
/// Docs generation over the real Rust project (<c>OXIDE_TEST_RUST_OPJ</c>) and the vanilla install (<c>OXIDE_TEST_RUST_MANAGED</c>, read only). Skipped when the variables are unset.
/// </summary>
public sealed class DocsGeneratorRealDataTests
{
    // The patcher needs Oxide.Core.dll to weave Simple hooks: the overlay below takes it from the patched folder whatever the vanilla folder holds (it may or may not have one).
    private static (IAssemblySource Input, ResolvedProject Project) Load()
    {
        var managed = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_MANAGED");
        var patched = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_PATCHED");
        var opj = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_OPJ");
        Assert.SkipWhen(string.IsNullOrEmpty(managed), "OXIDE_TEST_RUST_MANAGED is not set");
        Assert.SkipWhen(string.IsNullOrEmpty(patched), "OXIDE_TEST_RUST_PATCHED is not set");
        Assert.SkipWhen(string.IsNullOrEmpty(opj), "OXIDE_TEST_RUST_OPJ is not set");
        var (project, _) = LegacyOpjReader.Read(File.ReadAllBytes(opj));

        return (new OverlaySource(new DiskAssemblyStore(managed), new DiskAssemblyStore(patched), "Oxide.Core.dll"), new LayerMerger().Merge(project!));
    }

    private static async Task<(DocsData Data, DiagnosticList Diagnostics)> Generate(IAssemblySource input, ResolvedProject project)
    {
        var diagnostics = new DiagnosticList();

        return (await new DocsGenerator(Engine()).GenerateAsync(project, input, diagnostics, null, TestContext.Current.CancellationToken), diagnostics);
    }

    /// <summary>
    /// A folder whose listed files are taken from another folder.
    /// </summary>
    private sealed class OverlaySource(IAssemblySource primary, IAssemblySource secondary, params string[] fromSecondary) : IAssemblySource
    {
        private IAssemblySource For(string path) => fromSecondary.Contains(path, StringComparer.OrdinalIgnoreCase) ? secondary : primary;

        public bool Exists(string relativePath) => For(relativePath).Exists(relativePath);

        public Stream OpenRead(string relativePath) => For(relativePath).OpenRead(relativePath);

        public IEnumerable<string> EnumerateFiles(string searchPattern) => primary.EnumerateFiles(searchPattern);
    }

    [Fact]
    public async Task Real_Rust_docs_document_every_hook_but_the_two_that_are_never_called_and_are_identical_on_two_runs()
    {
        var (input, project) = Load();
        var watch = Stopwatch.StartNew();

        var (data, diagnostics) = await Generate(input, project);
        var first = DocsJson.Serialize(data);
        watch.Stop();
        var second = DocsJson.Serialize((await Generate(input, project)).Data);

        var hooks = project.Manifests.SelectMany(m => m.Hooks).Select(h => h.Hook).ToDictionary(h => h.Name, StringComparer.Ordinal);
        var summary = $"{diagnostics.Items.Count} diagnostics: {string.Join(" | ", diagnostics.Items.Take(10).Select(d => d.Code + " " + d.Message))}";

        // 867 hooks: all but the Initialize Oxide hook and InitLogging, which a plugin never sees.
        Assert.Equal(867, hooks.Count);
        Assert.Equal(865, data.Hooks.Length);
        Assert.Equal(770, data.Hooks.Count(h => h.Type == DocsHookType.Simple));
        Assert.Equal(95, data.Hooks.Count(h => h.Type == DocsHookType.Modify));
        Assert.DoesNotContain(data.Hooks, h => h.Name is "InitLogging" or "InitOxide");
        // Nothing is flagged in the project and no hook is deprecated; the 172 clone hooks are documented like any other hook.
        Assert.Equal(0, hooks.Values.Count(h => h.Flagged));
        Assert.Equal(0, hooks.Values.OfType<SimpleHook>().Count(h => h.Deprecation is not null));
        Assert.Equal(172, hooks.Values.Count(h => h.BaseHookName is not null));
        Assert.Equal(172, data.Hooks.Count(d => hooks[d.Name!].BaseHookName is not null));
        // Every hook was documented completely: no error, and no diagnostic from the in-memory patch run.
        Assert.Empty(data.Hooks.Where(h => h.Error is not null));
        Assert.True(diagnostics.Items.Count == 0, summary);
        // 52 Modify hooks do not call CallHook themselves (they patch the code around another hook), so there are no arguments to show.
        Assert.Equal(813, data.Hooks.Count(h => h.HookParameters is not null));
        Assert.Equal(52, data.Hooks.Count(h => h.HookParameters is null));
        Assert.Equal(140, data.Hooks.Count(h => h.ReturnTypeOverwrite is not null));
        Assert.Equal(second, first);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), $"docs took {watch.Elapsed}");
    }

    /// <summary>
    /// Compares the docs with the file the legacy tool wrote for the same project and the same vanilla folder (<c>OXIDE_TEST_LEGACY_DOCS</c>; made with
    /// <c>OxidePatcher.exe -c Rust.opj -p &lt;copy of Managed with Oxide.Core.dll&gt; -skip -docs docs.json</c> on a copy, since the legacy tool writes
    /// <c>_Original</c> files). Every value is equal except the names of locals (the legacy tool took them from the decompiler) and the
    /// order of the clones. Skipped when the variable is unset.
    /// </summary>
    [Fact]
    public async Task Real_Rust_docs_equal_the_legacy_docs_except_for_the_names_of_locals_and_the_code_after_the_injection()
    {
        var legacyPath = Environment.GetEnvironmentVariable("OXIDE_TEST_LEGACY_DOCS");
        Assert.SkipWhen(string.IsNullOrEmpty(legacyPath), "OXIDE_TEST_LEGACY_DOCS is not set");
        var (input, project) = Load();
        var (data, _) = await Generate(input, project);
        var legacy = DocsJson.Deserialize(File.ReadAllBytes(legacyPath))!;
        var hooks = project.Manifests.SelectMany(m => m.Hooks).Select(h => h.Hook).ToDictionary(h => h.Name, StringComparer.Ordinal);

        Assert.Equal(legacy.Hooks.Select(h => h.Name).Order(StringComparer.Ordinal), data.Hooks.Select(h => h.Name).Order(StringComparer.Ordinal));
        // The legacy tool found the injected call in the decompiled code of 830 hooks; the other 35 (Modify hooks that patch around a call) have no code either.
        Assert.Equal(830, legacy.Hooks.Count(h => h.CodeAfterInjection is not null));
        var renamed = 0;
        foreach (var expected in legacy.Hooks)
        {
            var actual = data.Hooks.Single(h => h.Name == expected.Name);
            Assert.Equal(expected with { HookParameters = null, CodeAfterInjection = null }, actual with { HookParameters = null }, new DocsHookComparer());
            Assert.Equal(expected.HookParameters?.Values, actual.HookParameters?.Values);
            Assert.Equal(expected.MethodData!.Arguments, actual.MethodData!.Arguments, new ArgumentsComparer());
            if (!(expected.HookParameters?.Keys ?? []).SequenceEqual(actual.HookParameters?.Keys ?? []))
            {
                renamed++;
                Assert.True(UsesLocals(hooks[expected.Name!]), $"{expected.Name}: arguments {string.Join(",", expected.HookParameters!.Keys)} vs {string.Join(",", actual.HookParameters!.Keys)}");
            }
        }

        Assert.Equal(172, renamed);
    }

    private static bool UsesLocals(HookDefinition hook) => hook switch
    {
        SimpleHook { ArgumentBehavior: ArgumentBehavior.UseArgumentString } simple => (simple.ArgumentString ?? string.Empty).Split([' ', ',', '=', '>'], StringSplitOptions.RemoveEmptyEntries).Any(t => t.Length > 1 && t[0] is 'l' or 'L' or 'v' or 'V' && char.IsAsciiDigit(t[1])),
        ModifyHook modify => modify.Instructions.Any(i => i.OpCode.StartsWith("ldloc", StringComparison.Ordinal)),
        _ => false
    };

    private sealed class DocsHookComparer : IEqualityComparer<DocsHook>
    {
        public bool Equals(DocsHook? x, DocsHook? y) =>
            x is not null && y is not null
            && x.Type == y.Type && x.Name == y.Name && x.HookName == y.HookName && x.HookDescription == y.HookDescription
            && x.ReturnTypeOverwrite == y.ReturnTypeOverwrite && x.ReturnBehavior == y.ReturnBehavior && x.TargetType == y.TargetType
            && x.Category == y.Category && x.MethodData!.MethodName == y.MethodData!.MethodName && x.MethodData.ReturnType == y.MethodData.ReturnType
            && x.CodeAfterInjection is null && y.CodeAfterInjection is null;

        public int GetHashCode(DocsHook obj) => obj.Name?.GetHashCode(StringComparison.Ordinal) ?? 0;
    }

    private sealed class ArgumentsComparer : IEqualityComparer<KeyValuePair<string, string>>
    {
        public bool Equals(KeyValuePair<string, string> x, KeyValuePair<string, string> y) => x.Key == y.Key && x.Value == y.Value;

        public int GetHashCode(KeyValuePair<string, string> obj) => obj.Key.GetHashCode(StringComparison.Ordinal);
    }
}
