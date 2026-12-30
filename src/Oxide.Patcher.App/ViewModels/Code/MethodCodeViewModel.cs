using System.Collections.Immutable;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Text;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Decompile.Mapping;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.ViewModels.Code;

/// <summary>
/// One method as decompiled C# (<see cref="Text"/>) and as IL (<see cref="Il"/>), linked line to instruction, with the project's hooks on the method placed on lines.
/// <para>
/// With a preview service, both show the method as the hooks ahead of the followed one leave it (<see cref="Version"/>). The game's own method shows until that is made,
/// and stays, with the reason in <see cref="Message"/>, when it cannot be. The pane of a hook can also show the method without or with the hook (<see cref="Stage"/>).
/// </para>
/// <para>
/// It follows the project and the game files; a load that was superseded is cancelled and its result is never shown.
/// </para>
/// </summary>
/// <remarks>
/// Not thread-safe: use it from the UI thread, on which <see cref="IGameCodeService.Invalidated"/> must be raised. The commands take no <see cref="CancellationToken"/>,
/// as the viewer cancels the load in flight itself. Call <see cref="Dispose"/> when the viewer is not shown any more.
/// </remarks>
public sealed partial class MethodCodeViewModel : ObservableObject, IDisposable
{
    private const string _instructionsMissing = "The instructions of the method are not loaded, so there is no position for a hook here.";
    internal const string Reading = _reading;
    private const string _reading = "The method is being read.";

    // Behind a note that only says why something is not drawn, where the view of after the hook still has it.
    private const string _afterShows = " After shows the result.";
    private const string _header = "The method header, not a statement";
    private const string _brace = "A brace, not a statement";

    // The hook that is followed; null for a viewer of a fixed method, which is then _fixed.
    private readonly HookId? _id;
    private readonly MethodKey _fixed;
    private readonly ProjectSession _session;
    private readonly IGameCodeService _code;
    private readonly IGameAssemblyService _assemblies;
    private readonly AsyncRelayCommand _loadCode;
    private readonly IMethodPreviewService? _previews;

    /// <summary>
    /// "Hooks on this method" of a method tab, which the shell gives it; null for the code pane of a hook tab, whose editor has it.
    /// </summary>
    public HookChainViewModel? Chain { get; internal set; }

    private CancellationTokenSource? _loadCts;
    private (string Folder, MethodKey Method)? _loaded;
    private DecompiledMethod? _decompiled;

    // Of a selection made in the IL: its statement (several parts of a loop header share a line, so the line alone does not say which).
    private StatementSpan? _rowStatement;

    // The row picked last in the IL, which its button stands on, and whether it is what is selected now: a line may have been selected since.
    private ListedInstructionRow? _row;
    private bool _rowIsSelected;
    private bool _started;
    private bool _disposed;

    // The game's own method, as it was read last.
    private (CodeViewState State, string? Message, DecompiledMethod? Code) _read = (CodeViewState.Loading, null, null);

    // The method with the earlier hooks: what it was last asked for, what came of that, and while it is being made the source that cancels it.
    private PreviewInputs? _asked;
    private PreviewedMethod? _previewed;
    private MethodListingViewModel.ShownBody? _hooked;
    private string? _previewProblem;
    private CancellationTokenSource? _previewCts;

    // What the followed hook does where it goes: what it was last woven for and what came of that. The main preview weaves it too, but that is out of date once
    // only the hook itself is edited, which does not make the main preview again.
    private (HookDefinition Of, PreviewInputs Inputs)? _weaveAsked;
    private (HookDefinition Of, MethodPreview? Preview)? _woven;
    private CancellationTokenSource? _weaveCts;

    // The method with the followed hook in it, to show what an IL hook changes and what it is after the hook: what it was last asked for and what came of that.
    private (HookDefinition Of, PreviewInputs Inputs)? _changeAsked;
    private (HookDefinition Of, PreviewInputs Inputs, PreviewedMethod With)? _changed;
    private CancellationTokenSource? _changeCts;

    // What After was made of.
    private PreviewedMethod? _afterOf;

    // Set while the two panes are being given another body, so that nothing is placed while one has the new one and the other still the old one.
    private bool _presenting;

    // Why the followed hook has no line, where it is drawn all the same and the reason is not shown as a note.
    private string? _drawnWithoutLine;

    // Whether the earlier hooks change the body, and the merged project and method that was read from.
    private (ResolvedProject Of, MethodKey Method, bool Changes)? _changesBody;

    // The project merged as the followed hook sees it, and the project it was made of.
    private (Project Of, ResolvedProject Merged)? _merged;

