using System.Collections.Immutable;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Oxide.Patcher.App;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Desktop.Services;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Serialization.Projects;
using Oxide.Patcher.Verification.Models;

namespace Oxide.Patcher.Desktop.Tests.Support;

/// <summary>
/// An <see cref="IDialogService"/> that records what it was asked and answers from preset values; the error dialog can be held open by a task.
/// </summary>
internal sealed class FakeDialogService : IDialogService
{
    public bool ConfirmAnswer { get; set; } = true;

    public SaveChoice SaveAnswer { get; set; } = SaveChoice.Save;

    /// <summary>
    /// When set, <see cref="ShowErrorAsync"/> does not complete until this task does (a dialog that is still open).
    /// </summary>
    public Task? ErrorGate { get; set; }

    /// <summary>
    /// When set, <see cref="AskToSaveAsync"/> does not answer until this task completes (the question is still open).
    /// </summary>
    public Task? SaveGate { get; set; }

    /// <summary>
    /// When set, <see cref="AskToSaveAsync"/> throws it.
    /// </summary>
    public Exception? SaveFailure { get; set; }

    public List<string> SaveQuestions { get; } = [];

    public List<(string Title, string Message)> Errors { get; } = [];

    public ValueTask<bool> ConfirmAsync(string title, string message, string accept, string cancel, ConfirmDefault defaultChoice = ConfirmDefault.Accept) => ValueTask.FromResult(ConfirmAnswer);

    public async ValueTask<SaveChoice> AskToSaveAsync(string documentName)
    {
        SaveQuestions.Add(documentName);
        if (SaveFailure is { } failure)
        {
            throw failure;
        }

        if (SaveGate is { } gate)
        {
            await gate;
        }

        return SaveAnswer;
    }

    public ValueTask<bool> PromptConvertAsync(ConvertDialogViewModel dialog) => ValueTask.FromResult(true);

    public ValueTask ShowErrorAsync(string title, string message)
    {
        Errors.Add((title, message));

        return ErrorGate is { } gate ? new ValueTask(gate) : ValueTask.CompletedTask;
    }

    public ValueTask ShowDetailsAsync(string title, string message, IReadOnlyList<string> details) => ValueTask.CompletedTask;

    public ValueTask<bool> ConfirmDetailsAsync(string title, string message, IReadOnlyList<string> details, string accept, string cancel) => ValueTask.FromResult(ConfirmAnswer);
}

/// <summary>
/// An <see cref="IUpdateCheckService"/> that finds nothing, unless it is given assemblies whose game files have changed. Nothing is read.
/// </summary>
internal sealed class FakeUpdateCheck(params string[] changed) : IUpdateCheckService
{
    public Task<UpdateCheckResult> CheckAsync(UpdateCheckRequest request, IProgress<PatchProgress>? progress, CancellationToken ct) =>
        Task.FromResult(new UpdateCheckResult(new ReviewReport([], [.. changed], []), [], []));
}

/// <summary>
/// An <see cref="IOriginalsRefresher"/> that writes nothing and does not return until <see cref="Release"/> is called.
/// </summary>
internal sealed class HeldOriginalsRefresher : IOriginalsRefresher
{
    private readonly TaskCompletionSource<ImmutableArray<RefreshedOriginal>> _held = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Release() => _held.TrySetResult([]);

    public Task<ImmutableArray<RefreshedOriginal>> RefreshAsync(string gameFolder, ImmutableArray<string> assemblies, CancellationToken ct) => _held.Task;
}

/// <summary>
/// An <see cref="IFilePickerService"/> that is cancelled every time.
/// </summary>
internal sealed class CancelledFilePicker : IFilePickerService
{
    public ValueTask<string?> PickOpenFileAsync(string title, IReadOnlyList<FileTypeFilter> filters) => ValueTask.FromResult<string?>(null);

    public ValueTask<string?> PickSaveFileAsync(string title, string suggestedName, IReadOnlyList<FileTypeFilter> filters) => ValueTask.FromResult<string?>(null);

