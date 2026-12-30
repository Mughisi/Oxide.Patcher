using System.Collections.Immutable;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mono.Cecil;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Text;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Launcher;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Decompile.Mapping;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Verification.Review;

namespace Oxide.Patcher.App.ViewModels.Code;

/// <summary>
/// The IL of the method a hook is placed in, from the game's unpatched assemblies: the instructions, locals, parameters and the instruction the injection index points at.
/// The code pane can have it show the method with the earlier hooks applied instead.
/// <para>
/// It follows the hook: it reloads when the game folder or the hook's method changes, and only moves the marker when the index or its base does. A viewer of a fixed method
/// has no hook and marks nothing.
/// </para>
/// <para>
/// In the original IL an index is marked only if it is <see cref="IndexBase.Original"/>, or <see cref="IndexBase.Modified"/> with no applied hook before this one changing
/// the method; else <see cref="Message"/> says why.
/// </para>
/// </summary>
/// <remarks>
/// Not thread-safe: use it from the UI thread. The commands take no <see cref="CancellationToken"/>, as the viewer cancels the load in flight itself.
/// Call <see cref="Dispose"/> when the viewer is not shown any more.
/// </remarks>
public sealed partial class MethodListingViewModel : ObservableObject, IDisposable
{
    // One of the two is null: the hook that is followed, or a stand-in that carries the fixed method for the lookup.
    private readonly HookId? _id;
    private readonly HookDefinition? _fixed;
    private readonly ProjectSession _session;
    private readonly IGameAssemblyService _assemblies;
    private readonly IGameCodeService? _code;

    private CancellationTokenSource? _loadCts;
    private Target? _loaded;

    // The method as it was read, and another body that is shown in its place (the method with the earlier hooks applied); either may be null.
    private Loaded? _own;
    private ShownBody? _shown;

    // Where a hook is in what is shown, when the caller knows better than the hook's own index says.
    private Func<HookDefinition, (int? Row, string? Reason)>? _locate;
    private bool _started;
    private bool _disposed;

    // Behind Lines; another one for other rows.
    private ObservableCollection<ListedInstructionRow> _lines = [];

    /// <summary>
    /// Creates the viewer of the method of the hook <paramref name="id"/>; nothing is read until <see cref="LoadCommand"/> runs.
    /// </summary>
    /// <param name="id">The hook; the viewer follows it in <paramref name="session"/>.</param>
    /// <param name="session">The open project: its game folder and its hook.</param>
    /// <param name="assemblies">Finds the method in the game's assemblies.</param>
    /// <param name="code">The decompiled code of the game, told to forget the folder on a reload; null when nothing decompiles.</param>
    /// <exception cref="ArgumentNullException">An argument other than <paramref name="code"/> is null.</exception>
    /// <exception cref="ArgumentException">The project has no hook <paramref name="id"/>.</exception>
    public MethodListingViewModel(HookId id, ProjectSession session, IGameAssemblyService assemblies, IGameCodeService? code = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(assemblies);

        if (HookEdits.Find(session.Project, id) is null)
        {
            throw new ArgumentException($"The project has no hook with id {id}.", nameof(id));
        }

        _id = id;
        _session = session;
        _assemblies = assemblies;
        _code = code;
        session.Changed += OnSessionChanged;
    }

    /// <summary>
    /// Creates the viewer of a fixed method; nothing is read until <see cref="LoadCommand"/> runs.
    /// </summary>
    internal MethodListingViewModel(MethodKey method, ProjectSession session, IGameAssemblyService assemblies, IGameCodeService? code = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(assemblies);
        ArgumentNullException.ThrowIfNull(method.AssemblyName);
        ArgumentNullException.ThrowIfNull(method.TypeName);
        ArgumentNullException.ThrowIfNull(method.Signature);

        _fixed = ProbeFor(method);
        _session = session;
        _assemblies = assemblies;
        _code = code;
        session.Changed += OnSessionChanged;
    }

    /// <summary>
    /// Raised with a row index when the view should scroll that row into view: the marker moved, or <see cref="GoToCommand"/> ran.
    /// </summary>
    public event EventHandler<int>? ScrollToIndex;

    /// <summary>
    /// What the viewer shows now.
    /// </summary>
    [ObservableProperty]
    public partial MethodListingState State { get; private set; } = MethodListingState.Loading;

