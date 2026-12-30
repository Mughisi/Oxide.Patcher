using System.Collections;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.ViewModels.Hooks;

/// <summary>
/// The editor of one hook: the fields every kind has, their validation and commit, and the conversion between kinds. The kinds add their own fields.
/// <para>
/// The properties hold what was typed. <see cref="Commit"/> applies the pending fields as one edit, and nothing is applied while one of them is invalid.
/// </para>
/// <para>
/// It reloads when the project changes its hook, discarding what was pending. When the hook is gone, has another kind or comes from another layer file, the editor is
/// <see cref="IsDetached"/> and does nothing more.
/// </para>
/// </summary>
/// <remarks>
/// Not thread-safe: use it from the UI thread. Call <see cref="Dispose()"/> when the editor is not shown any more.
/// </remarks>
public abstract partial class HookEditorViewModel : ObservableObject, INotifyDataErrorInfo, IDisposable
{
    // The reason of a flag the user sets: the words the old patcher stores for it.
    private const string _flaggedByUser = "Manually flagged.";

    private const string _noNumber = "Enter a whole number";
    private const string _retype = "The code changed since this number was typed; type it again";

    private readonly ProjectSession _session;
    private readonly Func<string, Func<Project, Project>, bool> _applyEdit;
    private readonly IDialogService _dialogs;

    // The text of the number boxes that hold no number, by the name of the text property.
    private readonly Dictionary<string, string> _notNumbers = new(StringComparer.Ordinal);

    private EventHandler<DataErrorsChangedEventArgs>? _errorsChanged;
    private HookDefinition _hook;

    // The layer file this editor's hook comes from (ProjectSession.LayerKeys): it stays with the file when the list changes its position.
    private object _file;
    private bool _started;
    private bool _loading;
    private bool _committing;
    private bool _converting;
    private bool _disposed;

    private string _hookName = string.Empty;
    private string? _description;
    private string? _category;

    // The first hook of the clone chain of this hook, whose category is then this one's; null for a hook that sets its own.
    private HookDefinition? _firstHook;
    private bool _disabled;
    private int _injectionIndex;
    private IndexBase _indexBase;

    // The number that is typed and not applied: it counts the body shown, not what the hook counts, and has no place where _typedProblem says why.
    private int? _typed;
    private string? _typedProblem;

    // The instructions that were on show when the number was typed, which it counts; empty when none were. Once others are shown the number is lost: only typing again gives it a meaning.
    private ImmutableArray<ListedInstruction> _typedIn = [];
    private bool _isTypedStale;

    // The text of the index box as the view was told it last.
    private string? _toldIndexText;

    private LayerChoice? _overrideTarget;

    /// <summary>
    /// Creates the editor of the hook <paramref name="id"/>. A derived class calls <see cref="Start"/> as the last thing its constructor does.
    /// </summary>
    /// <param name="id">The hook to edit.</param>
    /// <param name="session">The open project the hook is in; the editor follows its changes.</param>
    /// <param name="applyEdit">Applies an edit to the project and returns whether it changed anything: the shell's <see cref="EditorViewModel.ApplyEdit"/>.</param>
    /// <param name="dialogs">Asks the questions of the conversion.</param>
    /// <param name="expected">The kind of hook this editor is for.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The project has no hook <paramref name="id"/>, or it is not a hook of the <paramref name="expected"/> kind.</exception>
    protected HookEditorViewModel(HookId id, ProjectSession session, Func<string, Func<Project, Project>, bool> applyEdit, IDialogService dialogs, HookKind expected)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(applyEdit);
        ArgumentNullException.ThrowIfNull(dialogs);

        if (HookEdits.Find(session.Project, id) is not { Hook: { } hook, Layer: { } layer })
        {
            throw new ArgumentException($"The project has no hook with id {id}.", nameof(id));
        }

        if (HookEdits.KindOf(hook) != expected)
        {
            throw new ArgumentException($"Hook '{hook.Name}' is a {HookEdits.KindOf(hook)} hook, not a {expected} hook.", nameof(id));
        }

