using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.Decompile.Browsing;
using Oxide.Patcher.Decompile.Browsing.Models;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.ViewModels.Code;

/// <summary>
/// The code browser of the project's game folder: a tree of its assemblies, namespaces, types and members, read as it is opened, and a search over all of it.
/// It reloads, keeping open what was open, when the project or the game files change.
/// </summary>
/// <remarks>
/// Not thread-safe: use it from the UI thread, on which <see cref="IGameCodeService.Invalidated"/> must be raised. Call <see cref="Dispose"/> when the editor closes.
/// </remarks>
public sealed partial class CodeBrowserViewModel : ObservableObject, IDisposable
{
    private const int _batchSize = 500;
    private const int _searchLimit = 200;
    private const string _what = "the game's code";

    private static readonly TimeSpan _debounce = TimeSpan.FromMilliseconds(200);

    // Long enough for the UI thread to draw and take input between two batches.
    private static readonly TimeSpan _batchPause = TimeSpan.FromMilliseconds(1);

    private readonly ProjectSession _session;
    private readonly IGameCodeService _code;
    private readonly IGameAssemblyService _assemblies;
    private readonly CodeBrowserActions _actions;
    private readonly TimeProvider _clock;

    // Every read of the tree runs on the token of this; it is replaced when the tree is read again.
    private CancellationTokenSource _tree = new();
    private CancellationTokenSource? _searchCts;
    private IAssemblyBrowser? _browser;

    // The resolved game folder the browser is about.
    private string _folder;

    private Project? _project;
    private HashSet<string> _projectAssemblies = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<(string Assembly, string Scope), int> _hookCounts = [];
    private bool _listening;
    private bool _started;
    private bool _disposed;

    internal CodeBrowserViewModel(
        ProjectSession session,
        IGameCodeService code,
        IGameAssemblyService assemblies,
        CodeBrowserActions actions,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(assemblies);
        ArgumentNullException.ThrowIfNull(actions);

        _session = session;
        _code = code;
        _assemblies = assemblies;
        _actions = actions;
        _clock = timeProvider ?? TimeProvider.System;
        _folder = session.ResolveFolder(session.Project.TargetDirectory);
        ReadHooks();
        session.Changed += OnSessionChanged;
    }

    /// <summary>
    /// The managed assemblies of the game folder: those the project has a manifest for first, then by name.
    /// </summary>
    public ObservableCollection<CodeNodeViewModel> Roots { get; } = [];

    /// <summary>
    /// What <see cref="SearchText"/> found, best first.
    /// </summary>
    public ObservableCollection<SearchResult> SearchResults { get; } = [];

    /// <summary>
    /// What is searched for; the search starts when the text has not changed for a moment.
    /// </summary>
    [ObservableProperty]
    public partial string SearchText { get; set; } = string.Empty;

    /// <summary>
    /// True from the change of the text until its results are there; the first search of a game folder takes seconds.
    /// </summary>
    [ObservableProperty]
    public partial bool IsSearching { get; private set; }

    /// <summary>
    /// What there is to say about the results (nothing found, more than shown, a failure); null otherwise.
    /// </summary>
    [ObservableProperty]
    public partial string? SearchMessage { get; private set; }

    /// <summary>
    /// True while the assemblies of the game folder are listed.
    /// </summary>
    [ObservableProperty]
    public partial bool IsLoading { get; private set; }

    /// <summary>
    /// Also list the types and members the compiler made.
    /// </summary>
    [ObservableProperty]
    public partial bool ShowCompilerGenerated { get; set; }

    /// <summary>
    /// Why there is no tree (no game folder, no managed assemblies in it); null otherwise.
    /// </summary>
    [ObservableProperty]
    public partial string? Message { get; private set; }

    /// <summary>
    /// Something about the last command that the user should know; null when there is nothing.
    /// </summary>
    [ObservableProperty]
    public partial string? Notice { get; private set; }

