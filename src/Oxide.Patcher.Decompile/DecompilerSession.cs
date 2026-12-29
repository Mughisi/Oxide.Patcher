using System.Collections.Concurrent;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.CSharp.OutputVisitor;
using ICSharpCode.Decompiler.Metadata;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Decompile.Mapping;
using Oxide.Patcher.Decompile.Models;

namespace Oxide.Patcher.Decompile;

/// <summary>
/// Decompiles single methods of one game folder with ILSpy and caches the results until <see cref="Invalidate"/>. Thread-safe: ILSpy's <see cref="CSharpDecompiler"/> is not,
/// so each assembly has one decompiler and one lock. Everything is read into memory, so no file handle is held, and a missing assembly reference does not fail a decompile.
/// After <see cref="Dispose"/> new requests throw <see cref="ObjectDisposedException"/>.
/// </summary>
public sealed class DecompilerSession : IMethodDecompiler, IDisposable
{
    private const int _maxForwardDepth = 4;

    private readonly IAssemblySource _source;
    private readonly TimeProvider _clock;
    private Generation _generation;
    private volatile bool _disposed;
    private int _decompileCount;
    private long _lastDecompileTicks;

    /// <summary>
    /// Creates a session over a game folder.
    /// </summary>
    /// <param name="source">Where the assemblies are read from; read again after <see cref="Invalidate"/>.</param>
    /// <param name="clock">The time source used to measure how long a decompile takes; null uses <see cref="TimeProvider.System"/>.</param>
    public DecompilerSession(IAssemblySource source, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(source);

        _source = source;
        _clock = clock ?? TimeProvider.System;
        _generation = new Generation(source);
    }

    /// <summary>
    /// Test seam: awaited inside the assembly's lock right before ILSpy runs. An exception it throws is treated like an ILSpy failure.
    /// </summary>
    internal Func<MethodKey, CancellationToken, Task>? BeforeDecompileAsync { get; set; }

    /// <summary>
    /// Test seam: called when a request is about to wait for its assembly's lock.
    /// </summary>
    internal Action<MethodKey>? Queued { get; set; }

    /// <summary>
    /// Test seam: awaited by a request right after it released its assembly's lock, before it returns.
    /// </summary>
    internal Func<MethodKey, Task>? AfterGateReleasedAsync { get; set; }

    /// <summary>
    /// How many times ILSpy was asked to decompile a method since the session was created; for tests.
    /// </summary>
    internal int DecompileCount => Volatile.Read(ref _decompileCount);

