using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Launcher;
using Oxide.Patcher.App.ViewModels.Patching;
using Oxide.Patcher.App.ViewModels.Review;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.ViewModels.Shell;

// The game update review: the check after the project is opened, its tab and banner, and how it keeps out of the way of saving, patching and closing.
public sealed partial class EditorViewModel
{
    private const string _reviewTitle = "Game update review";
    private const string _preparingRunMessage = "The new game files are being prepared. Run the patch again when that has finished.";
    private const string _runningPreparationMessage = "A patch run is in progress. Prepare the new build when it has finished.";
    private const string _closingAfterPreparationMessage = "Closing once the new game files are prepared...";

    // True while a close waits for a preparation, so that a second close does not wait beside it and ask again.
    private bool _awaitingPreparation;

    // Completed when the editor stops being busy, for a close that waits for that.
    private TaskCompletionSource? _freed;

    /// <summary>
    /// The review of the project after a game update.
    /// </summary>
    public UpdateReviewViewModel Review { get; }

    /// <summary>
    /// The check that runs on its own once the project is open. It runs when the game folder and the Oxide.Core file are there; otherwise the task is complete.
    /// A network folder is asked for them off the UI thread. A check that fails says so in <see cref="UpdateReviewViewModel.Message"/> and does not fail the task.
    /// </summary>
    public Task StartupCheck { get; }

    /// <summary>
    /// What the review wants the user to know while its tab is not in front: that the game files have changed, or how many hooks no longer match them; null when
    /// there is nothing to say, and when the game folder is not the one that was checked.
    /// </summary>
    public string? ReviewBanner => SelectedTab?.Id == TabId.UpdateReview || !Review.IsOfCurrentFolder
        ? null
        : Review.State switch
        {
            ReviewState.NeedsNewFiles => "The game files have changed.",
            ReviewState.Ready => Review.CountUnmatched() switch
            {
                0 => null,
                1 => "1 hook no longer matches the new game files.",
                var count => $"{count} hooks no longer match the new game files.",
            },
            _ => null,
        };

    /// <summary>
    /// Brings the tab of the game update review to the front, opening it first when it is not open.
    /// </summary>
    [RelayCommand]
    private void OpenUpdateReview()
    {
        var tab = Tabs.FirstOrDefault(static existing => existing.Id == TabId.UpdateReview);
        if (tab is null)
        {
            tab = new EditorTab(TabId.UpdateReview, _reviewTitle, Review);
            Tabs.Add(tab);
        }

        SelectedTab = tab;
    }

    /// <summary>
    /// Brings the tab of the review to the front and checks the project against the game files, as the user asked. While files are prepared, which ends with a check,
    /// only the tab comes forward.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task CheckForGameUpdateAsync()
    {
        OpenUpdateReview();
        if (Review.CheckCommand.CanExecute(null))
        {
            await Review.CheckCommand.ExecuteAsync(null);
        }
    }

    private UpdateReviewViewModel CreateReview(IUpdateCheckService? checks, IOriginalsRefresher? refresher, IReviewCodeService? reviewCode, ILogger? logger)
    {
        var review = new UpdateReviewViewModel(
            Session,
            checks ?? new UnavailableUpdateCheckService(),
            refresher ?? new OriginalsRefresher(_clock),
            reviewCode ?? new UnavailableReviewCodeService(),
            _previews,
            _assemblies,
            _code,
            _dialogs,
            ApplyReviewEdit,
            id => OpenHookCommand.Execute(id))
        {
            BeforeCheck = CommitBeforeCheck,
            BeforeDecision = CommitBeforeDecisionAsync,
            BeforePreparation = CommitBeforePreparation,
            SaveBeforePreparation = SaveBeforePreparationAsync,
            Logger = logger ?? NullLogger.Instance,
        };
        review.PropertyChanged += OnReviewPropertyChanged;

        return review;
    }

    // The edits of a check can come long after the command that started it, or with none: they leave what the last command said, and a save that keeps them from
    // being made is not an error of its own.
    private bool ApplyReviewEdit(string description, Func<Project, Project> edit)
    {
        if (IsBusy)
        {
            return false;
        }

        var (error, notice) = (Error, Notice);
        var changed = ApplyEdit(description, edit);
        Error ??= error;
        Notice ??= notice;

        return changed;
    }

