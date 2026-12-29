using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;

namespace Oxide.Patcher.App.ViewModels.Hooks;

/// <summary>
/// The editor of a Simple hook: where it is injected, what it does with the value a plugin returns, which arguments it passes, the argument string and the deprecation notice.
/// See <see cref="HookEditorViewModel"/> for how editing, validation, reload and conversion work.
/// <para>
/// The argument string is checked with <see cref="ArgumentStringParser.Parse(string?)"/> whenever it is not the hook's own, whatever the behaviours say, so a string the
/// patch engine would reject never reaches the project. An unparsable string shows the parser's own message.
/// </para>
/// </summary>
public sealed partial class SimpleHookEditorViewModel : HookEditorViewModel
{
    private const string _dateFormat = "yyyy-MM-dd";
    private const int _defaultDays = 60;
    private const string _validType = "Return its value when it has the type of the method";
    private const string _validBool = "Return its value when it is a bool";

    // One list for each wording, so that the view's list is only replaced when the words change.
    private static readonly ReturnChoice _retired = new(ReturnBehavior.ModifyRefArg, "Modify ref arg (retired)");
    private static readonly IReadOnlyList<ReturnChoice> _returnChoices = Returns(_validType);
    private static readonly IReadOnlyList<ReturnChoice> _boolChoices = Returns(_validBool);
    private static readonly IReadOnlyList<ReturnChoice> _returnChoicesWithRetired = [.. _returnChoices, _retired];
    private static readonly IReadOnlyList<ReturnChoice> _boolChoicesWithRetired = [.. _boolChoices, _retired];

    private readonly TimeProvider _clock;
    private ScopeViewModel? _scope;
    private ReturnBehavior _returnBehavior;
    private ArgumentBehavior _argumentBehavior;
    private string? _argumentString;
    private bool _isDeprecated;
    private string _replacementHook = string.Empty;
    private string _removalDateText = string.Empty;

    // What is in the date box and is not RemovalDateText yet; null when there is nothing.
    private string? _typedDate;

    /// <summary>
    /// Creates the editor of the Simple hook <paramref name="id"/> and starts following <paramref name="session"/>.
    /// </summary>
    /// <param name="id">The hook to edit.</param>
    /// <param name="session">The open project.</param>
    /// <param name="applyEdit">Applies an edit to the project: <see cref="EditorViewModel.ApplyEdit"/>.</param>
    /// <param name="dialogs">Asks the questions of the conversion.</param>
    /// <param name="timeProvider">The clock that dates a new deprecation notice; null uses <see cref="TimeProvider.System"/>.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The project has no Simple hook <paramref name="id"/>.</exception>
    public SimpleHookEditorViewModel(HookId id, ProjectSession session, Func<string, Func<Project, Project>, bool> applyEdit, IDialogService dialogs, TimeProvider? timeProvider = null)
        : base(id, session, applyEdit, dialogs, HookKind.Simple)
    {
        _clock = timeProvider ?? TimeProvider.System;
        Start();
    }

    /// <summary>
    /// What the hook does with the value a plugin returns.
    /// </summary>
    public ReturnBehavior ReturnBehavior
    {
        get => _returnBehavior;
        set
        {
            if (SetField(ref _returnBehavior, value))
            {
                NotifyArgumentsDerived();
            }
        }
    }

    /// <summary>
    /// The choices of <see cref="ReturnBehavior"/>, worded for the method of the hook. The retired <see cref="ReturnBehavior.ModifyRefArg"/> is one of them only while the hook in the
    /// project has it.
    /// </summary>
    [ObservableProperty]
    public partial IReadOnlyList<ReturnChoice> ReturnChoices { get; private set; } = _returnChoices;

    /// <summary>
    /// The choices of <see cref="ArgumentBehavior"/>.
    /// </summary>
    public static IReadOnlyList<ArgumentChoice> ArgumentChoices { get; } =
    [
        new(ArgumentBehavior.None, "None"),
        new(ArgumentBehavior.JustThis, "This"),
        new(ArgumentBehavior.JustParams, "Parameters"),
        new(ArgumentBehavior.All, "This + parameters"),
        new(ArgumentBehavior.UseArgumentString, "Custom"),
    ];