        Id = id;
        Kind = expected;
        Name = hook.Name;
        _session = session;
        Where = new WhereViewModel(session, id, expected, () => CanEdit, MoveTo, IsIndexWrong);
        _applyEdit = applyEdit;
        _dialogs = dialogs;
        _hook = hook;
        LayerName = layer.Name;
        LayerIndex = HookEdits.LayerIndexOf(session.Project, layer);
        _file = session.LayerKeys[LayerIndex];
        Target = $"{hook.TypeName}.{HookListItemViewModel.FormatMethod(hook.Signature)}";
        TargetLine = $"{Target} · {hook.AssemblyName}";
    }


    /// <summary>
    /// The hook this editor edits; it never changes.
    /// </summary>
    public HookId Id { get; }

    /// <summary>
    /// The kind of hook this editor is for.
    /// </summary>
    public HookKind Kind { get; }

    /// <summary>
    /// The decompiled code and the original IL of the hook's method, with the injection point marked; null when nothing decompiles. The shell sets it when it creates
    /// the editor and starts it when the tab opens; the editor disposes it with itself.
    /// </summary>
    public MethodCodeViewModel? OriginalCode
    {
        get;
        init
        {
            field = value;
            if (value is not null)
            {
                value.PlacementChanged += OnPlacementChanged;
            }

            Where.Follow(value);
            OnOriginalCodeSet(value);
        }
    }

    /// <summary>
    /// Where in the method the hook is, and the arrows that move it; it follows <see cref="OriginalCode"/>.
    /// </summary>
    public WhereViewModel Where { get; }

    /// <summary>
    /// The original IL of the hook's method: <see cref="MethodCodeViewModel.Il"/> of <see cref="OriginalCode"/>. Without a code pane it is the viewer the shell set
    /// (started and disposed like the pane), which the Initialize Oxide hook does not get.
    /// </summary>
    public MethodListingViewModel? OriginalIl
    {
        get => OriginalCode?.Il ?? field;
        init;
    }

    /// <summary>
    /// What the editor's header shows: the kind and the unique name of the hook.
    /// </summary>
    public string Header => $"{KindLabel} hook: {Name}";

    /// <summary>
    /// The method the hook targets, as <c>Type.Name(ParameterTypes)</c>.
    /// </summary>
    public string Target { get; }

    /// <summary>
    /// <see cref="Target"/> and the assembly the method is in.
    /// </summary>
    public string TargetLine { get; }

    /// <summary>
    /// Whether this is the editor of a Simple hook.
    /// </summary>
    public bool IsSimpleKind => Kind == HookKind.Simple;

    /// <summary>
    /// Whether this is the editor of a Modify (IL) hook.
    /// </summary>
    public bool IsModifyKind => Kind == HookKind.Modify;

    /// <summary>
    /// Whether the hook is of a kind that can be converted: Simple and Modify.
    /// </summary>
    public bool HasKindChoice => Kind is HookKind.Simple or HookKind.Modify;

    /// <summary>
    /// The layer the hook comes from.
    /// </summary>
    [ObservableProperty]
    public partial string LayerName { get; private set; }

    /// <summary>
    /// The position of that layer in the project; two layers may have one name, not one position.
    /// </summary>
    [ObservableProperty]
    public partial int LayerIndex { get; private set; }

    /// <summary>
    /// The file name of that layer (<see cref="ProjectSession.LayerFileNames"/>).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverrideTitle))]
    public partial string LayerFileName { get; private set; } = string.Empty;

    /// <summary>
    /// <c>Overrides rust.opj</c>: the next layer file under this one that has the hook too; null when no file does.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOverride))]
    public partial string? OverrideText { get; private set; }

    /// <summary>
    /// Whether a layer file under this one has the hook too.
    /// </summary>
    public bool IsOverride => OverrideText is not null;

    /// <summary>
    /// Whether the hook was added and no save has written it yet.
    /// </summary>
    [ObservableProperty]
    public partial bool IsNew { get; private set; }

    /// <summary>
    /// The layer files a new hook can be saved to: those between the file of the hook it builds on and that of a hook that builds on it. Empty when there is no choice to
    /// make, and for a hook a file has already.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSaveToChoice))]
    public partial IReadOnlyList<LayerChoice> SaveToChoices { get; private set; } = [];

    /// <summary>
    /// The layer file a new hook is saved to. Choosing another one of <see cref="SaveToChoices"/> moves the hook there as one edit; what is typed stays typed. Null is
    /// ignored (a list hands it over while its entries change).
    /// </summary>
    public LayerChoice? SaveTo
    {
        get => SaveToChoices.FirstOrDefault(choice => choice.LayerIndex == LayerIndex);
        set
        {
            if (value?.LayerIndex is { } target && target != LayerIndex && CanEdit && SaveToChoices.Contains(value))
            {
                MoveToFile(target, value.Text);
            }
        }
    }

    /// <summary>
    /// Whether <see cref="SaveToChoices"/> has something to choose.
    /// </summary>
    public bool HasSaveToChoice => SaveToChoices.Count > 0;

    /// <summary>
    /// The later layer files the hook can be overridden in. Empty for a new hook, for one that is an override already, and when no file comes after.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PicksOverrideTarget))]
    [NotifyPropertyChangedFor(nameof(HasOverrideChoice))]
    public partial IReadOnlyList<LayerChoice> OverrideChoices { get; private set; } = [];

    /// <summary>
    /// Where <see cref="CreateOverrideCommand"/> puts the override: the last of <see cref="OverrideChoices"/> unless another is chosen. Null is ignored.
    /// </summary>
    public LayerChoice? OverrideTarget
    {
        get => _overrideTarget;
        set
        {
            if (value is not null && OverrideChoices.Contains(value))
            {
                SetOverrideTarget(value);
            }
        }
    }

    /// <summary>
    /// Whether there is a file to override the hook in.
    /// </summary>
    public bool HasOverrideChoice => OverrideChoices.Count > 0;

    /// <summary>
    /// Whether there is more than one file to choose from.
    /// </summary>
    public bool PicksOverrideTarget => OverrideChoices.Count > 1;

    /// <summary>
    /// <c>In rust.opj.</c>: where the hook is, in front of what an override does.
    /// </summary>
    public string OverrideTitle => $"In {LayerFileName}.";

    /// <summary>
    /// What the button that makes the override says: <c>Create override</c>, or with one file to make it in <c>Override in custom.opj</c>.
    /// </summary>
    public string OverrideLabel => PicksOverrideTarget || OverrideTarget is null ? "Create override" : "Override in " + OverrideTarget.Text;

    /// <summary>
    /// Says what an override or a move did; the shell shows it.
    /// </summary>
    internal Action<string>? Announce { get; init; }

    /// <summary>
    /// The unique name of the hook. Read-only, because the hook's identity (<see cref="Id"/>) is derived from it.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// The name of the Oxide hook call (not unique); editable. Must not be empty.
    /// </summary>
    public string HookName
    {
        get => _hookName;
        set => SetField(ref _hookName, value ?? string.Empty);
    }

    /// <summary>
    /// A description of the hook; editable; empty means none.
    /// </summary>
    public string? Description
    {
        get => _description;
        set => SetField(ref _description, value);
    }

    /// <summary>
    /// The category of the hook; editable; empty means none. A clone (a hook that builds on another) shows the category of the first hook of its chain instead and ignores what is set
    /// (<see cref="IsCategoryReadOnly"/>); changing it on that first hook changes it on the whole chain (<see cref="CloneCategories"/>).
    /// </summary>
    public string? Category
    {
        get => _firstHook is { } first ? first.Category : _category;
        set
        {
            if (_firstHook is null)
            {
                SetField(ref _category, value);
            }
        }
    }

    /// <summary>
    /// Whether the category cannot be set here: the editor is read-only, or the hook is a clone.
    /// </summary>
    public bool IsCategoryReadOnly => IsReadOnly || _firstHook is not null;

    /// <summary>
    /// <c>Set on OnPlayerHurt</c> for a clone: the unique name of the first hook of its chain; null for a hook that sets its own category.
    /// </summary>
    public string? CategorySetOn => _firstHook is { } first ? "Set on " + first.Name : null;

    /// <summary>
    /// Whether the hook is disabled (the patch run skips it); editable.
    /// </summary>
    public bool Disabled
    {
        get => _disabled;
        set => SetField(ref _disabled, value);
    }

    /// <summary>
    /// The instruction the hook goes in front of, counted as <see cref="IndexBase"/> says: the number that is stored. Must not be negative.
    /// </summary>
    public int InjectionIndex
    {
        get => _injectionIndex;
        set
        {
            if (!IsReadOnly || _loading)
            {
                SetPlace(new NewHookPlace(value, WhereViewModel.BaseOf(_hook)), typed: null, problem: null);
            }
        }
    }

    /// <summary>
    /// What <see cref="InjectionIndex"/> counts. The user does not choose it: it follows from the place (<see cref="HookPositions"/>).
    /// </summary>
    public IndexBase IndexBase => _indexBase;

    /// <summary>
    /// The number of the hook's instruction in the code and the IL as they are shown (<see cref="MethodCodeViewModel.Version"/>), which is what a typed number counts too; the stored
    /// <see cref="InjectionIndex"/> where that body is not known. Text that is no whole number is kept (see <see cref="SetNumberText"/>).
    /// </summary>
    public string InjectionIndexText
    {
        get => NumberText(_typed ?? Where.NumberOf(_hook));
        set
        {
            SetNumberText(value, Type);
            Where.Refresh();
        }
    }

    /// <summary>
    /// What is wrong with what is typed in the index box; null when nothing is.
    /// </summary>
    public string? InjectionIndexError => _notNumbers.ContainsKey(nameof(InjectionIndexText)) ? _noNumber : _typedProblem;

    /// <summary>
    /// What is wrong with the pending fields, one line each; empty when they are all fine. Only fields that differ from the hook are checked.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrors))]
    [NotifyCanExecuteChangedFor(nameof(CreateOverrideCommand))]
    public partial IReadOnlyList<string> ValidationErrors { get; private set; } = [];

    /// <summary>
    /// Whether <see cref="ValidationErrors"/> has anything.
    /// </summary>
    public bool HasErrors => ValidationErrors.Count > 0;

    /// <inheritdoc />
    bool INotifyDataErrorInfo.HasErrors => _notNumbers.Count > 0 || _typedProblem is not null;

    /// <inheritdoc />
    event EventHandler<DataErrorsChangedEventArgs>? INotifyDataErrorInfo.ErrorsChanged
    {
        add => _errorsChanged += value;
        remove => _errorsChanged -= value;
    }

    /// <inheritdoc />
    IEnumerable INotifyDataErrorInfo.GetErrors(string? propertyName) =>
        propertyName is null ? Array.Empty<string>()
        : _notNumbers.ContainsKey(propertyName) ? new[] { _noNumber }
        : propertyName == nameof(InjectionIndexText) && _typedProblem is { } problem ? new[] { problem }
        : Array.Empty<string>();

    /// <summary>
    /// True while a field of the editor, or a row of the instruction list, differs from the hook in the project: what the user typed has not been applied (yet). It follows
    /// the checks of <see cref="ValidationErrors"/>, so it is updated whenever a field is set, after a commit and after a reload from the project; an invalid value is pending too.
    /// The view shows it as the unsaved marker of the tab. Always false for a read-only editor.
    /// </summary>
    [ObservableProperty]
    public partial bool HasPendingEdits { get; private set; }

    /// <summary>
    /// Whether the editor holds typed text that the project does not have, and that would go with the editor: pending fields, and text in a number box that is no number.
    /// </summary>
    internal bool HoldsText => !IsDetached && (HasPendingEdits || _notNumbers.Count > 0);

    /// <summary>
    /// True for a hook of a read-only layer: nothing can be changed.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConvertCommand))]
    [NotifyCanExecuteChangedFor(nameof(SelectKindCommand))]
    [NotifyCanExecuteChangedFor(nameof(AskToDeleteCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleFlagCommand))]
    [NotifyPropertyChangedFor(nameof(IsCategoryReadOnly))]
    public partial bool IsReadOnly { get; private set; }

    /// <summary>
    /// True once the hook is gone from the project, has become another kind or comes from another layer file; the editor does nothing and follows nothing any more.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConvertCommand))]
    [NotifyCanExecuteChangedFor(nameof(SelectKindCommand))]
    [NotifyCanExecuteChangedFor(nameof(AskToDeleteCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteCommand))]
    [NotifyCanExecuteChangedFor(nameof(ToggleFlagCommand))]
    public partial bool IsDetached { get; private set; }

    /// <summary>
    /// Whether the hook is flagged: a patch run skips it until its position has been looked at.
    /// </summary>
    public bool IsFlagged => _hook.Flagged;

    /// <summary>
    /// Why the hook is flagged; null when it is not, or when nothing says why.
    /// </summary>
    public string? FlagReason => _hook.FlagReason;

    /// <summary>
    /// What the flag button does now, in words.
    /// </summary>
    public string FlagLabel => IsFlagged ? "Clear the flag: the position is right" : "Flag for review: a patch run skips it";

    /// <summary>
    /// The words of a flagged hook: why it is flagged, unless the user flagged it (or nothing says why).
    /// </summary>
    public string FlagText => FlagReason is null or _flaggedByUser ? "Flagged for review" : "Flagged: " + FlagReason;

    /// <summary>
    /// "Hooks on this method"; the shell that opens the editor gives it, and it closes with the editor.
    /// </summary>
    public HookChainViewModel? Chain { get; internal set; }

    /// <summary>
    /// Whether the last patch run did not apply this hook; <see cref="FailedHookMarker"/> and the shell that opens the editor set it.
    /// </summary>
    [ObservableProperty]
    public partial bool HasFailed { get; internal set; }

    /// <summary>
    /// Whether the question whether to delete the hook is open.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteCommand))]
    public partial bool IsAskingToDelete { get; private set; }

    /// <summary>
    /// What deleting the hook does to other hooks (<see cref="HookDeletion.Describe"/>); it follows the project while the question is open.
    /// </summary>
    [ObservableProperty]
    public partial string DeleteNote { get; private set; } = string.Empty;

    /// <summary>
    /// The hook as it is in the project now (as far as this editor knows).
    /// </summary>
    protected HookDefinition Hook => _hook;

    /// <summary>
    /// Whether the user can change the hook through this editor: it is neither read-only nor detached.
    /// </summary>
    protected bool CanEdit => !IsReadOnly && !IsDetached && !_disposed;

    /// <summary>
    /// True while the editor loads its fields from the hook in the project (the start and a reload), as opposed to the user setting them.
    /// </summary>
    protected bool IsLoadingFields => _loading;

    private string KindLabel => Kind switch
    {
        HookKind.Simple => "Simple",
        HookKind.Modify => "Modify",
        HookKind.CSharp => "C#",
        _ => "Initialize Oxide",
    };

    /// <summary>
    /// Applies every pending field that differs from the hook as one edit (<c>Edit &lt;hook name&gt;</c>, one undo step). Nothing is applied, and false is
    /// returned, when the editor is read-only or detached, when a pending field is invalid (<see cref="ValidationErrors"/> says which), when nothing is pending,
    /// or when the shell refused the edit (its <see cref="EditorViewModel.Error"/> says why).
    /// </summary>
    /// <returns>True when the project was changed.</returns>
    public bool Commit()
    {
        if (!CanEdit || _committing)
        {
            return false;
        }

        TakeTypedInput();
        Revalidate();
        if (HasErrors || !HasPendingChanges())
        {
            return false;
        }

        return ApplyEdit("Edit " + _hook.HookName, PendingEdit(), reload: false);
    }

    // The edit that applies what is pending; called only when it is all valid.
    private Func<Project, Project> PendingEdit()
    {
        var edit = CreateEdit();
        if (_firstHook is not null || SameText(Category, _hook.Category))
        {
            return edit;
        }

        // A new category of the first hook of a chain goes to the whole chain, in the same undo step.
        return project => CloneCategories.AlignChain(edit(project), Id);
    }

    /// <summary>
    /// Makes what is typed into a control that has not handed it over yet (the box of a date picker) the value of its field. <see cref="Commit"/> does it first; a view that goes while its control
    /// still has the text does it, so that the field shows it when the view is made again. Nothing is applied to the project.
    /// </summary>
    public virtual void TakeTypedInput()
    {
    }

    /// <summary>
    /// Stops following the session. Safe to call more than once.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Unsubscribe();
        Where.Follow(null);
        if (OriginalCode is { } code)
        {
            code.PlacementChanged -= OnPlacementChanged;
            code.Dispose();
        }

        OriginalIl?.Dispose();
        Chain?.Dispose();
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Releases what a derived class holds. Called once, by <see cref="Dispose()"/>.
    /// </summary>
    /// <param name="disposing">True.</param>
    protected virtual void Dispose(bool disposing)
    {
    }

    /// <summary>
    /// Loads the first values and starts following the session. The derived constructors call it last, when their fields exist.
    /// </summary>
    protected void Start()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        if (HookEdits.Find(_session.Project, Id) is { Hook: { } hook, Layer: { } layer })
        {
            Reload(hook, layer);
        }

        RefreshLayerFiles();
        _session.Changed += OnSessionChanged;
    }

    /// <summary>
    /// Sets a pending field, checks the fields again and tells the view. Ignored while the editor is read-only (a reload from the project is not ignored).
    /// </summary>
    /// <typeparam name="T">The type of the field.</typeparam>
    /// <param name="field">The backing field.</param>
    /// <param name="value">The new value.</param>
    /// <param name="propertyName">The property; filled in by the compiler.</param>
    /// <returns>True when the value changed.</returns>
    protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (IsReadOnly && !_loading)
        {
            return false;
        }

        if (!SetProperty(ref field, value, propertyName))
        {
            return false;
        }

        if (!_loading)
        {
            Revalidate();
        }

        return true;
    }

    /// <summary>
    /// The text of a number box: what was typed when that is no number, otherwise the number.
    /// </summary>
    /// <param name="number">The number the editor has.</param>
    /// <param name="propertyName">The text property; filled in by the compiler.</param>
    /// <returns>The text.</returns>
    protected string NumberText(int number, [CallerMemberName] string propertyName = "") =>
        _notNumbers.TryGetValue(propertyName, out var typed) ? typed : number.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Takes the text of a number box. A whole number goes to <paramref name="set"/>. Other text is kept, so that it is still in the box when the view is made again or has shown another
    /// editor, and is an error of the text property (<see cref="INotifyDataErrorInfo"/>); the number stays the last good one, and the text is not a pending edit: a save takes the other fields.
    /// Ignored while the editor is read-only.
    /// </summary>
    /// <param name="text">What the box holds.</param>
    /// <param name="set">Sets the number.</param>
    /// <param name="propertyName">The text property; filled in by the compiler.</param>
    protected void SetNumberText(string? text, Action<int> set, [CallerMemberName] string propertyName = "")
    {
        ArgumentNullException.ThrowIfNull(set);

        if (IsReadOnly)
        {
            return;
        }

        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number))
        {
            _ = _notNumbers.Remove(propertyName);
            set(number);
        }
        else
        {
            _notNumbers[propertyName] = text ?? string.Empty;
        }

        NotifyNumberText(propertyName);
    }

    /// <summary>
    /// The number of a number box has changed: its text is the number again.
    /// </summary>
    /// <param name="propertyName">The text property.</param>
    protected void NumberChanged(string propertyName)
    {
        _ = _notNumbers.Remove(propertyName);
        NotifyNumberText(propertyName);
    }

    /// <summary>
    /// Whether the hook name has been typed away to nothing, which no hook may be stored with.
    /// </summary>
    protected bool IsHookNameEmptied => !string.Equals(HookName, _hook.HookName, StringComparison.Ordinal) && string.IsNullOrWhiteSpace(HookName);

    /// <summary>
    /// Checks the pending fields and publishes <see cref="ValidationErrors"/>.
    /// </summary>
    protected void Revalidate()
    {
        var errors = new List<string>();
        if (IsHookNameEmptied)
        {
            errors.Add("The hook name must not be empty.");
        }

        if (InjectionIndex != WhereViewModel.IndexOf(_hook) && InjectionIndex < 0)
        {
            errors.Add("The injection index must not be negative.");
        }

        if (_typedProblem is { } problem)
        {
            errors.Add(problem);
        }

        CollectErrors(errors);
        if (!errors.SequenceEqual(ValidationErrors, StringComparer.Ordinal))
        {
            ValidationErrors = errors;
        }

        HasPendingEdits = !IsReadOnly && !IsDetached && HasPendingChanges();
    }

    /// <summary>
    /// Adds a line for every pending field of the derived kind that is invalid. The fields every kind has are checked by the base class.
    /// </summary>
    /// <param name="errors">Where the lines go.</param>
    protected abstract void CollectErrors(List<string> errors);

    /// <summary>
    /// Whether any field, common or of the derived kind, differs from <see cref="Hook"/>.
    /// </summary>
    /// <returns>True when a commit would change the hook.</returns>
    protected abstract bool HasPendingChanges();

    /// <summary>
    /// Builds the edit that applies all pending fields; called only when they are all valid and something is pending.
    /// </summary>
    /// <returns>The edit.</returns>
    protected abstract Func<Project, Project> CreateEdit();

    /// <summary>
    /// Sets the fields of the derived kind from <paramref name="hook"/>; the fields every kind has are set by the base class. The setters accept the values while this runs.
    /// </summary>
    /// <param name="hook">The hook as it is in the project.</param>
    protected abstract void LoadFields(HookDefinition hook);

    /// <summary>
    /// Called after an edit of this editor was applied that changed nothing but the fields it had pending: the derived class takes what it keeps from <paramref name="hook"/>.
    /// </summary>
    /// <param name="hook">The hook as it is in the project after the edit.</param>
    protected virtual void AcceptCommitted(HookDefinition hook)
    {
    }

    /// <summary>
    /// Runs the conversion of the hook to the other kind: asks the user and applies the edit. Called only when the editor can be edited.
    /// </summary>
    /// <returns>A task that completes when the conversion is done or declined.</returns>
    protected abstract Task ConvertCoreAsync();

    /// <summary>
    /// Called when <see cref="OriginalCode"/> is set: the derived class follows what it shows of it.
    /// </summary>
    /// <param name="code">The code of the hook's method; null when there is none.</param>
    protected virtual void OnOriginalCodeSet(MethodCodeViewModel? code)
    {
    }

    /// <summary>
    /// Called when the editor takes <see cref="Hook"/> from the project: at the start, after a reload and after an edit.
    /// </summary>
    protected virtual void OnHookTaken()
    {
    }

    /// <summary>
    /// Called when <see cref="IsReadOnly"/> or <see cref="IsDetached"/> changed: the derived class refreshes its commands.
    /// </summary>
    protected virtual void OnEditabilityChanged()
    {
    }

    /// <summary>
    /// Asks the user whether a hook may be converted (through the dialog service).
    /// </summary>
    /// <param name="title">The dialog title.</param>
    /// <param name="message">The question.</param>
    /// <param name="accept">The label of the yes button.</param>
    /// <returns>True when the user accepted.</returns>
    protected ValueTask<bool> ConfirmAsync(string title, string message, string accept) => _dialogs.ConfirmAsync(title, message, accept, "Cancel");

    /// <summary>
    /// Opens the dialog of the conversion to a Simple hook.
    /// </summary>
    /// <param name="dialog">The values to edit.</param>
    /// <returns>True when the user accepted.</returns>
    protected ValueTask<bool> PromptConvertAsync(ConvertDialogViewModel dialog) => _dialogs.PromptConvertAsync(dialog);

    /// <summary>
    /// Applies an edit of this hook through the shell. The editor does not reload for its own edit: it takes the new hook as its snapshot, and reloads only when
    /// <paramref name="reload"/> is true (the instruction list changed shape). When the edit turned the hook into another kind the editor detaches.
    /// </summary>
    /// <param name="description">What the edit does, for undo.</param>
    /// <param name="edit">The edit.</param>
    /// <param name="reload">Whether to reload every field from the project afterwards.</param>
    /// <returns>True when the project was changed.</returns>
    protected bool ApplyEdit(string description, Func<Project, Project> edit, bool reload) => ApplyEdit(description, edit, reload ? Reload : Accept);

    // Applies the edit and hands the hook it leaves to take, unless that hook is not this editor's any more.
    private bool ApplyEdit(string description, Func<Project, Project> edit, Action<HookDefinition, Layer> take)
    {
        bool applied;
        var (was, before) = (_hook, _session.Resolved);
        _committing = true;
        try
        {
            applied = _applyEdit(description, edit);
        }
        finally
        {
            _committing = false;
        }

        if (!applied)
        {
            return false;
        }

        if (HookEdits.Find(_session.Project, Id) is not { Hook: { } hook, Layer: { } layer } || !IsEditorOf(hook, layer))
        {
            Detach();
        }
        else
        {
            take(hook, layer);
            RefreshLayerFiles();
            RefreshDeleteNote();

            // However the hook was moved, what hooks behind it count may have moved with it.
            var moved = WhereViewModel.IndexOf(hook) != WhereViewModel.IndexOf(was) || WhereViewModel.BaseOf(hook) != WhereViewModel.BaseOf(was);
            if (moved && IndexShifts.Warning(before, _session.Resolved) is { } warning)
            {
                Announce?.Invoke(warning);
            }
        }

        return true;
    }

    /// <summary>
    /// Whether this is still the editor of <paramref name="hook"/> as <paramref name="layer"/> holds it: the same kind, from the same layer file, wherever that is in the list. The shell
    /// asks it to give the tab a new editor when it is not.
    /// </summary>
    /// <param name="hook">The hook of <see cref="Id"/> that applies now.</param>
    /// <param name="layer">The layer it sits in.</param>
    /// <returns>True when the editor can go on showing it.</returns>
    internal bool IsEditorOf(HookDefinition hook, Layer layer) =>
        HookEdits.KindOf(hook) == Kind && ReferenceEquals(_session.LayerKeys[HookEdits.LayerIndexOf(_session.Project, layer)], _file);

    // The hook as it is after an edit of this editor that applied what was pending.
    private void Accept(HookDefinition hook, Layer layer)
    {
        TakeHook(hook);
        TakePlace();
        AcceptCommitted(hook);
        Revalidate();
    }

    // The hook as it is after an edit that changed nothing a field shows: what is typed stays.
    private void KeepFields(HookDefinition hook, Layer layer)
    {
        TakeHook(hook);
        Revalidate();
    }

    private void TakeHook(HookDefinition hook)
    {
        _hook = hook;
        _ = RefreshCategorySource();
        OnPropertyChanged(nameof(IsFlagged));
        OnPropertyChanged(nameof(FlagReason));
        OnPropertyChanged(nameof(FlagLabel));
        OnPropertyChanged(nameof(FlagText));
        Where.Refresh();
        OnHookTaken();
    }

    // Takes whose category the hook has from the project; true when that is another hook, or no hook, than before.
    private bool RefreshCategorySource()
    {
        var first = _session.FirstHooks.GetValueOrDefault(Id);
        if (ReferenceEquals(first, _firstHook))
        {
            return false;
        }

        if (first is null)
        {
            // It sets its own again: the one the project has.
            _category = _hook.Category;
        }

        _firstHook = first;
        OnPropertyChanged(nameof(Category));
        OnPropertyChanged(nameof(IsCategoryReadOnly));
        OnPropertyChanged(nameof(CategorySetOn));

        return true;
    }

    /// <summary>
    /// Moves the hook: one edit, <c>Move &lt;hook name&gt;</c>, of the index and of what it counts. What is typed in the other fields stays.
    /// </summary>
    /// <param name="place">Where the hook goes.</param>
    /// <returns>True when the project was changed; false when the hook is there already, cannot be changed, or the shell refused the edit.</returns>
    public bool MoveTo(NewHookPlace place) =>
        ApplyFieldEdit(
            "Move " + _hook.HookName,
            project => Kind switch
            {
                HookKind.Simple => HookEdits.UpdateSimple(project, Id, hook => hook with { InjectionIndex = place.Index, IndexBase = place.Base }),
                HookKind.Modify => HookEdits.UpdateModify(project, Id, hook => hook with { InjectionIndex = place.Index, IndexBase = place.Base }),
                HookKind.CSharp => HookEdits.UpdateCSharp(project, Id, hook => hook with { InjectionIndex = place.Index }),
                _ => HookEdits.UpdateInitOxide(project, Id, hook => hook with { InjectionIndex = place.Index, IndexBase = place.Base }),
            },
            _ => TakePlace());

    // A typed index that cannot be applied: its error is under the box, which therefore has to stay.
    private bool IsIndexWrong() => InjectionIndex < 0 || InjectionIndexError is not null;

    // The place is the one the hook has: nothing of it is pending.
    private void TakePlace()
    {
        _ = _notNumbers.Remove(nameof(InjectionIndexText));
        SetPlace(new NewHookPlace(WhereViewModel.IndexOf(_hook), WhereViewModel.BaseOf(_hook)), typed: null, problem: null);
    }

    // A number the user typed, for the instructions they see. The one the hook is at is no change, whatever it is stored as; where the hook is at none of them, the number in the box is of
    // another body, and typing the same one means the instruction shown.
    private void Type(int number)
    {
        _typedIn = OriginalCode?.Il.Instructions ?? [];
        _isTypedStale = false;
        if (number == (OriginalCode is { } code ? code.ShownIndexOf(_hook).Index : WhereViewModel.IndexOf(_hook)))
        {
            TakePlace();

            return;
        }

        Translate(number);
    }

    private void Translate(int number)
    {
        var current = WhereViewModel.BaseOf(_hook);
        var (place, reason) = OriginalCode?.PlaceOfTyped(number, current) ?? (new NewHookPlace(number, current), null);
        SetPlace(place ?? new NewHookPlace(WhereViewModel.IndexOf(_hook), current), number, reason);
    }

    private void SetPlace(NewHookPlace place, int? typed, string? problem)
    {
        var (index, indexBase, wrong) = (_injectionIndex, _indexBase, _typedProblem);
        (_injectionIndex, _indexBase, _typed, _typedProblem) = (place.Index, place.Base, typed, problem);
        if (index != place.Index)
        {
            OnPropertyChanged(nameof(InjectionIndex));
        }

        if (indexBase != place.Base)
        {
            OnPropertyChanged(nameof(IndexBase));
        }

        if (!_loading)
        {
            Revalidate();
        }

        TellIndexText(always: wrong != problem);
        Where.Refresh();
    }

    // Another body is shown, or the hook is at another number of it: the number of the hook follows. What was typed and not applied does not.
    private void OnPlacementChanged(object? sender, EventArgs e)
    {
        if (_typed is { } number && OriginalCode is { } code && !_isTypedStale)
        {
            Keep(number, code);
        }

        TellIndexText();
    }

    // A typed number goes on counting the instructions it was typed for. With them still on show its place is worked out again: the earlier hooks may be known only now.
    private void Keep(int number, MethodCodeViewModel code)
    {
        var shown = code.Il.Instructions;
        if (_typedIn.IsEmpty)
        {
            // Typed before anything was there. It means one thing only while no earlier hook makes a second body.
            if (shown.IsEmpty || !code.EarlierHooksChangeBody())
            {
                _typedIn = shown;
                Translate(number);

                return;
            }
        }
        else if (shown.SequenceEqual(_typedIn))
        {
            Translate(number);

            return;
        }
        else if (shown.IsEmpty && code.IsBeingRead)
        {
            Refuse(number, MethodCodeViewModel.Reading);

            return;
        }

        _isTypedStale = true;
        Refuse(number, _retype);
    }

    private void Refuse(int number, string problem) => SetPlace(new NewHookPlace(WhereViewModel.IndexOf(_hook), WhereViewModel.BaseOf(_hook)), number, problem);

    private void TellIndexText(bool always = false)
    {
        if (always || !string.Equals(_toldIndexText, InjectionIndexText, StringComparison.Ordinal))
        {
            NotifyNumberText(nameof(InjectionIndexText));
        }
    }

    /// <summary>
    /// Applies an edit of one field at once, as a button that steps a value does: <paramref name="load"/> sets that field of the editor from the hook the edit left; what is typed
    /// in the other fields stays. Does nothing while the editor cannot be edited.
    /// </summary>
    /// <param name="description">What the edit does, for undo.</param>
    /// <param name="edit">The edit.</param>
    /// <param name="load">Sets the field; the setters take the value while it runs.</param>
    /// <returns>True when the project was changed.</returns>
    protected bool ApplyFieldEdit(string description, Func<Project, Project> edit, Action<HookDefinition> load) =>
        CanEdit && ApplyEdit(description, edit, (hook, _) =>
        {
            TakeHook(hook);
            _loading = true;
            try
            {
                load(hook);
            }
            finally
            {
                _loading = false;
            }

            Revalidate();
        });

    // The hook goes to another layer file as this editor asks it to. The editor takes the new file first, so that the shell, which looks while the edit is applied,
    // keeps this editor and with it what is typed.
    private bool ApplyInFile(int target, string description, Func<Project, Project> edit, Action<HookDefinition, Layer> take)
    {
        var (from, file) = (LayerIndex, _file);
        (LayerIndex, _file) = (target, _session.LayerKeys[target]);
        var applied = ApplyEdit(description, edit, take);
        if (!applied)
        {
            (LayerIndex, _file) = (from, file);
        }

        return applied;
    }

    private void MoveToFile(int target, string file)
    {
        var description = $"Move {_hook.HookName} to {file}";
        if (!ApplyInFile(target, description, project => HookEdits.MoveToLayer(project, Id, target), KeepFields))
        {
            // The list shows the entry that was picked; the hook is where it was.
            OnPropertyChanged(nameof(SaveTo));
        }
    }

    // Text that is no number is not pending, so the edit that makes the override would drop it from its box.
    private bool CanOverride() => CanEdit && OverrideTarget is not null && !HasErrors && _notNumbers.Count == 0;

    /// <summary>
    /// Copies the hook into <see cref="OverrideTarget"/> (<see cref="HookEdits.AddOverride"/>) with what is typed and not applied, as one edit; the file it came from keeps
    /// its version. Disabled while there is no file to override it in or a typed value cannot be applied.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanOverride))]
    private void CreateOverride()
    {
        if (!CanOverride())
        {
            return;
        }

        TakeTypedInput();
        Revalidate();
        if (!CanOverride() || OverrideTarget is not { LayerIndex: { } target, Text: var file })
        {
            return;
        }

        var pending = HasPendingChanges() ? PendingEdit() : null;
        Func<Project, Project> edit = project =>
        {
            var copied = HookEdits.AddOverride(project, Id, target);

            return pending is null ? copied : pending(copied);
        };
        if (ApplyInFile(target, $"Override {_hook.HookName} in {file}", edit, Accept))
        {
            Announce?.Invoke($"Override of {Name} created in {file}");
        }
    }

    private void SetOverrideTarget(LayerChoice? target)
    {
        if (SetProperty(ref _overrideTarget, target, nameof(OverrideTarget)))
        {
            OnPropertyChanged(nameof(OverrideLabel));
            CreateOverrideCommand.NotifyCanExecuteChanged();
        }
    }

    // What the hook can be done with, between the layer files: moved while no file has it, overridden once one does.
    private void RefreshChoices(ImmutableArray<string> files)
    {
        var project = _session.Project;
        IsNew = CanEdit && _session.IsNew(Id);

        List<LayerChoice> saveTo = [];
        List<LayerChoice> overrides = [];
        if (IsNew)
        {
            var (first, last) = HookEdits.LayersFor(project, Id);
            saveTo = Choices(index => index == LayerIndex || (index >= first && index <= last && !project.Layers[index].ReadOnly));
        }
        else if (CanEdit && !IsOverride)
        {
            overrides = Choices(index => index > LayerIndex && !project.Layers[index].ReadOnly);
        }

        if (saveTo.Count < 2)
        {
            saveTo = [];
        }

        if (!saveTo.SequenceEqual(SaveToChoices))
        {
            SaveToChoices = saveTo;
        }

        OnPropertyChanged(nameof(SaveTo));
        var chosen = OverrideTarget;
        if (!overrides.SequenceEqual(OverrideChoices))
        {
            OverrideChoices = overrides;
            OnPropertyChanged(nameof(OverrideLabel));
        }

        SetOverrideTarget(OverrideChoices.FirstOrDefault(choice => choice == chosen) ?? (OverrideChoices is [.., var latest] ? latest : null));

        List<LayerChoice> Choices(Func<int, bool> offered) =>
            [.. Enumerable.Range(0, project.Layers.Length).Where(offered).Select(index => new LayerChoice(index, index < files.Length ? files[index] : project.Layers[index].Name))];
    }

    private void RefreshLayerFiles()
    {
        var files = _session.LayerFileNames;
        LayerIndex = _session.LayerKeys.IndexOf(_file);
        LayerName = _session.Project.Layers[LayerIndex].Name;
        LayerFileName = LayerIndex >= 0 && LayerIndex < files.Length ? files[LayerIndex] : string.Empty;
        var under = _session.Listing.Manifests.SelectMany(static manifest => manifest.Hooks).FirstOrDefault(resolved => resolved.Hook.Id == Id)?.OverriddenLayerIndex;
        OverrideText = under is { } index && index < files.Length ? "Overrides " + files[index] : null;
        RefreshChoices(files);
    }

    private void RefreshDeleteNote()
    {
        if (!IsAskingToDelete)
        {
            return;
        }

        if (CanEdit)
        {
            DeleteNote = HookDeletion.Describe(_session, Id);
        }
        else
        {
            IsAskingToDelete = false;
        }
    }

    /// <summary>
    /// Whether the fields every kind has differ from <see cref="Hook"/>.
    /// </summary>
    /// <returns>True when one does.</returns>
    protected bool HasPendingCommonChanges() =>
        !string.Equals(HookName, _hook.HookName, StringComparison.Ordinal)
        || !SameText(Description, _hook.Description)
        || (_firstHook is null && !SameText(Category, _hook.Category))
        || Disabled != _hook.Disabled
        || _typedProblem is not null
        || InjectionIndex != WhereViewModel.IndexOf(_hook)
        || IndexBase != WhereViewModel.BaseOf(_hook);

    /// <summary>
    /// Two optional texts are the same when they are equal, an empty text counting as none.
    /// </summary>
    /// <param name="pending">The text in the editor.</param>
    /// <param name="original">The text in the hook.</param>
    /// <returns>True when they are the same.</returns>
    protected static bool SameText(string? pending, string? original) => string.Equals(NullIfEmpty(pending), NullIfEmpty(original), StringComparison.Ordinal);

    /// <summary>
    /// The text to store for a pending optional text: the hook's own value when they are the same (an unedited empty text stays as it was), otherwise the pending text, or null when it is empty.
    /// </summary>
    /// <param name="pending">The text in the editor.</param>
    /// <param name="original">The text in the hook.</param>
    /// <returns>The value to store.</returns>
    protected static string? MergeText(string? pending, string? original) => SameText(pending, original) ? original : NullIfEmpty(pending);

    /// <summary>
    /// The category an edit of a kind stores: the pending one (<see cref="MergeText"/>), or for a clone the one the hook has, which only its first hook changes.
    /// </summary>
    /// <param name="pending">The text in the editor.</param>
    /// <param name="original">The category of the hook.</param>
    /// <returns>The value to store.</returns>
    protected string? CategoryToStore(string? pending, string? original) => _firstHook is null ? MergeText(pending, original) : original;

    private static string? NullIfEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;

    private void NotifyNumberText(string propertyName)
    {
        OnPropertyChanged(propertyName);
        if (propertyName == nameof(InjectionIndexText))
        {
            _toldIndexText = InjectionIndexText;
            OnPropertyChanged(nameof(InjectionIndexError));
        }

        _errorsChanged?.Invoke(this, new DataErrorsChangedEventArgs(propertyName));
        CreateOverrideCommand.NotifyCanExecuteChanged();
    }

    private void Reload(HookDefinition hook, Layer layer)
    {
        TakeHook(hook);
        IsReadOnly = layer.ReadOnly;
        _loading = true;
        try
        {
            HookName = hook.HookName;
            Description = hook.Description;
            Category = hook.Category;
            Disabled = hook.Disabled;
            TakePlace();
            LoadFields(hook);
        }
        finally
        {
            _loading = false;
        }

        Revalidate();
    }

    private void OnSessionChanged(object? sender, SessionChange change)
    {
        if (_disposed || IsDetached || _committing)
        {
            return;
        }

        if (HookEdits.Find(_session.Project, Id) is not { Hook: { } hook, Layer: { } layer } || !IsEditorOf(hook, layer))
        {
            Detach();

            return;
        }

        LayerIndex = _session.LayerKeys.IndexOf(_file);
        if (!ReferenceEquals(hook, _hook) && !hook.Equals(_hook))
        {
            if (DiffersOutsideTheFieldsOnly(hook, _hook, _session.FirstHooks.ContainsKey(Id)))
            {
                KeepFields(hook, layer);
            }
            else
            {
                Reload(hook, layer);
            }
        }

        // The first hook of the chain may have changed, which this hook itself does not show.
        if (RefreshCategorySource())
        {
            Revalidate();
        }

        // Another hook may have changed, and the note is about the others; a save may have given the layer files their names, and a lower version may have come or gone.
        RefreshLayerFiles();
        RefreshDeleteNote();
    }

    // Whether the two differ in nothing a field shows: only in the base, the context fingerprint or the flag (the header shows the flag, and follows it without a reload), and, for a clone, whose
    // box shows the category of its first hook, in the category.
    private static bool DiffersOutsideTheFieldsOnly(HookDefinition hook, HookDefinition shown, bool clone) =>
        hook.Equals(shown with
        {
            BaseHookName = hook.BaseHookName,
            ContextFingerprint = hook.ContextFingerprint,
            Flagged = hook.Flagged,
            FlagReason = hook.FlagReason,
            Category = clone ? hook.Category : shown.Category,
        });

    private void Detach()
    {
        IsDetached = true;
        Unsubscribe();
    }

    private void Unsubscribe() => _session.Changed -= OnSessionChanged;

    partial void OnIsReadOnlyChanged(bool value)
    {
        Where.Refresh();
        OnEditabilityChanged();
    }

    partial void OnIsDetachedChanged(bool value)
    {
        if (value)
        {
            HasPendingEdits = false;
            IsAskingToDelete = false;
            SaveToChoices = [];
            OverrideChoices = [];
            SetOverrideTarget(null);
        }

        Where.Refresh();
        OnEditabilityChanged();
    }

    private bool CanChange() => CanEdit;

    private bool CanDelete() => CanEdit && IsAskingToDelete;

    /// <summary>
    /// Asks whether to delete the hook. Disabled while the editor is read-only or detached.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanChange))]
    private void AskToDelete()
    {
        if (!CanEdit)
        {
            return;
        }

        DeleteNote = HookDeletion.Describe(_session, Id);
        IsAskingToDelete = true;
    }

    /// <summary>
    /// Answers the question with no: nothing changes.
    /// </summary>
    [RelayCommand]
    private void Keep() => IsAskingToDelete = false;

    /// <summary>
    /// Deletes the hook (<see cref="HookEdits.RemoveHook"/>) as one edit, <c>Delete &lt;hook name&gt;</c>; only after <see cref="AskToDeleteCommand"/>. What is typed and can
    /// be applied goes in first, as an edit of its own, so that undoing the delete brings the hook back as it was typed; a value that cannot be applied does not stop the delete.
    /// When a layer under this one has the hook too, the editor detaches and the tab gets one for that version. A refused edit (a save runs) leaves the question open.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanDelete))]
    private void Delete()
    {
        if (!CanDelete())
        {
            return;
        }

        _ = Commit();
        if (ApplyEdit("Delete " + _hook.HookName, project => HookEdits.RemoveHook(project, Id), reload: true))
        {
            IsAskingToDelete = false;
        }
    }

    /// <summary>
    /// Flags the hook, with a reason that says the user did it, or clears its flag, as one edit. What is typed in the fields stays. Disabled while the editor is read-only or detached.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanChange))]
    private void ToggleFlag()
    {
        if (!CanEdit)
        {
            return;
        }

        var flag = !IsFlagged;
        ApplyEdit(
            (flag ? "Flag " : "Clear the flag of ") + _hook.HookName,
            project => HookEdits.SetFlag(project, Id, flag, flag ? _flaggedByUser : null),
            KeepFields);
    }

    private bool CanConvert() => CanEdit && HasKindChoice && !_converting;

    // No CancellationToken: the Toolkit would cancel the running command when it is started again, but here a second start must do nothing. The flag is checked and set
    // before the first await.

    /// <summary>
    /// Converts the hook to the other kind (Simple to Modify, Modify to Simple), after asking. Pending fields are committed first (and the conversion does not
    /// start when they are invalid), so the conversion keeps them. Disabled for the Initialize Oxide hook, and while the editor is read-only or detached or a
    /// conversion is waiting for an answer.
    /// </summary>
    /// <returns>A task that completes when the conversion is done or declined.</returns>
    [RelayCommand(CanExecute = nameof(CanConvert), AllowConcurrentExecutions = true)]
    private async Task ConvertAsync()
    {
        if (!CanConvert())
        {
            return;
        }

        _converting = true;
        NotifyConversionCommands();
        try
        {
            Revalidate();
            if (HasErrors || (HasPendingChanges() && !Commit()))
            {
                return;
            }

            await ConvertCoreAsync();
        }
        finally
        {
            _converting = false;
            NotifyConversionCommands();
        }
    }

    private void NotifyConversionCommands()
    {
        ConvertCommand.NotifyCanExecuteChanged();
        SelectKindCommand.NotifyCanExecuteChanged();
    }

    /// <summary>
    /// Chooses the kind of the hook: the other kind converts it, as <see cref="ConvertCommand"/> does; its own kind does nothing.
    /// </summary>
    /// <param name="kind">The kind chosen.</param>
    /// <returns>A task that completes when the conversion is done or declined.</returns>
    [RelayCommand(CanExecute = nameof(CanConvert), AllowConcurrentExecutions = true)]
    private Task SelectKindAsync(HookKind kind)
    {
        // The view has marked the part that was pressed already. It reads the kind again, so the mark is back on the kind of the hook until that has changed.
        OnPropertyChanged(nameof(IsSimpleKind));
        OnPropertyChanged(nameof(IsModifyKind));

        return kind == Kind ? Task.CompletedTask : ConvertCommand.ExecuteAsync(null);
    }
}
