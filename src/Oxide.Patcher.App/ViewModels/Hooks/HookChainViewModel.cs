using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.ViewModels.Hooks;

/// <summary>
/// "Hooks on this method": the hooks a method has, in the order they are applied (disabled ones where they would be), and a button that adds one after the last. A
/// hook tab and a method tab have one each. It follows the project; <see cref="Refresh"/> makes it look again at what the last patch run did not apply. Not
/// thread-safe: use it from the thread that edits the session (the UI thread). Call <see cref="Dispose"/> when the tab closes.
/// </summary>
public sealed partial class HookChainViewModel : ObservableObject, IDisposable
{
    private readonly ProjectSession _session;
    private readonly HookId? _current;
    private readonly MethodKey? _method;
    private readonly Func<HookId, bool> _hasFailed;
    private bool _disposed;

    /// <summary>
    /// The chain of a method tab.
    /// </summary>
    /// <param name="session">The open project.</param>
    /// <param name="method">The method of the tab.</param>
    /// <param name="open">Opens the tab of a hook.</param>
    /// <param name="add">Adds a hook on a method, after the last one.</param>
    /// <param name="hasFailed">Whether the last patch run did not apply a hook.</param>
    public HookChainViewModel(ProjectSession session, MethodKey method, Action<HookId> open, Func<MethodKey, Task> add, Func<HookId, bool> hasFailed)
        : this(session, method, null, open, add, hasFailed)
    {
    }

    /// <summary>
    /// The chain of a hook tab: the hooks on the method of its hook, wherever that one is moved.
    /// </summary>
    /// <param name="session">The open project.</param>
    /// <param name="current">The hook of the tab.</param>
    /// <param name="open">Opens the tab of a hook.</param>
    /// <param name="add">Adds a hook on a method, after the last one.</param>
    /// <param name="hasFailed">Whether the last patch run did not apply a hook.</param>
    public HookChainViewModel(ProjectSession session, HookId current, Action<HookId> open, Func<MethodKey, Task> add, Func<HookId, bool> hasFailed)
        : this(session, null, current, open, add, hasFailed)
    {
    }

    private HookChainViewModel(ProjectSession session, MethodKey? method, HookId? current, Action<HookId> open, Func<MethodKey, Task> add, Func<HookId, bool> hasFailed)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(open);
        ArgumentNullException.ThrowIfNull(add);
        ArgumentNullException.ThrowIfNull(hasFailed);

        _session = session;
        _method = method;
        _current = current;
        _hasFailed = hasFailed;
        OpenCommand = new RelayCommand<HookId>(open);

        // It cannot execute while it runs: asking twice adds one.
        AddCommand = new AsyncRelayCommand(() => Method() is { } shown ? add(shown) : Task.CompletedTask);
        Refresh();
        session.Changed += OnSessionChanged;
    }

    /// <summary>
    /// The hooks of the method, in the order they are applied.
    /// </summary>
    [ObservableProperty]
    public partial IReadOnlyList<ChainPill> Pills { get; private set; } = [];

    /// <summary>
    /// Whether the method has no hooks yet.
    /// </summary>
    [ObservableProperty]
    public partial bool IsEmpty { get; private set; } = true;

    /// <summary>
    /// What a hook that the hook of the tab builds on does to it; null when there is nothing to say.
    /// </summary>
    [ObservableProperty]
    public partial string? Warning { get; private set; }

    /// <summary>
    /// The hook <see cref="Warning"/> is about.
    /// </summary>
    [ObservableProperty]
    public partial HookId? WarningHook { get; private set; }

    /// <summary>
    /// The name of <see cref="WarningHook"/>.
    /// </summary>
    [ObservableProperty]
    public partial string? WarningName { get; private set; }

    /// <summary>
    /// Opens the tab of a hook.
    /// </summary>
    public IRelayCommand<HookId> OpenCommand { get; }

    /// <summary>
    /// Adds a hook on the method, applied after the last one.
    /// </summary>
    public IAsyncRelayCommand AddCommand { get; }

    /// <summary>
    /// Looks at the project again, and at which hooks failed.
    /// </summary>
    public void Refresh()
    {
        if (_disposed)
        {
            return;
        }

        List<HookDefinition> hooks = [];
        List<HookDefinition> applied = [];
        if (Method() is { } method)
        {
            hooks = [.. MethodHooks.Listed(_session, method)];
            applied = MethodHooks.Patched(_session.Resolved, method);
        }

        var pills = hooks.Select((hook, index) => PillOf(applied, hook, index)).ToList();
        if (!Pills.SequenceEqual(pills))
        {
            Pills = pills;
        }

        IsEmpty = pills.Count == 0;
        var (at, warning) = Warn(hooks);
        Warning = warning;
        WarningHook = at?.Id;
        WarningName = at?.Name;
    }

    /// <summary>
    /// Stops following the project.
    /// </summary>
    public void Dispose()
    {
        _disposed = true;
        _session.Changed -= OnSessionChanged;
    }

    private void OnSessionChanged(object? sender, SessionChange change) => Refresh();

    private MethodKey? Method()
    {
        if (_current is not { } id)
        {
            return _method;
        }

        var own = _session.Listing.Manifests.SelectMany(static manifest => manifest.Hooks).FirstOrDefault(resolved => resolved.Hook.Id == id);

        return own is null ? null : MethodKey.Of(own.Hook);
    }

    private ChainPill PillOf(List<HookDefinition> applied, HookDefinition hook, int index)
    {
        List<string> tags = [];
        if (!_session.IsSaved(hook.Id))
        {
            tags.Add("not saved");
        }

        if (hook.Disabled)
        {
            tags.Add("disabled");
        }

        if (hook.Flagged)
        {
            tags.Add("flagged");
        }

        if (_hasFailed(hook.Id))
        {
            tags.Add("failed");
        }

        var kind = HookEdits.KindOf(hook);
        var isThis = hook.Id == _current;
        var position = applied.FindIndex(each => each.Id == hook.Id);
        var when = position < 0 ? "not applied" : position == 0 ? "applied first" : "applied after " + applied[position - 1].Name;

        return new ChainPill(hook.Id, index + 1, kind, hook.Name, isThis, tags)
        {
            Hint = isThis ? "The hook you are editing" : $"Open {hook.Name} ({NameOf(kind)}, {when})",
        };
    }

    private static string NameOf(HookKind kind) => kind switch
    {
        HookKind.InitializeOxide => "Initialize Oxide",
        HookKind.CSharp => "C#",
        _ => kind.ToString(),
    };

    // What the bases of the hook of the tab do to it. A disabled base is not found by the engine: the hook stands alone, and what is above it does not reach it.
    private (HookDefinition? Base, string? Warning) Warn(List<HookDefinition> hooks)
    {
        if (hooks.Find(hook => hook.Id == _current) is not { } own)
        {
            return (null, null);
        }

        var visited = new HashSet<string>(StringComparer.Ordinal) { own.Name };
        for (var current = own; current.BaseHookName is { Length: > 0 } name && visited.Add(name);)
        {
            if (hooks.Find(hook => string.Equals(hook.Name, name, StringComparison.Ordinal)) is not { } parent)
            {
                break;
            }

            if (parent.Disabled)
            {
                return own.Disabled || own.Flagged ? (null, null) : (parent, $"{parent.Name} is disabled. This hook is still applied, without it.");
            }

            if (parent.Flagged)
            {
                return (parent, $"{parent.Name} is flagged. This hook builds on it, so a patch run skips this hook too.");
            }

            current = parent;
        }

        return (null, null);
    }
}
