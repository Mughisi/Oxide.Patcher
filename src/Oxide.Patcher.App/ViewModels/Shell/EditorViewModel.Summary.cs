using System.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Shell;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Patching;

namespace Oxide.Patcher.App.ViewModels.Shell;

// What the bars of the editor say about the project: the breadcrumb of the tab in front, the status chip, the counts, whether Oxide.Core is there; and the tab of the settings.
public sealed partial class EditorViewModel
{
    private const string _settingsTitle = "Project settings";

    /// <summary>
    /// Where the tab in front is: the assembly, the type and the method of a hook or a method tab, the assembly and the type of a type tab, the settings tab by its
    /// name; empty when no tab is open.
    /// </summary>
    public IReadOnlyList<string> Breadcrumb => SelectedTab switch
    {
        null => [],
        { HookId: { } id } => HookEdits.Find(Session.Project, id) is { Hook: { } hook }
            ? Crumbs(hook.AssemblyName, hook.TypeName, HookListItemViewModel.FormatMethod(hook.Signature))
            : [],
        { Content: MethodCodeViewModel { Target: { } key } } => Crumbs(key.AssemblyName, key.TypeName, HookListItemViewModel.FormatMethod(key.Signature)),
        { Content: TypeInfoViewModel type } => Crumbs(type.Assembly, type.FullName),
        { } tab => [tab.Title],
    };

    /// <summary>
    /// What the status chip says: the last patch run and the hooks that are flagged for review.
    /// </summary>
    public EditorStatus Status => EditorStatus.Of(
        PatchRun.State,
        PatchRun.IsVerifyRun,
        PatchRun.FailedHooks,
        PatchRun.Problems,
        Session.Resolved.Manifests.Sum(static manifest => manifest.Hooks.Count(static hook => hook.Hook.Flagged)));

    /// <summary>
    /// The project's name and how many hooks, modifiers and new fields it has.
    /// </summary>
    public string ProjectCounts
    {
        get
        {
            var manifests = Session.Resolved.Manifests;

            return string.Join(
                " · ",
                Session.DisplayName,
                Count(HookCount, "hook"),
                Count(manifests.Sum(static manifest => manifest.Modifiers.Length), "modifier"),
                Count(manifests.Sum(static manifest => manifest.Fields.Length), "field"));
        }
    }

    /// <summary>
    /// Whether the Oxide.Core file of the project is where a patch run looks for it (<see cref="PatchRunViewModel.DisabledReason"/>).
    /// </summary>
    public string OxideCoreText => PatchRun.DisabledReason is null ? "Oxide.Core found" : "Oxide.Core not found";

    /// <summary>
    /// Brings the tab of the project settings to the front, opening it first when it is not open.
    /// </summary>
    [RelayCommand]
    private void OpenSettings()
    {
        var tab = Tabs.FirstOrDefault(static existing => existing.Id == TabId.Settings);
        if (tab is null)
        {
            tab = new EditorTab(TabId.Settings, _settingsTitle, Settings);
            Tabs.Add(tab);
        }

        SelectedTab = tab;
    }

    partial void OnSelectedTabChanged(EditorTab? value)
    {
        OnPropertyChanged(nameof(Breadcrumb));
        OnPropertyChanged(nameof(ReviewBanner));
    }

    private static string[] Crumbs(string assembly, string typeName, string? method = null)
    {
        var name = assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? assembly[..^4] : assembly;

        return method is null ? [name, ShortTypeName(typeName)] : [name, ShortTypeName(typeName), method];
    }

    private static string Count(int count, string what) => count == 1 ? $"1 {what}" : $"{count} {what}s";

    private void RaiseProjectSummary()
    {
        OnPropertyChanged(nameof(Breadcrumb));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(ProjectCounts));
        OnPropertyChanged(nameof(ReviewBanner));
    }

    private void RaiseRunSummary(PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PatchRunViewModel.State) or nameof(PatchRunViewModel.IsVerifyRun) or nameof(PatchRunViewModel.Problems))
        {
            OnPropertyChanged(nameof(Status));
        }
        else if (e.PropertyName == nameof(PatchRunViewModel.DisabledReason))
        {
            OnPropertyChanged(nameof(OxideCoreText));
        }
    }
}
