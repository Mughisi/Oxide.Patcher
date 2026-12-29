using System.Collections.Immutable;
using System.Globalization;
using Oxide.Patcher.App.Editing.Exceptions;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.Legacy;

namespace Oxide.Patcher.App.Editing;

/// <summary>
/// The questions and steps of saving a project and exporting it as a legacy <c>.opj</c>: the file pickers, the confirmations, the writes through <see cref="ProjectSession"/>
/// and the account of what an export left out or changed. It keeps no state; <see cref="EditorViewModel"/> calls it and shows the outcome.
/// </summary>
/// <remarks>Not thread-safe: use it from the UI thread, like the session.</remarks>
public sealed class ProjectSaveFlow
{
    private static readonly IReadOnlyList<FileTypeFilter> _projectFilters = [new("Oxide Patcher projects", "*.opproj")];
    private static readonly IReadOnlyList<FileTypeFilter> _legacyFilters = [new("Legacy Oxide Patcher projects", "*.opj")];

    private static readonly StringComparison _pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly ProjectSession _session;
    private readonly IDialogService _dialogs;
    private readonly IFilePickerService _pickers;
    private readonly IRecentProjectsStore? _recent;
    private readonly TimeProvider _time;

    /// <summary>
    /// Creates the flow of <paramref name="session"/>.
    /// </summary>
    /// <param name="session">The open project.</param>
    /// <param name="dialogs">Asks the confirmations.</param>
    /// <param name="pickers">Asks for the files to save and export to.</param>
    /// <param name="recent">The recent projects list, which a file written by Save As is added to; null keeps no list.</param>
    /// <param name="timeProvider">The clock that dates the entry; null uses <see cref="TimeProvider.System"/>.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    public ProjectSaveFlow(ProjectSession session, IDialogService dialogs, IFilePickerService pickers, IRecentProjectsStore? recent = null, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(dialogs);
        ArgumentNullException.ThrowIfNull(pickers);

        _session = session;
        _dialogs = dialogs;
        _pickers = pickers;
        _recent = recent;
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Saves in place, or asks for a file when the project cannot be saved in place (it was opened from a bare legacy <c>.opj</c>, or has no file).
    /// </summary>
    /// <param name="ct">Cancels the write before it starts.</param>
    /// <returns>Completed when the project was saved.</returns>
    public async Task<SaveOutcome> SaveAsync(CancellationToken ct)
    {
        if (_session.OpenedAsLayerOnly || _session.FilePath is null)
        {
            return await SaveAsAsync(ct);
        }

        if (!await ConfirmLossAsync("Save project"))
        {
            return SaveOutcome.Cancelled;
        }

        var path = _session.FilePath;

        return await TrySaveAsync(overwrite => overwrite ? _session.SaveAsAsync(path, overwriteExistingLayerFiles: true, ct) : _session.SaveAsync(ct));
    }

