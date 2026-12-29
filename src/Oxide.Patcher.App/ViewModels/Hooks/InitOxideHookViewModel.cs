using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Editing;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.ViewModels.Hooks;

/// <summary>
/// The editor of the Initialize Oxide hook: the fields every hook has, where it is injected among them. It has no kind to choose: the hook cannot be converted.
/// See <see cref="HookEditorViewModel"/> for how editing, validation and reload work.
/// </summary>
public sealed class InitOxideHookViewModel : HookEditorViewModel
{
    /// <summary>
    /// Creates the editor of the Initialize Oxide hook <paramref name="id"/> and starts following <paramref name="session"/>.
    /// </summary>
    /// <param name="id">The hook to edit.</param>
    /// <param name="session">The open project.</param>
    /// <param name="applyEdit">Applies an edit to the project: <see cref="EditorViewModel.ApplyEdit"/>.</param>
    /// <param name="dialogs">Asks questions; the hook has no conversion to ask about.</param>
    /// <exception cref="ArgumentNullException">An argument is null.</exception>
    /// <exception cref="ArgumentException">The project has no Initialize Oxide hook <paramref name="id"/>.</exception>
    public InitOxideHookViewModel(HookId id, ProjectSession session, Func<string, Func<Project, Project>, bool> applyEdit, IDialogService dialogs)
        : base(id, session, applyEdit, dialogs, HookKind.InitializeOxide) =>
        Start();

    /// <inheritdoc />
    protected override void CollectErrors(List<string> errors)
    {
    }

    /// <inheritdoc />
    protected override bool HasPendingChanges() => HasPendingCommonChanges();

    /// <inheritdoc />
    protected override Func<Project, Project> CreateEdit()
    {
        // Captured now: the pending values at the time of the commit.
        var (hookName, description, category, disabled) = (HookName, Description, Category, Disabled);
        var (index, indexBase) = (InjectionIndex, IndexBase);

        return project => HookEdits.UpdateInitOxide(project, Id, hook => hook with
        {
            HookName = hookName,
            Description = MergeText(description, hook.Description),
            Category = CategoryToStore(category, hook.Category),
            Disabled = disabled,
            InjectionIndex = index,
            IndexBase = indexBase,
        });
    }

    /// <inheritdoc />
    protected override void LoadFields(HookDefinition hook)
    {
    }

    /// <inheritdoc />
    protected override Task ConvertCoreAsync() => Task.CompletedTask;
}