    private MethodCodeViewModel(
        HookId? id, MethodKey method, ProjectSession session, IGameCodeService code, IGameAssemblyService assemblies, IMethodPreviewService? previews, MethodListingViewModel il)
    {
        _assemblies = assemblies;
        _previews = previews;
        _id = id;
        _fixed = method;
        _session = session;
        _code = code;
        _loadCode = new AsyncRelayCommand(RunCodeLoadAsync, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        Il = il;

        // After the IL viewer subscribed: by the time this viewer reacts to a change, the IL viewer has.
        session.Changed += OnSessionChanged;
        code.Invalidated += OnGameFilesInvalidated;
        il.PropertyChanged += OnIlChanged;
    }

    /// <summary>
    /// Raised in the tab of a method by a pick (<see cref="PickCommand"/>), <see cref="HookHereCommand"/> and <see cref="HookMethodCommand"/>; the listener makes the hook.
    /// </summary>
    public event EventHandler<HookRequestedEventArgs>? HookRequested;

    /// <summary>
    /// Raised by <see cref="OpenHookCommand"/>; the listener shows the hook.
    /// </summary>
    public event EventHandler<HookId>? GoToHookRequested;

    // Raised when the followed hook's line, its note or the reason it has no line may be different.
    internal event EventHandler? PlacementChanged;

    /// <summary>
    /// The instructions of the method; it loads with this viewer.
    /// </summary>
    public MethodListingViewModel Il { get; }

    /// <summary>
    /// What is in scope where the followed hook goes; everything of the method when it has no position, as for a fixed method.
    /// </summary>
    public ScopeViewModel Scope { get; } = new();

    /// <summary>
    /// What the code pane shows.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(HookHereCommand))]
    [NotifyCanExecuteChangedFor(nameof(HookMethodCommand))]
    public partial CodeViewState State { get; private set; } = CodeViewState.Loading;

    /// <summary>
    /// Why there is no text, or why nothing of the text maps to instructions (an iterator or <c>async</c> method); null when there is nothing to say.
    /// </summary>
    [ObservableProperty]
    public partial string? Message { get; private set; }

    /// <summary>
    /// The decompiled C#, lines separated by <c>\n</c>; empty unless <see cref="State"/> is <see cref="CodeViewState.Ready"/>.
    /// </summary>
    [ObservableProperty]
    public partial string Text { get; private set; } = string.Empty;

    /// <summary>
    /// The lines of the C# as they are shown: those of <see cref="Text"/> with a header in front of each hook's lines and, between them, the lines of the followed hook
    /// and of a flagged one, which the code does not have (<see cref="CodeLayout"/>). Empty without text. Every other member counts the lines of <see cref="Text"/>.
    /// </summary>
    [ObservableProperty]
    public partial ImmutableArray<CodeLine> CodeLines { get; private set; } = [];

    /// <summary>
    /// Why the statements the followed IL hook changes are not shown before and after it, one sentence; null when they are, and when there is nothing to show so.
    /// </summary>
    [ObservableProperty]
    public partial string? ChangeNote { get; private set; }

    /// <summary>
    /// The number of lines of <see cref="Text"/>; 0 when there is none.
    /// </summary>
    [ObservableProperty]
    public partial int LineCount { get; private set; }

    /// <summary>
    /// "Where" of the hook editor beside this code, which moves the hook to what is picked; null in the tab of a method.
    /// </summary>
    internal WhereViewModel? Mover { get; set; }

    /// <summary>
    /// Asked before a pick moves the followed hook: whether the game files have changed since they were read, in which case it has them read again and says so. The shell gives it;
    /// null asks nothing.
    /// </summary>
    internal Func<Task<bool>>? HaveGameFilesChangedAsync { get; set; }

    /// <summary>
    /// What the button at the right of a line or a row reads: it moves the hook in the tab of a hook and makes one in the tab of a method.
    /// </summary>
    public string PickLabel => _id is null ? "Hook here" : "Move hook here";

    /// <summary>
    /// What the button on the selected line offers; not available while no line is selected.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PickCommand))]
    public partial PickOffer? LineOffer { get; private set; }

    /// <summary>
    /// What the button on the row picked last in <see cref="Il"/> offers; null when none was, or its listing was replaced.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PickCommand))]
    public partial PickOffer? RowOffer { get; private set; }

    /// <summary>
    /// What "Replace this instruction" offers on the row picked last in <see cref="Il"/>: null where there is no such button, as for a hook that is no IL hook and in the tab of a method.
    /// </summary>
    [ObservableProperty]
    public partial PickOffer? ReplaceOffer { get; private set; }

    /// <summary>
    /// The editor of the followed IL hook, whose <see cref="ModifyHookEditorViewModel.ReplaceCommand"/> takes <see cref="ReplaceOffer"/>; null when the hook is no IL hook.
    /// </summary>
    [ObservableProperty]
    public partial ModifyHookEditorViewModel? Replacer { get; internal set; }

    /// <summary>
    /// Which panes are shown.
    /// </summary>
    [ObservableProperty]
    public partial CodePaneMode Mode { get; set; } = CodePaneMode.Both;

    /// <summary>
    /// Which state of the method is shown (<see cref="CodeStage"/>); only a viewer with <see cref="HasStages"/> shows another than <see cref="CodeStage.Combined"/>.
    /// </summary>
    [ObservableProperty]
    public partial CodeStage Stage { get; set; } = CodeStage.Combined;

    /// <summary>
    /// Whether there is a choice of <see cref="Stage"/>: the viewer follows a hook and can preview the method with it.
    /// </summary>
    public bool HasStages => _id is not null && _previews is not null;

    /// <summary>
    /// Why the chosen <see cref="Stage"/> cannot be shown, one sentence that stands in place of the code and the IL; null when they are there, and in
    /// <see cref="CodeStage.Combined"/>.
    /// </summary>
    [ObservableProperty]
    public partial string? StageMessage { get; private set; }

    /// <summary>
    /// In <see cref="CodeStage.After"/>, that patching skips the hook although it is shown; null when it does not.
    /// </summary>
    [ObservableProperty]
    public partial string? SkipNote { get; private set; }

    /// <summary>
    /// The method with the hook in it, while <see cref="Stage"/> is <see cref="CodeStage.After"/> and it can be shown; null otherwise.
    /// </summary>
    [ObservableProperty]
    public partial AfterHookViewModel? After { get; private set; }

    /// <summary>
    /// <see cref="VersionNote"/>, null when there is neither code nor IL to say anything of.
    /// </summary>
    [ObservableProperty]
    public partial string? StateText { get; private set; }

    /// <summary>
    /// Which body is shown where there are earlier hooks (<see cref="CanChooseVersion"/>).
    /// </summary>
    [ObservableProperty]
    public partial CodeVersion Version { get; set; } = CodeVersion.WithHooks;

    /// <summary>
    /// Whether there are earlier hooks, so that the two versions differ and can be chosen between.
    /// </summary>
    [ObservableProperty]
    public partial bool CanChooseVersion { get; private set; }

    /// <summary>
    /// What is shown, for the toolbar: the body, and how many hooks in front of it are left out of it and why. Empty when there is neither code nor IL. Without a preview
    /// service the body is always the game's own.
    /// </summary>
    [ObservableProperty]
    public partial string VersionNote { get; private set; } = string.Empty;

    /// <summary>
    /// The method with the earlier hooks applied, whichever <see cref="Version"/> is shown; null when there are none, while it is being made and when it could not be made.
    /// </summary>
    [ObservableProperty]
    public partial MethodPreview? Preview { get; private set; }

    /// <summary>
    /// The one reason why both the code and the IL are empty, to show over both; null when either has something to show or they are empty for different reasons.
    /// </summary>
    [ObservableProperty]
    public partial string? SharedMessage { get; private set; }

    /// <summary>
    /// The selected line, counted from 1; 0 when none.
    /// </summary>
    [ObservableProperty]
    public partial int SelectedLine { get; private set; }

    /// <summary>
    /// The first and last instruction (both included) of the selected statement; null when none is selected.
    /// </summary>
    [ObservableProperty]
    public partial (int From, int To)? HighlightedIlIndexes { get; private set; }

    /// <summary>
    /// The first and last line (both included) of the statement of <see cref="HighlightedIlIndexes"/>; null when none is selected.
    /// </summary>
    [ObservableProperty]
    public partial (int From, int To)? HighlightedLines { get; private set; }

    /// <summary>
    /// The line the followed hook is drawn on; null when it has none, and for a fixed method.
    /// </summary>
    [ObservableProperty]
    public partial int? InjectionLine { get; private set; }

    /// <summary>
    /// The line in front of which the followed hook's lines are drawn although it has no <see cref="InjectionLine"/>: its instruction has no statement, and the lines
    /// are those the method with it has; null otherwise.
    /// </summary>
    [ObservableProperty]
    public partial int? DrawnLine { get; private set; }

    /// <summary>
    /// Why the followed hook has no line, or does not run right before the statement on it; null otherwise.
    /// </summary>
    [ObservableProperty]
    public partial string? InjectionNote { get; private set; }

    /// <summary>
    /// The other hooks on the method that have a line, ordered by line.
    /// </summary>
    [ObservableProperty]
    public partial ImmutableArray<HookMarker> Markers { get; private set; } = [];

    /// <summary>
    /// The other hooks on the method that have no line, one line of text each with the reason; null when every one is in <see cref="Markers"/>.
    /// </summary>
    [ObservableProperty]
    public partial string? MarkersNote { get; private set; }

    /// <summary>
    /// The method that is shown; null before the first load and when the followed hook is gone.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(HookHereCommand))]
    [NotifyCanExecuteChangedFor(nameof(HookMethodCommand))]
    [NotifyPropertyChangedFor(nameof(PathText))]
    [NotifyPropertyChangedFor(nameof(SignatureText))]
    [NotifyPropertyChangedFor(nameof(DeclarationText))]
    public partial MethodKey? Key { get; private set; }

    /// <summary>
    /// Where the method is, as <c>Assembly › Namespace.Type</c>; empty while there is no <see cref="Key"/>.
    /// </summary>
    public string PathText => Key is { } key ? $"{key.AssemblyName} \u203a {key.TypeName.Replace('/', '.')}" : string.Empty;

    /// <summary>
    /// The method's name and parameter types without their namespaces, as <c>Hurt(Single, String)</c>; empty while there is no <see cref="Key"/>.
    /// </summary>
    public string SignatureText => Key is { } key ? HookListItemViewModel.FormatMethod(key.Signature) : string.Empty;

    /// <summary>
    /// What a signature says of the declaration, as <c>public void</c> (visibility and return type); empty while there is no <see cref="Key"/>.
    /// </summary>
    public string DeclarationText =>
        Key is { } key ? $"{VisibilityName(key.Signature.Exposure)} {HookListItemViewModel.FormatReturnType(key.Signature.ReturnType)}" : string.Empty;

    /// <summary>
    /// The text of the button that runs <see cref="HookHereCommand"/>: <c>Add hook before line 4</c> while the start of a line that takes a hook is selected, <c>Add hook at IL #7</c> for another
    /// instruction that takes one, otherwise <c>Add hook at the start</c>.
    /// </summary>
    public string HookButtonText =>
        SelectionOffer is not { IsAvailable: true, Row: { } row } ? "Add hook at the start"
        : SelectedLine > 0 && (!_rowIsSelected || _rowStatement?.EntryInstruction == row) ? string.Create(CultureInfo.InvariantCulture, $"Add hook before line {SelectedLine}")
        : string.Create(CultureInfo.InvariantCulture, $"Add hook at IL #{row}");

    /// <summary>
    /// Why no hook can go to what is selected; null when one can, when it is there already and when nothing is selected.
    /// </summary>
    [ObservableProperty]
    public partial string? HookHereNote { get; private set; }

    /// <summary>
    /// How many hooks of the project are on the method, disabled ones included.
    /// </summary>
    [ObservableProperty]
    public partial int HookCount { get; private set; }

    /// <summary>
    /// Creates the viewer of the method and injection point of a hook; nothing is read until <see cref="LoadCommand"/> runs.
    /// </summary>
    /// <param name="id">The hook; the viewer follows it in <paramref name="session"/>.</param>
    /// <param name="session">The open project.</param>
    /// <param name="code">Decompiles the method.</param>
    /// <param name="assemblies">Finds the method for its original IL.</param>
    /// <param name="previews">Shows the method with the earlier hooks applied; null shows the game's own only.</param>
    /// <returns>The viewer.</returns>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The project has no hook <paramref name="id"/>.</exception>
    public static MethodCodeViewModel ForHook(HookId id, ProjectSession session, IGameCodeService code, IGameAssemblyService assemblies, IMethodPreviewService? previews = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(assemblies);

        return new MethodCodeViewModel(id, default, session, code, assemblies, previews, new MethodListingViewModel(id, session, assemblies, code));
    }

    /// <summary>
    /// Creates the viewer of a fixed method, for the code browser; nothing is read until <see cref="LoadCommand"/> runs.
    /// </summary>
    /// <param name="key">The method.</param>
    /// <param name="session">The open project.</param>
    /// <param name="code">Decompiles the method.</param>
    /// <param name="assemblies">Finds the method for its original IL.</param>
    /// <param name="previews">Shows the method with the earlier hooks applied; null shows the game's own only.</param>
    /// <returns>The viewer.</returns>
    /// <exception cref="ArgumentNullException">An argument is null, or <paramref name="key"/> names no method.</exception>
    public static MethodCodeViewModel ForMethod(MethodKey key, ProjectSession session, IGameCodeService code, IGameAssemblyService assemblies, IMethodPreviewService? previews = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(assemblies);

        return new MethodCodeViewModel(null, key, session, code, assemblies, previews, new MethodListingViewModel(key, session, assemblies, code));
    }

    /// <summary>
    /// Cancels the load in flight and stops following the project, of the IL viewer too. Safe to call more than once.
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
        Il.PropertyChanged -= OnIlChanged;
        _loadCts?.Cancel();
        _previewCts?.Cancel();
        _weaveCts?.Cancel();
        _changeCts?.Cancel();
        Il.Dispose();
        After?.Dispose();
        Chain?.Dispose();
    }

    /// <summary>
    /// Decompiles the method and lists its IL; a load that is running is cancelled and its result dropped. Does nothing after <see cref="Dispose"/>.
    /// </summary>
    /// <returns>A task that completes when both have finished or were superseded.</returns>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task LoadAsync()
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        _started = true;