    /// <summary>
    /// Completes when the tree that is being read is there, with everything that is open in it.
    /// </summary>
    internal Task RootsTask { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Completes when the last search has ended.
    /// </summary>
    internal Task SearchTask { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Cancels what is being read and searched, and stops following the project. Safe to call more than once.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _session.Changed -= OnSessionChanged;
        _code.Invalidated -= OnGameFilesInvalidated;
        _tree.Cancel();
        _tree.Dispose();
        _searchCts?.Cancel();
    }

    /// <summary>
    /// Lists the assemblies, the first time it runs; the view runs it when the browser is shown.
    /// </summary>
    /// <returns>A task that completes when the assemblies are listed.</returns>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task LoadAsync()
    {
        if (!_started && !_disposed)
        {
            _started = true;
            Listen();
            Rebuild(keepOpen: false);
        }

        return RootsTask;
    }

    /// <summary>
    /// Opens a node and reads its children when they are not there; the same as setting <see cref="CodeNodeViewModel.IsExpanded"/>.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanExpand), AllowConcurrentExecutions = true)]
    private Task ExpandAsync(CodeNodeViewModel? node)
    {
        if (node is null)
        {
            return Task.CompletedTask;
        }

        if (node.IsExpanded)
        {
            return EnsureLoaded(node);
        }

        // The change of the property starts the read.
        node.IsExpanded = true;

        return node.LoadTask;
    }

    private static bool CanExpand(CodeNodeViewModel? node) => node is { HasChildren: true };

    /// <summary>
    /// Opens the tab of a method or type node or search result. A field, property or event that was found has no view of its own: its type is opened.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanOpen))]
    private void Open(object? target)
    {
        if (MethodOf(target) is { } method)
        {
            _actions.OpenMethod(method);
        }
        else if (TypeOf(target) is { } type)
        {
            _actions.OpenType(type.Assembly, type.Type);
        }
    }

    private static bool CanOpen(object? target) => MethodOf(target) is not null || TypeOf(target) is not null;

    /// <summary>
    /// Makes a hook at the start of the method of a method node or search result.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanHookThisMethod))]
    private void HookThisMethod(object? target)
    {
        if (MethodOf(target) is { } method)
        {
            _actions.HookMethod(method);
        }
    }

    private static bool CanHookThisMethod(object? target) => MethodOf(target) is not null;

    /// <summary>
    /// Opens the hook on the method of a method node or search result; the first one when it has several.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanGoToHook))]
    private void GoToHook(object? target)
    {
        Notice = null;
        if (MethodOf(target) is not { } method)
        {
            return;
        }

        var hooks = MethodHooks.On(_session, method);
        if (hooks.Count == 0)
        {
            return;
        }

        if (hooks.Count > 1)
        {
            Notice = $"{hooks.Count} hooks are on {method.TypeName}.{method.Signature.Name}; the first one, '{hooks[0].Name}', was opened.";
        }

        _actions.OpenHook(hooks[0].Id);
    }

    private bool CanGoToHook(object? target) => MethodOf(target) is { } method && CountOf(method.AssemblyName, ScopeOf(method)) > 0;

    /// <summary>
    /// Forgets what was read of the game folder and reads it again: for files that changed, and for a share that was not reachable.
    /// </summary>
    [RelayCommand]
    private void Refresh()
    {
        if (_disposed)
        {
            return;
        }

        _started = true;
        Listen();
        Notice = null;
        if (MethodListingViewModel.FolderProblem(_folder, _what) is null)
        {
            // The service says that the files were forgotten, which reads the tree again.
            _assemblies.Invalidate(_folder);
            _code.Invalidate(_folder);
        }
        else
        {
            Rebuild(keepOpen: true);
            Search();
        }
    }

    partial void OnSearchTextChanged(string value) => Search();

    partial void OnShowCompilerGeneratedChanged(bool value)
    {
        if (_started && !_disposed)
        {
            Rebuild(keepOpen: true);
        }
    }

    private void Rebuild(bool keepOpen)
    {
        _tree.Cancel();
        _tree.Dispose();
        _tree = new CancellationTokenSource();
        Notice = null;
        RootsTask = RebuildAsync(keepOpen, _tree.Token);
    }

    private async Task RebuildAsync(bool keepOpen, CancellationToken ct)
    {
        if (!keepOpen)
        {
            Roots.Clear();
        }

        var folder = _folder;
        if (MethodListingViewModel.FolderProblem(folder, _what) is { } problem)
        {
            ShowNoTree(problem);

            return;
        }

        Message = null;
        IsLoading = true;
        IReadOnlyList<string> names;
        try
        {
            if (_code.BrowserFor(folder) is not { } browser)
            {
                ShowNoTree(MissingFolder(folder));

                return;
            }

            _browser = browser;
            names = await OffThread(() => browser.ManagedAssembliesAsync(ct), ct);
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
#pragma warning disable CA1031 // Whatever reading the folder throws is shown; the editor goes on.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            if (!ct.IsCancellationRequested)
            {
                ShowNoTree("The game folder could not be read: " + ex.Message.ReplaceLineEndings(" "));
            }

            return;
        }

        var open = ShowRoots(names);
        IsLoading = false;
        if (names.Count == 0)
        {
            Message = $"The game folder has no managed assemblies, or cannot be reached: {folder}. Refresh to read it again.";
        }

        await Task.WhenAll(open);
    }

    private void ShowNoTree(string message)
    {
        Roots.Clear();
        IsLoading = false;
        Message = message;
    }

    /// <summary>
    /// Makes <see cref="Roots"/> the assemblies of these names, keeping the nodes that are there; returns the reads of what was open in them.
    /// </summary>
    private List<Task> ShowRoots(IReadOnlyList<string> names)
    {
        var existing = Roots.ToDictionary(static root => root.Name, StringComparer.OrdinalIgnoreCase);
        var nodes = InOrder(names.Select(name => existing.GetValueOrDefault(name) ?? NewNode(CodeNodeKind.Assembly, name, name, name)));
        var kept = nodes.ToHashSet();
        for (var i = Roots.Count - 1; i >= 0; i--)
        {
            if (!kept.Contains(Roots[i]))
            {
                Roots.RemoveAt(i);
            }
        }

        var open = new List<Task>();
        for (var i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            var at = Roots.IndexOf(node);
            if (at < 0)
            {
                Roots.Insert(i, node);
                continue;
            }

            // A move that moves nothing still tells the view, which may drop the row's container and selection.
            if (at != i)
            {
                Roots.Move(at, i);
            }

            open.Add(Reset(node, node.Snapshot()));
        }

        return open;
    }

    private List<CodeNodeViewModel> InOrder(IEnumerable<CodeNodeViewModel> roots) =>
    [
        .. roots.OrderByDescending(root => _projectAssemblies.Contains(root.Name)).ThenBy(static root => root.Name, StringComparer.OrdinalIgnoreCase),
    ];

    private CodeNodeViewModel NewNode(CodeNodeKind kind, string name, string display, string assembly, string? type = null, MethodKey? method = null)
    {
        var node = new CodeNodeViewModel(kind, name, display, OnExpanded)
        {
            Assembly = assembly,
            TypeFullName = type,
            Method = method,
        };
        Count(node);

        return node;
    }

    private void OnExpanded(CodeNodeViewModel node) => _ = EnsureLoaded(node);

    /// <summary>
    /// Forgets the children of a node; when <paramref name="open"/> is not null the node is opened again with that open below it.
    /// </summary>
    private Task Reset(CodeNodeViewModel node, CodeNodeViewModel.Expansion? open)
    {
        if (!node.HasChildren)
        {
            return Task.CompletedTask;
        }

        Clear(node);
        node.Pending = open;
        if (open is null)
        {
            node.IsExpanded = false;
            node.LoadTask = Task.CompletedTask;

            return node.LoadTask;
        }

        return ExpandAsync(node);
    }

    private static void Clear(CodeNodeViewModel node)
    {
        node.Version++;
        node.State = CodeNodeViewModel.ChildState.NotLoaded;
        node.Children.Clear();
        node.Children.Add(CodeNodeViewModel.Placeholder());
    }

    private Task EnsureLoaded(CodeNodeViewModel node)
    {
        if (_disposed || !node.HasChildren)
        {
            return Task.CompletedTask;
        }

        if (node.State is CodeNodeViewModel.ChildState.Loading or CodeNodeViewModel.ChildState.Loaded)
        {
            return node.LoadTask;
        }

        if (node.State == CodeNodeViewModel.ChildState.Failed)
        {
            Clear(node);
        }

        node.State = CodeNodeViewModel.ChildState.Loading;
        node.LoadTask = LoadChildrenAsync(node, _tree.Token);

        return node.LoadTask;
    }

    private async Task LoadChildrenAsync(CodeNodeViewModel node, CancellationToken ct)
    {
        // The tree can be read again (the token), or this node alone forgotten and read again (the version).
        var version = node.Version;
        bool OutOfDate() => ct.IsCancellationRequested || node.Version != version;
        var open = new List<Task>();
        try
        {
            var children = await ReadChildrenAsync(node, ct);
            if (OutOfDate())
            {
                return;
            }

            for (var i = 0; i < children.Count; i++)
            {
                if (i > 0 && i % _batchSize == 0)
                {
                    await Task.Delay(_batchPause, _clock, ct);
                    if (OutOfDate())
                    {
                        return;
                    }
                }

                // The placeholder stays last until everything is there.
                var child = children[i]();
                node.Children.Insert(node.Children.Count - 1, child);
                if (node.Pending?.Selected == child.Identity)
                {
                    child.IsSelected = true;
                }

                if (node.Pending is { } pending && pending.TryGetValue(child.Identity, out var below))
                {
                    open.Add(Reset(child, below));
                }
            }

            node.Children.RemoveAt(node.Children.Count - 1);
            node.State = CodeNodeViewModel.ChildState.Loaded;
            node.Pending = null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
#pragma warning disable CA1031 // Whatever reading an assembly throws becomes one row of the tree; the editor goes on.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            if (!OutOfDate())
            {
                node.Children.Clear();
                node.Children.Add(MessageRow("Could not be read: " + ex.Message.ReplaceLineEndings(" ")));
                node.State = CodeNodeViewModel.ChildState.Failed;
            }

            return;
        }

        await Task.WhenAll(open);
    }

    private static CodeNodeViewModel MessageRow(string text) => new(CodeNodeKind.Message, string.Empty, text);

    /// <summary>
    /// Reads what is below a node, off the UI thread; the nodes are made as they are added.
    /// </summary>
    private async Task<IReadOnlyList<Func<CodeNodeViewModel>>> ReadChildrenAsync(CodeNodeViewModel node, CancellationToken ct)
    {
        var browser = _browser!;
        var assembly = node.Assembly!;
        var generated = ShowCompilerGenerated;
        switch (node.Kind)
        {
            case CodeNodeKind.Assembly:
                var namespaces = await OffThread(() => browser.NamespacesAsync(assembly, ct), ct);
                if (namespaces.IsEmpty)
                {
                    // The browser gives no reason: a damaged file looks like one that only forwards to other assemblies.
                    return [static () => MessageRow("No types to show: the assembly declares none, or it could not be read.")];
                }

                return [.. namespaces.Select(name => (Func<CodeNodeViewModel>)(() => NamespaceNode(assembly, name)))];

            case CodeNodeKind.Namespace:
                var types = await OffThread(() => browser.TypesAsync(assembly, node.Name, generated, ct), ct);

                return [.. types.Select(type => (Func<CodeNodeViewModel>)(() => NewNode(CodeNodeKind.Type, type.Name, type.Name, assembly, type.FullName)))];

            default:
                var type = node.TypeFullName!;
                var members = await OffThread(() => browser.MembersAsync(assembly, type, generated, ct), ct);

                return [.. members.Select(member => (Func<CodeNodeViewModel>)(() => MemberNode(assembly, type, member)))];
        }
    }

    private CodeNodeViewModel NamespaceNode(string assembly, string name)
    {
        var node = new CodeNodeViewModel(CodeNodeKind.Namespace, name, name.Length == 0 ? "(global namespace)" : name, OnExpanded) { Assembly = assembly };
        Count(node);

        return node;
    }

    private CodeNodeViewModel MemberNode(string assembly, string type, MemberSummary member) => member.Kind switch
    {
        MemberKind.NestedType => NewNode(CodeNodeKind.Type, member.Name, SimpleTypeName(member.Name), assembly, type + "/" + member.Name),
        MemberKind.Method => NewNode(
            CodeNodeKind.Method,
            member.Name,
            member.Display,
            assembly,
            type,
            member.Signature is { } signature ? new MethodKey(assembly, type, signature) : null),
        MemberKind.Field => NewNode(CodeNodeKind.Field, member.Name, member.Display, assembly, type),
        MemberKind.Property => NewNode(CodeNodeKind.Property, member.Name, member.Display, assembly, type),
        _ => NewNode(CodeNodeKind.Event, member.Name, member.Display, assembly, type),
    };

    // The metadata name of a nested type without its arity, and without the namespace a few tools give it.
    private static string SimpleTypeName(string name)
    {
        var tick = name.IndexOf('`', StringComparison.Ordinal);
        var bare = tick < 0 ? name : name[..tick];

        return bare[(bare.LastIndexOf('.') + 1)..];
    }

    private void Search()
    {
        _searchCts?.Cancel();
        _searchCts = null;
        SearchResults.Clear();
        SearchMessage = null;
        var query = (SearchText ?? string.Empty).Trim();
        if (_disposed || query.Length == 0)
        {
            IsSearching = false;

            return;
        }

        if (MethodListingViewModel.FolderProblem(_folder, _what) is { } problem)
        {
            IsSearching = false;
            SearchMessage = problem;

            return;
        }

        Listen();
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        IsSearching = true;
        SearchTask = SearchAsync(_folder, query, cts);
    }

    private async Task SearchAsync(string folder, string query, CancellationTokenSource cts)
    {
        var ct = cts.Token;
        try
        {
            await Task.Delay(_debounce, _clock, ct);
            if (_code.BrowserFor(folder) is not { } browser)
            {
                SearchMessage = MissingFolder(folder);
            }
            else
            {
                // One more than is shown tells whether there is more.
                var found = await OffThread(() => browser.SearchAsync(query, _searchLimit + 1, ct), ct);
                ct.ThrowIfCancellationRequested();

                foreach (var result in found.Take(_searchLimit))
                {
                    SearchResults.Add(result);
                }

                SearchMessage = found.Length == 0 ? "Nothing matches."
                    : found.Length > _searchLimit ? $"Only the first {_searchLimit} matches are shown."
                    : null;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
#pragma warning disable CA1031 // Whatever the search throws is shown; the editor goes on.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            SearchMessage = "The search failed: " + ex.Message.ReplaceLineEndings(" ");
        }
        finally
        {
            if (ReferenceEquals(_searchCts, cts))
            {
                _searchCts = null;
                IsSearching = false;
            }

            cts.Dispose();
        }
    }

    // Until something was read of the game folder there is nothing that could be out of date.
    private void Listen()
    {
        if (!_listening)
        {
            _listening = true;
            _code.Invalidated += OnGameFilesInvalidated;
        }
    }

    private void OnSessionChanged(object? sender, SessionChange change)
    {
        if (!ReferenceEquals(_project, _session.Project) && ReadHooks())
        {
            ShowHooks();
        }

        var folder = _session.ResolveFolder(_session.Project.TargetDirectory);
        if (string.Equals(folder, _folder, StringComparison.Ordinal))
        {
            return;
        }

        _folder = folder;
        if (_started)
        {
            Rebuild(keepOpen: false);
        }

        Search();
    }

    private void OnGameFilesInvalidated(object? sender, string gameFolder)
    {
        // A blank or unreadable folder shows nothing that could be out of date.
        if (!Path.IsPathFullyQualified(_folder) || !GameFolderLock.IsSameFolder(_folder, gameFolder))
        {
            return;
        }

        if (_started)
        {
            Rebuild(keepOpen: true);
        }

        Search();
    }

    /// <summary>
    /// Counts the hooks of the project; false when nothing the tree shows of them changed.
    /// </summary>
    private bool ReadHooks()
    {
        _project = _session.Project;
        var assemblies = new HashSet<string>(
            _project.Layers.SelectMany(static layer => layer.Manifests).Select(static manifest => manifest.AssemblyName),
            StringComparer.OrdinalIgnoreCase);
        var counts = new Dictionary<(string, string), int>();
        foreach (var hook in _session.Listing.Manifests.SelectMany(static manifest => manifest.Hooks).Select(static resolved => resolved.Hook))
        {
            var assembly = hook.AssemblyName.ToUpperInvariant();
            void Add(string scope) => counts[(assembly, scope)] = counts.GetValueOrDefault((assembly, scope)) + 1;

            Add(string.Empty);
            var nested = hook.TypeName.IndexOf('/', StringComparison.Ordinal);
            var outermost = nested < 0 ? hook.TypeName : hook.TypeName[..nested];
            var dot = outermost.LastIndexOf('.');
            Add(NamespaceScope(dot < 0 ? string.Empty : outermost[..dot]));

            // The type and every type around it.
            for (var type = hook.TypeName; type.Length > 0; type = type[..Math.Max(type.LastIndexOf('/'), 0)])
            {
                Add(TypeScope(type));
            }

            Add(ScopeOf(new MethodKey(hook.AssemblyName, hook.TypeName, hook.Signature)));
        }

        var changed = !assemblies.SetEquals(_projectAssemblies)
            || counts.Count != _hookCounts.Count
            || counts.Any(count => _hookCounts.GetValueOrDefault(count.Key) != count.Value);
        _projectAssemblies = assemblies;
        _hookCounts = counts;

        return changed;
    }

    /// <summary>
    /// Puts the counts onto the nodes that are there and the project's assemblies first.
    /// </summary>
    private void ShowHooks()
    {
        foreach (var root in Roots)
        {
            Recount(root);
        }

        var ordered = InOrder(Roots);
        for (var i = 0; i < ordered.Count; i++)
        {
            var at = Roots.IndexOf(ordered[i]);
            if (at != i)
            {
                Roots.Move(at, i);
            }
        }

        GoToHookCommand.NotifyCanExecuteChanged();
    }

    private void Recount(CodeNodeViewModel node)
    {
        Count(node);
        foreach (var child in node.Children)
        {
            Recount(child);
        }
    }

    private void Count(CodeNodeViewModel node)
    {
        if (node.Assembly is not { } assembly)
        {
            return;
        }

        switch (node.Kind)
        {
            case CodeNodeKind.Assembly:
                node.IsProjectAssembly = _projectAssemblies.Contains(assembly);
                node.HookCount = CountOf(assembly, string.Empty);
                break;
            case CodeNodeKind.Namespace:
                node.HookCount = CountOf(assembly, NamespaceScope(node.Name));
                break;
            case CodeNodeKind.Type:
                node.HookCount = CountOf(assembly, TypeScope(node.TypeFullName!));
                break;
            case CodeNodeKind.Method when node.Method is { } method:
                node.HookCount = CountOf(assembly, ScopeOf(method));
                break;
            default:
                break;
        }
    }

    private int CountOf(string assembly, string scope) => _hookCounts.GetValueOrDefault((assembly.ToUpperInvariant(), scope));

    private static string NamespaceScope(string @namespace) => "N\u001f" + @namespace;

    private static string TypeScope(string type) => "T\u001f" + type;

    // What names a method, as MethodHooks matches it: the return type tells only the conversion operators apart.
    private static string ScopeOf(MethodKey method)
    {
        var signature = method.Signature;
        var parameters = signature.Parameters.IsDefault ? [] : signature.Parameters;
        var returns = signature.Name is "op_Implicit" or "op_Explicit" ? signature.ReturnType : string.Empty;

        return string.Join('\u001f', ["M", method.TypeName, signature.Name, signature.Exposure.ToString(), returns, .. parameters]);
    }

    private static MethodKey? MethodOf(object? target) => target switch
    {
        CodeNodeViewModel node => node.Method,
        SearchResult { Kind: MemberKind.Method, Signature: { } signature } result => new MethodKey(result.AssemblyName, result.TypeFullName, signature),
        _ => null,
    };

    private static (string Assembly, string Type)? TypeOf(object? target) => target switch
    {
        CodeNodeViewModel { Kind: CodeNodeKind.Type, Assembly: { } assembly, TypeFullName: { } type } => (assembly, type),
        SearchResult result => (result.AssemblyName, result.TypeFullName),
        _ => null,
    };

    private static string MissingFolder(string folder) => $"The game folder does not exist: {folder}. Set it in the project settings to see {_what}.";

    // The browser does part of its work on the caller's thread: none of it runs on the UI thread.
    private static Task<T> OffThread<T>(Func<ValueTask<T>> request, CancellationToken ct) => Task.Run(() => request().AsTask(), ct).WaitAsync(ct);
}
