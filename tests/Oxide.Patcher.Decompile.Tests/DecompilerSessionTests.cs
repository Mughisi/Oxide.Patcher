using System.Text;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Decompile.Models;
using Xunit;

namespace Oxide.Patcher.Decompile.Tests;

public class DecompilerSessionTests
{
    private const string _calc = "public class Calc { public int Add(int a, int b) { return a + b; } }";
    private static readonly TimeSpan _patience = TimeSpan.FromSeconds(30);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static (byte[] Image, MethodKey Key, InMemoryAssemblyStore Store) CalcFolder(string source = _calc)
    {
        var image = TestGame.Compile(source, "Game");

        return (image, TestGame.KeyOf(image, "Game.dll", "Calc", "Add"), TestGame.Folder(("Game.dll", image)));
    }

    private static string ManySource(int count)
    {
        var text = new StringBuilder("public class Many {");
        for (var i = 0; i < count; i++)
        {
            text.Append(System.Globalization.CultureInfo.InvariantCulture, $" public int M{i}(int a) {{ return a + {i + 100}; }}");
        }

        return text.Append(" }").ToString();
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void RaiseMax(ref int target, int value)
    {
        int seen;
        while (value > (seen = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, seen) != seen)
        {
        }
    }

    [Fact]
    public async Task Decompiles_a_method_to_text()
    {
        var (_, key, store) = CalcFolder();
        using var session = new DecompilerSession(store);

        var result = await session.DecompileAsync(key, Token);

        Assert.Equal(DecompileOutcome.Ok, result.Outcome);
        Assert.Null(result.Message);
        Assert.NotNull(result.Method);
        Assert.Contains("int Add(int a, int b)", result.Method.Text);
        Assert.Contains("return a + b;", result.Method.Text);
        Assert.DoesNotContain('\r', result.Method.Text);
    }

    [Fact]
    public async Task A_method_that_is_not_there_is_MethodNotFound_and_an_assembly_that_is_not_there_is_AssemblyNotFound()
    {
        var (_, key, store) = CalcFolder();
        using var session = new DecompilerSession(store);

        var noMethod = await session.DecompileAsync(TestGame.Renamed(key, "Subtract"), Token);
        var noType = await session.DecompileAsync(key with { TypeName = "Nope.Calc" }, Token);
        var noAssembly = await session.DecompileAsync(key with { AssemblyName = "Missing.dll" }, Token);
        var badName = await session.DecompileAsync(key with { AssemblyName = "../Game.dll" }, Token);

        Assert.Equal(DecompileOutcome.MethodNotFound, noMethod.Outcome);
        Assert.Contains("Subtract", noMethod.Message);
        Assert.Equal(DecompileOutcome.MethodNotFound, noType.Outcome);
        Assert.Contains("Nope.Calc", noType.Message);
        Assert.Equal(DecompileOutcome.AssemblyNotFound, noAssembly.Outcome);
        Assert.Contains("Missing.dll", noAssembly.Message);
        Assert.Equal(DecompileOutcome.AssemblyNotFound, badName.Outcome);
        Assert.All(new[] { noMethod, noType, noAssembly, badName }, r => Assert.Null(r.Method));
    }

    [Fact]
    public async Task An_assembly_that_is_not_a_readable_assembly_is_Failed()
    {
        var (_, key, _) = CalcFolder();
        var store = TestGame.Folder(("Game.dll", [1, 2, 3, 4]));
        using var session = new DecompilerSession(store);

        var result = await session.DecompileAsync(key, Token);

        Assert.Equal(DecompileOutcome.Failed, result.Outcome);
        Assert.Contains("Game.dll", result.Message);
    }

    [Fact]
    public async Task An_abstract_or_interface_or_extern_method_is_NoBody()
    {
        const string source = """
            using System.Runtime.InteropServices;
            public abstract class Shape { public abstract int Area(); }
            public interface IThing { int Do(int x); }
            public class Native
            {
                [DllImport("kernel32.dll")] public static extern int GetTickCount();
                public static extern void Missing();
            }
            """;
        var image = TestGame.Compile(source, "Game");
        using var session = new DecompilerSession(TestGame.Folder(("Game.dll", image)));

        var abstractMethod = await session.DecompileAsync(TestGame.KeyOf(image, "Game.dll", "Shape", "Area"), Token);
        var interfaceMethod = await session.DecompileAsync(TestGame.KeyOf(image, "Game.dll", "IThing", "Do"), Token);
        var pinvoke = await session.DecompileAsync(TestGame.KeyOf(image, "Game.dll", "Native", "GetTickCount"), Token);
        var externMethod = await session.DecompileAsync(TestGame.KeyOf(image, "Game.dll", "Native", "Missing"), Token);

        Assert.Equal(DecompileOutcome.NoBody, abstractMethod.Outcome);
        Assert.Contains("abstract", abstractMethod.Message);
        Assert.Equal(DecompileOutcome.NoBody, interfaceMethod.Outcome);
        Assert.Contains("interface", interfaceMethod.Message);
        Assert.Equal(DecompileOutcome.NoBody, pinvoke.Outcome);
        Assert.Contains("P/Invoke", pinvoke.Message);
        Assert.Equal(DecompileOutcome.NoBody, externMethod.Outcome);
        Assert.Contains("extern", externMethod.Message);
        Assert.All(new[] { abstractMethod, interfaceMethod, pinvoke, externMethod }, r => Assert.Null(r.Method));
    }

    [Fact]
    public async Task A_decompiler_exception_is_Failed_with_the_message_and_the_session_stays_usable()
    {
        var (_, key, store) = CalcFolder();
        using var session = new DecompilerSession(store);
        session.BeforeDecompileAsync = (_, _) => throw new InvalidOperationException("the decompiler blew up");

        var failed = await session.DecompileAsync(key, Token);
        session.BeforeDecompileAsync = null;
        var recovered = await session.DecompileAsync(key, Token);

        Assert.Equal(DecompileOutcome.Failed, failed.Outcome);
        Assert.Contains("the decompiler blew up", failed.Message);
        Assert.Null(failed.Method);
        Assert.Equal(DecompileOutcome.Ok, recovered.Outcome);
        Assert.Contains("return a + b;", recovered.Method!.Text);
    }

    [Fact]
    public async Task The_second_request_for_a_method_is_served_from_the_cache()
    {
        var (_, key, store) = CalcFolder();
        using var session = new DecompilerSession(store);

        var first = await session.DecompileAsync(key, Token);
        var second = await session.DecompileAsync(key, Token);

        Assert.Equal(DecompileOutcome.Ok, second.Outcome);
        Assert.Same(first.Method, second.Method);
        Assert.Equal(1, session.DecompileCount);
    }

    [Fact]
    public async Task A_method_that_is_not_there_is_remembered_too_and_a_failure_is_not()
    {
        var (_, key, store) = CalcFolder();
        using var session = new DecompilerSession(store);
        var missing = TestGame.Renamed(key, "Subtract");

        await session.DecompileAsync(missing, Token);
        await session.DecompileAsync(missing, Token);
        session.BeforeDecompileAsync = (_, _) => throw new InvalidOperationException("boom");
        await session.DecompileAsync(key, Token);
        await session.DecompileAsync(key, Token);

        // The missing method never reached the decompiler; the failing one was attempted twice because failures are not cached.
        Assert.Equal(2, session.DecompileCount);
    }

    [Fact]
    public async Task Concurrent_requests_for_methods_of_one_assembly_do_not_run_two_decompiles_at_once()
    {
        var image = TestGame.Compile(ManySource(16), "Many");
        using var session = new DecompilerSession(TestGame.Folder(("Many.dll", image)));
        var keys = Enumerable.Range(0, 16).Select(i => TestGame.KeyOf(image, "Many.dll", "Many", $"M{i}")).ToArray();
        int running = 0, maximum = 0, entered = 0, queued = 0;
        var firstEntered = NewSignal();
        var allQueued = NewSignal();
        var releaseFirst = NewSignal();
        session.Queued = _ =>
        {
            if (Interlocked.Increment(ref queued) == 16)
            {
                allQueued.TrySetResult();
            }
        };
        session.BeforeDecompileAsync = async (_, _) =>
        {
            RaiseMax(ref maximum, Interlocked.Increment(ref running));
            if (Interlocked.Increment(ref entered) == 1)
            {
                firstEntered.SetResult();
                await releaseFirst.Task;
            }
            else
            {
                await Task.Yield();
            }

            Interlocked.Decrement(ref running);
        };

        var requests = keys.AsParallel().Select(key => session.DecompileAsync(key, Token).AsTask()).ToArray();
        await firstEntered.Task.WaitAsync(_patience, Token);
        await allQueued.Task.WaitAsync(_patience, Token);

        // While the first decompile is held, the other fifteen are waiting for the assembly: none has started.
        Assert.Equal(1, Volatile.Read(ref entered));
        releaseFirst.SetResult();
        var results = await Task.WhenAll(requests);

        Assert.Equal(1, maximum);
        Assert.All(results, r => Assert.Equal(DecompileOutcome.Ok, r.Outcome));
        for (var i = 0; i < 16; i++)
        {
            var result = results.Single(r => r.Method!.Text.Contains($"a + {i + 100};", StringComparison.Ordinal));
            Assert.Contains($"M{i}(", result.Method!.Text);
        }
    }

    private enum FirstFate
    {
        Succeeds,
        IsCancelled,
        Throws
    }

    /// <summary>
    /// Parks the first request inside the assembly lock, queues seven more for the very same method behind it, then lets the first one
    /// end the way <paramref name="fate"/> says. The first request is then held right after it released the lock until the seven others
    /// have finished, which is exactly the moment in which a result that is cached only after the lock is released is not yet there.
    /// Returns every result (the cancelled one as null) and the number of real decompiles.
    /// </summary>
    private static async Task<(DecompileResult?[] Results, int Decompiles)> SameMethodRaceAsync(FirstFate fate)
    {
        var (_, key, store) = CalcFolder();
        using var session = new DecompilerSession(store);
        var entered = NewSignal();
        var release = NewSignal();
        var queued = 0;
        var allQueued = NewSignal();
        var calls = 0;
        var released = 0;
        var othersFinished = NewSignal();
        session.AfterGateReleasedAsync = async _ =>
        {
            if (Interlocked.Increment(ref released) == 1)
            {
                await othersFinished.Task.WaitAsync(_patience);
            }
        };
        session.Queued = _ =>
        {
            if (Interlocked.Increment(ref queued) == 8)
            {
                allQueued.TrySetResult();
            }
        };
        session.BeforeDecompileAsync = async (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.SetResult();
                await release.Task.WaitAsync(ct);
                if (fate == FirstFate.Throws)
                {
                    throw new InvalidOperationException("the first decompile failed");
                }
            }
        };
        using var cancelFirst = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var first = session.DecompileAsync(key, cancelFirst.Token).AsTask();
        await entered.Task.WaitAsync(_patience, Token);
        var others = Enumerable.Range(0, 7).Select(_ => session.DecompileAsync(key, Token).AsTask()).ToArray();
        await allQueued.Task.WaitAsync(_patience, Token);
        if (fate == FirstFate.IsCancelled)
        {
            await cancelFirst.CancelAsync();
        }
        else
        {
            release.SetResult();
        }

        var results = new DecompileResult?[8];
        var rest = await Task.WhenAll(others).WaitAsync(_patience, Token);
        othersFinished.SetResult();
        if (fate == FirstFate.IsCancelled)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        }
        else
        {
            results[0] = await first;
        }