    /// <summary>
    /// One line about the state: why there are no rows (<see cref="MethodListingState.GameFolderNotSet"/>, <see cref="MethodListingState.MethodNotFound"/>,
    /// <see cref="MethodListingState.Failed"/>), that the method has no body, or, when the rows are there, why the injection index is not marked. Null when there is nothing to say.
    /// </summary>
    [ObservableProperty]
    public partial string? Message { get; private set; }

    /// <summary>
    /// The instructions of the body that is shown, in body order; empty unless <see cref="State"/> is <see cref="MethodListingState.Ready"/>. A row's position in the list is its <see cref="ListedInstructionRow.Index"/>.
    /// </summary>
    [ObservableProperty]
    public partial ImmutableArray<ListedInstructionRow> Rows { get; private set; } = [];

    /// <summary>
    /// What the list shows: <see cref="Rows"/>, and where the code pane has put the hooks into them (<see cref="IlLayout"/>), with the headers and the instructions the
    /// shown hook inserts between them. The same collection while the rows are the same, so that a selection and the scroll position outlive a change of the hooks.
    /// </summary>
    [ObservableProperty]
    public partial ReadOnlyObservableCollection<ListedInstructionRow> Lines { get; private set; } = new([]);

    /// <summary>
    /// Whether <see cref="Lines"/> are a layout of <see cref="Rows"/> rather than the rows as they are.
    /// </summary>
    internal bool IsArranged { get; private set; }

    /// <summary>
    /// The method's <c>this</c>, parameters and locals, one line each (<c>a0: int</c>, <c>l1: Player</c>), with the numbers the Modify editor uses; see
    /// <see cref="MethodListing.Symbols(MethodDefinition)"/>. Empty unless <see cref="State"/> is <see cref="MethodListingState.Ready"/>.
    /// </summary>
    [ObservableProperty]
    public partial IReadOnlyList<string> LocalsAndParameters { get; private set; } = [];

    /// <summary>
    /// The index of the row that is marked as the injection point; null when no row is marked (the hook counts modified instructions, or its index is outside the body).
    /// </summary>
    [ObservableProperty]
    public partial int? InjectionIndex { get; private set; }

    /// <summary>
    /// Set while the hook is moved to an instruction the user has selected in the list: the marker moves without <see cref="ScrollToIndex"/>, so that the list stays where the user is
    /// looking.
    /// </summary>
    internal bool KeepsScroll { get; set; }

    /// <summary>
    /// The instructions behind <see cref="Rows"/>, for <see cref="HookCodeMapper"/>; already in step with them when they change.
    /// </summary>
    internal ImmutableArray<ListedInstruction> Instructions { get; private set; } = [];

    /// <summary>
    /// What <see cref="LocalsAndParameters"/> lists, for <see cref="ScopeViewModel"/>; already in step with <see cref="Rows"/> when they change.
    /// </summary>
    internal ImmutableArray<ScopeSymbol> Symbols { get; private set; } = [];

    /// <summary>
    /// The hash of the game's own body, whatever body is shown; null when it was not read.
    /// </summary>
    internal string? BodyHash { get; private set; }

    /// <summary>
    /// How many locals the game's own method has, whatever body is shown; null when it was not read.
    /// </summary>
    internal int? OriginalLocalCount => _own?.Symbols.Count(static symbol => symbol.Kind == ScopeKind.Local);

    /// <summary>
    /// Makes <see cref="Lines"/> a layout of <see cref="Rows"/>, changing only what differs.
    /// </summary>
    internal void Arrange(ImmutableArray<ListedInstructionRow> lines)
    {
        IsArranged = true;
        var wanted = new HashSet<ListedInstructionRow>(lines);
        var at = 0;
        foreach (var line in lines)
        {
            while (at < _lines.Count && !wanted.Contains(_lines[at]) && !SameLine(_lines[at], line))
            {
                _lines.RemoveAt(at);
            }

            if (at >= _lines.Count || !(ReferenceEquals(_lines[at], line) || SameLine(_lines[at], line)))
            {
                _lines.Insert(at, line);
            }

            at++;
        }

        while (_lines.Count > at)
        {
            _lines.RemoveAt(at);
        }
    }

    // A header or an inserted instruction is made anew for every layout: one that says the same is the same line.
    private static bool SameLine(ListedInstructionRow shown, ListedInstructionRow wanted) =>
        shown.Index < 0 && wanted.Index < 0 && shown.Kind == wanted.Kind && shown.Hook == wanted.Hook && shown.HookName == wanted.HookName && shown.Detail == wanted.Detail
        && shown.IsFlagged == wanted.IsFlagged && shown.OpCode == wanted.OpCode && shown.Operand == wanted.Operand;