    /// <summary>
    /// Which arguments the hook passes.
    /// </summary>
    public ArgumentBehavior ArgumentBehavior
    {
        get => _argumentBehavior;
        set
        {
            if (SetField(ref _argumentBehavior, value))
            {
                NotifyArgumentsDerived();
            }
        }
    }

    /// <summary>
    /// The argument string, checked while it is typed; empty means none.
    /// </summary>
    public string? ArgumentString
    {
        get => _argumentString;
        set
        {
            if (SetField(ref _argumentString, value))
            {
                NotifyArgumentsDerived();
            }
        }
    }

    /// <summary>
    /// Whether the argument string has anything to do with the hook: its arguments or its return value come from it, or it holds text (the hook's own, or typed and not applied).
    /// </summary>
    public bool ShowsArgumentString =>
        ArgumentBehavior == ArgumentBehavior.UseArgumentString
        || ReturnBehavior == ReturnBehavior.UseArgumentString
        || !string.IsNullOrEmpty(Current.ArgumentString)
        || !SameText(ArgumentString, Current.ArgumentString);

    /// <summary>
    /// What the argument string passes, under its box; or what is wrong with it (<see cref="ArgumentHelpIsError"/>).
    /// </summary>
    public string ArgumentHelp
    {
        get
        {
            var parsed = ArgumentStringParser.Parse(ArgumentString);
            if (!parsed.Errors.IsEmpty)
            {
                return parsed.Errors[0].Message;
            }

            if (ArgumentBehavior != ArgumentBehavior.UseArgumentString)
            {
                return "Only the part after => is used unless Arguments is Custom.";
            }

            var passed = string.Join(", ", parsed.Expressions.Select(NameOf));

            return $"Passes {(passed.Length == 0 ? "nothing" : passed)}. Click a row of In scope here to add it.";
        }
    }

    /// <summary>
    /// Whether <see cref="ArgumentHelp"/> says what is wrong.
    /// </summary>
    public bool ArgumentHelpIsError => !ArgumentStringParser.Parse(ArgumentString).Errors.IsEmpty;

    /// <summary>
    /// Whether the hook is deprecated: it passes a replacement hook name and a removal date to <c>CallDeprecatedHook</c>. Ticking it (a change that is not a reload) resets
    /// <see cref="ReplacementHook"/> and <see cref="RemovalDateText"/> to the defaults, and so does unticking it.
    /// </summary>
    public bool IsDeprecated
    {
        get => _isDeprecated;
        set
        {
            if (value != _isDeprecated && !IsLoadingFields && CanEdit)
            {
                SetDeprecationText(string.Empty, DefaultDateText());
            }

            if (SetField(ref _isDeprecated, value))
            {
                NotifyDeprecationDerived();
            }
        }
    }

    /// <summary>
    /// The name of the hook that replaces this one, as typed; it is trimmed when applied and may be empty (see <see cref="ReplacementHint"/>). Used while <see cref="IsDeprecated"/>.
    /// </summary>
    public string ReplacementHook
    {
        get => _replacementHook;
        set
        {
            if (SetField(ref _replacementHook, value ?? string.Empty))
            {
                NotifyDeprecationDerived();
            }
        }
    }

    /// <summary>
    /// The day the deprecated hook is removed, as typed: <c>yyyy-MM-dd</c>. Checked while it is typed. Used while <see cref="IsDeprecated"/>.
    /// </summary>
    public string RemovalDateText
    {
        get => _removalDateText;
        set
        {
            var typed = _typedDate;
            _typedDate = null;
            if (SetField(ref _removalDateText, value ?? string.Empty))
            {
                NotifyDeprecationDerived();
            }
            else if (typed is not null)
            {
                Revalidate();
            }
        }
    }

