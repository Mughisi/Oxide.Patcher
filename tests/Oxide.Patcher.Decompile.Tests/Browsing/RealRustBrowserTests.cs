using System.Diagnostics;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Decompile.Browsing;
using Oxide.Patcher.Decompile.Browsing.Models;
using Oxide.Patcher.Diagnostics;
using Xunit;

namespace Oxide.Patcher.Decompile.Tests.Browsing;

/// <summary>
/// Browses the real Rust server assemblies. Skipped when <c>OXIDE_TEST_RUST_MANAGED</c> is not set; the folder is only read.
/// </summary>
public class RealRustBrowserTests
{
    private const string _game = "Assembly-CSharp.dll";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static DiskAssemblyStore Rust()
    {
        var managed = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_MANAGED");
        Assert.SkipWhen(string.IsNullOrEmpty(managed), "OXIDE_TEST_RUST_MANAGED is not set");
        Assert.SkipUnless(Directory.Exists(managed), managed + " does not exist");

        return new DiskAssemblyStore(managed);
    }

    private static AssemblyIndex Index(IAssemblySource store) =>
        new(new AssemblyLoader(store, new DiagnosticList()).LoadOriginal(_game, null) ?? throw new InvalidOperationException(_game + " did not load."));

    private static async Task<List<TypeSummary>> AllTypes(AssemblyBrowser browser)
    {
        var all = new List<TypeSummary>();
        var pending = new Stack<TypeSummary>();
        foreach (var space in await browser.NamespacesAsync(_game, Token))
        {
            foreach (var type in await browser.TypesAsync(_game, space, true, Token))
            {
                pending.Push(type);
            }
        }

        while (pending.TryPop(out var type))
        {
            all.Add(type);
            foreach (var nested in (await browser.MembersAsync(_game, type.FullName, true, Token)).Where(m => m.Kind == MemberKind.NestedType))
            {
                pending.Push(await browser.DescribeTypeAsync(_game, type.FullName + "/" + nested.Name, Token)
                    ?? throw new InvalidOperationException(nested.Name + " was not found."));
            }
        }

        return all;
    }

    [Fact]
    public async Task Assembly_CSharp_types_sum_to_the_Cecil_count()
    {
        var store = Rust();
        using var browser = new AssemblyBrowser(store);

        var types = await AllTypes(browser);

        Assert.Contains(_game, browser.Assemblies());
        Assert.Equal(Index(store).TypeCount, types.Count);
    }

    [Fact]
    public async Task The_game_assemblies_are_listed_as_managed()
    {
        using var browser = new AssemblyBrowser(Rust());

        var managed = await browser.ManagedAssembliesAsync(Token);

        TestContext.Current.SendDiagnosticMessage($"{managed.Length} of {browser.Assemblies().Length} assemblies are managed");
        Assert.Contains(_game, managed);
        Assert.Contains("UnityEngine.dll", managed);
        Assert.Subset(browser.Assemblies().ToHashSet(StringComparer.Ordinal), managed.ToHashSet(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Compiler_generated_types_are_a_minority_and_all_flagged()
    {
        using var browser = new AssemblyBrowser(Rust());

        var types = await AllTypes(browser);
        var flagged = types.Count(t => t.IsCompilerGenerated);

        TestContext.Current.SendDiagnosticMessage($"{flagged} of {types.Count} types are compiler-generated");
        Assert.InRange(flagged, 1, types.Count / 2);
        Assert.All(types, t => Assert.Equal(t.FullName.Contains('<') || t.FullName.Contains('>'), t.IsCompilerGenerated));
    }

    [Fact]
    public async Task Search_finds_BasePlayer_Hurt_by_type_member_form_and_each_result_is_a_method_a_hook_could_target()
    {
        var store = Rust();
        using var browser = new AssemblyBrowser(new OneAssembly(store, _game));
        var index = Index(store);

        var results = await browser.SearchAsync("BasePlayer::Hurt", 100, Token);

        TestContext.Current.SendDiagnosticMessage(string.Join("; ", results.Take(10).Select(r => $"{r.TypeFullName}: {r.Display}")));
        Assert.Contains(results, r => r.TypeFullName == "BasePlayer" && r.Signature?.Name == "Hurt");
        Assert.All(results.Where(r => r.Kind == MemberKind.Method), r => Assert.NotNull(index.FindMethod(r.TypeFullName, r.Signature!)));
        Assert.Equal(MemberKind.Method, results[0].Kind);
        Assert.Equal(("BasePlayer", "Hurt"), (results[0].TypeFullName, results[0].Signature!.Name));
    }

    [Fact]
    public async Task Building_the_search_index_for_Assembly_CSharp_takes_under_10_seconds_and_a_query_under_100_ms_after()
    {
        using var browser = new AssemblyBrowser(new OneAssembly(Rust(), _game));
        Assert.Equal([_game], browser.Assemblies());

        var build = Stopwatch.StartNew();
        var first = await browser.SearchAsync("Hurt", 100, Token);
        build.Stop();
        var slowest = TimeSpan.Zero;
        foreach (var query in new[] { "Hurt", "a", "e", "BasePlayer::Hurt", "Player.On", "zzzz_nothing" })
        {
            var watch = Stopwatch.StartNew();
            await browser.SearchAsync(query, 100, Token);
            watch.Stop();
            slowest = watch.Elapsed > slowest ? watch.Elapsed : slowest;
        }

        var timing = $"index built (first query included) in {build.ElapsedMilliseconds} ms; slowest later query {slowest.TotalMilliseconds:F1} ms";
        TestContext.Current.SendDiagnosticMessage(timing);
        Assert.NotEmpty(first);
        Assert.True(build.Elapsed < TimeSpan.FromSeconds(10), timing);
        Assert.True(slowest < TimeSpan.FromMilliseconds(100), timing);
    }

    [Fact]
    public async Task Searching_the_whole_folder_works()
    {
        using var browser = new AssemblyBrowser(Rust());

        var build = Stopwatch.StartNew();
        var results = await browser.SearchAsync("BasePlayer", 20, Token);
        build.Stop();

        TestContext.Current.SendDiagnosticMessage($"whole folder ({browser.Assemblies().Length} assemblies) indexed in {build.ElapsedMilliseconds} ms");
        Assert.Contains(results, r => r.Kind == MemberKind.NestedType && r.TypeFullName == "BasePlayer" && r.AssemblyName == _game);
    }

    /// <summary>
    /// The game folder with all but one assembly hidden.
    /// </summary>
    private sealed class OneAssembly(IAssemblySource inner, string name) : IAssemblySource
    {
        public bool Exists(string relativePath) => inner.Exists(relativePath);

        public Stream OpenRead(string relativePath) => inner.OpenRead(relativePath);

        public IEnumerable<string> EnumerateFiles(string searchPattern) =>
            inner.EnumerateFiles(searchPattern).Where(file => string.Equals(file, name, StringComparison.OrdinalIgnoreCase));
    }
}