    /// <summary>
    /// Asks for a project file and saves there. The file goes to the top of the recent projects list, as opening it would put it there.
    /// </summary>
    /// <param name="ct">Cancels the write before it starts.</param>
    /// <returns>Completed when the project was saved; not completed when the user backed out or the save failed.</returns>
    public async Task<SaveOutcome> SaveAsAsync(CancellationToken ct)
    {
        var picked = await _pickers.PickSaveFileAsync("Save project as", FileNameFor(_session.DisplayName, ".opproj"), _projectFilters);
        if (picked is null)
        {
            return SaveOutcome.Cancelled;
        }

        var path = WithExtension(picked, ".opproj");
        if (path is null)
        {
            return SaveOutcome.Failed("A project is saved as .opproj: choose a file name that ends in .opproj.");
        }

        // The picker may not have prompted for this name (the extension was added above), so the check is ours. Saving over the project's own file is no replacement.
        var fullPath = Path.GetFullPath(path);
        if (File.Exists(fullPath) && !string.Equals(fullPath, _session.FilePath, _pathComparison))
        {
            var existsMessage = $"{Path.GetFileName(fullPath)} already exists in {Path.GetDirectoryName(fullPath)}. Replace it? (the previous file is kept once as .bak)";
            if (!await _dialogs.ConfirmAsync("Save project as", existsMessage, "Replace", "Cancel"))
            {
                return SaveOutcome.Cancelled;
            }
        }

        var rewritten = _session.LayerFilesRewrittenBySaveAs(path);
        if (rewritten.Count > 0)
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(path));
            var names = string.Join(", ", rewritten.Select(static file => Path.GetFileName(file)));
            var message = $"Saving to {folder} also rewrites {rewritten.Count} layer file(s) that the original project uses: {names}. Continue?";
            if (!await _dialogs.ConfirmAsync("Save project as", message, "Continue", "Cancel"))
            {
                return SaveOutcome.Cancelled;
            }
        }

        if (!await ConfirmLossAsync("Save project as"))
        {
            return SaveOutcome.Cancelled;
        }

        var outcome = await TrySaveAsync(overwrite => _session.SaveAsAsync(path, overwrite, ct));

        return outcome.Completed ? await AddToRecentAsync(outcome, fullPath) : outcome;
    }

    /// <summary>
    /// What the loader skipped is not in memory, so writing the files takes it out of them: that is asked first, with the reasons, and no is the default. Nothing is asked once a save
    /// has written the files.
    /// </summary>
    private async ValueTask<bool> ConfirmLossAsync(string title) =>
        _session.LostBySaving.IsEmpty
        || await _dialogs.ConfirmDetailsAsync(
            title,
            "Part of the project could not be loaded and will not be in the saved files. Save anyway?",
            [.. _session.LostBySaving.Select(LoadProblems.Describe)],
            "Save",
            "Cancel");

    /// <summary>
    /// Puts the saved file on the recent projects list. The project is saved whatever becomes of that: a list that cannot be written (a locked recent.json) is only a notice.
    /// </summary>
    private async Task<SaveOutcome> AddToRecentAsync(SaveOutcome saved, string path)
    {
        if (_recent is null)
        {
            return saved;
        }

        try
        {
            // Not the save's token: the save is done.
            await _recent.AddAsync(RecentProject.Of(_session, path, _time.GetUtcNow()), CancellationToken.None);

            return saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return saved with { Notice = "The project is saved, but the recent projects list could not be updated: " + OneLine(ex.Message) };
        }
    }

    /// <summary>
    /// Asks for a legacy <c>.opj</c> and writes the project there; the project itself is not saved or changed. Nothing is left out without being asked about first: when part of the
    /// project was lost as it was loaded or merged, or a hook is disabled or cannot be held by the legacy format, one question before anything is written lists all of it with the reasons.
    /// A dialog after the write lists the clones written differently when that is all there is to say.
    /// </summary>
    /// <param name="ct">Cancels the export before the file is replaced.</param>
    /// <returns>Completed when the file was written, with a notice of one line: the hooks that were left out, or else the name of the file.</returns>
    public async Task<SaveOutcome> ExportLegacyAsync(CancellationToken ct)
    {
        var picked = await _pickers.PickSaveFileAsync("Export as legacy .opj", FileNameFor(_session.DisplayName, ".opj"), _legacyFilters);
        if (picked is null)
        {
            return SaveOutcome.Cancelled;
        }

        var path = WithExtension(picked, ".opj");
        if (path is null)
        {
            return SaveOutcome.Failed("A legacy project is exported as .opj: choose a file name that ends in .opj.");
        }

        if (_session.ExportTargetExists(path))
        {
            var message = $"{Path.GetFileName(path)} already exists. Exporting replaces it; the previous file is kept once as .bak "
                + "(a later export over the same file replaces that copy). Replace it?";
            if (!await _dialogs.ConfirmAsync("Replace file", message, "Replace", "Cancel"))
            {
                return SaveOutcome.Cancelled;
            }
        }

        // Not from the list of hooks, which keeps one hook per name and so can be without a disabled one.
        var disabled = new LayerMerger().DisabledHooks(_session.Project);
        var lost = _session.MissingFromProject.Concat(_session.Resolved.Diagnostics.Where(LoadProblems.MeansSomethingIsMissing)).ToList();

        // What the writer will say is asked for ahead, so that the one question is about everything at once.
        var ahead = Account.Of(OpjV1Writer.WriteWithDiagnostics(_session.Resolved).Diagnostics, disabled);
        var asked = lost.Count > 0 || ahead.LeftOut > 0;
        if (asked)
        {
            var details = lost.Select(static d => "Not in the exported legacy file: " + OneLine(d.Message)).Concat(ahead.Details).ToList();
            var question = lost.Count > 0 ? LossQuestion(ahead) : $"{Counts(ahead, Tense.Coming)}. Export anyway?";
            if (!await _dialogs.ConfirmDetailsAsync("Export as legacy .opj", question, details, "Export", "Cancel"))
            {
                return SaveOutcome.Cancelled;
            }
        }

        ImmutableArray<Diagnostic> diagnostics;
        try
        {
            diagnostics = await _session.ExportLegacyAsync(path, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return SaveOutcome.Failed("Could not save: " + OneLine(ex.Message));
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            // Exporting over a layer file of the project, or a path the exporter does not accept (a network or device path): the message says which.
            return SaveOutcome.Failed(OneLine(ex.Message));
        }

        var written = Account.Of(diagnostics, disabled);
        if (!asked && written.Details.Count > 0)
        {
            await _dialogs.ShowDetailsAsync("Export as legacy .opj", $"The file was written. {Counts(written, Tense.Done)}.", written.Details);
        }

        return new SaveOutcome(true, Notice: ExportNotice(Path.GetFileName(path), written, lost.Count > 0));
    }

    /// <summary>
    /// The one line of the status bar after the file was written.
    /// </summary>
    private string ExportNotice(string fileName, Account written, bool lost)
    {
        if (written.LeftOut == 0)
        {
            return lost ? $"Exported {fileName}, but not everything in the project is in it" : $"Exported {fileName}";
        }

        var names = written.Skipped.Select(d => d.Hook is { } id ? HookNameOf(id) ?? id.Value : d.Message)
            .Concat(written.Disabled.Select(static hook => hook.Name))
            .Take(3);
        var what = written.Disabled.Count == 0 ? "could not be written in the old format" : written.LeftOut == 1 ? "was left out" : "were left out";

        return $"{Hooks(written.LeftOut)} {what}: {string.Join(", ", names)}{(written.LeftOut > 3 ? "..." : string.Empty)}";
    }

    /// <summary>
    /// The question of an export that lost part of the project before it came to writing.
    /// </summary>
    private static string LossQuestion(Account account)
    {
        var also = account.Details.Count == 0 ? string.Empty : $" {Counts(account, Tense.Also)}.";

        return $"Part of the project could not be loaded, or was dropped because of a clash, and will not be in the file.{also} Export anyway?";
    }

    /// <summary>
    /// When a count of <see cref="Counts"/> speaks of: what happened, what will happen, or what will happen on top of something else.
    /// </summary>
    private enum Tense
    {
        Done,
        Coming,
        Also,
    }

    /// <summary>
    /// How many hooks are left out and written differently, as a sentence without its full stop; at least one of the two counts is above zero.
    /// </summary>
    private static string Counts(Account account, Tense tense)
    {
        var leftOut = account.LeftOut;
        var different = account.Unlinked.Count;
        var parts = new List<string>(2);
        if (leftOut > 0)
        {
            parts.Add($"{Hooks(leftOut)} {Verb(leftOut)} left out");
        }

        if (different > 0)
        {
            // The second count does not repeat the word "hooks", nor, in a question, its "will (also) be".
            var count = leftOut > 0 ? different.ToString(CultureInfo.InvariantCulture) : Hooks(different);
            parts.Add(tense != Tense.Done && leftOut > 0 ? $"{count} written differently" : $"{count} {Verb(different)} written differently");
        }

        return string.Join(" and ", parts);

        string Verb(int count) => tense switch
        {
            Tense.Also => "will also be",
            Tense.Coming => "will be",
            _ => count == 1 ? "was" : "were",
        };
    }

    private static string Hooks(int count) => string.Create(CultureInfo.InvariantCulture, $"{count} {(count == 1 ? "hook" : "hooks")}");

    /// <summary>
    /// The name the hook list shows for a hook: the first hook of the listing with that id (disabled hooks included).
    /// </summary>
    private string? HookNameOf(HookId id)
    {
        foreach (var manifest in _session.Listing.Manifests)
        {
            foreach (var resolved in manifest.Hooks)
            {
                if (resolved.Hook.Id == id)
                {
                    return resolved.Hook.Name;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Runs a save. A layer file that is in the way is confirmed once and the save repeated with permission to replace it. IO errors and the session's refusals
    /// (writing a layer over the legacy file that was opened, for example) become the outcome's error.
    /// </summary>
    private async Task<SaveOutcome> TrySaveAsync(Func<bool, ValueTask> write)
    {
        try
        {
            try
            {
                await write(false);
            }
            catch (LayerFileExistsException ex)
            {
                var message = "These layer files already exist and were not created by this project: " + string.Join(", ", ex.ExistingPaths)
                    + ". Saving replaces them; the previous file is kept once as .bak. Replace them?";
                if (!await _dialogs.ConfirmAsync("Replace layer files", message, "Replace", "Cancel"))
                {
                    return SaveOutcome.Cancelled;
                }

                await write(true);
            }

            return new SaveOutcome(true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return SaveOutcome.Failed("Could not save: " + OneLine(ex.Message));
        }
    }

    /// <summary>
    /// The path with <paramref name="extension"/> added when it has none; null when it has another extension.
    /// </summary>
    private static string? WithExtension(string path, string extension)
    {
        var current = Path.GetExtension(path);
        if (current.Length == 0)
        {
            return path + extension;
        }

        return string.Equals(current, extension, StringComparison.OrdinalIgnoreCase) ? path : null;
    }

    private static string FileNameFor(string name, string extension)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var safe = string.Concat(name.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c)).Trim();

        return (safe.Length == 0 ? "project" : safe) + extension;
    }

    private static string OneLine(string text) => string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>
    /// The hooks of a merged project that a legacy file leaves out (the writer's findings, and the disabled ones, which the merge does not give the writer) or writes differently.
    /// </summary>
    private sealed record Account(IReadOnlyList<Diagnostic> Skipped, IReadOnlyList<HookDefinition> Disabled, IReadOnlyList<Diagnostic> Unlinked)
    {
        public int LeftOut => Skipped.Count + Disabled.Count;

        /// <summary>
        /// One line each, what is left out first.
        /// </summary>
        public IReadOnlyList<string> Details =>
        [
            .. Skipped.Select(static d => d.Message),
            .. Disabled.Select(static hook => $"Hook '{hook.Name}' is not in the exported legacy file: it is disabled."),
            .. Unlinked.Select(static d => d.Message),
        ];

        public static Account Of(ImmutableArray<Diagnostic> written, IReadOnlyList<HookDefinition> disabled) =>
            new([.. written.Where(static d => d.Code == DiagnosticCodes.LegacyExportHookSkipped)], disabled, [.. written.Where(static d => d.Code == DiagnosticCodes.LegacyExportCloneUnlinked)]);
    }
}
