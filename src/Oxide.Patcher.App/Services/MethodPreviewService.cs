using System.Collections.Immutable;
using Microsoft.Extensions.Logging.Abstractions;
using Mono.Cecil;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Text;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Decompile;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Preview;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// Previews a method with <see cref="MethodPreviewer"/> and decompiles the patched assembly from memory. The code is kept for the last 16 methods, by what it is made
/// from: previewing again after a change of the open hook only weaves, which takes milliseconds, and does not write or decompile the assembly. The code of a game
/// folder is dropped when <see cref="IGameCodeService.Invalidated"/> names it. Thread-safe.
/// </summary>
public sealed class MethodPreviewService : IMethodPreviewService, IDisposable
{
    private const int _capacity = 16;

    private readonly IGameCodeService _code;

    // A null logger: the lines of a preview would be taken for those of a patch run.
    private readonly MethodPreviewer _previewer = new(
        [new SimpleHookApplier(), new ModifyHookApplier(), new InitOxideHookApplier()],
        new FieldInjector(),
        NullLogger<PatchEngine>.Instance);

    // Guards the cache and the count of the invalidations.
    private readonly Lock _gate = new();

    // The least recently used first.
    private readonly List<Entry> _cache = [];
    private int _invalidations;
    private int _decompileCount;

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="code">Says when the files of a game folder are to be read again.</param>
    public MethodPreviewService(IGameCodeService code)
    {
        ArgumentNullException.ThrowIfNull(code);

        _code = code;
        code.Invalidated += OnInvalidated;
    }

    /// <summary>
    /// How many patched assemblies were decompiled; for tests.
    /// </summary>
    internal int DecompileCount => Volatile.Read(ref _decompileCount);

    /// <inheritdoc />
    public ValueTask<PreviewedMethod> PreviewAsync(ProjectSession session, string gameFolder, MethodKey method, HookId? before, CancellationToken ct) =>
        MakeAsync(session, gameFolder, method, before, false, ct);

    /// <inheritdoc />
    public ValueTask<PreviewedMethod> PreviewThroughAsync(ProjectSession session, string gameFolder, MethodKey method, HookId hook, CancellationToken ct) =>
        MakeAsync(session, gameFolder, method, hook, true, ct);

    private async ValueTask<PreviewedMethod> MakeAsync(ProjectSession session, string gameFolder, MethodKey method, HookId? before, bool through, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(gameFolder);
        ct.ThrowIfCancellationRequested();

        // Before the first await: the session belongs to the caller's thread.
        var merged = MethodHooks.ResolvedWith(session, before);
        var inputs = PreviewInputs.Of(merged, gameFolder, method, before, through);
        var request = new PreviewRequest(merged, method.AssemblyName, method.TypeName, method.Signature, before, WithImage: false)
        {
            DescribeOperand = ShortOperand.Of,
            IncludesBefore = through,
        };
        var input = GameInputSource.Create(gameFolder, null, merged.Project.OxideCorePath);
        var (cached, invalidations) = Find(inputs);
        if (cached is not null)
        {
            var (woven, _) = await _previewer.PreviewAsync(request, input, ct).ConfigureAwait(false);

            // The same rows and outcomes: the code still stands. Anything else (a file that changed unseen) is made again below.
            if (woven is not null && woven.Rows.SequenceEqual(cached.Rows) && woven.Earlier.SequenceEqual(cached.Earlier))
            {
                return cached.With(woven);
            }
        }

        var (preview, problem) = await _previewer.PreviewAsync(request with { WithImage = true }, input, ct).ConfigureAwait(false);
        if (preview is not { Image: { } image })
        {
            return new PreviewedMethod(preview, null, problem);
        }

        var source = new PatchedSource(input, method.AssemblyName, image);
        DecompileResult decompiled;
        using (var decompiler = new DecompilerSession(source))
        {
            Interlocked.Increment(ref _decompileCount);
            decompiled = await decompiler.DecompileAsync(method, ct).ConfigureAwait(false);
        }

        if (decompiled.Method is not { } code)
        {
            return new PreviewedMethod(preview with { Image = null }, null, decompiled.Message);
        }

        if (await Task.Run(() => ReadBack(source, image, method), ct).ConfigureAwait(false) is not { } body || body.Offsets.Length != preview.Rows.Length)
        {
            return new PreviewedMethod(preview with { Image = null }, null, "The patched method could not be read back.");
        }

        var entry = new Entry(inputs, preview.Rows, preview.Earlier, code, body.Offsets, body.Symbols, body.ShortOperands);
        Keep(entry, invalidations);

        return entry.With(preview);
    }