    // A network folder is not looked at by PatchRun, and one that does not answer takes long to say so: it is asked here, off the UI thread.
    private async Task RunStartupCheckAsync(IFileSystemProbe probe)
    {
        var project = Session.Project;
        var folder = Session.ResolveFolder(project.TargetDirectory);
        if (ProjectCardViewModel.IsNetworkOrDevicePath(folder))
        {
            var core = PatchRunViewModel.OxideCoreFile(project, folder);
            if (!await Task.Run(() => probe.FileExists(core)) || _disposed || Review.State != ReviewState.NotChecked)
            {
                return;
            }
        }

        await Review.StartCheckAsync();
    }

    // The review works on the project the user sees, like a patch run: what is typed goes in first.
    private bool CommitBeforeCheck()
    {
        if (_closing)
        {
            return false;
        }

        if (!IsBusy || !AnythingPending())
        {
            ClearMessages();
        }

        return CommitPendingEdits() != PendingEditsOutcome.Busy;
    }

    // Files are not replaced under a save, whose end can close the window, or under a patch run, which reads and writes them.
    private bool CommitBeforePreparation()
    {
        if (IsBusy)
        {
            Error = _busyMessage;

            return false;
        }

        if (PatchRun.IsRunning || PatchRun.HasInPlaceRun)
        {
            Error = _runningPreparationMessage;

            return false;
        }

        return CommitBeforeCheck();
    }

    // The save of the Save command, for a preparation that must not replace files before the project is on disk.
    private async Task<SaveOutcome> SaveBeforePreparationAsync()
    {
        if (IsBusy)
        {
            Error = _busyMessage;

            return SaveOutcome.Failed(_busyMessage);
        }

        var outcome = SaveOutcome.Failed("A value that cannot be applied has to be corrected first.");
        await RunAsync(async settled => await GuardedAsync(settled, "Save project", async () => outcome = await _saveFlow.SaveAsync(CancellationToken.None)));

        return outcome;
    }

    // A decision changes hooks, and their editors then show the new values: a value that could not be applied would be lost, so it stops the decision as it stops a
    // save.
    private async Task<bool> CommitBeforeDecisionAsync()
    {
        if (_closing)
        {
            return false;
        }

        if (IsBusy)
        {
            Error = _busyMessage;

            return false;
        }

        ClearMessages();
        if (CommitPendingEdits() == PendingEditsOutcome.Committed && !Tabs.Any(static tab => tab.Content is HookEditorViewModel { HoldsText: true }))
        {
            return true;
        }

        await RefusePendingAsync(_reviewTitle);

        return false;
    }

    partial void OnIsBusyChanged(bool value)
    {
        if (value || _disposed)
        {
            return;
        }

        // First the flags a check could not add while the editor was busy: a close that waits is to see them.
        _ = Review.ApplyPendingFlagsAsync();
        _freed?.TrySetResult();
        _freed = null;
    }

    // Files that are being replaced are left to finish, and before the project is judged: a preparation still edits it. False when this close is not the one to go on.
    private async Task<bool> WaitForPreparationAsync()
    {
        if (_awaitingPreparation)
        {
            return false;
        }

        if (Review.PrepareNewFilesCommand.ExecutionTask is not { IsCompleted: false } preparation)
        {
            return true;
        }

        _awaitingPreparation = true;
        Notice = _closingAfterPreparationMessage;

        // Not awaited for its result: a preparation that fails ends the wait all the same.
        await Task.WhenAny(preparation);

        // A save may have started meanwhile; a close cannot go on beside it, so it goes on after it.
        while (IsBusy && !_disposed)
        {
            _freed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await _freed.Task;
        }

        _awaitingPreparation = false;

        return !_disposed;
    }

    private void OnReviewPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(UpdateReviewViewModel.State))
        {
            OnPropertyChanged(nameof(ReviewBanner));
        }
    }
}