    /// <summary>
    /// Takes what is in the date box while it is typed, before the picker has taken it: a day as <c>yyyy-MM-dd</c>, or the text that is no date. It is a pending edit at once, so that whatever
    /// commits, saves, runs or closes has it; <see cref="RemovalDateText"/> (and with it the picker, and the error of a text that is no date) follows in <see cref="TakeTypedInput"/>, so that the box
    /// is left alone while the user types. Ignored while the editor is read-only.
    /// </summary>
    /// <param name="text">What was typed.</param>
    public void TypeRemovalDate(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (!CanEdit)
        {
            return;
        }

        _typedDate = text;
        Revalidate();
    }

    /// <inheritdoc />
    public override void TakeTypedInput()
    {
        if (_typedDate is { } typed)
        {
            RemovalDateText = typed;
        }
    }

    /// <summary>
    /// What an empty <see cref="ReplacementHook"/> means; null when the hook is not deprecated or names a replacement. It is a hint, not an error: the patch engine accepts the empty name.
    /// </summary>
    public string? ReplacementHint =>
        IsDeprecated && string.IsNullOrWhiteSpace(ReplacementHook)
            ? "No replacement hook is named. That is allowed: the deprecation notice then names no replacement."
            : null;

    /// <summary>
    /// What is wrong with <see cref="RemovalDateText"/>; null when the hook is not deprecated or the text is a date.
    /// </summary>
    public string? RemovalDateError =>
        IsDeprecated && !TryParseDate(RemovalDateText, out _)
            ? "Removal date: enter a date that exists, written like 2027-03-02 (yyyy-MM-dd)."
            : null;

    /// <summary>
    /// Whether <see cref="RemovalDateError"/> has a message.
    /// </summary>
    public bool HasRemovalDateError => RemovalDateError is not null;

    private SimpleHook Current => (SimpleHook)Hook;

    private static IReadOnlyList<ReturnChoice> ReturnChoicesFor(SimpleHook hook)
    {
        var isBool = string.Equals(hook.Signature.ReturnType, "System.Boolean", StringComparison.Ordinal);

        return hook.ReturnBehavior == ReturnBehavior.ModifyRefArg
            ? isBool ? _boolChoicesWithRetired : _returnChoicesWithRetired
            : isBool ? _boolChoices : _returnChoices;
    }

    private static IReadOnlyList<ReturnChoice> Returns(string ofTheReturnType) =>
    [
        new(ReturnBehavior.Continue, "Always continue"),
        new(ReturnBehavior.ExitWhenNonNull, "Return when a plugin returns non-null"),
        new(ReturnBehavior.ExitWhenValidType, ofTheReturnType),
        new(ReturnBehavior.UseArgumentString, "Use the argument string"),
    ];

    // How the code names one expression of an argument string: the name of the parameter or the local, and the members behind it.
    private string NameOf(ArgumentExpression expression)
    {
        var head = expression.Kind switch
        {
            ArgumentKind.This => "this",
            ArgumentKind.True => "true",
            ArgumentKind.False => "false",
            ArgumentKind.Null => "null",
            ArgumentKind.Parameter => NameInScope("a", expression.Index),
            ArgumentKind.Local => NameInScope("l", expression.Index),
            _ => string.Create(CultureInfo.InvariantCulture, $"r{expression.Index}"),
        };

        return expression.Members.IsEmpty ? head : head + "." + string.Join('.', expression.Members);
    }

    private string NameInScope(string prefix, int index)
    {
        var token = prefix + index.ToString(CultureInfo.InvariantCulture);
        var rows = _scope?.Rows.Where(row => row.Token == token).ToList();

        return rows is { Count: > 0 } ? (rows.Find(static row => row.IsAvailable) ?? rows[0]).Name : token;
    }

    private void OnScopeChanged(object? sender, PropertyChangedEventArgs e) => OnPropertyChanged(nameof(ArgumentHelp));

    private void NotifyArgumentsDerived()
    {
        OnPropertyChanged(nameof(ShowsArgumentString));
        OnPropertyChanged(nameof(ArgumentHelp));
        OnPropertyChanged(nameof(ArgumentHelpIsError));
        AddArgumentCommand.NotifyCanExecuteChanged();
    }

    private bool CanAddArgument(ScopeRow? row) => CanEdit && ArgumentBehavior == ArgumentBehavior.UseArgumentString && row is { IsAvailable: true };

