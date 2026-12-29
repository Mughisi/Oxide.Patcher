using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.ViewModels.Patching;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.ViewModels.Shell;

// Generate docs: asks where docs.json goes, runs the docs runner and says what it wrote. It never runs while a patch run or another docs run is going, and a patch run is refused while it goes.
public sealed partial class EditorViewModel
{
    private const string _docsTitle = "Generate docs";
    private const string _docsFileName = "docs.json";
    private const string _docsRunningMessage = "Docs are being generated.";
    private const string _docsStage = "Generating docs...";
    private const string _docsNotJsonMessage = "The docs file must be a .json file.";

    // The run that owns the docs state; null when none. Disposed by the method that made it.
    private CancellationTokenSource? _docsRun;
    private string? _lastDocsPath;

    /// <summary>
    /// True from the moment a docs run is started (the file picker is open) until it has ended.
    /// </summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(GenerateDocsCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelDocsCommand))]
    public partial bool IsGeneratingDocs { get; private set; }

    /// <summary>
    /// That a docs run is going (<c>Generating docs...</c>, with the steps of the current pass when it reports them; <c>Cancelling...</c> after Cancel); empty when none is running.
    /// </summary>
    [ObservableProperty]
    public partial string DocsStage { get; private set; } = string.Empty;

    private bool CanGenerateDocs() => !IsBusy && !IsGeneratingDocs && !PatchRun.IsRunning && PatchRun.DisabledReason is null;

    /// <summary>
    /// Writes the project's hook documentation (<c>docs.json</c>) to a <c>.json</c> file the user picks, asking before one is replaced. Pending text is committed first.
    /// It is refused while a patch run, docs run or save is going or settings are missing, and ends with a <see cref="Notice"/> or an <see cref="Error"/>.
    /// </summary>
    /// <returns>A task that completes when the run has ended.</returns>
    [RelayCommand(CanExecute = nameof(CanGenerateDocs), AllowConcurrentExecutions = true)]
    private async Task GenerateDocsAsync()
    {
        if (_disposed)
        {
            return;
        }

        var refusal = PatchRun.IsRunning ? "A patch run is in progress."
            : IsGeneratingDocs ? "Docs are already being generated."
            : IsBusy ? _busyMessage
            : null;
        if (refusal is not null)
        {
            Notice = null;
            Error = refusal;

            return;
        }

        ClearMessages();
        // Never Busy: a save was refused above. A value that cannot be applied stays pending, as for Patch.
        _ = CommitPendingEdits();

        // What was committed can have changed the folders: look at the disk again, as Patch does.
        PatchRun.Refresh();
        if (PatchRun.DisabledReason is { } reason)
        {
            Error = reason;

            return;
        }

        // The slot is taken before the picker, so nothing else starts while it is open.
        using var run = new CancellationTokenSource();
        _docsRun = run;
        IsGeneratingDocs = true;
        try
        {
            await RunDocsAsync(run);
        }
        catch (OperationCanceledException) when (run.IsCancellationRequested)
        {
            if (!_disposed)
            {
                Error = null;
                Notice = "Docs generation was cancelled.";
            }
        }
#pragma warning disable CA1031 // Any exception of the runner ends the run with a message: it reads and rewrites assemblies and writes a file, so it can fail in ways nobody can list, and the command must show that, not take the application down.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            if (!_disposed)
            {
                Error = OneLine(ex.Message);
            }
        }
        finally
        {
            _docsRun = null;
            DocsStage = string.Empty;
            IsGeneratingDocs = false;
        }
    }

    /// <summary>
    /// Asks for the file (and before replacing one), runs the runner and says what was written; does nothing when the user backs out.
    /// </summary>
    private async Task RunDocsAsync(CancellationTokenSource run)
    {
        var suggested = _lastDocsPath is null ? _docsFileName : Path.GetFileName(_lastDocsPath);
        var path = await _filePicker.PickSaveFileAsync(_docsTitle, suggested, [new FileTypeFilter("Docs file", "*.json")]);
        if (path is null || _disposed)
        {
            return;
        }

        run.Token.ThrowIfCancellationRequested();

        var extension = Path.GetExtension(path);
        if (extension.Length == 0)
        {
            path += ".json";
        }
        else if (!string.Equals(extension, ".json", StringComparison.OrdinalIgnoreCase))
        {
            Error = _docsNotJsonMessage;

            return;
        }

        if (File.Exists(path))
        {
            var replace = await _dialogs.ConfirmAsync(_docsTitle, $"{Path.GetFileName(path)} already exists. Replace it?", "Replace", "Cancel");
            if (!replace || _disposed)
            {
                return;
            }

            run.Token.ThrowIfCancellationRequested();
        }

        _lastDocsPath = path;
        DocsStage = _docsStage;
        var resolved = Session.Resolved;
        var request = new DocsRunRequest(resolved, Session.ResolveFolder(resolved.Project.TargetDirectory), null, path);
        var progress = new Progress<PatchProgress>(report =>
        {
            // Reports arrive later than they are made: those of a run that is over or cancelled are dropped.
            if (ReferenceEquals(_docsRun, run) && !run.IsCancellationRequested)
            {
                // The engine's stage names are those of a patch ("Writing"); nothing is written into the game here. Only the wait for the folder is said as it is.
                DocsStage = report.Stage == GameFolderLock.WaitingStage ? report.Stage
                    : report.Total > 0 ? $"{_docsStage} ({report.Done}/{report.Total})" : _docsStage;
            }
        });

        var result = await _docsRunner.RunAsync(request, progress, run.Token);
        if (!_disposed)
        {
            Error = null;
            var hooks = result.HookCount == 1 ? "1 hook" : $"{result.HookCount} hooks";
            var errors = result.HooksWithErrors == 0 ? "none with errors" : $"{result.HooksWithErrors} with errors (see the file)";
            Notice = $"Wrote {Path.GetFileName(result.OutputPath)}: {hooks}, {errors}";
        }
    }

    /// <summary>
    /// Cancels the docs run that is going; no file is written then.
    /// </summary>
    [RelayCommand(CanExecute = nameof(IsGeneratingDocs))]
    private void CancelDocs()
    {
        if (_docsRun is { } run)
        {
            run.Cancel();
            DocsStage = "Cancelling...";
        }
    }

    // The docs command depends on what the patch run publishes (whether it is running and why it is disabled), and so do the status chip and the status bar.
    private void OnPatchRunPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        RaiseRunSummary(e);
        if (e.PropertyName is nameof(PatchRunViewModel.IsRunning) or nameof(PatchRunViewModel.DisabledReason))
        {
            GenerateDocsCommand.NotifyCanExecuteChanged();
        }
    }
}
