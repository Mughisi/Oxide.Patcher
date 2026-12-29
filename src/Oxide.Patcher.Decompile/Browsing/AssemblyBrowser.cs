using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Reflection.PortableExecutable;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Decompile.Browsing.Models;

namespace Oxide.Patcher.Decompile.Browsing;

/// <summary>
/// The code browser over one game folder, read with Cecil from the same files as <see cref="DecompilerSession"/>. Thread-safe: each assembly is read once into memory
/// and used by one request at a time, and <see cref="Invalidate"/> makes later requests read the files again. Types and members that damaged metadata spoils are left out.
/// After <see cref="Dispose"/> new requests throw <see cref="ObjectDisposedException"/>.
/// </summary>
public sealed class AssemblyBrowser : IAssemblyBrowser, IDisposable
{
    private const string _moduleType = "<Module>";
    private const int _maxForwardDepth = 4;

    private readonly IAssemblySource _source;
    private Generation _generation;
    private volatile bool _disposed;

    /// <summary>
    /// Creates a browser over a game folder.
    /// </summary>
    /// <param name="source">Where the assemblies are read from; read again after <see cref="Invalidate"/>.</param>
    public AssemblyBrowser(IAssemblySource source)
    {
        ArgumentNullException.ThrowIfNull(source);

        _source = source;
        _generation = new Generation(source);
    }

    /// <inheritdoc />
    public ImmutableArray<string> Assemblies() => Current().Assemblies.Value;

