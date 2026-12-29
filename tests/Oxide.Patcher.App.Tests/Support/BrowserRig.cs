using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Support;

/// <summary>
/// A code browser over a scripted <see cref="FakeAssemblyBrowser"/> and a project on disk whose game folder exists. It records what the browser asks the
/// shell to open. Use it from <see cref="UiThread"/>.
/// </summary>
internal sealed class BrowserRig : IDisposable
{
    public const string Game = "Game.dll";

    public const string Player = "Game.Player";

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(30);

    public static MethodSignature Heal { get; } = CorpusGame.Heal;

    public static MethodSignature Update { get; } = CorpusGame.Update;

    public TempDirectory Temp { get; } = new();

    public FakeAssemblyBrowser Browser { get; } = new();

    public FakeGameCodeService Code { get; } = new();

    public FakeGameAssemblyService Assemblies { get; } = new();

    public ManualTimers Clock { get; } = new();

    public ProjectSession Session { get; private set; } = null!;

    public CodeBrowserViewModel ViewModel { get; private set; } = null!;

    public string GameFolder { get; private set; } = string.Empty;

    public List<MethodKey> OpenedMethods { get; } = [];

    public List<(string Assembly, string Type)> OpenedTypes { get; } = [];

    public List<MethodKey> HookedMethods { get; } = [];

    public List<HookId> OpenedHooks { get; } = [];

    /// <summary>
    /// A rig with <c>Game.dll</c> (type <c>Game.Player</c> with <c>Heal</c> and <c>Update</c>) and a project with the given hooks in a manifest for it.
    /// </summary>
    public static Task<BrowserRig> CreateAsync(params HookDefinition[] hooks) => CreateAsync(null, hooks);

    /// <param name="gameFolder">The game folder of the project; null for a new folder that exists.</param>
    public static async Task<BrowserRig> CreateAsync(string? gameFolder, params HookDefinition[] hooks)
    {
        var rig = new BrowserRig();
        rig.GameFolder = gameFolder ?? rig.Temp.Combine("managed");
        if (gameFolder is null)
        {
            Directory.CreateDirectory(rig.GameFolder);
        }

        rig.Browser.Add(Game, "Game", "Player", FakeAssemblyBrowser.Method(Heal), FakeAssemblyBrowser.Method(Update));
        var project = new Project("Code", rig.GameFolder, null,
        [
            new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(Game, [.. hooks], [], [])]),
        ]);
        rig.Session = await EditorCorpus.OpenAsync(rig.Temp, project, "project", CancellationToken.None);
        rig.Code.OnBrowserFor = _ => rig.Browser;
        rig.ViewModel = new CodeBrowserViewModel(
            rig.Session,
            rig.Code,
            rig.Assemblies,
            new CodeBrowserActions(rig.OpenedMethods.Add, (assembly, type) => rig.OpenedTypes.Add((assembly, type)), rig.HookedMethods.Add, rig.OpenedHooks.Add),
            rig.Clock);

        return rig;
    }

    public static SimpleHook Hook(string name, MethodSignature signature, int order = 0, string type = Player, string assembly = Game) =>
        EditorCorpus.Simple(name, assembly, type, signature) with { Order = order };

    public Task LoadAsync() => ViewModel.LoadCommand.ExecuteAsync(null);

    public Task ExpandAsync(CodeNodeViewModel node) => ViewModel.ExpandCommand.ExecuteAsync(node);

    public CodeNodeViewModel Root(string name) => ViewModel.Roots.Single(root => root.Name == name);

    /// <summary>
    /// Loads the roots and expands assembly, namespace and type; returns the type node.
    /// </summary>
    public async Task<CodeNodeViewModel> ExpandPlayerAsync()
    {
        await LoadAsync();
        var assembly = Root(Game);
        await ExpandAsync(assembly);
        var space = assembly.Children.Single();
        await ExpandAsync(space);
        var type = space.Children.Single();
        await ExpandAsync(type);

        return type;
    }

    public static CodeNodeViewModel Child(CodeNodeViewModel node, string name) => node.Children.Single(child => child.Name == name);

    /// <summary>
    /// Lets the pending continuations of the view-model run until the condition holds.
    /// </summary>
    public static async Task WaitAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow + _timeout;
        while (!condition())
        {
            Xunit.Assert.True(DateTime.UtcNow < until, "The condition did not come to hold.");
            await Task.Delay(1);
        }
    }

    public void Dispose()
    {
        ViewModel?.Dispose();
        Temp.Dispose();
    }
}
