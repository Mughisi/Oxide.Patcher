using System.ComponentModel;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Support;

/// <summary>
/// An editor over a project of two hooks on a tiny game on disk, with the real services that find and decompile its methods. The code service is wrapped so
/// that a test can count who listens to it. Use it from <see cref="UiThread"/>.
/// </summary>
internal sealed class NavigationRig : IDisposable
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

    private readonly GameAssemblyService _realAssemblies = new();
    private readonly GameCodeService _realCode = new();

    private NavigationRig()
    {
        Code.OnDecompileAsync = _realCode.DecompileAsync;
        Code.OnBrowserFor = _realCode.BrowserFor;
        Assemblies.OnFindAsync = _realAssemblies.FindMethodAsync;
        Code.OnHasChangedAsync = _realCode.HasChangedAsync;
        Code.OnInvalidate = _realCode.Invalidate;
        Assemblies.OnHasChangedAsync = _realAssemblies.HasChangedAsync;
        Assemblies.OnInvalidate = _realAssemblies.Invalidate;
    }

    public TempDirectory Temp { get; } = new();

    public FakeDialogService Dialogs { get; } = new();

    public FakeFilePickerService Picker { get; } = new();

    public FakeGameAssemblyService Assemblies { get; } = new();

    public FakeGameCodeService Code { get; } = new();

    public FakePatchRunner Runner { get; } = new();

    public ProjectSession Session { get; private set; } = null!;

    public EditorViewModel Editor { get; private set; } = null!;

    public string GameFolder { get; private set; } = string.Empty;

    public static MethodKey Heal { get; } = new(CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal);

    public static MethodKey Update { get; } = new(CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Update);

    public static SimpleHook HealHook { get; } = CorpusGame.Simple("HealHook", CorpusGame.Heal) with { IndexBase = IndexBase.Original };

    public static SimpleHook UpdateHook { get; } = CorpusGame.Simple("UpdateHook", CorpusGame.Update) with { IndexBase = IndexBase.Original };

    /// <summary>
    /// With <paramref name="healOff"/> the hook on <c>Heal</c> is disabled, so that a new hook on that method is its first.
    /// </summary>
    public static async Task<NavigationRig> CreateAsync(bool healOff = false)
    {
        var rig = new NavigationRig();
        rig.GameFolder = rig.Temp.Combine("game");
        CorpusGame.Write(rig.GameFolder);
        var project = new Project("Code", rig.GameFolder, null,
        [
            new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [HealHook with { Disabled = healOff }, UpdateHook], [], [])]),
        ]);
        rig.Session = await EditorCorpus.OpenAsync(rig.Temp, project, "project", CancellationToken.None);
        if (rig.Session.Project.TargetDirectory != rig.GameFolder)
        {
            rig.Session.Apply("game folder", p => p with { TargetDirectory = rig.GameFolder });
        }

        rig.Editor = new EditorViewModel(rig.Session, rig.Dialogs, rig.Picker, new FakeWindowService(), rig.Assemblies, rig.Runner, code: rig.Code);

        return rig;
    }

    public IReadOnlyList<HookDefinition> Hooks() =>
        [.. Session.Project.Layers.SelectMany(static layer => layer.Manifests).SelectMany(static manifest => manifest.Hooks)];

    public MethodCodeViewModel OpenMethod(MethodKey key)
    {
        Editor.OpenMethodCommand.Execute(key);

        return (MethodCodeViewModel)Editor.SelectedTab!.Content!;
    }

    public static int LineOf(MethodCodeViewModel pane, string text) =>
        Array.FindIndex(pane.Text.Split('\n'), line => line.Contains(text, StringComparison.Ordinal)) + 1;

    public static async Task WaitForReadyAsync(MethodCodeViewModel pane)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool Ready() => pane.State == CodeViewState.Ready && pane.Il.State == MethodListingState.Ready;
        void Check(object? sender, PropertyChangedEventArgs e)
        {
            if (Ready())
            {
                done.TrySetResult();
            }
        }

        pane.PropertyChanged += Check;
        pane.Il.PropertyChanged += Check;
        try
        {
            if (!Ready())
            {
                await done.Task.WaitAsync(_timeout);
            }
        }
        finally
        {
            pane.PropertyChanged -= Check;
            pane.Il.PropertyChanged -= Check;
        }
    }

    public void Dispose()
    {
        Editor?.Dispose();
        _realCode.Dispose();
        _realAssemblies.Dispose();
        Temp.Dispose();
    }
}