    /// <summary>
    /// How long the last decompile took, by the session's clock; zero before the first one.
    /// </summary>
    internal TimeSpan LastDecompileDuration => _clock.GetElapsedTime(0, Volatile.Read(ref _lastDecompileTicks));

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">The session was disposed before the request started.</exception>
    /// <exception cref="ArgumentException"><paramref name="key"/> has no assembly, type or signature.</exception>
    public async ValueTask<DecompileResult> DecompileAsync(MethodKey key, CancellationToken ct)
    {
        if (key.AssemblyName is null || key.TypeName is null || key.Signature is null)
        {
            throw new ArgumentException("The key must name an assembly, a type and a method signature.", nameof(key));
        }

        ct.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(_disposed, this);

        // This request lives and dies with the generation it started in.
        var generation = Volatile.Read(ref _generation);
        if (generation.Cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        // Off the caller's thread, as reading and decompiling can take seconds. Cancelling ends the wait at once; the work stops at ILSpy's next cancellation check.
        var work = Task.Run(() => RunAsync(generation, key, ct), ct);

        return await work.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Invalidate()
    {
        if (_disposed)
        {
            return;
        }

        Volatile.Write(ref _generation, new Generation(_source));
    }

    /// <summary>
    /// Ends the session for new requests; see the class remarks. Calling it again does nothing.
    /// </summary>
    public void Dispose() => _disposed = true;

    private static DecompileResult NoBody(MethodDefinition method)
    {
        var name = $"{method.DeclaringType.FullName}.{method.Name}";
        var reason = method switch
        {
            { IsAbstract: true } when method.DeclaringType.IsInterface => $"'{name}' is an interface method and has no body.",
            { IsAbstract: true } => $"'{name}' is abstract and has no body.",
            { IsPInvokeImpl: true } => $"'{name}' is a P/Invoke (extern) method: it is implemented by native code and has no managed body.",
            { IsInternalCall: true } => $"'{name}' is implemented inside the runtime and has no managed body.",
            { IsRuntime: true } => $"'{name}' is implemented by the runtime (a delegate member, for example) and has no managed body.",
            _ => $"'{name}' is declared extern and has no body."
        };

        return new DecompileResult(DecompileOutcome.NoBody, reason, null);
    }

    private static DecompiledMethod Decompile(CSharpDecompiler decompiler, MethodDefinition method)
    {
        var handle = MetadataTokens.MethodDefinitionHandle((int)method.MetadataToken.RID);
        var tree = decompiler.Decompile(handle);
        using var writer = new StringWriter { NewLine = "\n" };

        // The statement map needs the text locations this writer records in the tree.
        var tokens = TokenWriter.CreateWriterThatSetsLocationsInAST(writer, "    ");
        tree.AcceptVisitor(new CSharpOutputVisitor(tokens, FormattingOptionsFactory.CreateAllman()));

        return StatementMapper.Map(decompiler, tree, writer.ToString(), method);
    }

    private async Task<DecompileResult> RunAsync(Generation generation, MethodKey key, CancellationToken ct)
    {
        var assemblyName = key.AssemblyName;
        for (var depth = 0; ; depth++)
        {
            var (result, forwardedTo) = await DecompileInAsync(generation, assemblyName, key, ct).ConfigureAwait(false);
            if (result is not null)
            {
                // Already cached by DecompileInAsync, inside the lock of the assembly that produced it.
                return result;
            }

            // The type is forwarded (a facade): the method lives in another assembly, which has its own decompiler and lock. The lock of
            // this one was released first, so two assemblies never wait for each other.
            if (depth >= _maxForwardDepth)
            {
                return new DecompileResult(DecompileOutcome.MethodNotFound, $"The type '{key.TypeName}' is forwarded through too many assemblies.", null);
            }

            assemblyName = forwardedTo!;
        }
    }

    /// <summary>
    /// Stores a result in the cache of the generation the request started in and returns it; a failure is not stored, so it can be retried.
    /// Call it while the assembly's lock is held.
    /// </summary>
    private static DecompileResult Remember(Generation generation, MethodKey key, DecompileResult result)
    {
        if (result.Outcome is not DecompileOutcome.Failed)
        {
            generation.Cache[key] = result;
        }

        return result;
    }

    /// <summary>
    /// Decompiles in one assembly; a null result with a file name means the method is in the assembly the type is forwarded to.
    /// </summary>
    private async Task<(DecompileResult? Result, string? ForwardedTo)> DecompileInAsync(Generation generation, string assemblyName, MethodKey key, CancellationToken ct)
    {
        var entry = generation.Entries.GetOrAdd(assemblyName, static _ => new AssemblyEntry());
        Queued?.Invoke(key);
        await entry.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Another request may have decompiled this very method while this one waited.
            if (generation.Cache.TryGetValue(key, out var cached))
            {
                return (cached, null);
            }

            if (!entry.IsLoaded)
            {
                entry.Load(generation, assemblyName);
            }

            if (entry.Failure is not null)
            {
                return (Remember(generation, key, entry.Failure), null);
            }

            var (method, message) = entry.Find(key);
            if (method is null)
            {
                return (Remember(generation, key, new DecompileResult(DecompileOutcome.MethodNotFound, message, null)), null);
            }

            var home = method.Module.Assembly.Name.Name;
            if (!string.Equals(home, entry.SimpleName, StringComparison.OrdinalIgnoreCase))
            {
                return (null, home + ".dll");
            }

            // An extern method without DllImport has IL flags but no code (RVA 0), and Cecil still reports a body for it.
            if (!method.HasBody || method.RVA == 0)
            {
                return (Remember(generation, key, NoBody(method)), null);
            }

            return (Remember(generation, key, await DecompileAsync(entry, method, key, ct).ConfigureAwait(false)), null);
        }
        finally
        {
            entry.Gate.Release();
            if (AfterGateReleasedAsync is { } afterRelease)
            {
                await afterRelease(key).ConfigureAwait(false);
            }
        }
    }

    private async Task<DecompileResult> DecompileAsync(AssemblyEntry entry, MethodDefinition method, MethodKey key, CancellationToken ct)
    {
        var decompiler = entry.Decompiler!;
        var start = _clock.GetTimestamp();
        Interlocked.Increment(ref _decompileCount);
        decompiler.CancellationToken = ct;
        try
        {
            if (BeforeDecompileAsync is { } hook)
            {
                await hook(key, ct).ConfigureAwait(false);
            }

            return new DecompileResult(DecompileOutcome.Ok, null, Decompile(decompiler, method));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // ILSpy throws many exception types on odd IL; any of them is a failed decompile, reported as data.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            // A cancelled decompile may surface as another exception type on its way out of ILSpy: it is still a cancellation.
            ct.ThrowIfCancellationRequested();

            return new DecompileResult(DecompileOutcome.Failed, $"The decompiler failed on '{method.DeclaringType.FullName}.{method.Name}': {ex.Message}", null);
        }
        finally
        {
            decompiler.CancellationToken = default;
            Volatile.Write(ref _lastDecompileTicks, _clock.GetElapsedTime(start).Ticks);
        }
    }

    /// <summary>
    /// One assembly of one generation. Everything but the lock is used only while holding it.
    /// </summary>
    private sealed class AssemblyEntry
    {
        private AssemblyDefinition? _cecil;
        private AssemblyIndex? _index;

        public SemaphoreSlim Gate { get; } = new(1, 1);

        public bool IsLoaded { get; private set; }

        /// <summary>
        /// Set when the assembly could not be loaded; every request of the generation gets it.
        /// </summary>
        public DecompileResult? Failure { get; private set; }

        public string SimpleName { get; private set; } = string.Empty;

        public CSharpDecompiler? Decompiler { get; private set; }

        public void Load(Generation generation, string assemblyName)
        {
            IsLoaded = true;
            var file = AssemblyFiles.FileFor(generation.Source, assemblyName);
            if (file is null)
            {
                Failure = new DecompileResult(DecompileOutcome.AssemblyNotFound, $"The assembly '{assemblyName}' does not exist in the game folder.", null);

                return;
            }

            try
            {
                byte[] image;
                using (var stream = generation.Source.OpenRead(file))
                {
                    image = SourceAssemblyResolverAdapter.ReadAll(stream);
                }

                _cecil = AssemblyDefinition.ReadAssembly(new MemoryStream(image, writable: false), new ReaderParameters { AssemblyResolver = generation.CecilResolver });
                _index = new AssemblyIndex(_cecil);
                SimpleName = _cecil.Name.Name;
                var peFile = new PEFile(file, new MemoryStream(image, writable: false), PEStreamOptions.PrefetchEntireImage);
                Decompiler = new CSharpDecompiler(peFile, generation.Resolver, new DecompilerSettings { ThrowOnAssemblyResolveErrors = false });
            }
#pragma warning disable CA1031 // Cecil and ILSpy surface many exception types for a damaged image; any of them means "not a readable assembly".
            catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
            {
                Decompiler = null;
                Failure = new DecompileResult(DecompileOutcome.Failed, $"The assembly '{file}' could not be read: {ex.Message}", null);
            }
        }

        public (MethodDefinition? Method, string? Message) Find(MethodKey key)
        {
            var index = _index!;
            if (index.FindType(key.TypeName) is null)
            {
                return (null, $"The type '{key.TypeName}' does not exist in '{key.AssemblyName}'.");
            }

            var method = index.FindMethod(key.TypeName, key.Signature);

            return method is null
                ? (null, $"The method '{key.Signature.Name}' with this signature does not exist in type '{key.TypeName}' of '{key.AssemblyName}'.")
                : (method, null);
        }
    }

    /// <summary>
    /// What one request uses: created lazily, replaced as a whole by <see cref="Invalidate"/>, never disposed.
    /// </summary>
    private sealed class Generation(IAssemblySource source)
    {
        public IAssemblySource Source { get; } = source;

        /// <summary>
        /// ILSpy's view of the referenced assemblies, shared by the decompilers of this generation.
        /// </summary>
        public SourceAssemblyResolverAdapter Resolver { get; } = new(source);

        /// <summary>
        /// Cecil's view, used to turn a method key into a token and to follow type forwards.
        /// </summary>
        public SourceAssemblyResolver CecilResolver { get; } = new(source);

        public ConcurrentDictionary<string, AssemblyEntry> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);

        public ConcurrentDictionary<MethodKey, DecompileResult> Cache { get; } = new();
    }
}