    /// <inheritdoc />
    public async ValueTask<ImmutableArray<string>> ManagedAssembliesAsync(CancellationToken ct)
    {
        var generation = Current();
        ct.ThrowIfCancellationRequested();

        var work = Task.Run(
            () => generation.Assemblies.Value
                .Where(name =>
                {
                    ct.ThrowIfCancellationRequested();

                    return IsManaged(generation.Source, name);
                })
                .ToImmutableArray(),
            ct);

        return await work.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ImmutableArray<string>> NamespacesAsync(string assembly, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        return await InAssemblyAsync(
            Current(),
            assembly,
            loaded => loaded.Definition.Modules
                .SelectMany(m => m.Types)
                .Where(t => !CSharpText.IsCompilerGenerated(t))
                .Select(t => t.Namespace)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToImmutableArray(),
            [],
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ImmutableArray<TypeSummary>> TypesAsync(string assembly, string @namespace, bool includeCompilerGenerated, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(@namespace);

        return await InAssemblyAsync(
            Current(),
            assembly,
            loaded =>
            {
                var types = new List<TypeSummary>();
                foreach (var type in loaded.Definition.Modules.SelectMany(m => m.Types))
                {
                    ct.ThrowIfCancellationRequested();

                    if (type.Namespace == @namespace && (includeCompilerGenerated || !CSharpText.IsCompilerGenerated(type))
                        && TryRead(() => Summarize(type, assembly), out var summary))
                    {
                        types.Add(summary);
                    }
                }

                return types
                    .OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(t => t.FullName, StringComparer.Ordinal)
                    .ToImmutableArray();
            },
            [],
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<ImmutableArray<MemberSummary>> MembersAsync(string assembly, string typeFullName, bool includeCompilerGenerated, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(typeFullName);

        return await InTypeAsync(
            assembly,
            typeFullName,
            (type, _) => MembersOf(type)
                .Where(m => includeCompilerGenerated || !m.Summary.IsCompilerGenerated)
                .Select(m => m.Summary)
                .OrderBy(m => m.Kind)
                .ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(m => m.Display, StringComparer.Ordinal)
                .ToImmutableArray(),
            [],
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async ValueTask<TypeSummary?> DescribeTypeAsync(string assembly, string typeFullName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        ArgumentNullException.ThrowIfNull(typeFullName);

        return await InTypeAsync<TypeSummary?>(assembly, typeFullName, Summarize, null, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="limit"/> is negative.</exception>
    public async ValueTask<ImmutableArray<SearchResult>> SearchAsync(string query, int limit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);

        var generation = Current();
        ct.ThrowIfCancellationRequested();

        if (limit == 0 || string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var index = await generation.IndexAsync().WaitAsync(ct).ConfigureAwait(false);

        return await Task.Run(() => index.Search(query, limit, ct), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Invalidate()
    {
        if (!_disposed)
        {
            Volatile.Write(ref _generation, new Generation(_source));
        }
    }

    /// <summary>
    /// Ends the browser for new requests; see the class remarks. Calling it again does nothing.
    /// </summary>
    public void Dispose() => _disposed = true;

    /// <summary>
    /// Whether the file a name stands for has .NET metadata, told from its headers.
    /// </summary>
    private static bool IsManaged(IAssemblySource source, string assemblyName)
    {
        try
        {
            if (AssemblyFiles.FileFor(source, assemblyName) is not { } file)
            {
                return false;
            }

            using var stream = source.OpenRead(file);
            using var image = new PEReader(stream);

            return image.HasMetadata;
        }
#pragma warning disable CA1031 // A damaged image, a file that is gone or one that is locked: not something to browse.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return false;
        }
    }

    /// <summary>
    /// Reads the assembly a name stands for; null when there is none or it is not a readable .NET assembly.
    /// </summary>
    private static AssemblyDefinition? Read(Generation generation, string assemblyName)
    {
        try
        {
            var file = AssemblyFiles.FileFor(generation.Source, assemblyName);
            if (file is null)
            {
                return null;
            }

            byte[] image;
            using (var stream = generation.Source.OpenRead(file))
            {
                image = SourceAssemblyResolverAdapter.ReadAll(stream);
            }

            return AssemblyDefinition.ReadAssembly(new MemoryStream(image, writable: false), new ReaderParameters { AssemblyResolver = generation.Resolver });
        }
#pragma warning disable CA1031 // Cecil surfaces many exception types for a native or damaged image; any of them means "nothing to browse".
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    private static TypeSummary Summarize(TypeDefinition type, string assemblyName)
    {
        var outermost = type;
        while (outermost.DeclaringType is { } enclosing)
        {
            outermost = enclosing;
        }

        return new TypeSummary(
            assemblyName,
            type.FullName,
            CSharpText.NameOf(type),
            outermost.Namespace,
            CSharpText.KindOf(type),
            CSharpText.Declaration(type),
            CSharpText.IsCompilerGenerated(type),
            type.IsNested);
    }

    /// <summary>
    /// Every member a type declares that can be read, with the name a search finds it by.
    /// </summary>
    private static List<(MemberSummary Summary, string SearchName)> MembersOf(TypeDefinition type) =>
    [
        .. ReadEach(() => type.NestedTypes, nested =>
        {
            // Not always the bare name: a nested type may carry a namespace, which is then part of its full name.
            var name = nested.FullName[(type.FullName.Length + 1)..];

            return (new MemberSummary(MemberKind.NestedType, name, CSharpText.Declaration(nested), null, CSharpText.IsCompilerGenerated(nested)), CSharpText.Identifier(nested.Name));
        }),
        .. ReadEach(() => type.Fields, field =>
            (new MemberSummary(MemberKind.Field, field.Name, CSharpText.Field(field), null, CSharpText.IsCompilerGenerated(field)), field.Name)),
        .. ReadEach(() => type.Properties, property =>
            (new MemberSummary(MemberKind.Property, property.Name, CSharpText.Property(property), null, property.Name.StartsWith('<')), property.Name)),
        .. ReadEach(() => type.Events, @event =>
            (new MemberSummary(MemberKind.Event, @event.Name, CSharpText.Event(@event), null, @event.Name.StartsWith('<')), @event.Name)),
        .. ReadEach(() => type.Methods, method =>
            (new MemberSummary(MemberKind.Method, method.Name, CSharpText.Method(method), MethodSignatures.Of(method), CSharpText.IsCompilerGenerated(method)), CSharpText.SearchName(method)))
    ];

    /// <summary>
    /// Reads each item of one of a type's member lists, leaving out the items that cannot be read. Cecil reads such a list as a whole, so
    /// damage it meets while doing so (a method signature, say) takes the whole list, but only that one.
    /// </summary>
    private static List<TResult> ReadEach<TItem, TResult>(Func<IEnumerable<TItem>> list, Func<TItem, TResult> read)
    {
        var results = new List<TResult>();
        if (TryRead(list, out var items))
        {
            foreach (var item in items)
            {
                if (TryRead(() => read(item), out var result))
                {
                    results.Add(result);
                }
            }
        }

        return results;
    }

    /// <summary>
    /// Runs one read of lazily loaded metadata; false when it is damaged.
    /// </summary>
    private static bool TryRead<T>(Func<T> read, [MaybeNullWhen(false)] out T value)
    {
        try
        {
            value = read();

            return true;
        }
#pragma warning disable CA1031 // Cecil surfaces many exception types for damaged metadata; any of them means "leave this one out".
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
#pragma warning restore CA1031
        {
            value = default;

            return false;
        }
    }

    private static SearchIndex BuildIndex(Generation generation)
    {
        var index = new SearchIndex();
        foreach (var assemblyName in generation.Assemblies.Value)
        {
            using var assembly = Read(generation, assemblyName);
            if (assembly is null)
            {
                continue;
            }

            try
            {
                foreach (var type in assembly.Modules.SelectMany(m => m.Types))
                {
                    AddToIndex(index, assemblyName, type, null);
                }
            }
#pragma warning disable CA1031 // As above: one damaged assembly must not lose the index of the others.
            catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
            {
                continue;
            }
        }

        return index;
    }

    private static void AddToIndex(SearchIndex index, string assemblyName, TypeDefinition type, SearchIndex.Type? owner)
    {
        // What the compiler made is not searched, and neither is anything inside it.
        if (type.Name == _moduleType || CSharpText.IsCompilerGenerated(type))
        {
            return;
        }

        var dotted = owner is not null
            ? owner.DottedName + "." + CSharpText.Identifier(type.Name)
            : (type.Namespace.Length == 0 ? string.Empty : type.Namespace + ".") + CSharpText.Identifier(type.Name);
        var entry = new SearchIndex.Type(assemblyName, type.FullName, CSharpText.Identifier(type.Name), dotted);
        // A type whose header cannot be read is no hit itself, but what it declares is still searched.
        if (TryRead(() => CSharpText.Declaration(type), out var declaration))
        {
            index.AddType(entry, owner, declaration);
        }

        foreach (var (member, name) in MembersOf(type))
        {
            if (member.Kind != MemberKind.NestedType && !member.IsCompilerGenerated)
            {
                index.AddMember(entry, member.Kind, name, member.Display, member.Signature);
            }
        }

        foreach (var nested in type.NestedTypes)
        {
            AddToIndex(index, assemblyName, nested, entry);
        }
    }

    private Generation Current()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        return Volatile.Read(ref _generation);
    }

    /// <summary>
    /// Runs <paramref name="read"/> off the caller's thread, holding the assembly's lock; <paramref name="missing"/> when it cannot be read.
    /// </summary>
    private static async Task<T> InAssemblyAsync<T>(Generation generation, string assemblyName, Func<Loaded, T> read, T missing, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var entry = generation.Entries.GetOrAdd(assemblyName, static _ => new AssemblyEntry());
        var work = Task.Run(
            async () =>
            {
                await entry.Gate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (!entry.IsLoaded)
                    {
                        entry.IsLoaded = true;
                        entry.Loaded = Read(generation, assemblyName) is { } definition ? new Loaded(definition, new AssemblyIndex(definition)) : null;
                    }

                    return entry.Loaded is null ? missing : read(entry.Loaded);
                }
#pragma warning disable CA1031 // Cecil reads lazily: damaged metadata shows up here, with many exception types. It is "nothing to browse".
                catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
#pragma warning restore CA1031
                {
                    return missing;
                }
                finally
                {
                    entry.Gate.Release();
                }
            },
            ct);

        return await work.WaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Like <see cref="InAssemblyAsync{T}"/> for one type, which may be defined in another assembly that the named one forwards to.
    /// </summary>
    private async Task<T> InTypeAsync<T>(string assemblyName, string typeFullName, Func<TypeDefinition, string, T> read, T missing, CancellationToken ct)
    {
        var generation = Current();
        for (var depth = 0; depth <= _maxForwardDepth; depth++)
        {
            var name = assemblyName;
            var (result, forwardedTo) = await InAssemblyAsync<(T, string?)>(
                generation,
                name,
                loaded =>
                {
                    if (loaded.Index.FindType(typeFullName) is not { } type)
                    {
                        return (missing, null);
                    }

                    // The lock of this assembly is released before the other one is taken, so two assemblies never wait for each other.
                    var home = type.Module.Assembly.Name.Name;

                    return string.Equals(home, loaded.Definition.Name.Name, StringComparison.OrdinalIgnoreCase)
                        ? (read(type, name), null)
                        : (missing, home + ".dll");
                },
                (missing, null),
                ct).ConfigureAwait(false);
            if (forwardedTo is null)
            {
                return result;
            }

            assemblyName = forwardedTo;
        }

        return missing;
    }

    private sealed record Loaded(AssemblyDefinition Definition, AssemblyIndex Index);

    /// <summary>
    /// One assembly of one generation. Everything but the lock is used only while holding it.
    /// </summary>
    private sealed class AssemblyEntry
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);

        public bool IsLoaded { get; set; }

        public Loaded? Loaded { get; set; }
    }

    /// <summary>
    /// What one request uses: filled lazily, replaced as a whole by <see cref="Invalidate"/>, never disposed.
    /// </summary>
    private sealed class Generation
    {
        private readonly Lock _indexGate = new();
        private Task<SearchIndex>? _index;

        public Generation(IAssemblySource source)
        {
            Source = source;
            Resolver = new SourceAssemblyResolver(source);
            Assemblies = new Lazy<ImmutableArray<string>>(() => ListAssemblies(source));
        }

        public IAssemblySource Source { get; }

        /// <summary>
        /// Cecil's view of the referenced assemblies, used to follow type forwards.
        /// </summary>
        public SourceAssemblyResolver Resolver { get; }

        public Lazy<ImmutableArray<string>> Assemblies { get; }

        public ConcurrentDictionary<string, AssemblyEntry> Entries { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The search index, built once; a build that failed is started again.
        /// </summary>
        public Task<SearchIndex> IndexAsync()
        {
            lock (_indexGate)
            {
                if (_index is null || _index.IsFaulted)
                {
                    _index = Task.Run(() => BuildIndex(this));
                }

                return _index;
            }
        }

        // Files of the folder's root only. A pristine copy is listed under the name hooks store, spelled like the file it belongs to.
        private static ImmutableArray<string> ListAssemblies(IAssemblySource source) =>
        [
            .. source.EnumerateFiles("*.dll")
                .Concat(source.EnumerateFiles("*.exe"))
                .Where(file => !file.Contains('/', StringComparison.Ordinal))
                .OrderBy(file => AssemblyFiles.HookNameOf(file) != file)
                .Select(AssemblyFiles.HookNameOf)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
        ];
    }
}
