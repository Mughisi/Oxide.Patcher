using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Serialization.Legacy;
using Xunit;

namespace Oxide.Patcher.Assemblies;

/// <summary>
/// Tests against the vanilla Rust Managed folder named by <c>OXIDE_TEST_RUST_MANAGED</c> and the patched one named by <c>OXIDE_TEST_RUST_PATCHED</c> (read only: nothing is written there).
/// </summary>
public sealed class RealAssemblyTests
{
    private static string Managed()
    {
        var path = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_MANAGED");
        Assert.SkipWhen(string.IsNullOrEmpty(path), "OXIDE_TEST_RUST_MANAGED is not set");

        return path;
    }

    [Fact]
    public void The_vanilla_Assembly_CSharp_loads_without_diagnostics_and_is_indexed_in_one_pass()
    {
        var store = new DiskAssemblyStore(Managed());
        var diagnostics = new DiagnosticList();
        var loader = new AssemblyLoader(store, diagnostics);

        // No sink: nothing may be written into the game folder.
        var assembly = loader.LoadOriginal("Assembly-CSharp.dll", null);
        Assert.NotNull(assembly);
        var index = new AssemblyIndex(assembly);

        Assert.Empty(diagnostics.Items);
        Assert.False(loader.IsSuspect("Assembly-CSharp.dll"));
        Assert.True(index.TypeCount > 5_000);
        var player = index.FindType("BasePlayer");
        Assert.NotNull(player);
        var method = player.Methods.First(m => m.HasBody && !m.IsConstructor);
        Assert.Same(method, index.FindMethod("BasePlayer", MethodSignatures.Of(method)));
    }

    [Fact]
    public void An_already_patched_Assembly_CSharp_without_an_original_is_reported_as_suspect()
    {
        var path = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_PATCHED");
        Assert.SkipWhen(string.IsNullOrEmpty(path), "OXIDE_TEST_RUST_PATCHED is not set");
        var store = new DiskAssemblyStore(path);
        Assert.SkipWhen(store.Exists("Assembly-CSharp_Original.dll"), "the patched folder has an original copy");
        var diagnostics = new DiagnosticList();
        var loader = new AssemblyLoader(store, diagnostics);

        Assert.Null(loader.LoadOriginal("Assembly-CSharp.dll", null));

        Assert.Equal(DiagnosticCodes.AssemblyAlreadyPatched, Assert.Single(diagnostics.Items).Code);
        Assert.True(loader.IsSuspect("Assembly-CSharp.dll"));
    }

    [Fact]
    public void Every_reference_of_Assembly_CSharp_resolves_through_the_source()
    {
        var store = new DiskAssemblyStore(Managed());
        using var resolver = new SourceAssemblyResolver(store);

        var assembly = new AssemblyLoader(store, new DiagnosticList()).LoadOriginal("Assembly-CSharp.dll", null);

        var unresolved = assembly!.MainModule.AssemblyReferences
            .Where(r =>
            {
                try
                {
                    return resolver.Resolve(r) is null;
                }
                catch (Mono.Cecil.AssemblyResolutionException)
                {
                    return true;
                }
            })
            .Select(r => r.Name)
            .ToArray();
        Assert.Empty(unresolved);
    }

    [Fact]
    public void Every_Assembly_CSharp_hook_of_the_Rust_project_resolves_with_the_exact_FindMethod()
    {
        var managed = Managed();
        var opj = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_OPJ");
        Assert.SkipWhen(string.IsNullOrEmpty(opj), "OXIDE_TEST_RUST_OPJ is not set");
        var (project, _) = LegacyOpjReader.Read(File.ReadAllBytes(opj));
        var store = new DiskAssemblyStore(managed);
        var assembly = new AssemblyLoader(store, new DiagnosticList()).LoadOriginal("Assembly-CSharp.dll", null);
        var index = new AssemblyIndex(assembly!);

        var hooks = project!.Layers.Single().Manifests
            .Where(m => m.AssemblyName == "Assembly-CSharp.dll")
            .SelectMany(m => m.Hooks)
            .ToArray();
        var unresolved = hooks
            .Where(h => index.FindMethod(h.TypeName, h.Signature) is null)
            .Select(h => $"{h.Name}: {h.TypeName}::{h.Signature.Name}")
            .ToArray();

        Assert.True(hooks.Length >= 850, $"expected the 850 Assembly-CSharp hooks, found {hooks.Length}");
        Assert.Empty(unresolved);
    }
}