    partial void OnRowsChanged(ImmutableArray<ListedInstructionRow> value)
    {
        IsArranged = false;
        _lines = new ObservableCollection<ListedInstructionRow>(value);
        Lines = new ReadOnlyObservableCollection<ListedInstructionRow>(_lines);
    }

    /// <summary>
    /// Shows another body of the method in place of the one that was read, or with null the one that was read again.
    /// </summary>
    /// <param name="body">The body.</param>
    /// <param name="locate">
    /// The row of what is shown that the hook is at, or why it has none; null takes the hook's own index, which then has to count the game's instructions.
    /// </param>
    internal void Show(ShownBody? body, Func<HookDefinition, (int? Row, string? Reason)>? locate)
    {
        if (_disposed)
        {
            return;
        }

        var same = ReferenceEquals(_shown, body) && (_locate is null) == (locate is null);
        _locate = locate;
        if (same)
        {
            // The same rows, but what the hook is located by may have changed: the other body it counts, where this one is the game's.
            if (State == MethodListingState.Ready && CurrentHook() is { } current)
            {
                ApplyMarker(current);
            }

            return;
        }

        ClearMarker();
        _shown = body;
        Present();
    }

    /// <summary>
    /// Stops following the project and cancels the load in flight. Safe to call more than once.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _session.Changed -= OnSessionChanged;
        _loadCts?.Cancel();
    }

    /// <summary>
    /// Looks the method up and lists it. Starting it again (or a change of the game folder or of the hook's method) cancels the load that is running, whose result is
    /// then dropped. The first run also makes the viewer follow the project. Does nothing after <see cref="Dispose"/>.
    /// </summary>
    /// <returns>A task that completes when this load has finished or was superseded.</returns>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task LoadAsync()
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        _started = true;

        return RunLoadAsync();
    }

    /// <summary>
    /// Forgets what the application read of the game folder, then loads again: for when the game files were updated while the editor was open.
    /// </summary>
    /// <returns>A task that completes when the load has finished or was superseded.</returns>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task ReloadAsync()
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        if (!string.IsNullOrWhiteSpace(_session.Project.TargetDirectory))
        {
            var folder = _session.ResolveFolder(_session.Project.TargetDirectory);
            _assemblies.Invalidate(folder);
            _code?.Invalidate(folder);
        }

        _started = true;

        return RunLoadAsync();
    }

    /// <summary>
    /// Asks the view to scroll a row into view. An index that is not a row of the list is ignored.
    /// </summary>
    /// <param name="index">The row, as in <see cref="ListedInstructionRow.Index"/>; a branch operand is one.</param>
    [RelayCommand]
    private void GoTo(int index)
    {
        if (index >= 0 && index < Rows.Length)
        {
            ScrollToIndex?.Invoke(this, index);
        }
    }

    private async Task RunLoadAsync()
    {
        // Every load has a token of its own. Starting one cancels the one before it; a load whose token is cancelled publishes nothing.
        var cts = new CancellationTokenSource();
        var previous = _loadCts;
        _loadCts = cts;
        previous?.Cancel();
        var token = cts.Token;
        try
        {
            await LoadCoreAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Superseded, or the viewer was disposed: nobody wants its result.
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                _loadCts = null;
            }

            cts.Dispose();
        }
    }

    /// <summary>
    /// The followed hook as it is now, or the stand-in of the fixed method; null when the followed hook is gone.
    /// </summary>
    private HookDefinition? CurrentHook() => _id is { } id ? HookEdits.Find(_session.Project, id)?.Hook : _fixed;

    // The lookup takes a hook; of a fixed method only the assembly, the type and the signature mean anything.
    internal static SimpleHook ProbeFor(MethodKey method) =>
        new(default, method.Signature.Name, method.Signature.Name, null, null, method.AssemblyName, method.TypeName, method.Signature, string.Empty, false, null, null, 0, null)
        {
            InjectionIndex = 0,
        };

    private async Task LoadCoreAsync(CancellationToken token)
    {
        if (CurrentHook() is not { } hook)
        {
            _loaded = null;
            Publish(MethodListingState.Failed, "The hook is no longer in the project.");

            return;
        }

        var folder = _session.ResolveFolder(_session.Project.TargetDirectory);
        _loaded = new Target(_session.Project.TargetDirectory, hook.AssemblyName, hook.TypeName, hook.Signature);
        Publish(MethodListingState.Loading, null);
        if (FolderProblem(folder, "the original IL") is { } problem)
        {
            Publish(MethodListingState.GameFolderNotSet, problem);

            return;
        }

        MethodDefinition? method;
        try
        {
            method = await _assemblies.FindMethodAsync(folder, hook, token);
        }
        catch (ObjectDisposedException ex)
        {
            // The service was disposed: the application is closing, or something is wrong with its wiring. Documented by the service.
            if (!token.IsCancellationRequested)
            {
                Publish(MethodListingState.Failed, OneLine(ex.Message));
            }

            return;
        }

        if (token.IsCancellationRequested)
        {
            return;
        }

        if (method is null)
        {
            Publish(MethodListingState.MethodNotFound, $"The game has no method {hook.TypeName}.{HookListItemViewModel.FormatMethod(hook.Signature)} in {hook.AssemblyName} in {folder}. The game may have been updated.");

            return;
        }

        // Reading the body decodes it, and an operand may need a type from another assembly: off the UI thread.
        Loaded loaded;
        try
        {
            loaded = await Task.Run(() => Read(method), token);
        }
        catch (ObjectDisposedException)
        {
            // The game files were reloaded (or the service was disposed) between the lookup and this read, so the method's assembly is gone. There is no automatic retry.
            if (!token.IsCancellationRequested)
            {
                Publish(MethodListingState.Failed, "The game files were reloaded while this method was being read. Press Reload to read it again.");
            }

            return;
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException)
        {
            if (!token.IsCancellationRequested)
            {
                Publish(MethodListingState.Failed, "The method could not be read: " + OneLine(ex.Message));
            }

            return;
        }

        if (token.IsCancellationRequested)
        {
            return;
        }

        _own = loaded;
        var before = Rows;
        Present();

        // The same rows stay where another body is shown; what is known of the game's own method is new all the same.
        if (Rows == before)
        {
            OnPropertyChanged(nameof(Rows));
        }
    }

    // Publishes the body that is shown: the other one when there is one, else the one that was read.
    private void Present()
    {
        var body = _shown is { } shown ? new Loaded(shown.Instructions, shown.Rows, shown.Symbols, _own?.BodyHash) : _own;
        if (body is null)
        {
            // The other body went before the method was read; whatever else happened to that read is on show already.
            if (State == MethodListingState.Ready)
            {
                Clear(MethodListingState.Loading, null);
            }

            return;
        }

        Instructions = body.Instructions;
        Symbols = body.Symbols;
        BodyHash = body.BodyHash;
        Rows = body.Rows;
        LocalsAndParameters = [.. body.Symbols.Select(static symbol => symbol.Token + ": " + symbol.Type)];
        State = MethodListingState.Ready;
        Message = body.Rows.IsEmpty ? "This method has no IL (it is abstract or implemented outside the assembly)." : null;
        if (CurrentHook() is { } current)
        {
            ApplyMarker(current);
        }
    }

    private void ClearMarker()
    {
        if (InjectionIndex is { } marked && marked < Rows.Length)
        {
            Rows[marked].IsInjectionPoint = false;
        }

        InjectionIndex = null;
    }

    private static Loaded Read(MethodDefinition method)
    {
        var listed = MethodListing.Read(method);
        var rows = ImmutableArray.CreateBuilder<ListedInstructionRow>(listed.Length);
        for (var i = 0; i < listed.Length; i++)
        {
            rows.Add(new ListedInstructionRow(listed[i], ShortOperand.Of(method.Body.Instructions[i].Operand)));
        }

        return new Loaded(listed, rows.MoveToImmutable(), MethodListing.Symbols(method), method.HasBody ? MethodHasher.Hash(method) : null);
    }

    /// <summary>
    /// Shows a state without rows (a load that is starting, or one that found nothing).
    /// </summary>
    private void Publish(MethodListingState state, string? message)
    {
        _own = null;
        Clear(state, message);
    }

    private void Clear(MethodListingState state, string? message)
    {
        ClearMarker();
        Instructions = [];
        Symbols = [];
        BodyHash = null;
        Rows = [];
        LocalsAndParameters = [];
        State = state;
        Message = message;
    }

    /// <summary>
    /// The reason the game folder cannot be used to show <paramref name="what"/>, or null when it can. A network or device path is never probed (it can hang for a long time): it counts as set.
    /// </summary>
    internal static string? FolderProblem(string folder, string what)
    {
        if (string.IsNullOrWhiteSpace(folder))
        {
            return $"The project has no game folder. Set it in the project settings to see {what}.";
        }

        if (ProjectCardViewModel.IsNetworkOrDevicePath(folder) || Directory.Exists(folder))
        {
            return null;
        }

        return $"The game folder does not exist: {folder}. Set it in the project settings to see {what}.";
    }

    private void OnSessionChanged(object? sender, SessionChange change)
    {
        if (_disposed || !_started)
        {
            return;
        }

        if (CurrentHook() is not { } hook)
        {
            if (_loaded is not null)
            {
                _loadCts?.Cancel();
                _loaded = null;
                Publish(MethodListingState.Failed, "The hook is no longer in the project.");
            }

            return;
        }

        if (_loaded != new Target(_session.Project.TargetDirectory, hook.AssemblyName, hook.TypeName, hook.Signature))
        {
            // Another game folder or another method: what is shown (or being loaded) is for something else. Starting the load cancels the one in flight.
            LoadCommand.Execute(null);
        }
        else if (State == MethodListingState.Ready)
        {
            ApplyMarker(hook);
        }
    }

    /// <summary>
    /// Marks the row the hook's injection index points at, when it can be pointed out, and says why when it cannot. Raises <see cref="ScrollToIndex"/> when a different row is
    /// marked than before. Does nothing for a method without rows.
    /// </summary>
    private void ApplyMarker(HookDefinition hook)
    {
        if (_fixed is not null || Rows.IsEmpty || !TryGetPosition(hook, out var position))
        {
            return;
        }

        int? marked = null;
        string? message = null;
        if (_locate is { } locate)
        {
            (var row, message) = locate(hook);
            if (row is { } found && (found < 0 || found >= Rows.Length))
            {
                message = $"The injection index {found} is outside this method, which has {Rows.Length} instructions.";
            }
            else
            {
                marked = row;
            }
        }
        else if (HookCodeMapper.WhyIndexHasNoPlace(hook, MethodHooks.On(_session, MethodKey.Of(hook))) is { } why)
        {
            message = why;
        }
        else if (position < 0 || position >= Rows.Length)
        {
            message = $"The injection index {position} is outside this method, which has {Rows.Length} instructions.";
        }
        else
        {
            marked = position;
        }

        var previous = InjectionIndex;
        if (previous == marked && string.Equals(Message, message, StringComparison.Ordinal))
        {
            return;
        }

        if (previous is { } old && old < Rows.Length)
        {
            Rows[old].IsInjectionPoint = false;
        }

        if (marked is { } index)
        {
            Rows[index].IsInjectionPoint = true;
        }

        InjectionIndex = marked;
        Message = message;
        if (marked is { } scrollTo && marked != previous && !KeepsScroll)
        {
            ScrollToIndex?.Invoke(this, scrollTo);
        }
    }

    private static bool TryGetPosition(HookDefinition hook, out int index)
    {
        switch (hook)
        {
            case SimpleHook simple:
                index = simple.InjectionIndex;

                return true;
            case ModifyHook modify:
                index = modify.InjectionIndex;

                return true;
            case InitOxideHook init:
                index = init.InjectionIndex;

                return true;
            case CSharpHook csharp:
                index = csharp.InjectionIndex;

                return true;
            default:
                index = 0;

                return false;
        }
    }

    private static string OneLine(string text) => string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>
    /// A body that is shown in place of the one that was read.
    /// </summary>
    /// <param name="Rows">Its rows.</param>
    /// <param name="Instructions">The instructions behind them.</param>
    /// <param name="Symbols">Its <c>this</c>, parameters and locals.</param>
    internal sealed record ShownBody(ImmutableArray<ListedInstructionRow> Rows, ImmutableArray<ListedInstruction> Instructions, ImmutableArray<ScopeSymbol> Symbols);

    /// <summary>
    /// What the rows on show belong to: the game folder and the method of the hook (its assembly, type and signature).
    /// </summary>
    private sealed record Target(string Folder, string Assembly, string Type, MethodSignature Signature);

    private sealed record Loaded(ImmutableArray<ListedInstruction> Instructions, ImmutableArray<ListedInstructionRow> Rows, ImmutableArray<ScopeSymbol> Symbols, string? BodyHash);
}
