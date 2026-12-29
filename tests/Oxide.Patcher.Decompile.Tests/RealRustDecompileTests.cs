using System.Diagnostics;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Diagnostics;
using Xunit;

namespace Oxide.Patcher.Decompile.Tests;

/// <summary>
/// Decompiles the real Rust server assemblies. Skipped when <c>OXIDE_TEST_RUST_MANAGED</c> is not set; the folder is only read.
/// </summary>
public class RealRustDecompileTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static (DiskAssemblyStore Store, MethodKey Big, MethodKey Small) Rust()
    {
        var managed = Environment.GetEnvironmentVariable("OXIDE_TEST_RUST_MANAGED");
        Assert.SkipWhen(string.IsNullOrEmpty(managed), "OXIDE_TEST_RUST_MANAGED is not set");
        Assert.SkipUnless(Directory.Exists(managed), managed + " does not exist");
        var store = new DiskAssemblyStore(managed);
        var assembly = new AssemblyLoader(store, new DiagnosticList()).LoadOriginal("Assembly-CSharp.dll", null)
            ?? throw new InvalidOperationException("Assembly-CSharp did not load.");
        var index = new AssemblyIndex(assembly);
        var big = index.FindType("BasePlayer")!.Methods.Single(m => m.Name == "OnProjectileAttack");
        var small = index.FindType("WireTool")!.Methods.Single(m => m.Name == "AttemptClearSlot");

        return (
            store,
            new MethodKey("Assembly-CSharp.dll", "BasePlayer", MethodSignatures.Of(big)),
            new MethodKey("Assembly-CSharp.dll", "WireTool", MethodSignatures.Of(small)));
    }

    [Fact]
    public async Task Decompiles_BasePlayer_OnProjectileAttack_within_a_budget_and_the_second_time_is_instant()
    {
        var (store, big, _) = Rust();
        using var session = new DecompilerSession(store);

        var first = Stopwatch.StartNew();
        var result = await session.DecompileAsync(big, Token);
        first.Stop();
        var second = Stopwatch.StartNew();
        var again = await session.DecompileAsync(big, Token);
        second.Stop();

        var timing = $"BasePlayer.OnProjectileAttack: first request {first.ElapsedMilliseconds} ms (includes reading Assembly-CSharp and its references), second {second.Elapsed.TotalMilliseconds:F3} ms, {result.Method?.Text.Length} characters";
        TestContext.Current.SendDiagnosticMessage(timing);
        Assert.True(result.Outcome == DecompileOutcome.Ok, result.Message);
        Assert.Contains("OnProjectileAttack(RPCMessage msg)", result.Method!.Text);
        Assert.True(first.Elapsed < TimeSpan.FromSeconds(30), timing);
        Assert.Same(result.Method, again.Method);
        Assert.True(second.Elapsed < TimeSpan.FromMilliseconds(200), timing);
        Assert.Equal(1, session.DecompileCount);
    }

    [Fact]
    public async Task Cancelling_a_running_decompile_returns_promptly()
    {
        var (store, big, small) = Rust();
        using var session = new DecompilerSession(store);

        // Reading the assembly is not cancellable (it is one pass over an in-memory image); warm it up so that the cancel hits ILSpy.
        var warm = await session.DecompileAsync(small, Token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(50));

        var stopwatch = Stopwatch.StartNew();
        var outcome = await Record.ExceptionAsync(() => session.DecompileAsync(big, cancel.Token).AsTask());
        var awaited = stopwatch.Elapsed;
        stopwatch.Restart();
        var again = await session.DecompileAsync(big, Token);
        var recovered = stopwatch.Elapsed;

        var timing = $"cancelled call ended after {awaited.TotalMilliseconds:F0} ms; the same method decompiled again took {recovered.TotalMilliseconds:F0} ms";
        TestContext.Current.SendDiagnosticMessage(timing);
        Assert.Equal(DecompileOutcome.Ok, warm.Outcome);
        Assert.IsAssignableFrom<OperationCanceledException>(outcome);
        Assert.True(awaited < TimeSpan.FromSeconds(2), timing);
        Assert.Equal(DecompileOutcome.Ok, again.Outcome);
        Assert.Contains("OnProjectileAttack(RPCMessage msg)", again.Method!.Text);
    }
}