    /// <inheritdoc />
    public async ValueTask<PreviewedMethod> WeaveAsync(ProjectSession session, string gameFolder, MethodKey method, HookId before, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(gameFolder);
        ct.ThrowIfCancellationRequested();

        // Before the first await: the session belongs to the caller's thread.
        var merged = MethodHooks.ResolvedWith(session, before);
        var request = new PreviewRequest(merged, method.AssemblyName, method.TypeName, method.Signature, before, WithImage: false)
        {
            DescribeOperand = ShortOperand.Of,
        };
        var input = GameInputSource.Create(gameFolder, null, merged.Project.OxideCorePath);
        var (preview, problem) = await _previewer.PreviewAsync(request, input, ct).ConfigureAwait(false);

        return new PreviewedMethod(preview, null, problem);
    }

    /// <summary>
    /// Stops following the code service. Calling it again does nothing.
    /// </summary>
    public void Dispose() => _code.Invalidated -= OnInvalidated;

    // The rows are read from the method before it is written: only the written one has the offsets the decompiler's statements count.
    private static Body? ReadBack(IAssemblySource source, byte[] image, MethodKey key)
    {
        using var resolver = new SourceAssemblyResolver(source);
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(image, writable: false), new ReaderParameters { AssemblyResolver = resolver });
        if (new AssemblyIndex(assembly).FindMethod(key.TypeName, key.Signature) is not { HasBody: true } method)
        {
            return null;
        }

        return new Body(
            [.. method.Body.Instructions.Select(static instruction => instruction.Offset)],
            MethodListing.Symbols(method),
            [.. method.Body.Instructions.Select(static instruction => ShortOperand.Of(instruction.Operand))]);
    }

    private (Entry? Cached, int Invalidations) Find(PreviewInputs inputs)
    {
        lock (_gate)
        {
            var at = _cache.FindIndex(entry => entry.Inputs.Equals(inputs));
            if (at < 0)
            {
                return (null, _invalidations);
            }

            var found = _cache[at];
            _cache.RemoveAt(at);
            _cache.Add(found);

            return (found, _invalidations);
        }
    }

    // Code that was read before files were forgotten is not kept: it may be of the old files.
    private void Keep(Entry entry, int invalidations)
    {
        lock (_gate)
        {
            if (invalidations != _invalidations)
            {
                return;
            }

            _ = _cache.RemoveAll(kept => kept.Inputs.Equals(entry.Inputs));
            _cache.Add(entry);
            if (_cache.Count > _capacity)
            {
                _cache.RemoveAt(0);
            }
        }
    }

    private void OnInvalidated(object? sender, string gameFolder)
    {
        lock (_gate)
        {
            _invalidations++;
            _ = _cache.RemoveAll(entry => GameFolderLock.IsSameFolder(entry.Inputs.Folder, gameFolder));
        }
    }

    private sealed record Body(ImmutableArray<int> Offsets, ImmutableArray<ScopeSymbol> Symbols, ImmutableArray<string?> ShortOperands);

    private sealed record Entry(
        PreviewInputs Inputs,
        ImmutableArray<PreviewRow> Rows,
        ImmutableArray<PreviewedHook> Earlier,
        DecompiledMethod Code,
        ImmutableArray<int> Offsets,
        ImmutableArray<ScopeSymbol> Symbols,
        ImmutableArray<string?> ShortOperands)
    {
        /// <summary>
        /// The answer for a preview with these rows: they get the offsets of the code.
        /// </summary>
        public PreviewedMethod With(MethodPreview preview) =>
            new(
                preview with
                {
                    Rows = [.. preview.Rows.Select((row, i) => row with { Instruction = row.Instruction with { Offset = Offsets[i] } })],
                    Image = null,
                },
                Code,
                null)
            {
                Symbols = Symbols,
                ShortOperands = ShortOperands,
            };
    }

    /// <summary>
    /// The game folder with the patched assembly, in memory, answering for the file a decompiler opens: the assembly or its pristine copy.
    /// </summary>
    private sealed class PatchedSource(IAssemblySource game, string assemblyName, byte[] image) : IAssemblySource
    {
        private readonly string _original = Path.GetFileNameWithoutExtension(assemblyName) + "_Original" + Path.GetExtension(assemblyName);

        public bool Exists(string relativePath) => IsPatched(relativePath) || game.Exists(relativePath);

        public Stream OpenRead(string relativePath) => IsPatched(relativePath) ? new MemoryStream(image, writable: false) : game.OpenRead(relativePath);

        public IEnumerable<string> EnumerateFiles(string searchPattern) => game.EnumerateFiles(searchPattern);

        private bool IsPatched(string path) =>
            string.Equals(path, assemblyName, StringComparison.OrdinalIgnoreCase) || string.Equals(path, _original, StringComparison.OrdinalIgnoreCase);
    }
}
