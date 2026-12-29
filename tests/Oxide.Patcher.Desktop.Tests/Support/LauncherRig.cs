using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.ViewModels.Launcher;

namespace Oxide.Patcher.Desktop.Tests.Support;

/// <summary>
/// An <see cref="IRecentProjectsStore"/> kept in memory, newest first.
/// </summary>
internal sealed class FakeRecentStore : IRecentProjectsStore
{
    public List<RecentProject> Projects { get; } = [];

    /// <summary>
    /// How many times <see cref="LoadAsync"/> was called.
    /// </summary>
    public int LoadCount { get; private set; }

    public ValueTask<IReadOnlyList<RecentProject>> LoadAsync(CancellationToken ct)
    {
        LoadCount++;

        return ValueTask.FromResult<IReadOnlyList<RecentProject>>([.. Projects]);
    }

    public ValueTask AddAsync(RecentProject project, CancellationToken ct)
    {
        Projects.RemoveAll(existing => string.Equals(existing.Path, project.Path, StringComparison.OrdinalIgnoreCase));
        Projects.Insert(0, project);

        return ValueTask.CompletedTask;
    }

    public ValueTask RemoveAsync(string path, CancellationToken ct)
    {
        Projects.RemoveAll(existing => string.Equals(existing.Path, path, StringComparison.OrdinalIgnoreCase));

        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// An <see cref="IFilePickerService"/> that counts the open requests and is cancelled every time.
/// </summary>
internal sealed class RecordingFilePicker : IFilePickerService
{
    public int OpenCalls { get; private set; }

    public ValueTask<string?> PickOpenFileAsync(string title, IReadOnlyList<FileTypeFilter> filters)
    {
        OpenCalls++;

        return ValueTask.FromResult<string?>(null);
    }

    public ValueTask<string?> PickSaveFileAsync(string title, string suggestedName, IReadOnlyList<FileTypeFilter> filters) => ValueTask.FromResult<string?>(null);

    public ValueTask<string?> PickFolderAsync(string title) => ValueTask.FromResult<string?>(null);
}

/// <summary>
/// An <see cref="IWindowService"/> that records the sessions it was asked to open.
/// </summary>
internal sealed class RecordingWindowService : IWindowService
{
    public List<ProjectSession> Opened { get; } = [];

    public List<ProjectSession> Closed { get; } = [];

    public void ShowLauncher()
    {
    }

    public void OpenEditor(ProjectSession session) => Opened.Add(session);

    public void CloseEditor(ProjectSession session) => Closed.Add(session);
}

/// <summary>
/// A <see cref="TimeProvider"/> with a fixed time and a UTC local time zone, so that the cards' texts and the renders do not change.
/// </summary>
internal sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public override DateTimeOffset GetUtcNow() => now;
}

/// <summary>
/// Collects the errors WPF traces for data bindings (a path that does not exist, a converter that fails) on the thread that created it. While it is attached the binding trace switch is at
/// <see cref="SourceLevels.Error"/>; disposing restores the switch and removes the listener. Attach it before the window is created: bindings are evaluated while it loads.
/// </summary>
internal sealed class BindingErrorListener : TraceListener
{
    private readonly int _threadId = Environment.CurrentManagedThreadId;
    private readonly SourceLevels _previousLevel;
    private readonly List<string> _errors = [];

    public BindingErrorListener()
    {
        // Without Refresh the trace source of the bindings stays switched off for the process (WPF decides once whether to trace).
        PresentationTraceSources.Refresh();
        _previousLevel = PresentationTraceSources.DataBindingSource.Switch.Level;
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Error;
        _ = PresentationTraceSources.DataBindingSource.Listeners.Add(this);
    }

    /// <summary>
    /// The traced error messages.
    /// </summary>
    public IReadOnlyList<string> Errors
    {
        get
        {
            lock (_errors)
            {
                return [.. _errors];
            }
        }
    }

    public override void Write(string? message) => Add(message);

    public override void WriteLine(string? message) => Add(message);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            PresentationTraceSources.DataBindingSource.Listeners.Remove(this);
            PresentationTraceSources.DataBindingSource.Switch.Level = _previousLevel;
        }

        base.Dispose(disposing);
    }

    private void Add(string? message)
    {
        if (Environment.CurrentManagedThreadId != _threadId || string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        lock (_errors)
        {
            // The framework's own date picker: the text box of its template binds its automation name, label and help text to the DatePicker above it, and reports that it has none while
            // the template is built or taken down. It is not a binding of ours (the picker's own names are set); the header line that came before the message goes with it.
            if (message.Contains("target element is 'DatePickerTextBox'", StringComparison.Ordinal) && message.Contains("AncestorType='System.Windows.Controls.DatePicker'", StringComparison.Ordinal))
            {
                if (_errors.Count > 0 && _errors[^1].StartsWith("System.Windows.Data Error:", StringComparison.Ordinal) && _errors[^1].TrimEnd().EndsWith(':'))
                {
                    _errors.RemoveAt(_errors.Count - 1);
                }

                return;
            }

            _errors.Add(message);
        }
    }
}

/// <summary>
/// A launcher window over a view-model with fake services, shown and loaded, for the tests of the launcher.
/// </summary>
internal sealed class LauncherRig : IDisposable
{
    /// <summary>
    /// The fixed time of the clock, so that the cards say the same thing every run.
    /// </summary>
    public static readonly DateTimeOffset Now = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private LauncherRig(FakeRecentStore store, RecordingFilePicker picker, RecordingWindowService windows, FakeDialogService dialogs, LauncherViewModel viewModel, LauncherWindow window)
    {
        Store = store;
        Picker = picker;
        Windows = windows;
        Dialogs = dialogs;
        ViewModel = viewModel;
        Window = window;
    }

    public FakeRecentStore Store { get; }

    public RecordingFilePicker Picker { get; }

    public RecordingWindowService Windows { get; }

    public FakeDialogService Dialogs { get; }

    public LauncherViewModel ViewModel { get; }

    public LauncherWindow Window { get; }

    /// <summary>
    /// Creates the window (themed like the application), shows it and waits until the recent list is loaded and drawn.
    /// </summary>
    public static async Task<LauncherRig> ShowAsync(params RecentProject[] projects)
    {
        var store = new FakeRecentStore();
        store.Projects.AddRange(projects);
        var picker = new RecordingFilePicker();
        var windows = new RecordingWindowService();
        var dialogs = new FakeDialogService();
        var viewModel = new LauncherViewModel(store, picker, dialogs, windows, new FixedClock(Now));
        var window = new LauncherWindow(viewModel);
        WindowHelpers.ApplyTheme(window);
        WindowHelpers.AllowAnySize(window);
        window.Show();
        await StaRunner.WaitUntilAsync(() => store.LoadCount > 0 && viewModel.Projects.Count == projects.Length && !viewModel.IsBusy);
        await SettleAsync(window);

        return new LauncherRig(store, picker, windows, dialogs, viewModel, window);
    }

    /// <summary>
    /// Lets bindings, templates and layout finish.
    /// </summary>
    public static Task SettleAsync(Window window)
    {
        window.UpdateLayout();
        window.Dispatcher.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();

        return Task.CompletedTask;
    }

    /// <summary>
    /// A recent project opened <paramref name="minutesAgo"/> minutes before <see cref="Now"/>.
    /// </summary>
    public static RecentProject Recent(string path, string name, int minutesAgo = 5, int? hooks = 2) => new(path, name, Now.AddMinutes(-minutesAgo), hooks);

    public void Dispose()
    {
        Window.Close();
    }
}