        Array.Copy(rest, 0, results, 1, 7);

        return (results, session.DecompileCount);
    }

    [Fact]
    public async Task Concurrent_requests_for_the_same_uncached_method_decompile_it_once()
    {
        var (results, decompiles) = await SameMethodRaceAsync(FirstFate.Succeeds);

        Assert.Equal(1, decompiles);
        Assert.All(results, r => Assert.Equal(DecompileOutcome.Ok, r!.Outcome));
        Assert.All(results, r => Assert.Same(results[0]!.Method, r!.Method));
    }

    [Fact]
    public async Task When_the_first_of_several_requests_for_one_method_is_cancelled_the_waiters_decompile_it_once_between_them()
    {
        var (results, decompiles) = await SameMethodRaceAsync(FirstFate.IsCancelled);

        Assert.Equal(2, decompiles);
        Assert.Null(results[0]);
        Assert.All(results.Skip(1), r => Assert.Equal(DecompileOutcome.Ok, r!.Outcome));
        Assert.All(results.Skip(1), r => Assert.Same(results[1]!.Method, r!.Method));
    }

    [Fact]
    public async Task When_the_first_of_several_requests_for_one_method_fails_the_failure_is_not_cached_and_the_waiters_decompile_it_once_between_them()
    {
        var (results, decompiles) = await SameMethodRaceAsync(FirstFate.Throws);

        Assert.Equal(2, decompiles);
        Assert.Equal(DecompileOutcome.Failed, results[0]!.Outcome);
        Assert.All(results.Skip(1), r => Assert.Equal(DecompileOutcome.Ok, r!.Outcome));
        Assert.All(results.Skip(1), r => Assert.Same(results[1]!.Method, r!.Method));
    }

    [Fact]
    public async Task Concurrent_requests_for_methods_of_different_assemblies_may_overlap()
    {
        var a = TestGame.Compile("public class A { public int F(int x) { return x + 1; } }", "AsmA");
        var b = TestGame.Compile("public class B { public int F(int x) { return x + 2; } }", "AsmB");
        using var session = new DecompilerSession(TestGame.Folder(("AsmA.dll", a), ("AsmB.dll", b)));
        int running = 0, maximum = 0;
        var bothRunning = NewSignal();
        session.BeforeDecompileAsync = async (_, _) =>
        {
            var now = Interlocked.Increment(ref running);
            RaiseMax(ref maximum, now);
            if (now == 2)
            {
                bothRunning.TrySetResult();
            }

            // Each decompile waits for the other one to be running too: it only gets there when the assemblies do not block each other.
            await bothRunning.Task.WaitAsync(_patience, Token);
            Interlocked.Decrement(ref running);
        };

        var forA = session.DecompileAsync(TestGame.KeyOf(a, "AsmA.dll", "A", "F"), Token).AsTask();
        var forB = session.DecompileAsync(TestGame.KeyOf(b, "AsmB.dll", "B", "F"), Token).AsTask();
        var results = await Task.WhenAll(forA, forB);

        Assert.Equal(2, maximum);
        Assert.Contains("x + 1;", results[0].Method!.Text);
        Assert.Contains("x + 2;", results[1].Method!.Text);
    }

    [Fact]
    public async Task Cancelling_a_request_before_it_starts_throws_OperationCanceledException()
    {
        var (_, key, store) = CalcFolder();
        using var session = new DecompilerSession(store);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => session.DecompileAsync(key, cancelled.Token).AsTask());

        Assert.Equal(0, session.DecompileCount);
        Assert.Equal(DecompileOutcome.Ok, (await session.DecompileAsync(key, Token)).Outcome);
    }

    [Fact]
    public async Task A_request_that_waits_for_the_assembly_lock_cancels_promptly()
    {
        var image = TestGame.Compile(ManySource(2), "Many");
        using var session = new DecompilerSession(TestGame.Folder(("Many.dll", image)));
        var first = TestGame.KeyOf(image, "Many.dll", "Many", "M0");
        var second = TestGame.KeyOf(image, "Many.dll", "Many", "M1");
        var firstEntered = NewSignal();
        var secondQueued = NewSignal();
        var releaseFirst = NewSignal();
        session.Queued = key =>
        {
            if (key == second)
            {
                secondQueued.TrySetResult();
            }
        };
        session.BeforeDecompileAsync = async (key, _) =>
        {
            if (key == first)
            {
                firstEntered.SetResult();
                await releaseFirst.Task;
            }
        };
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var holder = session.DecompileAsync(first, Token).AsTask();
        await firstEntered.Task.WaitAsync(_patience, Token);
        var waiter = session.DecompileAsync(second, cancel.Token).AsTask();
        await secondQueued.Task.WaitAsync(_patience, Token);
        await cancel.CancelAsync();

        // The holder is still decompiling; the waiter ends at once. A timeout here would be a TimeoutException, not the expected one.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter.WaitAsync(TimeSpan.FromSeconds(10), Token));
        Assert.False(holder.IsCompleted);
        releaseFirst.SetResult();
        Assert.Equal(DecompileOutcome.Ok, (await holder).Outcome);
        Assert.Equal(DecompileOutcome.Ok, (await session.DecompileAsync(second, Token)).Outcome);
    }

    [Fact]
    public async Task Invalidate_makes_the_next_request_read_the_source_again()
    {
        var (_, key, store) = CalcFolder();
        using var session = new DecompilerSession(store);
        var before = await session.DecompileAsync(key, Token);

        store.Write("Game.dll", TestGame.Compile("public class Calc { public int Add(int a, int b) { return a - b; } }", "Game"));
        var stale = await session.DecompileAsync(key, Token);
        session.Invalidate();
        var after = await session.DecompileAsync(key, Token);

        Assert.Contains("a + b;", before.Method!.Text);
        Assert.Same(before.Method, stale.Method);
        Assert.Contains("a - b;", after.Method!.Text);
        Assert.Equal(2, session.DecompileCount);
    }

    [Fact]
    public async Task A_request_in_flight_when_Invalidate_runs_finishes_with_its_old_data_and_the_next_one_sees_the_new()
    {
        var (_, key, store) = CalcFolder();
        using var session = new DecompilerSession(store);
        var entered = NewSignal();
        var release = NewSignal();
        var calls = 0;
        session.BeforeDecompileAsync = async (_, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.SetResult();
                await release.Task;
            }
        };

        var old = session.DecompileAsync(key, Token).AsTask();
        await entered.Task.WaitAsync(_patience, Token);
        store.Write("Game.dll", TestGame.Compile("public class Calc { public int Add(int a, int b) { return a - b; } }", "Game"));
        session.Invalidate();
        var fresh = await session.DecompileAsync(key, Token).AsTask().WaitAsync(_patience, Token);
        release.SetResult();
        var finished = await old;
        var again = await session.DecompileAsync(key, Token);

        // The new generation did not wait for the old one, the old one kept its own data, and its result never leaked into the new cache.
        Assert.Contains("a - b;", fresh.Method!.Text);
        Assert.Contains("a + b;", finished.Method!.Text);
        Assert.Same(fresh.Method, again.Method);
        Assert.Equal(2, session.DecompileCount);
    }

    [Fact]
    public async Task Dispose_lets_a_running_request_finish_and_makes_every_later_request_throw_ObjectDisposedException()
    {
        var (_, key, store) = CalcFolder();
        var session = new DecompilerSession(store);
        var entered = NewSignal();
        var release = NewSignal();
        session.BeforeDecompileAsync = async (_, _) =>
        {
            entered.SetResult();
            await release.Task;
        };

        var running = session.DecompileAsync(key, Token).AsTask();
        await entered.Task.WaitAsync(_patience, Token);
        session.Dispose();
        release.SetResult();
        var finished = await running;

        Assert.Equal(DecompileOutcome.Ok, finished.Outcome);
        Assert.Contains("return a + b;", finished.Method!.Text);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => session.DecompileAsync(key, Token).AsTask());
        session.Invalidate();
        session.Dispose();
    }

    [Fact]
    public async Task X_Original_is_read_when_it_exists_and_X_otherwise()
    {
        var original = TestGame.Compile(_calc, "Game");
        var patched = TestGame.Compile("public class Calc { public int Add(int a, int b) { return a * b; } }", "Game");
        var key = TestGame.KeyOf(original, "Game.dll", "Calc", "Add");
        using var both = new DecompilerSession(TestGame.Folder(("Game.dll", patched), ("Game_Original.dll", original)));
        using var only = new DecompilerSession(TestGame.Folder(("Game.dll", patched)));
        using var named = new DecompilerSession(TestGame.Folder(("Game.dll", patched), ("Game_Original.dll", original)));

        var fromOriginal = await both.DecompileAsync(key, Token);
        var fromPatched = await only.DecompileAsync(key, Token);
        var byOriginalName = await named.DecompileAsync(key with { AssemblyName = "Game_Original.dll" }, Token);

        Assert.Contains("a + b;", fromOriginal.Method!.Text);
        Assert.Contains("a * b;", fromPatched.Method!.Text);
        Assert.Contains("a + b;", byOriginalName.Method!.Text);
    }

    [Fact]
    public async Task No_file_handle_is_kept_after_a_decompile()
    {
        var image = TestGame.Compile(_calc, "Game");
        var key = TestGame.KeyOf(image, "Game.dll", "Calc", "Add");
        var directory = Path.Combine(Path.GetTempPath(), "oxide-patcher-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var game = Path.Combine(directory, "Game.dll");
            File.WriteAllBytes(game, image);
            File.WriteAllBytes(Path.Combine(directory, "System.Runtime.dll"), TestGame.SystemRuntime);
            using var session = new DecompilerSession(new DiskAssemblyStore(directory));

            var result = await session.DecompileAsync(key, Token);

            Assert.Equal(DecompileOutcome.Ok, result.Outcome);

            // An exclusive open fails while any handle (read, with whatever sharing) is still open; the session is still alive here.
            foreach (var file in Directory.GetFiles(directory))
            {
                using var exclusive = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Iterator_and_async_methods_decompile()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Threading.Tasks;
            public class Flow
            {
                public IEnumerable<int> Count(int n) { for (int i = 0; i < n; i++) { yield return i; } }
                public async Task<int> Later(int n) { await Task.Yield(); return n + 1; }
            }
            """;
        var image = TestGame.Compile(source, "Game");
        using var session = new DecompilerSession(TestGame.Folder(("Game.dll", image)));

        var iterator = await session.DecompileAsync(TestGame.KeyOf(image, "Game.dll", "Flow", "Count"), Token);
        var async = await session.DecompileAsync(TestGame.KeyOf(image, "Game.dll", "Flow", "Later"), Token);

        Assert.Equal(DecompileOutcome.Ok, iterator.Outcome);
        Assert.Contains("yield return", iterator.Method!.Text);
        Assert.Equal(DecompileOutcome.Ok, async.Outcome);
        Assert.Contains("await", async.Method!.Text);
    }

    [Fact]
    public async Task Nested_generic_overloaded_ref_and_compiler_generated_methods_are_found_by_the_key_a_hook_carries()
    {
        const string source = """
            namespace N
            {
                public class Outer
                {
                    public class Inner
                    {
                        public int Get(int x) { return x + 1; }
                        public int Get(ref int x) { x++; return x; }
                        public void Fill(out int y) { y = 2; }
                        public T Id<T>(T value) { return value; }
                    }

                    public System.Func<int, int> Make(int k) { return x => x + k; }
                }

                public class Gen<T> { public T Echo(T t) { return t; } }
            }
            """;
        var image = TestGame.Compile(source, "Game");
        using var session = new DecompilerSession(TestGame.Folder(("Game.dll", image)));

        var byValue = await session.DecompileAsync(TestGame.KeyOf(image, "Game.dll", "N.Outer/Inner", "Get", ["System.Int32"]), Token);
        var byRef = await session.DecompileAsync(TestGame.KeyOf(image, "Game.dll", "N.Outer/Inner", "Get", ["System.Int32&"]), Token);
        var outParameter = await session.DecompileAsync(TestGame.KeyOf(image, "Game.dll", "N.Outer/Inner", "Fill"), Token);
        var generic = await session.DecompileAsync(TestGame.KeyOf(image, "Game.dll", "N.Outer/Inner", "Id"), Token);
        var ofGenericType = await session.DecompileAsync(TestGame.KeyOf(image, "Game.dll", "N.Gen`1", "Echo"), Token);
        var closure = await session.DecompileAsync(TestGame.KeyOf(image, "Game.dll", m => m.Name.StartsWith("<Make>b__", StringComparison.Ordinal)), Token);

        Assert.Contains("return x + 1;", byValue.Method!.Text);
        Assert.Contains("ref int x", byRef.Method!.Text);
        Assert.Contains("out int y", outParameter.Method!.Text);
        Assert.Contains("T Id<T>(T value)", generic.Method!.Text);
        Assert.Contains("T Echo(T t)", ofGenericType.Method!.Text);
        Assert.Equal(DecompileOutcome.Ok, closure.Outcome);
        Assert.Contains("x + ", closure.Method!.Text);
    }

    [Fact]
    public async Task A_type_forwarded_to_another_assembly_is_decompiled_from_that_assembly()
    {
        var library = TestGame.Compile("namespace Fwd { public class T { public int F(int x) { return x * 2; } } }", "FwdLib");
        var facade = TestGame.Compile("[assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(Fwd.T))]", "Facade", library);
        using var session = new DecompilerSession(TestGame.Folder(("Facade.dll", facade), ("FwdLib.dll", library)));

        var result = await session.DecompileAsync(TestGame.KeyOf(library, "Facade.dll", "Fwd.T", "F"), Token);

        Assert.Equal(DecompileOutcome.Ok, result.Outcome);
        Assert.Contains("return x * 2;", result.Method!.Text);
    }
}
