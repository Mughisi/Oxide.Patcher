using CommunityToolkit.Mvvm.Input;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Models.Hooks;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Verification.Review;

namespace Oxide.Patcher.App.ViewModels.Shell;

// The code of the game in the editor: method and type tabs, making a hook from the code, and going to a hook.
public sealed partial class EditorViewModel
{
    private const string _staleCodeMessage = "No hook was made: the game files changed since this code was read. It is being read again; choose the place once more.";
    private const string _staleMoveMessage = "The hook was not moved: the game files changed since this code was read. It is being read again; choose the place once more.";

    private const string _changedMessage = "No hook was made: the project was changed meanwhile.";

    private bool _checkGameFilesAgain;

    /// <summary>
    /// The check of the game files that <see cref="Refresh"/> started; completed when none is running.
    /// </summary>
    internal Task GameFilesCheck { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Brings the tab of a hook to the front, opening it first when it is not open; the same command as <see cref="OpenHookCommand"/>.
    /// </summary>
    public IRelayCommand<HookId> GoToHookCommand => OpenHookCommand;

    /// <summary>
    /// Brings the tab of a method to the front, opening it first when it is not open: its code and original IL, a <see cref="MethodCodeViewModel"/>. Does nothing
    /// when the editor has nothing that decompiles.
    /// </summary>
    /// <param name="key">The method.</param>
    [RelayCommand]
    private void OpenMethod(MethodKey key)
    {
        if (_disposed || _code is null)
        {
            return;
        }

        var id = TabId.ForMethod(key);
        if (Tabs.FirstOrDefault(existing => existing.Id == id) is { } open)
        {
            SelectedTab = open;

            return;
        }

        var pane = MethodCodeViewModel.ForMethod(key, Session, _code, _assemblies, _previews);
        pane.HookRequested += OnHookRequested;
        pane.GoToHookRequested += OnGoToHookRequested;
        pane.Chain = CreateChain(key);
        var tab = new EditorTab(id, $"{ShortTypeName(key.TypeName)}.{key.Signature.Name}", pane);
        Tabs.Add(tab);
        SelectedTab = tab;
        pane.LoadCommand.Execute(null);
    }

    /// <summary>
    /// Brings the tab of a type to the front, opening it first when it is not open; its content is a <see cref="TypeInfoViewModel"/>. Does nothing when the
    /// editor has nothing that decompiles.
    /// </summary>
    /// <param name="type">The assembly file name and the Cecil full name of the type.</param>
    [RelayCommand]
    private void OpenType((string Assembly, string TypeFullName) type)
    {
        if (_disposed || _code is null)
        {
            return;
        }

        var id = TabId.ForType(type.Assembly, type.TypeFullName);
        if (Tabs.FirstOrDefault(existing => existing.Id == id) is { } open)
        {
            SelectedTab = open;

            return;
        }

        var info = new TypeInfoViewModel(
            type.Assembly,
            type.TypeFullName,
            Session,
            _code,
            key => OpenMethodCommand.Execute(key),
            (assembly, name) => OpenTypeCommand.Execute((assembly, name)));
        var tab = new EditorTab(id, ShortTypeName(type.TypeFullName), info);
        Tabs.Add(tab);
        SelectedTab = tab;
        info.LoadCommand.Execute(null);
    }

    /// <summary>
    /// Opens the tab of the method a hook is in (<see cref="OpenMethodCommand"/>). It cannot execute for a hook the project does not have, for one that names no
    /// method, and when the editor has nothing that decompiles.
    /// </summary>
    /// <param name="id">The hook.</param>
    [RelayCommand(CanExecute = nameof(CanShowHookCode))]
    private void ShowHookCode(HookId? id)
    {
        if (MethodOfHook(id) is { } key)
        {
            OpenMethod(key);
        }
    }

    private bool CanShowHookCode(HookId? id) => _code is not null && MethodOfHook(id) is not null;

    private MethodKey? MethodOfHook(HookId? id) =>
        id is { } value
        && HookEdits.Find(Session.Project, value) is { Hook: { } hook }
        && !string.IsNullOrWhiteSpace(hook.AssemblyName)
        && !string.IsNullOrWhiteSpace(hook.TypeName)
        && !string.IsNullOrWhiteSpace(hook.Signature?.Name)
            ? MethodKey.Of(hook)
            : null;

    private CodeBrowserViewModel? CreateCodeBrowser() => _code is null
        ? null
        : new CodeBrowserViewModel(
            Session,
            _code,
            _assemblies,
            new CodeBrowserActions(
                key => OpenMethodCommand.Execute(key),
                (assembly, type) => OpenTypeCommand.Execute((assembly, type)),
                key => RequestHook(new HookRequestedEventArgs(key, null)),
                id => OpenHookCommand.Execute(id)),
            _clock);

    /// <summary>
    /// Makes a hook in a method (<see cref="HookEdits.AddToMethod"/>, one undo step), applied after the last one, and opens its tab. Nothing is made, and <see cref="Error"/> says
    /// why, when the shell is busy, the folder or method is not there, or the instruction cannot be placed.
    /// <para>
    /// When the game files or the method's body have changed since the request was made, they are read again and <see cref="Error"/> asks to choose once more.
    /// </para>
    /// </summary>
    /// <param name="request">
    /// The method and the instruction the hook goes in front of (a row of <see cref="HookRequestedEventArgs.Preview"/> or a number of the game's body); without one, the start of the method.
    /// </param>
    /// <returns>A task that completes when the hook is made or refused.</returns>
    [RelayCommand]
    private async Task HookThisMethodAsync(HookRequestedEventArgs request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var (key, picked, shownHash) = (request.Method, request.Row, request.BodyHash);
        ArgumentNullException.ThrowIfNull(key.Signature, nameof(request));

        if (_disposed || _closing)
        {
            return;
        }

        ClearMessages();
        if (IsBusy)
        {
            Error = _busyMessage;

            return;
        }

        var directory = Session.Project.TargetDirectory;
        var folder = Session.ResolveFolder(directory);
        if (MethodListingViewModel.FolderProblem(folder, "the method") is { } problem)
        {
            Error = problem;

            return;
        }

        (MethodSignature Signature, string Hash, int InstructionCount)? found;
        (Project Of, NewHookPlace? Place, string? Reason)? behind = null;
        bool stale;
        try
        {
            found = await ReadTargetAsync(folder, key);
            if (picked is { } row && found is { } read && row >= 0
                && (request.Version == CodeVersion.WithHooks || (row < read.InstructionCount && MethodHooks.ChangesBody(Session.Resolved, key with { Signature = read.Signature }))))
            {
                behind = await FindBehindHooksAsync(folder, key with { Signature = read.Signature }, request, row);
            }

            // Last, right before the hook is made: what it takes from the code must still be what the disk has.
            stale = await ReloadChangedGameFilesAsync(folder);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or BadImageFormatException or IOException)
        {
            // The game files were reloaded while the body was read, or cannot be read.
            if (!_disposed)
            {
                Error = "No hook was made, the method could not be read: " + OneLine(ex.Message);
            }

            return;
        }

        if (_disposed || _closing)
        {
            return;
        }

        // The files can have been read again since the request was made: then only the body tells that its index belongs to the old one.
        if (!stale && shownHash is not null && found is { } target && !string.Equals(target.Hash, shownHash, StringComparison.Ordinal))
        {
            stale = true;
            ReadGameFilesAgain(folder);
        }

        var name = $"{key.TypeName}.{HookListItemViewModel.FormatMethod(key.Signature)}";
        var index = picked ?? 0;
        if (stale)
        {
            Error = _staleCodeMessage;

            return;
        }

        var refusal = !string.Equals(directory, Session.Project.TargetDirectory, StringComparison.Ordinal) ? "the game folder was changed meanwhile."
            : found is null ? $"the game has no method {name} in {key.AssemblyName}, or that file is already patched and has no _Original copy (restore the game files first)."
            : found.Value.InstructionCount == 0 ? $"{name} has no body."
            : index < 0 || (request.Version == CodeVersion.Original && index >= found.Value.InstructionCount) ? $"{name} has no instruction {index}."
            : null;
        if (refusal is not null)
        {
            Error = "No hook was made: " + refusal;

            return;
        }

        var (signature, hash, _) = found!.Value;
        var hooked = key with { Signature = signature };
        var place = new NewHookPlace(index, IndexBase.Original);
        if (behind is { } counted)
        {
            if (!ReferenceEquals(counted.Of, Session.Project))
            {
                Error = _changedMessage;

                return;
            }

            if (counted.Place is not { } there)
            {
                Error = $"No hook was made: {char.ToLowerInvariant(counted.Reason![0])}{counted.Reason[1..]}";

                return;
            }

            place = there;
        }
        else if (MethodHooks.ChangesBody(Session.Resolved, hooked))
        {
            if (picked is not null)
            {
                // A hook that changes the method came while it was looked at.
                Error = _changedMessage;

                return;
            }

            place = new NewHookPlace(0, IndexBase.Modified);
        }

        var after = MethodHooks.LastApplied(Session.Resolved, hooked);
        var without = Session.Project;
        HookId added = default;
        var changed = ApplyEdit($"Hook {signature.Name}", project =>
        {
            var (next, id) = HookEdits.AddToMethod(project, hooked, place, hash, after, project.Layers.Length - 1);
            added = id;

            return next;
        });
        if (changed)
        {
            OpenHook(added);
            Notice = MovedNotice(MethodHooks.MovedAhead(without, Session.Project, hooked));
        }
    }

    // A hook that is not applied now can have been moved in front of the new hook's chain, where its index may count another body: the order is left as it is.
    private static string? MovedNotice(List<HookDefinition> moved)
    {
        if (moved is [])
        {
            return null;
        }

        var one = moved is [_];
        var names = one ? moved[0].Name : string.Join(", ", moved.SkipLast(1).Select(static hook => hook.Name)) + " and " + moved[^1].Name;
        var them = one ? "it" : "them";
        var back = moved.TrueForAll(static hook => hook.Disabled) ? $"switching {them} on"
            : moved.TrueForAll(static hook => hook.Flagged && !hook.Disabled) ? $"unflagging {them}"
            : $"{(one ? "it is" : "they are")} applied again";

        return $"{names} now {(one ? "applies" : "apply")} before the new hook's chain; check {(one ? "its position" : "their positions")} before {back}.";
    }

    /// <summary>
    /// What a picked instruction is stored as behind the hooks of the method, and the project that was asked about: the place counts its hooks. A row that was picked with the hooks applied has a
    /// place only while they still make the body it was picked in. Without the preview service, or when the hooks cannot all be applied, there is no place, and the reason says so.
    /// </summary>
    private async Task<(Project Of, NewHookPlace? Place, string? Reason)> FindBehindHooksAsync(string folder, MethodKey key, HookRequestedEventArgs request, int row)
    {
        var project = Session.Project;
        var preview = _previews is null ? null : (await _previews.PreviewAsync(Session, folder, key, null, CancellationToken.None)).Preview;
        if (request.Version == CodeVersion.Original)
        {
            var (place, reason) = HookPositions.FromOriginal(preview, row, null, MethodHooks.ChangesBody(Session.Resolved, key));

            return (project, place, reason);
        }

        if (preview is null || request.Preview is not { } shown || !preview.Rows.SequenceEqual(shown.Rows))
        {
            return (project, null, "The hooks on the method changed since this code was read.");
        }

        var (picked, why) = HookPositions.FromRow(preview, row, null);

        return (project, picked, why);
    }

    /// <summary>
    /// Asked before a hook moves to a picked place: whether the game files have changed since the code was read. They are read again then, and <see cref="Error"/> asks to choose once more.
    /// </summary>
    private async Task<bool> HaveGameFilesChangedAsync()
    {
        try
        {
            if (!await ReloadChangedGameFilesAsync(Session.ResolveFolder(Session.Project.TargetDirectory)))
            {
                return false;
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or BadImageFormatException or IOException or UnauthorizedAccessException)
        {
            if (!_disposed)
            {
                Error = "The hook was not moved, the game files could not be read: " + OneLine(ex.Message);
            }

            return true;
        }

        if (!_disposed)
        {
            ClearMessages();
            Error = _staleMoveMessage;
        }

        return true;
    }

    // The chain of a hook tab and that of a method tab: their pills open tabs, their button adds a hook at the start of the method, after the last one.
    private HookChainViewModel CreateChain(HookId current) => new(Session, current, id => OpenHookCommand.Execute(id), AddHookToMethodAsync, DidFail);

    private HookChainViewModel CreateChain(MethodKey method) => new(Session, method, id => OpenHookCommand.Execute(id), AddHookToMethodAsync, DidFail);

    private bool DidFail(HookId id) => HookList.Find(id) is { Failed: true };

    private Task AddHookToMethodAsync(MethodKey key)
    {
        var request = new HookRequestedEventArgs(key, null);

        return HookThisMethodCommand.CanExecute(request) ? HookThisMethodCommand.ExecuteAsync(request) : Task.CompletedTask;
    }

    /// <summary>
    /// The signature, body hash and instruction count of a method of the unpatched game; null when the game does not have it.
    /// </summary>
    private async Task<(MethodSignature Signature, string Hash, int InstructionCount)?> ReadTargetAsync(string folder, MethodKey key)
    {
        var method = await _assemblies.FindMethodAsync(folder, MethodListingViewModel.ProbeFor(key), CancellationToken.None);
        if (method is null)
        {
            return null;
        }

        // Reading the body decodes it: off the UI thread.
        return await Task.Run(() => (MethodSignatures.Of(method), MethodHasher.Hash(method), method.HasBody ? method.Body.Instructions.Count : 0));
    }

    // One look at a time: on a share that does not answer, activating again must not pile up one more each time. What was asked for meanwhile is looked at
    // once more, since the running look may have been taken before the change.
    private void CheckGameFiles()
    {
        if (!GameFilesCheck.IsCompleted)
        {
            _checkGameFilesAgain = true;

            return;
        }

        GameFilesCheck = CheckGameFilesAsync();
    }

    private async Task CheckGameFilesAsync()
    {
        do
        {
            _checkGameFilesAgain = false;
            var folder = Session.ResolveFolder(Session.Project.TargetDirectory);
            if (folder.Length > 0)
            {
                _ = await ReloadChangedGameFilesAsync(folder);
            }
        }
        while (_checkGameFilesAgain && !_disposed);
    }

    /// <summary>
    /// Asks whether what was read of a game folder is still what is on disk and, when it is not, has it read again; true when it was not.
    /// </summary>
    private async Task<bool> ReloadChangedGameFilesAsync(string folder)
    {
        var changed = await _assemblies.HasChangedAsync(folder, CancellationToken.None)
            || (_code is not null && await _code.HasChangedAsync(folder, CancellationToken.None));
        if (changed && !_disposed)
        {
            ReadGameFilesAgain(folder);
        }

        return changed;
    }

    // The assemblies first: inside the code service's event the views read the IL again from them.
    private void ReadGameFilesAgain(string folder)
    {
        _assemblies.Invalidate(folder);
        _code?.Invalidate(folder);
    }

    private void OnHookRequested(object? sender, HookRequestedEventArgs e) => RequestHook(e);

    private void RequestHook(HookRequestedEventArgs request)
    {
        // One at a time: a second request while the method of the first is read would make a second hook.
        if (HookThisMethodCommand.CanExecute(request))
        {
            HookThisMethodCommand.Execute(request);
        }
    }

    /// <summary>
    /// A Cecil type name without its namespace, nested types kept: <c>Game.Outer/Inner</c> gives <c>Outer.Inner</c>.
    /// </summary>
    private static string ShortTypeName(string typeName)
    {
        var nested = typeName.IndexOf('/', StringComparison.Ordinal);
        var outer = nested < 0 ? typeName : typeName[..nested];

        return typeName[(outer.LastIndexOf('.') + 1)..].Replace('/', '.');
    }
}