        return Task.WhenAll(Il.LoadCommand.ExecuteAsync(null), _loadCode.ExecuteAsync(null));
    }

    /// <summary>
    /// Reads the method again. It forgets nothing by itself: when the game files changed, whoever saw it told the services, which also reloads this viewer.
    /// </summary>
    /// <returns>A task that completes when the load has finished or was superseded.</returns>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task ReloadAsync() => LoadAsync();

    /// <summary>
    /// Selects a line of the code and highlights the instructions of its statement, scrolling the IL to them.
    /// </summary>
    /// <param name="line">The line, counted from 1; a line the text does not have selects nothing.</param>
    [RelayCommand]
    private void SelectLine(int line)
    {
        var code = _decompiled;
        if (code is null || line < 1 || line > code.LineCount)
        {
            Select(0, null);

            return;
        }

        var statement = code.StatementAtLine(line);
        Select(line, statement);
        if (statement is not null)
        {
            Il.GoToCommand.Execute(statement.InstructionStart);
        }
    }

    /// <summary>
    /// Selects an instruction, and the line of the statement it belongs to.
    /// </summary>
    /// <param name="row">A row of <see cref="Il"/>; null is ignored. A row of a listing that was replaced and a row that only <see cref="MethodListingViewModel.Lines"/> has are no place: nothing is selected then.</param>
    [RelayCommand]
    private void SelectIlRow(ListedInstructionRow? row)
    {
        if (row is null)
        {
            return;
        }

        if (!IsListed(row))
        {
            // The header of a hook, or a row of an older listing: no place, and what was selected before is not what the user is at now.
            _row = null;
            Select(0, null);

            return;
        }

        var statement = _decompiled?.Statements.FirstOrDefault(s => s.InstructionStart <= row.Index && row.Index < s.InstructionEnd);
        _row = row;
        Select(statement?.StartLine ?? 0, statement, fromRow: true);
    }

    private bool IsListed(ListedInstructionRow row) => row.Index >= 0 && row.Index < Il.Rows.Length && ReferenceEquals(Il.Rows[row.Index], row);

    private static string VisibilityName(MethodExposure exposure) => exposure switch
    {
        MethodExposure.Public => "public",
        MethodExposure.Protected => "protected",
        MethodExposure.Internal => "internal",
        _ => "private",
    };

    // Without a selection the hook goes to the start of the method, which needs no instructions.
    private bool CanHookHere() => CanHookMethod() && (HasSelection ? SelectionOffer is { IsAvailable: true } : true);

    /// <summary>
    /// Asks for a new hook in the method (<see cref="HookRequested"/>): at what is selected, as its button does, or without a position when nothing is selected. Only in the tab of a method.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanHookHere))]
    private void HookHere()
    {
        if (!CanHookHere())
        {
            return;
        }

        if (HasSelection)
        {
            HookAtSelection();
        }
        else
        {
            HookMethod();
        }
    }

    private bool CanHookAtSelection() => PickCommand.CanExecute(SelectionOffer);

    /// <summary>
    /// Does what the button of the selected line or instruction does (<see cref="PickCommand"/>); what Ctrl+Enter runs from the IL.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanHookAtSelection))]
    private void HookAtSelection()
    {
        if (CanHookAtSelection())
        {
            PickCommand.Execute(SelectionOffer);
        }
    }

    /// <summary>
    /// What a double click or Ctrl+Enter on a line asks for: selects the line unless it is selected already (the selection may come from an instruction, which says which statement of the
    /// line is meant), then does what its button does (<see cref="LineOffer"/>). A line that cannot be selected or has no place for a hook asks for nothing.
    /// </summary>
    /// <param name="line">The line, counted from 1.</param>
    [RelayCommand]
    private void HookAtLine(int line)
    {
        if (SelectedLine != line)
        {
            SelectLine(line);
        }

        if (SelectedLine == line && PickCommand.CanExecute(LineOffer))
        {
            PickCommand.Execute(LineOffer);
        }
    }

    private bool CanHookMethod() => _id is null && Key is not null && State is CodeViewState.Ready or CodeViewState.Failed;

    /// <summary>
    /// Asks for a new hook at the start of the method (<see cref="HookRequested"/>, without a position), whatever is selected. Only in the tab of a method.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanHookMethod))]
    private void HookMethod()
    {
        if (CanHookMethod() && Key is { } key)
        {
            HookRequested?.Invoke(this, new HookRequestedEventArgs(key, null, bodyHash: Il.BodyHash));
        }
    }

    private static bool CanPick(PickOffer? offer) => offer is { IsAvailable: true };

    /// <summary>
    /// Takes what is offered at a line or an instruction (<see cref="OfferForLine"/>, <see cref="OfferForRow"/>): in the tab of a hook the hook moves there, in the tab of a method a new one is
    /// asked for there (<see cref="HookRequested"/>). An offer of a body that is not the one shown any more does nothing: its number belongs to the old one.
    /// </summary>
    /// <param name="offer">The offer.</param>
    /// <returns>A task that completes when the hook was moved, or the request made.</returns>
    [RelayCommand(CanExecute = nameof(CanPick))]
    private async Task PickAsync(PickOffer? offer)
    {
        if (offer is not { IsAvailable: true, Row: { } row } || !IsOfShownBody(offer) || Key is not { } key)
        {
            return;
        }

        if (_id is null)
        {
            var hooked = ShownVersion == CodeVersion.WithHooks ? _previewed?.Preview : null;
            HookRequested?.Invoke(this, new HookRequestedEventArgs(key, row, hooked is null ? CodeVersion.Original : CodeVersion.WithHooks, Il.BodyHash, hooked));

            return;
        }

        var inIl = _rowIsSelected;
        if (HaveGameFilesChangedAsync is { } haveChanged && await haveChanged())
        {
            return;
        }

        // The project may have changed too while the files were looked at.
        if (_disposed || !IsOfShownBody(offer))
        {
            return;
        }

        Il.KeepsScroll = inIl;
        try
        {
            Mover?.MoveTo(row, offer.After);
        }
        finally
        {
            Il.KeepsScroll = false;
        }
    }

    /// <summary>
    /// Asks for a hook whose lines or instructions are shown (<see cref="GoToHookRequested"/>).
    /// </summary>
    /// <param name="id">The hook.</param>
    [RelayCommand]
    private void OpenHook(HookId id) => GoToHookRequested?.Invoke(this, id);

    // ------------------------------------------------------------------------------------------------------------------------ loading

    /// <summary>
    /// The code behind <see cref="Text"/>; null unless <see cref="State"/> is <see cref="CodeViewState.Ready"/>.
    /// </summary>
    internal DecompiledMethod? Decompiled => _decompiled;

    /// <summary>
    /// Whether <see cref="InjectionLine"/> and <see cref="InjectionNote"/> say where the followed hook is: it was placed with both the code and the IL there.
    /// </summary>
    internal bool IsPlaced { get; private set; }

    /// <summary>
    /// Why the followed hook has no line: the place says so, or else what keeps the code or the IL from being there.
    /// </summary>
    internal string WhyNoLine =>
        InjectionNote
        ?? _drawnWithoutLine
        ?? (State == CodeViewState.Loading || Il.State == MethodListingState.Loading ? _reading : Message ?? Il.Message ?? "The method's code is not there.");

    // Whether the followed hook is drawn although its instruction has no statement, so that why it has none is nothing to tell.
    internal bool IsDrawnWithoutLine => _drawnWithoutLine is not null;

    /// <summary>
    /// The method the viewer is about, known before <see cref="Key"/> says what is shown; null when the followed hook is gone.
    /// </summary>
    internal MethodKey? Target => CurrentKey();

    // Whether the method with the earlier hooks is being made: what is on show may be out of date, and no instruction of it is to be stored.
    internal bool IsReading => _previewCts is { IsCancellationRequested: false };

    // Whether anything of the method is being read.
    internal bool IsBeingRead => IsReading || State == CodeViewState.Loading || Il.State == MethodListingState.Loading;

    // The last making of the method with the earlier hooks.
    internal Task PreviewWork { get; private set; } = Task.CompletedTask;

    // The last weaving of the followed hook on its own.
    internal Task WeaveWork { get; private set; } = Task.CompletedTask;

    // The body shown: before and after a hook are told on top of the earlier hooks, whatever Version says.
    private CodeVersion ShownVersion => ShownStage == CodeStage.Combined ? Version : CodeVersion.WithHooks;

    private CodeStage ShownStage => HasStages ? Stage : CodeStage.Combined;

    // The last making of the method with the followed hook in it.
    internal Task ChangeWork { get; private set; } = Task.CompletedTask;

    // The rows of the method with the earlier hooks, which an index of the modified method and a branch operand count; null when there is no such body.
    internal ImmutableArray<ListedInstructionRow>? RowsWithHooks => _hooked?.Rows;

    // Whether that body is there without one of the earlier hooks, for want of Oxide.Core: a number that counts them then has no row in it.
    internal bool LacksEarlierHooks => _previewed?.Preview is { IsIncomplete: true };

    /// <summary>
    /// The row of the method with the earlier hooks a hook's index points at; null when there is none, or no such body.
    /// </summary>
    internal int? RowWithHooks(HookDefinition hook) =>
        _previewed?.Preview is { } preview ? HookPositions.RowOf(preview, WhereViewModel.IndexOf(hook), WhereViewModel.BaseOf(hook)).Row : null;

    /// <summary>
    /// The instruction of the shown body a hook is at, or why it has none. Where no other body than the game's is known, that is its stored index.
    /// </summary>
    internal (int? Index, string? Reason) ShownIndexOf(HookDefinition hook)
    {
        var index = WhereViewModel.IndexOf(hook);
        var counted = WhereViewModel.BaseOf(hook);
        if (_previewed?.Preview is not { } preview)
        {
            return (index, null);
        }

        if (ShownVersion == CodeVersion.WithHooks)
        {
            return counted == IndexBase.Modified && !preview.IsIncomplete ? (index, null) : HookPositions.RowOf(preview, index, counted);
        }

        if (counted == IndexBase.Original)
        {
            return (index, null);
        }

        // Which instruction a number that counts the earlier hooks means is not known while one of them is missing.
        if (preview.IsIncomplete)
        {
            return HookPositions.RowOf(preview, index, counted);
        }

        // The game's own method is shown, and the index counts the method with the earlier hooks.
        if (index < 0 || index >= preview.Rows.Length)
        {
            return (null, string.Create(CultureInfo.InvariantCulture, $"The method has no instruction #{index}."));
        }

        return preview.Rows[index].OriginalIndex is { } original ? (original, null) : (null, InsideOf(preview.Rows[index]));
    }

    /// <summary>
    /// What an instruction of the shown body is stored as for a hook that counts <paramref name="current"/> (null for a new hook), or why it has no number. Where the earlier hooks are not known the
    /// number stays as it is, as a step of an arrow does: a pick asks <see cref="PlaceOfPick"/>.
    /// </summary>
    internal (NewHookPlace? Place, string? Reason) PlaceOf(int shownIndex, IndexBase? current)
    {
        if (IsReading)
        {
            return (null, _reading);
        }

        if (_previewed?.Preview is { } preview)
        {
            if (ShownVersion == CodeVersion.Original)
            {
                return HookPositions.FromOriginal(preview, shownIndex, current, EarlierHooksChangeBody());
            }

            // A row of this body is what such an index counts, so it is stored as it is, out of the body or not; unless the body lacks an earlier hook.
            return current == IndexBase.Modified && !preview.IsIncomplete ? (new NewHookPlace(shownIndex, IndexBase.Modified), null) : HookPositions.FromRow(preview, shownIndex, current);
        }

        // The earlier hooks are there but their method is not: the game's own is shown.
        return _previewProblem is null && current is { } kept ? (new NewHookPlace(shownIndex, kept), null) : HookPositions.FromOriginal(null, shownIndex, current, EarlierHooksChangeBody());
    }

    /// <summary>
    /// What a picked instruction of the shown body is stored as, or why it cannot be picked: also when it is not known how the earlier hooks change the body.
    /// </summary>
    private (NewHookPlace? Place, string? Reason) PlaceOfPick(int row, IndexBase? current) =>
        IsBeingRead ? (null, _reading)
        : _previewed?.Preview is null ? HookPositions.FromOriginal(null, row, current, EarlierHooksChangeBody())
        : PlaceOf(row, current);

    /// <summary>
    /// What a number that is typed is stored as: it counts the shown body, like the number that is shown for the hook. It is taken as it is, with what the hook counts, where the body that number
    /// counts is not known. One past the end of the body has no place.
    /// </summary>
    internal (NewHookPlace? Place, string? Reason) PlaceOfTyped(int number, IndexBase current)
    {
        if (number >= 0 && IsBeingRead && EarlierHooksChangeBody())
        {
            return (null, _reading);
        }

        // A number that counts the earlier hooks, which the body shown lacks, may be of any size.
        var preview = _previewed?.Preview;
        if (number < 0 || (current == IndexBase.Modified && (preview is null ? EarlierHooksChangeBody() : preview.IsIncomplete)))
        {
            return (new NewHookPlace(number, current), null);
        }

        var count = Il.Instructions.Length;

        return count > 0 && number >= count ? (null, string.Create(CultureInfo.InvariantCulture, $"The method has no instruction #{number}."))
            : preview is null ? (new NewHookPlace(number, current), null)
            : PlaceOf(number, current);
    }

    /// <summary>
    /// Whether an instruction of the shown body can be picked at all for a hook that counts <paramref name="current"/>.
    /// </summary>
    internal bool OffersPicks(IndexBase current) =>
        !IsBeingRead && !Il.Instructions.IsEmpty && (current == IndexBase.Original || _previewed?.Preview is { IsIncomplete: false } || !EarlierHooksChangeBody());

    /// <summary>
    /// Both numbers of the followed hook's place, <c>#28 with earlier hooks (#22 in the original)</c>, where earlier hooks change the body; null where there is one number, and where it is not known.
    /// </summary>
    internal string? NumbersOf(HookDefinition hook)
    {
        if (_previewed?.Preview is not { IsIncomplete: false } preview)
        {
            return WhereViewModel.BaseOf(hook) == IndexBase.Original && EarlierHooksChangeBody()
                ? string.Create(CultureInfo.InvariantCulture, $"#{WhereViewModel.IndexOf(hook)} in the original")
                : null;
        }

        if (!preview.ChangesBody || RowWithHooks(hook) is not { } row)
        {
            return null;
        }

        var place = preview.Rows[row].OriginalIndex is { } original ? string.Create(CultureInfo.InvariantCulture, $"#{original} in the original")
            : HookAround(preview, row) is { } around ? "inside the code of " + NameOf(around)
            : preview.Rows[row].Hook is { } next ? "before the code of " + NameOf(next)
            : "an instruction an earlier hook inserted";

        return string.Create(CultureInfo.InvariantCulture, $"#{row} with earlier hooks ({place})");
    }

    // Read off the hooks themselves: where their method is not there whole, nothing else says it.
    internal bool EarlierHooksChangeBody()
    {
        if ((Key ?? CurrentKey()) is not { } key)
        {
            return false;
        }

        var merged = Merged();
        if (_changesBody is not { } known || !ReferenceEquals(known.Of, merged) || known.Method != key)
        {
            _changesBody = known = (merged, key, EarlierHooks(merged, key).Any(static hook => hook is not ModifyHook { RemoveCount: 0, Instructions.IsDefaultOrEmpty: true }));
        }

        return known.Changes;
    }

    /// <summary>
    /// The method to show now; null when the followed hook is gone.
    /// </summary>
    private MethodKey? CurrentKey()
    {
        if (_id is not { } id)
        {
            return _fixed;
        }

        return HookEdits.Find(_session.Project, id) is { Hook: { } hook } ? MethodKey.Of(hook) : null;
    }

    private async Task RunCodeLoadAsync()
    {
        // Every load has a token of its own. Starting one cancels the one before it; a load whose token is cancelled publishes nothing.
        var cts = new CancellationTokenSource();
        var previous = _loadCts;
        _loadCts = cts;
        previous?.Cancel();
        var token = cts.Token;
        try
        {
            await LoadCodeAsync(token);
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

    private async Task LoadCodeAsync(CancellationToken token)
    {
        if (CurrentKey() is not { } key)
        {
            ShowHookGone();

            return;
        }

        var directory = _session.Project.TargetDirectory;
        var folder = _session.ResolveFolder(directory);
        _loaded = (directory, key);
        Key = key;
        DropWeave();
        DropPreview();
        Show(CodeViewState.Loading, null);
        if (MethodListingViewModel.FolderProblem(folder, "the code") is { } problem)
        {
            Show(CodeViewState.GameFolderNotSet, problem);

            return;
        }

        DecompileResult result;
        try
        {
            result = await _code.DecompileAsync(folder, key, token);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException or UnauthorizedAccessException)
        {
            // The service was disposed (the application is closing), or the folder could not be asked about.
            if (!token.IsCancellationRequested)
            {
                Show(CodeViewState.Failed, "The method could not be decompiled: " + ex.Message.ReplaceLineEndings(" "));
            }

            return;
        }

        if (token.IsCancellationRequested)
        {
            return;
        }

        switch (result.Outcome)
        {
            case DecompileOutcome.Ok:
                Show(CodeViewState.Ready, result.Method!.NoMapReason, result.Method);
                FollowPreview();
                FollowWeave();
                await PreviewWork;
                await WeaveWork;
                break;
            case DecompileOutcome.NoBody:
                Show(CodeViewState.NoBody, result.Message);
                break;
            case DecompileOutcome.MethodNotFound or DecompileOutcome.AssemblyNotFound:
                Show(CodeViewState.MethodNotFound, result.Message);
                break;
            default:
                Show(CodeViewState.Failed, result.Message);
                break;
        }
    }

    private void ShowHookGone()
    {
        _loaded = null;
        Key = null;
        DropWeave();
        DropPreview();
        Show(CodeViewState.Failed, "The hook is no longer in the project.");
    }

    /// <summary>
    /// Replaces what is shown; the selection goes with the old text. The state is set last, when everything that belongs to it is there.
    /// </summary>
    private void Show(CodeViewState state, string? message, DecompiledMethod? code = null)
    {
        _read = (state, message, code);
        Select(0, null);
        Present();
        State = state;
        UpdateOffers();
        UpdateSharedMessage();
        PlacementChanged?.Invoke(this, EventArgs.Empty);
    }

    // Puts the body that is chosen into both panes. A line that is selected stays selected where the code is replaced by another reading of the same version.
    private void Present(bool keepsLine = false)
    {
        var hooked = ShownVersion == CodeVersion.WithHooks ? _previewed : null;
        var code = hooked?.Code ?? _read.Code;
        var replaced = !ReferenceEquals(code, _decompiled);
        var line = replaced && keepsLine ? SelectedLine : 0;
        _presenting = true;
        try
        {
            if (replaced)
            {
                Select(0, null);
                _decompiled = code;

                // The lines of the old text go first; those of the new one follow when the hooks are placed.
                CodeLines = [];
                Text = code?.Text ?? string.Empty;
                LineCount = code?.LineCount ?? 0;
            }

            Il.Show(hooked is null ? null : _hooked, _previewed is null ? null : ShownIndexOf);
        }
        finally
        {
            _presenting = false;
        }

        Message = hooked is not null ? hooked.Code!.NoMapReason
            : ShownVersion == CodeVersion.WithHooks && _previewProblem is { } problem ? string.Join(' ', new[] { _read.Message, "The earlier hooks are not shown. " + problem }.OfType<string>())
            : _read.Message;
        Preview = IsReading ? null : _previewed?.Preview;
        if (line > 0)
        {
            SelectLine(line);
        }

        PlaceHooks();
        UpdateScope();
        UpdateOffers();
        UpdateSharedMessage();
    }

    // The position is the one the IL marks: none when the hook has no place in the instructions that are shown.
    private void UpdateScope() =>
        Scope.Update(Il.Symbols, _decompiled, Il.Instructions, Il.InjectionIndex, Il.State == MethodListingState.Loading ? _reading : Il.Message, AddedLocals());

    // Which earlier hook added a local of the shown body; null when the game's own body is shown, or the game's own locals are not known yet.
    private Func<int, string?>? AddedLocals()
    {
        if (ShownVersion != CodeVersion.WithHooks || _previewed?.Preview is not { } preview || Il.OriginalLocalCount is not { } original)
        {
            return null;
        }

        return number => number < original
            ? null
            : preview.Rows.FirstOrDefault(row => row.Hook is not null && ScopeViewModel.Uses(row.Instruction, number))?.Hook is { } hook ? NameOf(hook) : null;
    }

    private string NameOf(HookId hook) => HookEdits.Find(_session.Project, hook)?.Hook.Name ?? hook.Value;

    private string InsideOf(PreviewRow row) => row.Hook is { } hook ? "Inside the code of " + NameOf(hook) : "An earlier hook inserted this instruction.";

    // ------------------------------------------------------------------------------------------------------------------------ the earlier hooks

    // The hooks a patch run has applied to the method when the followed hook goes in; every one of them in the tab of a method.
    private List<HookDefinition> EarlierHooks(ResolvedProject resolved, MethodKey key) =>
        [.. MethodHooks.Applied(resolved, key).TakeWhile(hook => hook.Id != _id).Where(static hook => !hook.Flagged)];

    // A switched-off or flagged hook takes a merge of its own, which is made once for each state of the project.
    private ResolvedProject Merged()
    {
        var project = _session.Project;
        if (_merged is not { } merged || !ReferenceEquals(merged.Of, project))
        {
            _merged = merged = (project, MethodHooks.ResolvedWith(_session, _id));
        }

        return merged.Merged;
    }

    // Starts making the method with the earlier hooks, when there are any and they are not what it was last made from.
    private void FollowPreview()
    {
        if (_disposed || _previews is null || Key is not { } key || _loaded is not { } loaded || _read.State != CodeViewState.Ready)
        {
            return;
        }

        var resolved = Merged();
        if (EarlierHooks(resolved, key).Count == 0)
        {
            DropPreview();

            return;
        }

        var folder = _session.ResolveFolder(loaded.Folder);
        var inputs = PreviewInputs.Of(resolved, folder, key, _id);
        if (!inputs.Equals(_asked))
        {
            _asked = inputs;
            PreviewWork = PreviewAsync(_previews, folder, key);
        }
    }

    private async Task PreviewAsync(IMethodPreviewService previews, string folder, MethodKey key)
    {
        // What is on show stays until the new body is there.
        _previewCts?.Cancel();
        var cts = new CancellationTokenSource();
        _previewCts = cts;
        _previewProblem = null;
        try
        {
            Present(keepsLine: true);
            var own = FollowedHook();
            var inputs = _asked!;
            PreviewedMethod previewed;
            try
            {
                previewed = await previews.PreviewAsync(_session, folder, key, _id, cts.Token);
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // Nothing awaits this after an edit: whatever went wrong is the reason the game's own method stays.
            catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
            {
                previewed = new PreviewedMethod(null, null, ex.Message.ReplaceLineEndings(" "));
            }

            // Superseded, or dropped: nobody wants it.
            if (cts.IsCancellationRequested)
            {
                return;
            }

            _previewCts = null;
            Keep(previewed);

            // It weaves the followed hook too, so that is only done again when the hook was edited since.
            if (own is not null && _previewed is { Preview: { } woven })
            {
                _weaveCts?.Cancel();
                _weaveCts = null;
                _weaveAsked = (own, inputs);
                _woven = (own, woven);
            }

            FollowWeave();
            Present(keepsLine: true);
        }
        finally
        {
            if (ReferenceEquals(_previewCts, cts))
            {
                _previewCts = null;
            }

            cts.Dispose();
        }
    }

    private void Keep(PreviewedMethod previewed)
    {
        if (previewed is not { Preview: { } preview, Code: not null })
        {
            _previewed = null;
            _hooked = null;
            _previewProblem = previewed.Problem ?? "The method could not be previewed.";

            return;
        }

        _previewed = previewed;
        _previewProblem = null;
        _hooked = new MethodListingViewModel.ShownBody(
            [.. preview.Rows.Select((row, i) => new ListedInstructionRow(row.Instruction, previewed.ShortOperands.IsDefaultOrEmpty ? null : previewed.ShortOperands[i]))],
            [.. preview.Rows.Select(static row => row.Instruction)],
            previewed.Symbols);
    }

    private HookDefinition? FollowedHook() => _id is { } id && HookEdits.Find(_session.Project, id) is { Hook: { } hook } ? hook : null;

    // Weaves the followed hook when it is not what it was last woven for, so that what it inserts is what it inserts now.
    private void FollowWeave()
    {
        if (_disposed || _previews is null || IsReading || Key is not { } key || _loaded is not { } loaded || _read.State != CodeViewState.Ready || FollowedHook() is not { } own)
        {
            return;
        }

        var folder = _session.ResolveFolder(loaded.Folder);
        var inputs = PreviewInputs.Of(Merged(), folder, key, _id);
        if (_weaveAsked is { } asked && asked.Of == own && asked.Inputs.Equals(inputs))
        {
            return;
        }

        _weaveAsked = (own, inputs);
        WeaveWork = WeaveAsync(_previews, folder, key, own);
    }

    private async Task WeaveAsync(IMethodPreviewService previews, string folder, MethodKey key, HookDefinition own)
    {
        _weaveCts?.Cancel();
        var cts = new CancellationTokenSource();
        _weaveCts = cts;
        try
        {
            MethodPreview? woven;
            try
            {
                woven = (await previews.WeaveAsync(_session, folder, key, own.Id, cts.Token)).Preview;
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // Nothing awaits this after an edit: whatever went wrong, the IL is shown without what the hook inserts.
            catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
            {
                woven = null;
            }

            if (cts.IsCancellationRequested)
            {
                return;
            }

            _weaveCts = null;
            _woven = (own, woven);
            PlaceHooks();
        }
        finally
        {
            if (ReferenceEquals(_weaveCts, cts))
            {
                _weaveCts = null;
            }

            cts.Dispose();
        }
    }

    private void DropWeave()
    {
        _weaveCts?.Cancel();
        _weaveCts = null;
        _weaveAsked = null;
        _woven = null;
        _changeCts?.Cancel();
        _changeCts = null;
        _changeAsked = null;
        _changed = null;
    }

    private void DropPreview()
    {
        var shown = _previewed is not null || _previewCts is not null || _previewProblem is not null;
        _previewCts?.Cancel();
        _previewCts = null;
        _asked = null;
        _previewed = null;
        _hooked = null;
        _previewProblem = null;
        if (shown)
        {
            Present(keepsLine: true);
        }
    }

    partial void OnVersionChanged(CodeVersion value) => Present();

    // The body stays where Version is the usual one: only what is drawn into it changes.
    partial void OnStageChanged(CodeStage value) => Present(keepsLine: true);

    private void UpdateSharedMessage()
    {
        SharedMessage = (State, Il.State) switch
        {
            (CodeViewState.GameFolderNotSet, MethodListingState.GameFolderNotSet) =>
                MethodListingViewModel.FolderProblem(_session.ResolveFolder(_session.Project.TargetDirectory), "the code and the IL"),

            // The listing's reason names the method, the assembly and the folder.
            (CodeViewState.MethodNotFound, MethodListingState.MethodNotFound) => Il.Message,
            (CodeViewState.NoBody, MethodListingState.Ready) when Il.Rows.IsEmpty => Message,
            (CodeViewState.Failed, MethodListingState.Failed) when string.Equals(Message, Il.Message, StringComparison.Ordinal) => Message,
            _ => null,
        };
        UpdateStage();
    }

    // ------------------------------------------------------------------------------------------------------------------------ before and after

    // What is said and shown for the chosen stage, and the caption of the toolbar, which names it.
    private void UpdateStage()
    {
        if (_disposed)
        {
            return;
        }

        var stage = ShownStage;
        string? why = null;
        (PreviewedMethod With, HookDefinition Hook)? after = null;

        // Where both halves are empty for one reason it is said already.
        if (stage != CodeStage.Combined && SharedMessage is null)
        {
            why = stage == CodeStage.Before ? WhyNoEarlier("Before") : WhyNoEarlier("After") ?? WhyNoAfter(out after);
        }

        StageMessage = why;
        SkipNote = stage == CodeStage.After && FollowedHook() is { } own ? DescribeSkip(own) : null;
        ShowAfter(why is null ? after : null);
        StateText = Key is { } key && (_decompiled is not null || !Il.Instructions.IsEmpty) ? DescribeState(MethodHooks.On(_session, key)) : null;
        VersionNote = StateText ?? string.Empty;
    }

    private static string? DescribeSkip(HookDefinition hook) => hook switch
    {
        { Flagged: true, Disabled: true } => "Patching skips this hook: it is flagged and switched off.",
        { Flagged: true } => "Patching skips this hook: it is flagged.",
        { Disabled: true } => "Patching skips this hook: it is switched off.",
        _ => null,
    };

    // Why the method as the followed hook finds it cannot be shown; null when it can. Without earlier hooks that is the game's method, which needs nothing made.
    private string? WhyNoEarlier(string stage)
    {
        if (_read.State == CodeViewState.Loading || Key is not { } key || _loaded is not { } loaded)
        {
            return _reading;
        }

        var merged = Merged();
        if (EarlierHooks(merged, key).Count == 0)
        {
            return null;
        }

        if (_read.State != CodeViewState.Ready)
        {
            return NotShown(_read.Message ?? "the method could not be read.");
        }

        // Also while the body on show is of the hooks as they were: a new one is on its way.
        if (IsReading || (_previewed is null && _previewProblem is null) || !PreviewInputs.Of(merged, _session.ResolveFolder(loaded.Folder), key, _id).Equals(_asked))
        {
            return _reading;
        }

        return _previewed?.Preview is not { } preview ? NotShown(_previewProblem ?? "the method could not be previewed.")
            : preview.IsIncomplete ? NotShown(Missing(preview))
            : null;

        string NotShown(string why) => $"{stage} is not shown: {why.ReplaceLineEndings(" ")}";
    }

    // Why the method with the followed hook cannot be shown; null when it can, with what to show.
    private string? WhyNoAfter(out (PreviewedMethod With, HookDefinition Hook)? after)
    {
        after = null;
        if (_previews is null || Key is not { } key || _loaded is not { } loaded || FollowedHook() is not { } own)
        {
            return _reading;
        }

        if (_read.State != CodeViewState.Ready)
        {
            return NotShown(_read.Message ?? "the method could not be read.");
        }

        var folder = _session.ResolveFolder(loaded.Folder);
        if (Through(_previews, folder, key, own, PreviewInputs.Of(Merged(), folder, key, _id)) is not { } with)
        {
            return _reading;
        }

        if (with.Preview is not { } preview)
        {
            return NotShown(with.Problem ?? "the method could not be previewed.");
        }

        if (preview.Earlier.FirstOrDefault(each => each.Id == own.Id) is not { Outcome: HookOutcome.Applied } applied)
        {
            var reason = preview.Earlier.FirstOrDefault(each => each.Id == own.Id)?.Reason;

            return NotShown(reason is null ? "this hook does not apply." : $"this hook does not apply ({Inside(reason)}).");
        }

        if (preview.IsIncomplete)
        {
            return NotShown(Missing(preview));
        }

        if (with.Code is null)
        {
            return NotShown(with.Problem ?? "the method with this hook cannot be decompiled.");
        }

        // What it marks is told against the instructions of the game.
        if (Il.State == MethodListingState.Loading)
        {
            return _reading;
        }

        after = (with, own);

        return null;

        static string NotShown(string why) => "After is not shown: " + why.ReplaceLineEndings(" ");
    }

    // A reason of the engine as part of a sentence.
    private static string Inside(string reason) => reason.ReplaceLineEndings(" ").TrimEnd(' ', '.');

    // Which earlier hook a body without all of them lacks: the one that says it wants Oxide, or else the first that was not applied.
    private string Missing(MethodPreview preview)
    {
        var failed = preview.Earlier.Where(each => each.Id != _id && each.Outcome != HookOutcome.Applied).ToList();
        var one = failed.FirstOrDefault(static each => each.Reason?.Contains("Oxide", StringComparison.Ordinal) == true) ?? failed.FirstOrDefault();

        return one is null ? "an earlier hook is missing from the code."
            : $"the earlier hook {NameOf(one.Id)} cannot be applied{(one.Reason is { } reason ? $" ({Inside(reason)})" : string.Empty)}.";
    }

    private void ShowAfter((PreviewedMethod With, HookDefinition Hook)? shown)
    {
        if (ReferenceEquals(shown?.With, _afterOf))
        {
            return;
        }

        var old = After;
        _afterOf = shown?.With;
        After = shown is { } now && Key is { } key ? MakeAfter(key, now.With, now.Hook) : null;
        old?.Dispose();
    }

    private AfterHookViewModel MakeAfter(MethodKey key, PreviewedMethod with, HookDefinition hook)
    {
        var (preview, code, own) = (with.Preview!, with.Code!, hook.Id);
        ImmutableArray<ListedInstructionRow> rows =
        [
            .. preview.Rows.Select((row, i) =>
            {
                var listed = new ListedInstructionRow(row.Instruction, with.ShortOperands.IsDefaultOrEmpty ? null : with.ShortOperands[i]);
                if (row.Hook == own)
                {
                    (listed.Kind, listed.Hook) = (IlRowKind.OwnHook, own);
                }

                return listed;
            }),
        ];

        var il = new MethodListingViewModel(key, _session, _assemblies, _code);
        il.Show(new MethodListingViewModel.ShownBody(rows, [.. preview.Rows.Select(static row => row.Instruction)], with.Symbols), null);
        var lines = CodeLayout.Marked(code, preview, own, ChangedLines(key, hook, with));
        var marked = lines.Any(static line => line.Kind == CodeLineKind.OwnHook);
        var message = code.NoMapReason is { } unmapped ? unmapped
            : marked ? null
            : !preview.Rows.Any(row => row.Hook == own) ? "This hook adds no instructions, so nothing is marked."
            : "No line of the C# is certainly this hook's; the IL marks what it added.";

        return new AfterHookViewModel(code, lines, il, message);
    }

    // The lines of the method with an IL hook that Combined draws as what stands in the place of the statements the hook changes; none where that cannot be told.
    private ImmutableArray<int> ChangedLines(MethodKey key, HookDefinition own, PreviewedMethod with)
    {
        if (own is not ModifyHook hook || _decompiled is not { NoMapReason: null } before || Il.Instructions.IsEmpty
            || PlaceOwn(hook, before, MethodHooks.On(_session, key)).InstructionIndex is not { } at || at < 0 || at >= Il.Instructions.Length
            || !ChangesStatements(hook, before, at))
        {
            return [];
        }

        var rows = with.Preview!.Rows;
        var shown = EarlierHooks(Merged(), key).Count > 0 ? _previewed!.Preview!.Rows : default;
        if (!Corresponds(rows, hook.Id, hook.RemoveCount, at, shown))
        {
            return [];
        }

        var code = with.Code!;
        var change = StatementChange.Of(before, code, at, hook.RemoveCount, rows.Count(row => row.Hook == hook.Id)).Change;
        if (change is not { IsBlock: true })
        {
            return change?.AddedAt ?? [];
        }

        // A block can hold lines that only read differently beside the hook's own. Certain are those of a statement with an instruction the hook inserts, and what
        // the decompiler remarks only with the hook.
        var lines = code.Text.Split('\n');
        var inserted = code.Statements.Where(statement => rows.Skip(statement.InstructionStart).Take(statement.InstructionEnd - statement.InstructionStart).Any(row => row.Hook == hook.Id)).ToList();

        return
        [
            .. change.AddedAt.Where(number => StatementChange.IsRemark(lines[number - 1])
                || (lines[number - 1].Trim() is not ("{" or "}") && inserted.Exists(statement => statement.StartLine <= number && number <= statement.EndLine))),
        ];
    }

    // ------------------------------------------------------------------------------------------------------------------------ selection and hooks

    private void Select(int line, StatementSpan? statement, bool fromRow = false)
    {
        _rowStatement = fromRow ? statement : null;
        _rowIsSelected = fromRow;
        SelectedLine = line;
        HighlightedIlIndexes = statement is null ? null : (statement.InstructionStart, statement.InstructionEnd - 1);
        HighlightedLines = statement is null ? null : (statement.StartLine, statement.EndLine);
        UpdateOffers();
    }

    private bool HasSelection => _rowIsSelected || SelectedLine > 0;

    // What is offered at what is selected: at an instruction that was picked in the IL, else at the line.
    private PickOffer? SelectionOffer => _rowIsSelected ? RowOffer : LineOffer;

    // Everything an offer follows leads here: the selection, the bodies, the hooks before this one, and what "Where" says of the followed hook.
    internal void UpdateOffers()
    {
        if (_row is { } row && !IsListed(row))
        {
            _row = null;
            _rowIsSelected = false;
        }

        LineOffer = OfferForLine(SelectedLine);
        RowOffer = _row is { } listed ? OfferForRow(listed.Index) : null;
        ReplaceOffer = _row is { } replaced && Replacer is not null ? OfferToReplace(replaced.Index) : null;
        HookHereNote = SelectionOffer is { Reason: { } reason, IsQuiet: false } ? reason : null;
        OnPropertyChanged(nameof(HookButtonText));
        HookHereCommand.NotifyCanExecuteChanged();
        HookAtSelectionCommand.NotifyCanExecuteChanged();
    }

    // The body a number of the shown code counts. The hash tells two builds of the game apart.
    private object ShownBody => (ShownVersion, _previewed?.Preview, _decompiled, Il.Instructions, Il.BodyHash);

    // Whether an offer counts the body that is shown, and not one that was there before.
    internal bool IsOfShownBody(PickOffer offer) => !IsBeingRead && ShownBody.Equals(offer.Body);

    // An IL hook goes in front of any instruction, the others only in front of a statement. A new hook is an IL hook behind an IL hook (HookEdits.AddToMethod).
    private bool GoesAnywhere(MethodKey key) => (_id is null ? MethodHooks.LastApplied(_session.Resolved, key) : FollowedHook()) is ModifyHook;

    /// <summary>
    /// What a line of the code offers: the place in front of its statement, or after it for a hook that is on that side of its line (<see cref="WhereViewModel.Side"/>). Of the line that is
    /// selected by an instruction it is the statement of that instruction.
    /// </summary>
    /// <param name="sourceLine">The line, counted from 1 in <see cref="Text"/>.</param>
    /// <returns>The offer, or why there is none.</returns>
    public PickOffer OfferForLine(int sourceLine)
    {
        if (sourceLine < 1 || sourceLine > LineCount)
        {
            return Refuse("Select a line or an instruction first.", quiet: true);
        }

        if (WhyNothingIsOffered() is { } refusal)
        {
            return refusal;
        }

        if (_decompiled is not { } code || Il.Instructions.IsEmpty)
        {
            return Refuse(_instructionsMissing);
        }

        // A statement on a brace (the return at the end of a void method) takes no hook from either pane: the line lookup has none there.
        var found = code.StatementAtLine(sourceLine);
        var statement = _rowIsSelected && sourceLine == SelectedLine && (found ?? (object?)code.UnmappedAtLine(sourceLine)) is not null ? _rowStatement ?? found : found;
        if (statement is null)
        {
            return Refuse(WhyNoStatement(code, sourceLine));
        }

        var after = Mover?.Side == InsertSide.After;
        if ((after ? statement.AfterInstruction : statement.EntryInstruction) is not { } row)
        {
            return Refuse((after ? statement.NoAfterReason : statement.NoEntryReason) ?? _instructionsMissing);
        }

        return Offer(row, after ? statement.IlStart : null);
    }

    /// <summary>
    /// What an instruction of the listing offers: the place in front of it. Only an IL hook goes in front of one that starts no statement.
    /// </summary>
    /// <param name="row">The instruction: its <see cref="ListedInstructionRow.Index"/>.</param>
    /// <returns>The offer, or why there is none.</returns>
    public PickOffer OfferForRow(int row)
    {
        if (WhyNothingIsOffered() is { } refusal)
        {
            return refusal;
        }

        if (row < 0 || row >= Il.Instructions.Length)
        {
            return Refuse(string.Create(CultureInfo.InvariantCulture, $"The method has no instruction #{row}."));
        }

        return Key is { } key && !GoesAnywhere(key) && WhyNoStart(row) is { } reason ? Refuse(reason) : Offer(row, null);
    }

    partial void OnReplacerChanged(ModifyHookEditorViewModel? value) => UpdateOffers();

    /// <summary>
    /// What "Replace this instruction" offers at a row: the followed IL hook moves there, removes that instruction and inserts a copy of it (<see cref="InstructionCopy"/>),
    /// whose branch operand counts the method as the hook finds it.
    /// </summary>
    /// <param name="row">The instruction: its <see cref="ListedInstructionRow.Index"/>.</param>
    /// <returns>The offer, or why there is none.</returns>
    internal PickOffer OfferToReplace(int row)
    {
        if (WhyNothingIsOffered() is { } refusal)
        {
            return refusal;
        }

        if (FollowedHook() is not ModifyHook hook)
        {
            return Refuse(_reading);
        }

        if (row < 0 || row >= Il.Instructions.Length)
        {
            return Refuse(string.Create(CultureInfo.InvariantCulture, $"The method has no instruction #{row}."));
        }

        var (place, noPlace) = PlaceOfPick(row, WhereViewModel.BaseOf(hook));
        if (place is null)
        {
            return Refuse(noPlace!);
        }

        var (copy, noCopy) = CopyOf(row);
        if (copy is null)
        {
            return Refuse(noCopy!);
        }

        if (hook is { RemoveCount: 1, Instructions: [var only] } && ShownIndexOf(hook).Index == row && InstructionCopy.AreSame(only, copy))
        {
            return Refuse("The hook replaces this instruction with a copy of it already.", quiet: true);
        }

        return new PickOffer(true, "Removes this instruction and puts a copy of it in the hook, to edit", null, row) { Body = ShownBody, Place = place, Copy = copy };
    }

    /// <summary>
    /// The copy of the instruction a hook is at, when the hook is at one that can be replaced; null otherwise.
    /// </summary>
    internal InstructionData? CopyAt(HookDefinition hook) =>
        !IsBeingRead && ShownIndexOf(hook).Index is { } row && row >= 0 && row < Il.Instructions.Length ? CopyOf(row).Copy : null;

    // The copy of a shown instruction, taken from the method with the earlier hooks, which is the one the hook finds and whose rows its branch operands count.
    private (InstructionData? Copy, string? Reason) CopyOf(int row)
    {
        var preview = _previewed?.Preview;
        var body = Il.Instructions;
        var at = row;
        if (preview is not null)
        {
            if (ShownVersion == CodeVersion.Original)
            {
                var (there, gone) = HookPositions.RowOf(preview, row, IndexBase.Original);
                if (there is not { } found)
                {
                    return (null, gone);
                }

                at = found;
            }

            body = _hooked!.Instructions;
        }

        if (!InstructionCopy.TryCreate(body[at], out var copy, out var reason))
        {
            return (null, reason);
        }

        if (InstructionCopy.WhyNotReplaceable(body, at) is { } why)
        {
            return (null, why);
        }

        // Without one of the earlier hooks, or all of them, the rows are not numbered as the hook will find them.
        return copy.OpType == OpType.Instruction && (preview is null ? EarlierHooksChangeBody() : preview.IsIncomplete)
            ? (null, "The earlier hooks cannot be applied, so where this instruction jumps to cannot be counted after them.")
            : (copy, null);
    }

    private static PickOffer Refuse(string reason, bool quiet = false) => new(false, string.Empty, reason, null) { IsQuiet = quiet };

    // Whether the view on show has the button that moves the hook: After has none, nor has a Before that is not shown.
    internal bool HasPickButton => ShownStage == CodeStage.Combined || (ShownStage == CodeStage.Before && StageMessage is null);

    private PickOffer? WhyNothingIsOffered() =>
        ShownStage == CodeStage.After ? Refuse("After only shows the result.", quiet: true)
        : ShownStage == CodeStage.Before && WhyNoEarlier("Before") is { } notShown ? Refuse(notShown, quiet: true)
        : IsReading || State == CodeViewState.Loading ? Refuse(_reading)
        : Il.State == MethodListingState.Loading ? Refuse(State == CodeViewState.Ready ? _instructionsMissing : _reading)
        : _id is not null && Mover is not { CanMove: true } ? Refuse("This hook cannot be changed.", quiet: true)
        : null;

    private PickOffer Offer(int row, int? after)
    {
        if (Key is not { } key)
        {
            return Refuse(_reading);
        }

        var followed = FollowedHook();
        var preview = ShownVersion == CodeVersion.WithHooks ? _previewed?.Preview : null;
        if (preview is not null && !GoesAnywhere(key) && HookAround(preview, row) is { } around)
        {
            return Refuse("Inside the code of " + NameOf(around));
        }

        if (followed is not null && ShownIndexOf(followed).Index == row)
        {
            return Refuse("The hook is here already.", quiet: true);
        }

        if (PlaceOfPick(row, followed is null ? null : WhereViewModel.BaseOf(followed)).Reason is { } reason)
        {
            return Refuse(reason);
        }

        var before = preview is not null && row < preview.Rows.Length && preview.Rows[row].Hook is { } next && HookAround(preview, row) is null ? NameOf(next) : null;
        var text = _id is null
            ? before is null ? "Add a hook here" : "Add a hook before " + before
            : before is not null ? "Move this hook to before " + before
            : after is not null ? "Move this hook to after this line"
            : "Move this hook here";

        return new PickOffer(true, text, null, row) { Body = ShownBody, After = after };
    }

    // Why an instruction does not start a statement a hook can go in front of; null when it does.
    private string? WhyNoStart(int row)
    {
        if (WhyInside(row) is { } inside)
        {
            return inside;
        }

        if (_decompiled is not { } code)
        {
            return "The C# of the method is not there, so it is not known where its statements start.";
        }

        // The code of an earlier hook that was put in front of a statement of the game starts at a place, though the decompiler may count it to another statement, or to none.
        var mapping = code.MapInstruction(row);
        var behind = GameRowBehind(row);
        if (behind is { } game && code.MapInstruction(game).IsEntry)
        {
            return null;
        }

        if (mapping.Statement is not { } statement)
        {
            return behind is { } next && code.MapInstruction(next).Statement is not null ? WhyNoStart(next) : mapping.Reason ?? "No statement starts at this instruction.";
        }

        if (code.StatementAtLine(statement.StartLine) is null && code.UnmappedAtLine(statement.StartLine) is null)
        {
            return WhyNoStatement(code, statement.StartLine);
        }

        return mapping.IsEntry ? null
            : statement.EntryInstruction is not { } entry ? statement.NoEntryReason
            : row > entry ? string.Create(CultureInfo.InvariantCulture, $"Halfway through line {statement.StartLine}")
            : string.Create(CultureInfo.InvariantCulture, $"In front of the start of line {statement.StartLine}");
    }

    // Of the first row of the code of an earlier hook: the instruction of the game that comes after the inserted ones; null for any other row.
    private int? GameRowBehind(int row)
    {
        if (ShownVersion != CodeVersion.WithHooks || _previewed?.Preview is not { } preview || preview.Rows[row].Hook is null || HookAround(preview, row) is not null)
        {
            return null;
        }

        for (var next = row; next < preview.Rows.Length; next++)
        {
            if (preview.Rows[next].Hook is null)
            {
                return next;
            }
        }

        return null;
    }

    /// <summary>
    /// Why a hook that goes in front of statements cannot go in front of an instruction of the shown body because it is inside the code of an earlier hook; null when it is not.
    /// </summary>
    internal string? WhyInside(int row) =>
        ShownVersion == CodeVersion.WithHooks && _previewed?.Preview is { } preview && HookAround(preview, row) is { } around ? "Inside the code of " + NameOf(around) : null;

    // The earlier hook that has instructions both before a place and after it, in one run of inserted ones. The first instruction of a hook's code is not inside it, but can be inside that of an
    // earlier one.
    private static HookId? HookAround(MethodPreview preview, int row)
    {
        var rows = preview.Rows;
        if (row <= 0 || row >= rows.Length || rows[row].Hook is null)
        {
            return null;
        }

        var before = new HashSet<HookId>();
        for (var i = row - 1; i >= 0 && rows[i].Hook is { } hook; i--)
        {
            _ = before.Add(hook);
        }

        for (var i = row; i < rows.Length && rows[i].Hook is { } hook; i++)
        {
            if (before.Contains(hook))
            {
                return hook;
            }
        }

        return null;
    }

    private static string WhyNoStatement(DecompiledMethod code, int line)
    {
        if (code.UnmappedAtLine(line)?.Reason is { } reason)
        {
            return reason;
        }

        var lines = code.Text.Split('\n');

        return lines[line - 1].Trim() is "{" or "}" ? _brace
            : line <= Array.FindIndex(lines, static text => text.Trim() == "{") ? _header
            : "There is no statement on this line.";
    }

    /// <summary>
    /// Puts the hooks of the project on the method onto lines; nothing is placed until both the code and the IL are there.
    /// </summary>
    private void PlaceHooks()
    {
        int? line = null;
        string? note = null;
        ImmutableArray<HookMarker> markers = [];
        var unplaced = new List<string>();
        var il = Il.Instructions;
        var hooks = Key is { } key ? MethodHooks.On(_session, key) : [];
        HookCount = hooks.Count;
        var placed = false;
        int? ownRow = null;
        var followed = Key is null ? null : FollowedHook();
        if (_decompiled is { } code && !il.IsEmpty && Key is not null)
        {
            var hooked = ShownVersion == CodeVersion.WithHooks ? _previewed?.Preview : null;
            if (followed is not null)
            {
                var placement = PlaceOwn(followed, code, hooks);
                (line, note, ownRow) = (placement.Line, placement.Reason, placement.InstructionIndex);
                placed = true;
            }

            var others = hooks.Where(hook => hook.Id != _id)
                .Select(hook => (Hook: hook, Placement: hooked is null ? HookCodeMapper.Place(hook, code, il, hooks) : PlaceAmong(hook, hooked, code, hooks)))
                .ToList();

            // By line, and on one line as they are applied.
            markers =
            [
                .. others.OrderBy(static other => other.Hook.Order)
                    .Where(static other => other.Placement.Line is not null)
                    .Select(static other => new HookMarker(other.Hook.Id, other.Hook.HookName, other.Placement.Line!.Value, other.Placement)
                    {
                        IsFlagged = other.Hook.Flagged,
                        IsDisabled = other.Hook.Disabled,
                    })
                    .OrderBy(static marker => marker.Line),
            ];
            unplaced.AddRange(others.Where(static other => other.Placement.Line is null).Select(static other => $"{other.Hook.Name} is not marked: {other.Placement.Reason}"));
        }

        var (isDrawn, afterShows) = LayOut(followed, ownRow);
        _drawnWithoutLine = isDrawn ? note : null;
        if (isDrawn)
        {
            note = null;
        }
        else if (afterShows && note is not null && ChangeNote?.EndsWith(_afterShows, StringComparison.Ordinal) != true)
        {
            note += _afterShows;
        }

        InjectionLine = line;
        InjectionNote = note;
        IsPlaced = placed;
        if (!Markers.SequenceEqual(markers))
        {
            Markers = markers;
        }

        MarkersNote = unplaced.Count == 0 ? null : string.Join('\n', unplaced);
        CanChooseVersion = _previews is not null && _read.State == CodeViewState.Ready && Key is { } shown && EarlierHooks(Merged(), shown).Count > 0;
        UpdateStage();
        PlacementChanged?.Invoke(this, EventArgs.Empty);
        UpdateOffers();
    }

    // Puts the hooks into the C# lines and into the IL rows. Of a followed hook whose instruction has no statement it says whether it is drawn all the same, and
    // where it is not, whether After shows what it does.
    private (bool IsDrawn, bool AfterShows) LayOut(HookDefinition? own, int? ownRow)
    {
        var hooked = ShownVersion == CodeVersion.WithHooks ? _previewed?.Preview : null;
        HookDefinition[] hooks = Key is { } key ? [.. MethodHooks.Listed(_session, key)] : [];

        // Before the hook, and behind the view of after it, nothing is drawn.
        if (ShownStage != CodeStage.Combined)
        {
            ChangeNote = null;
            DrawnLine = null;
            var plain = _decompiled is { } shownCode ? CodeLayout.Of(shownCode, null, null, null, []) : [];
            if (!CodeLines.SequenceEqual(plain))
            {
                CodeLines = plain;
            }

            if (!Il.Rows.IsEmpty)
            {
                Il.Arrange(IlLayout.Of(null, null, null, hooks, Il.Rows));
            }

            return default;
        }

        // The game's own method has no hooks in it: only the followed one is drawn into it.
        HookDefinition[] drawn = ShownVersion == CodeVersion.WithHooks ? hooks : own is null ? [] : [own];
        var (change, note) = Change(own, ownRow);
        var (hasNoStatement, added, afterShows) = WithoutStatement(own, ownRow, change);
        var lines = _decompiled is { } code ? CodeLayout.Of(code, hooked, own, ownRow, drawn, Il.Symbols, change, added) : [];
        ChangeNote = added.IsEmpty ? note : null;
        DrawnLine = added.IsEmpty ? null : Math.Min(added[0].Before, LineCount);
        if (!CodeLines.SequenceEqual(lines))
        {
            CodeLines = lines;
        }

        var outcome = (hasNoStatement && (change is not null || !added.IsEmpty), afterShows);
        if (Il.Rows.IsEmpty)
        {
            return outcome;
        }

        var preview = hooked;
        if (own is not null && ShownVersion == CodeVersion.WithHooks)
        {
            var woven = _woven is { } result && result.Of == own ? result.Preview : null;
            if (woven is null)
            {
                // The rows stay as they are until what the hook inserts now is there.
                if ((IsReading || _weaveCts is not null) && Il.IsArranged)
                {
                    // Except those of a hook that was deleted since, which have nothing to name them.
                    if (Il.Lines.Any(row => IsGone(row, hooks)))
                    {
                        Il.Arrange([.. Il.Lines.Where(row => !IsGone(row, hooks))]);
                    }

                    return outcome;
                }

                preview = hooked is null ? null : hooked with { Own = null };
            }
            else if (hooked is not null)
            {
                preview = hooked with { Own = woven.Own };
            }
            else if (_previewed is null && _previewProblem is null && !IsReading && Key is { } shown && EarlierHooks(Merged(), shown).Count == 0)
            {
                preview = woven;
            }
        }

        Il.Arrange(IlLayout.Of(preview, own, ownRow, hooks, Il.Rows));

        return outcome;
    }

    // Of a followed hook whose instruction the shown code has no statement for: whether it is such a one, the lines it adds as the method with it has them (none where
    // that is being made, or the two differ by more than added lines), and whether After shows a result that reads differently.
    private (bool HasNoStatement, ImmutableArray<AddedLines> Added, bool AfterShows) WithoutStatement(HookDefinition? own, int? row, ChangedStatements? change)
    {
        if (own is null || _decompiled is not { NoMapReason: null } code || row is not { } at || at < 0 || at >= Il.Instructions.Length
            || code.MapInstruction(at).Statement is { } statement && statement.StartLine >= 1 && statement.StartLine <= code.LineCount)
        {
            return (false, [], false);
        }

        // What it changes is drawn already.
        (bool, ImmutableArray<AddedLines>, bool) none = (true, [], false);
        if (change is not null || _previews is null || _read.State != CodeViewState.Ready || IsReading || Key is not { } key || _loaded is not { } loaded)
        {
            return none;
        }

        var merged = Merged();
        var folder = _session.ResolveFolder(loaded.Folder);
        var inputs = PreviewInputs.Of(merged, folder, key, _id);
        var earlier = EarlierHooks(merged, key).Count > 0;

        // The code with the earlier hooks may be of them as they were: a new one is on its way.
        if ((earlier && (!inputs.Equals(_asked) || _previewed?.Preview is not { IsIncomplete: false }))
            || (_woven is { } woven && woven.Of == own && woven.Preview?.Own is { Outcome: not HookOutcome.Applied }))
        {
            return none;
        }

        if (Through(_previews, folder, key, own, inputs) is not { Preview: { IsIncomplete: false } with, Code: { } after }
            || with.Earlier.FirstOrDefault(each => each.Id == own.Id) is not { Outcome: HookOutcome.Applied })
        {
            return none;
        }

        // The code the hook goes into, which is not the one shown where the earlier hooks are left out of that.
        var under = earlier ? _previewed!.Code! : _read.Code!;
        if (own is CSharpHook { Mode: CSharpHookMode.ReplaceBody })
        {
            return (true, [], !string.Equals(under.Text, after.Text, StringComparison.Ordinal));
        }

        var removed = own switch
        {
            ModifyHook modify => modify.RemoveCount,
            CSharpHook { Mode: CSharpHookMode.Replace } csharp => csharp.ReplaceCount,
            _ => 0,
        };
        var inserted = with.Rows.Count(each => each.Hook == own.Id);
        var index = inserted > 0 ? with.Rows.TakeWhile(each => each.Hook != own.Id).Count() : at;
        var afterShows = StatementChange.Differs(under, after, index, removed, inserted);
        if (!ReferenceEquals(under, code) || !Corresponds(with.Rows, own.Id, removed, at, earlier ? _previewed!.Preview!.Rows : default))
        {
            return (true, [], afterShows);
        }

        var added = StatementChange.Added(
            code, after, at, removed, inserted,
            CodeLayout.Owners(code, earlier ? _previewed!.Preview : null, code.Text.Split('\n')),
            CodeLayout.Owners(after, with, after.Text.Split('\n')));

        return (true, added, afterShows);
    }

    // What the followed IL hook changes of the shown code, or why that cannot be told. Only a hook that removes something, or inserts inside a statement, changes one.
    private (ChangedStatements? Change, string? Note) Change(HookDefinition? own, int? row)
    {
        if (_previews is null || own is not ModifyHook hook || _decompiled is not { } code || _read.State != CodeViewState.Ready || row is not { } at || at < 0
            || at >= Il.Instructions.Length || Key is not { } key || _loaded is not { } loaded || !ChangesStatements(hook, code, at))
        {
            return (null, null);
        }

        var merged = Merged();
        var earlier = EarlierHooks(merged, key).Count > 0;
        if (earlier && ShownVersion == CodeVersion.Original)
        {
            return (null, NotShownHere("they are only shown with the earlier hooks."));
        }

        if (IsReading)
        {
            return (null, null);
        }

        var folder = _session.ResolveFolder(loaded.Folder);
        var inputs = PreviewInputs.Of(merged, folder, key, _id);
        if (earlier)
        {
            // The shown code may be of the hooks as they were: a new one is on its way.
            if (!inputs.Equals(_asked))
            {
                return (null, null);
            }

            if (_previewed?.Preview is not { IsIncomplete: false })
            {
                return (null, NotShown(_previewed is null ? "the earlier hooks cannot be applied." : "an earlier hook is missing from the code."));
            }
        }

        // Before anything that promises After: a hook that does not apply has none.
        const string doesNotApply = "the hook does not apply.";
        if (_woven is { } woven && woven.Of == own && woven.Preview?.Own is { Outcome: not HookOutcome.Applied })
        {
            return (null, NotShown(doesNotApply));
        }

        if (code.NoMapReason is not null)
        {
            return (null, NotShownHere("this method's code cannot be matched to its instructions."));
        }

        if (Through(_previews, folder, key, own, inputs) is not { } through)
        {
            return (null, null);
        }

        if (through is not { Preview: { } with, Code: { } after })
        {
            return (null, NotShown("the method with this hook cannot be decompiled."));
        }

        if (with.Earlier.FirstOrDefault(each => each.Id == hook.Id) is not { Outcome: HookOutcome.Applied })
        {
            return (null, NotShown(doesNotApply));
        }

        if (!Corresponds(with.Rows, hook.Id, hook.RemoveCount, at, earlier ? _previewed!.Preview!.Rows : default))
        {
            return (null, NotShownHere(StatementChange.NotMatched));
        }

        var (change, reason) = StatementChange.Of(code, after, at, hook.RemoveCount, with.Rows.Count(each => each.Hook == hook.Id));

        return (change, reason is null ? null : NotShownHere(reason));

        static string NotShown(string why) => "Before and after are not shown: " + why;

        // Where only the drawing is wanting, the view of after the hook still has the result.
        static string NotShownHere(string why) => NotShown(why) + _afterShows;
    }

    // The method with the followed hook in it, as the hook is now; null while it is being made, and it is asked for.
    private PreviewedMethod? Through(IMethodPreviewService previews, string folder, MethodKey key, HookDefinition own, PreviewInputs inputs)
    {
        if (_changeAsked is not { } asked || asked.Of != own || !asked.Inputs.Equals(inputs))
        {
            _changeAsked = (own, inputs);
            ChangeWork = PreviewChangeAsync(previews, folder, key, own, inputs);
        }

        return _changed is { } changed && changed.Of == own && changed.Inputs.Equals(inputs) ? changed.With : null;
    }

    private static bool ChangesStatements(ModifyHook hook, DecompiledMethod code, int at)
    {
        if (hook.RemoveCount > 0)
        {
            return true;
        }

        // In front of a statement the hook only adds: there is none to show before and after.
        return !hook.Instructions.IsDefaultOrEmpty
            && code.MapInstruction(at) is { IsEntry: false, Statement: { } statement }
            && at > statement.InstructionStart;
    }

    // Whether the body with the hook is the shown one with the hook's instructions in the place of the removed ones, and nothing else: an instruction that stays is
    // the same instruction of the game, or of the same earlier hook.
    private bool Corresponds(ImmutableArray<PreviewRow> with, HookId id, int removed, int at, ImmutableArray<PreviewRow> shown)
    {
        var count = shown.IsDefault ? Il.Instructions.Length : shown.Length;
        var inserted = with.Count(row => row.Hook == id);
        if (with.Length != count - removed + inserted)
        {
            return false;
        }

        for (var i = 0; i < with.Length; i++)
        {
            if (i >= at && i < at + inserted)
            {
                if (with[i].Hook != id)
                {
                    return false;
                }

                continue;
            }

            var there = i < at ? i : i - inserted + removed;
            if (there < 0 || there >= count || with[i].OriginalIndex != (shown.IsDefault ? there : shown[there].OriginalIndex) || with[i].Hook != (shown.IsDefault ? null : shown[there].Hook))
            {
                return false;
            }
        }

        return true;
    }

    private async Task PreviewChangeAsync(IMethodPreviewService previews, string folder, MethodKey key, HookDefinition own, PreviewInputs inputs)
    {
        _changeCts?.Cancel();
        var cts = new CancellationTokenSource();
        _changeCts = cts;
        try
        {
            PreviewedMethod with;
            var waited = false;
            try
            {
                var work = previews.PreviewThroughAsync(_session, folder, key, own.Id, cts.Token);
                waited = !work.IsCompleted;
                with = await work;
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // Nothing awaits this after an edit: whatever went wrong, the hook is drawn without what it changes.
            catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
            {
                with = new PreviewedMethod(null, null, ex.Message.ReplaceLineEndings(" "));
            }

            if (cts.IsCancellationRequested)
            {
                return;
            }

            _changeCts = null;
            _changed = (own, inputs, with);

            // An answer that was there at once is read by the caller, which is laying the lines out.
            if (waited)
            {
                PlaceHooks();
            }
        }
        finally
        {
            if (ReferenceEquals(_changeCts, cts))
            {
                _changeCts = null;
            }

            cts.Dispose();
        }
    }

    private static bool IsGone(ListedInstructionRow row, HookDefinition[] hooks) => row.Hook is { } id && !hooks.Any(hook => hook.Id == id);

    // The followed hook is at the instruction of the shown body its index means.
    private HookPlacement PlaceOwn(HookDefinition own, DecompiledMethod code, List<HookDefinition> hooks)
    {
        if (_previewed is null)
        {
            return HookCodeMapper.Place(own, code, Il.Instructions, hooks);
        }

        var (index, reason) = ShownIndexOf(own);

        return index is { } at ? HookCodeMapper.PlaceAt(at, code, Il.Instructions) : NotPlaced(reason);
    }

    // Another hook in the method with the earlier hooks: an applied one is where its code is. The index of one that is not applied counts a body of its own, which is this
    // one only as far as it counts the game's instructions.
    private HookPlacement PlaceAmong(HookDefinition hook, MethodPreview preview, DecompiledMethod code, List<HookDefinition> hooks)
    {
        for (var row = 0; row < preview.Rows.Length; row++)
        {
            if (preview.Rows[row].Hook == hook.Id)
            {
                return HookCodeMapper.PlaceAt(row, code, Il.Instructions);
            }
        }

        if (WhereViewModel.BaseOf(hook) == IndexBase.Modified && HookCodeMapper.WhyIndexHasNoPlace(hook, hooks) is { } why)
        {
            return NotPlaced(why);
        }

        var index = WhereViewModel.IndexOf(hook);

        // One that is applied and inserts nothing only took instructions away: it is marked on what follows them.
        if (preview.Earlier.Any(each => each.Id == hook.Id && each.Outcome == HookOutcome.Applied))
        {
            for (var row = 0; row < preview.Rows.Length; row++)
            {
                if (preview.Rows[row].OriginalIndex >= index)
                {
                    return HookCodeMapper.PlaceAt(row, code, Il.Instructions);
                }
            }
        }

        var (found, reason) = HookPositions.RowOf(preview, index, IndexBase.Original);

        return found is { } at ? HookCodeMapper.PlaceAt(at, code, Il.Instructions) : NotPlaced(reason);
    }

    private static HookPlacement NotPlaced(string? reason) => new(PlacementState.NotMappable, null, null, null, null, reason);

    // A disabled or flagged hook is left out by a patch run, so it is not an earlier hook.
    private string DescribeState(List<HookDefinition> hooks)
    {
        if (_previews is null || Key is not { } key)
        {
            if (_id is null)
            {
                return hooks.Count == 0 ? "No hooks applied" : "The untouched game method";
            }

            return hooks.TakeWhile(hook => hook.Id != _id).Any(static hook => !hook.Disabled && !hook.Flagged)
                ? "The untouched game method"
                : "No earlier hooks on this method";
        }

        var stage = ShownStage;
        if (stage != CodeStage.Combined && StageMessage is not null)
        {
            return stage == CodeStage.Before ? "Before this hook" : "After this hook";
        }

        var before = MethodHooks.Listed(_session, key).TakeWhile(hook => hook.Id != _id).ToList();
        var disabled = before.Count(static hook => hook.Disabled);
        // A flagged hook at a certain place is drawn into the C#, under a header that says so; the IL never has it.
        var drawn = CodeLines.Where(static line => line is { Kind: CodeLineKind.HookHeader, IsFlagged: true, IsOwn: false }).Select(static line => line.Hook).ToHashSet();
        var inCode = before.Count(hook => !hook.Disabled && hook.Flagged && drawn.Contains(hook.Id));
        var flagged = before.Count(static hook => !hook.Disabled && hook.Flagged) - inCode;
        var earlier = EarlierHooks(Merged(), key);
        var failed = _previewed?.Preview is { } preview
            ? preview.Earlier.Count(hook => hook.Outcome != HookOutcome.Applied && earlier.Any(each => each.Id == hook.Id))
            : 0;
        var applied = earlier.Count - failed;

        string shown;
        if (stage == CodeStage.Before)
        {
            shown = "Before this hook: " + (applied == 0 ? "the game's code" : string.Create(CultureInfo.InvariantCulture, $"{applied} earlier {(applied == 1 ? "hook" : "hooks")} applied"));
        }
        else if (stage == CodeStage.After)
        {
            shown = "After this hook" + (applied == 0 ? string.Empty : string.Create(CultureInfo.InvariantCulture, $", with {applied} earlier {(applied == 1 ? "hook" : "hooks")}"))
                + " · later hooks not included";
        }
        else if (earlier.Count == 0 || (_id is null && applied == 0))
        {
            shown = _id is null ? "No hooks applied" : "No earlier hooks on this method";
        }
        else if (Version == CodeVersion.Original || _previewed is null)
        {
            shown = "The untouched game method";
        }
        else
        {
            shown = _id is not null ? "As it is when this hook goes in"
                : applied == 1 ? "1 hook applied"
                : string.Create(CultureInfo.InvariantCulture, $"{applied} hooks applied");
        }

        var onlyInCode = inCode == 0 ? string.Empty : string.Create(CultureInfo.InvariantCulture, $" · {inCode} flagged, in the C# only");

        return shown + Left(disabled, "disabled") + Left(flagged, "flagged") + onlyInCode + Left(failed, "could not be applied");

        static string Left(int count, string why) => count == 0 ? string.Empty : string.Create(CultureInfo.InvariantCulture, $" · {count} {why}, not shown");
    }

    // ------------------------------------------------------------------------------------------------------------------------ following

    private void OnIlChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_presenting)
        {
            return;
        }

        if (e.PropertyName == nameof(MethodListingViewModel.Rows))
        {
            PlaceHooks();
            UpdateOffers();
        }

        if (e.PropertyName is nameof(MethodListingViewModel.Rows) or nameof(MethodListingViewModel.State) or nameof(MethodListingViewModel.Message))
        {
            UpdateSharedMessage();
        }

        if (e.PropertyName is nameof(MethodListingViewModel.Rows) or nameof(MethodListingViewModel.State) or nameof(MethodListingViewModel.Message) or nameof(MethodListingViewModel.InjectionIndex))
        {
            UpdateScope();
            PlacementChanged?.Invoke(this, EventArgs.Empty);
            UpdateOffers();
        }
    }

    private void OnSessionChanged(object? sender, SessionChange change)
    {
        if (_disposed || !_started)
        {
            return;
        }

        if (CurrentKey() is not { } key)
        {
            if (_loaded is not null)
            {
                _loadCts?.Cancel();
                ShowHookGone();
            }
        }
        else if (_loaded != (_session.Project.TargetDirectory, key))
        {
            // Another game folder or another method. The IL viewer noticed it by itself.
            _loadCode.Execute(null);
        }
        else
        {
            FollowPreview();
            FollowWeave();
            PlaceHooks();
        }
    }

    private void OnGameFilesInvalidated(object? sender, string gameFolder)
    {
        if (_disposed || !_started || _loaded is not { } loaded)
        {
            return;
        }

        var folder = _session.ResolveFolder(loaded.Folder);
        if (folder.Length == 0 || !GameFolderLock.IsSameFolder(folder, gameFolder))
        {
            return;
        }

        Il.LoadCommand.Execute(null);
        _loadCode.Execute(null);
    }
}