    public ValueTask<string?> PickFolderAsync(string title) => ValueTask.FromResult<string?>(null);
}

/// <summary>
/// An <see cref="IAppLifetime"/> that counts the exits.
/// </summary>
internal sealed class FakeAppLifetime : IAppLifetime
{
    public int ExitCount { get; private set; }

    public void Exit() => ExitCount++;
}

/// <summary>
/// No window is active: dialogs are centred on the screen and need no <see cref="Application"/>.
/// </summary>
internal sealed class NoActiveWindow : IActiveWindowProvider
{
    public Window? GetActiveWindow() => null;
}

/// <summary>
/// An <see cref="ILogger"/> that keeps its entries.
/// </summary>
internal sealed class ListLogger : ILogger
{
    public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Entries.Add((logLevel, formatter(state, exception), exception));
}

/// <summary>
/// Builds the container of the desktop application over fakes, and small projects on disk.
/// </summary>
internal static class TestApp
{
    public const string AssemblyFile = "Assembly-CSharp.dll";

    private static readonly MethodSignature _hurt = new(MethodExposure.Public, "System.Void", "Hurt", ["System.Single"]);

    /// <summary>
    /// The paths of the app over a temporary folder: settings and logs are under it.
    /// </summary>
    public static WindowsAppPaths Paths(TempDirectory temp) =>
        new(name => name switch
        {
            WindowsAppPaths.SettingsVariable => temp.Combine("settings"),
            WindowsAppPaths.LogsVariable => temp.Combine("logs"),
            _ => null,
        }, _ => throw new InvalidOperationException("The user's folders must not be used by a test."));

    /// <summary>
    /// The real services of the application layer and the real window service over fake dialogs, picker and lifetime, with the dispatcher of the calling thread.
    /// Whatever <paramref name="configure"/> registers first wins (the registrations of the shell are <c>TryAdd</c>).
    /// </summary>
    public static ServiceProvider Services(TempDirectory temp, FakeDialogService? dialogs = null, FakeAppLifetime? lifetime = null, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IAppPaths>(Paths(temp));
        services.AddSingleton<IDialogService>(dialogs ?? new FakeDialogService());
        services.AddSingleton<IFilePickerService>(new CancelledFilePicker());
        services.AddSingleton<IAppLifetime>(lifetime ?? new FakeAppLifetime());
        services.AddSingleton<IActiveWindowProvider>(new NoActiveWindow());
        configure?.Invoke(services);
        services.TryAddSingleton<IUpdateCheckService>(new FakeUpdateCheck());
        services.AddPatcherApp();
        services.AddDesktopShell(Dispatcher.CurrentDispatcher);

        return services.BuildServiceProvider();
    }

    private static SimpleHook Hook(string name) =>
        new(HookId.From(AssemblyFile, "BasePlayer", _hurt, name), name, name, null, null, AssemblyFile, "BasePlayer", _hurt, "hash=", false, null, null, 0, null)
        {
            InjectionIndex = 1,
            ReturnBehavior = ReturnBehavior.ExitWhenValidType,
            ArgumentBehavior = ArgumentBehavior.All,
        };

    /// <summary>
    /// Writes a one-layer project with two hooks as <c>name.opproj</c> in <paramref name="folder"/> and returns its path.
    /// </summary>
    public static async Task<string> WriteProjectAsync(string folder, string name, string gameFolder = @"C:\Game\Managed")
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name + ".opproj");
        var layer = new Layer("main", LayerRole.Custom, false, "build-1", [new Manifest(AssemblyFile, [Hook("OnPlayerHurt"), Hook("OnPlayerKilled")], [], [])]);
        await ProjectFile.SaveAsync(path, new Project(name, gameFolder, null, ImmutableArray.Create(layer)), CancellationToken.None);

        return path;
    }

    public static async Task<ProjectSession> OpenSessionAsync(string folder, string name, string gameFolder = @"C:\Game\Managed") =>
        await ProjectSession.OpenAsync(await WriteProjectAsync(folder, name, gameFolder), CancellationToken.None);
}