    /// <summary>
    /// Appends a symbol of "In scope here" to the arguments of the argument string, in front of its <c>=&gt;</c>, and applies it. Only with custom arguments.
    /// </summary>
    /// <param name="row">The row that was picked.</param>
    [RelayCommand(CanExecute = nameof(CanAddArgument))]
    private void AddArgument(ScopeRow? row)
    {
        if (!CanAddArgument(row))
        {
            return;
        }

        var text = ArgumentString ?? string.Empty;
        var arrow = text.IndexOf("=>", StringComparison.Ordinal);
        var arguments = (arrow < 0 ? text : text[..arrow]).TrimEnd(' ', '\t', '\r', '\n', ',').Trim();
        var added = arguments.Length == 0 ? row!.Token : arguments + ", " + row!.Token;
        ArgumentString = arrow < 0 ? added : added + " " + text[arrow..];
        _ = Commit();
    }

    /// <inheritdoc />
    protected override void CollectErrors(List<string> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);

        if (!SameText(ArgumentString, Current.ArgumentString))
        {
            foreach (var error in ArgumentStringParser.Parse(ArgumentString).Errors)
            {
                errors.Add($"Argument string: {error.Message}");
            }
        }

        if (RemovalDateError is { } dateError)
        {
            errors.Add(dateError);
        }
    }

    /// <inheritdoc />
    protected override bool HasPendingChanges() =>
        HasPendingCommonChanges()
        || ReturnBehavior != Current.ReturnBehavior
        || ArgumentBehavior != Current.ArgumentBehavior
        || !SameText(ArgumentString, Current.ArgumentString)
        || HasPendingDeprecation();

    /// <inheritdoc />
    protected override Func<Project, Project> CreateEdit()
    {
        // Captured now: the pending values at the time of the commit.
        var (hookName, description, category, disabled) = (HookName, Description, Category, Disabled);
        var (index, indexBase, returns, arguments, argumentString) = (InjectionIndex, IndexBase, ReturnBehavior, ArgumentBehavior, ArgumentString);
        var (deprecated, replacement) = (IsDeprecated, ReplacementHook);
        var day = TryParseDate(RemovalDateText, out var parsed) ? parsed : default;

        return project => HookEdits.UpdateSimple(project, Id, hook => hook with
        {
            HookName = hookName,
            Description = MergeText(description, hook.Description),
            Category = CategoryToStore(category, hook.Category),
            Disabled = disabled,
            InjectionIndex = index,
            IndexBase = indexBase,
            ReturnBehavior = returns,
            ArgumentBehavior = arguments,
            ArgumentString = MergeText(argumentString, hook.ArgumentString),
            Deprecation = deprecated ? MergeDeprecation(hook.Deprecation, replacement, day) : null,
        });
    }

    /// <inheritdoc />
    protected override void LoadFields(HookDefinition hook)
    {
        var simple = (SimpleHook)hook;
        ReturnBehavior = simple.ReturnBehavior;
        ArgumentBehavior = simple.ArgumentBehavior;
        ArgumentString = simple.ArgumentString;
        LoadDeprecation(simple.Deprecation);
        NotifyArgumentsDerived();
    }

    /// <inheritdoc />
    protected override void OnHookTaken()
    {
        var returns = ReturnChoicesFor(Current);
        if (!ReferenceEquals(returns, ReturnChoices))
        {
            ReturnChoices = returns;
        }

        NotifyArgumentsDerived();
    }

    /// <inheritdoc />
    protected override void OnOriginalCodeSet(MethodCodeViewModel? code)
    {
        // The help names what is passed as the code names it.
        _scope = code?.Scope;
        if (_scope is not null)
        {
            _scope.PropertyChanged += OnScopeChanged;
        }
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (_scope is not null)
        {
            _scope.PropertyChanged -= OnScopeChanged;
        }

        base.Dispose(disposing);
    }

    /// <inheritdoc />
    protected override void OnEditabilityChanged() => AddArgumentCommand.NotifyCanExecuteChanged();

    /// <inheritdoc />
    protected override void AcceptCommitted(HookDefinition hook)
    {
        // What was typed is what the hook has now, in the spelling the hook has it: the name trimmed, the date without its spaces.
        LoadDeprecation(((SimpleHook)hook).Deprecation);
    }

    /// <inheritdoc />
    protected override async Task ConvertCoreAsync()
    {
        // The pending fields were applied before this runs, so the hook is what the user sees.
        var message = Current.Deprecation is null
            ? "This hook's argument settings are removed. You can undo this."
            : "This hook's argument settings and its deprecation notice are removed. You can undo this.";
        if (!await ConfirmAsync("Convert to a Modify hook", message, "Convert") || !CanEdit)
        {
            return;
        }

        ApplyEdit($"Convert {Hook.HookName} to a Modify hook", project => HookEdits.ConvertToModify(project, Id, [], 0), reload: false);
    }

    private static bool TryParseDate(string? text, out DateTime date)
    {
        date = default;

        return text is not null && DateTime.TryParseExact(text.Trim(), _dateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    private static string DateText(DateTime date) => date.ToString(_dateFormat, CultureInfo.InvariantCulture);

    /// <summary>
    /// The notice to store for a pending one: the hook's own when nothing about it was edited, so an untouched value (a name with spaces, a date with a time of day) is never rewritten.
    /// </summary>
    private static Deprecation MergeDeprecation(Deprecation? existing, string replacement, DateTime day)
    {
        if (existing is null)
        {
            return new Deprecation(replacement.Trim(), DateTime.SpecifyKind(day.Date, DateTimeKind.Utc));
        }

        var name = string.Equals(replacement, existing.ReplacementHook, StringComparison.Ordinal) ? existing.ReplacementHook : replacement.Trim();
        var date = day.Date == existing.RemovalDate.Date
            ? existing.RemovalDate
            : DateTime.SpecifyKind(day.Date + existing.RemovalDate.TimeOfDay, existing.RemovalDate.Kind);

        return new Deprecation(name, date);
    }

    private bool HasPendingDeprecation()
    {
        var current = Current.Deprecation;
        if (!IsDeprecated)
        {
            return current is not null;
        }

        if (current is null)
        {
            return true;
        }

        return (!string.Equals(ReplacementHook, current.ReplacementHook, StringComparison.Ordinal) && !string.Equals(ReplacementHook.Trim(), current.ReplacementHook, StringComparison.Ordinal))
            || !TryParseDate(_typedDate ?? RemovalDateText, out var day)
            || day.Date != current.RemovalDate.Date;
    }

    private string DefaultDateText() => DateText(_clock.GetLocalNow().Date.AddDays(_defaultDays));

    /// <summary>
    /// Sets the three fields from the hook's notice; without one the controls show the defaults.
    /// </summary>
    private void LoadDeprecation(Deprecation? notice)
    {
        SetDeprecationText(notice?.ReplacementHook ?? string.Empty, notice is null ? DefaultDateText() : DateText(notice.RemovalDate));
        if (_isDeprecated != (notice is not null))
        {
            _isDeprecated = notice is not null;
            OnPropertyChanged(nameof(IsDeprecated));
        }

        NotifyDeprecationDerived();
    }

    /// <summary>
    /// Sets the two texts without checking the fields: the caller is about to change the switch or to load.
    /// </summary>
    private void SetDeprecationText(string replacement, string date)
    {
        if (!string.Equals(_replacementHook, replacement, StringComparison.Ordinal))
        {
            _replacementHook = replacement;
            OnPropertyChanged(nameof(ReplacementHook));
        }

        // What was typed and not taken goes too, and the box is told to show the field again.
        var typed = _typedDate;
        _typedDate = null;
        if (typed is not null || !string.Equals(_removalDateText, date, StringComparison.Ordinal))
        {
            _removalDateText = date;
            OnPropertyChanged(nameof(RemovalDateText));
        }
    }

    private void NotifyDeprecationDerived()
    {
        OnPropertyChanged(nameof(ReplacementHint));
        OnPropertyChanged(nameof(RemovalDateError));
        OnPropertyChanged(nameof(HasRemovalDateError));
    }
}
