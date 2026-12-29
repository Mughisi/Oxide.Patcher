using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.App.Services.Platform;
using Oxide.Patcher.App.ViewModels.Hooks;
using Oxide.Patcher.App.ViewModels.Shell;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Serialization.Projects;
using Xunit;

namespace Oxide.Patcher.Desktop.Tests.Support;

/// <summary>
/// An <see cref="IPatchRunner"/> that records its requests and returns a prepared result at once.
/// </summary>
internal sealed class FakePatchRunner : IPatchRunner
{
    /// <summary>
    /// What every run returns.
    /// </summary>
    public PatchRunResult Result { get; set; } = new(new PatchReport([], []), TimeSpan.FromMilliseconds(5));

    /// <summary>
    /// When set, a run does this instead of returning <see cref="Result"/> at once (a test holds the run open, reports progress, ends it).
    /// </summary>
    public Func<PatchRunRequest, IProgress<PatchProgress>?, CancellationToken, Task<PatchRunResult>>? OnRun { get; set; }

    public List<PatchRunRequest> Requests { get; } = [];

    public Task<PatchRunResult> RunAsync(PatchRunRequest request, IProgress<PatchProgress>? progress, CancellationToken ct)
    {
        Requests.Add(request);

        return OnRun is { } run ? run(request, progress, ct) : Task.FromResult(Result);
    }
}

/// <summary>
/// An <see cref="IClipboardService"/> that keeps what was put on it and never touches the real clipboard.
/// </summary>
internal sealed class FakeClipboardService : IClipboardService
{
    /// <summary>
    /// When false, every copy fails.
    /// </summary>
    public bool Succeeds { get; set; } = true;

    public List<string> Texts { get; } = [];

    public bool TrySetText(string text)
    {
        if (Succeeds)
        {
            Texts.Add(text);
        }

        return Succeeds;
    }
}

/// <summary>
/// An <see cref="IDocsRunner"/> that records its requests and runs what the test says.
/// </summary>
internal sealed class FakeDocsRunner : IDocsRunner
{
    /// <summary>
    /// When set, a run does this instead of answering at once.
    /// </summary>
    public Func<DocsRunRequest, IProgress<PatchProgress>?, CancellationToken, Task<DocsRunResult>>? OnRun { get; set; }

    public List<DocsRunRequest> Requests { get; } = [];

    public Task<DocsRunResult> RunAsync(DocsRunRequest request, IProgress<PatchProgress>? progress, CancellationToken ct)
    {
        Requests.Add(request);

        return OnRun is { } run ? run(request, progress, ct) : Task.FromResult(new DocsRunResult(request.OutputPath, 5, 0, 0, TimeSpan.Zero));
    }
}

/// <summary>
/// An <see cref="IFilePickerService"/> whose save picker answers with a fixed path; the other pickers are cancelled.
/// </summary>
internal sealed class SavePathPicker(string path) : IFilePickerService
{
    public ValueTask<string?> PickOpenFileAsync(string title, IReadOnlyList<FileTypeFilter> filters) => ValueTask.FromResult<string?>(null);

    public ValueTask<string?> PickSaveFileAsync(string title, string suggestedName, IReadOnlyList<FileTypeFilter> filters) => ValueTask.FromResult<string?>(path);

    public ValueTask<string?> PickFolderAsync(string title) => ValueTask.FromResult<string?>(null);
}

/// <summary>
/// An <see cref="IGameAssemblyService"/> that finds no method: the original-IL viewers show their "not found" state.
/// </summary>
internal sealed class NoGameAssemblies : IGameAssemblyService
{
    public ValueTask<MethodDefinition?> FindMethodAsync(string gameFolder, HookDefinition hook, CancellationToken ct) => ValueTask.FromResult<MethodDefinition?>(null);

    public ValueTask<bool> HasChangedAsync(string gameFolder, CancellationToken ct) => ValueTask.FromResult(false);

    public void Invalidate(string gameFolder)
    {
    }
}

/// <summary>
/// An <see cref="IGameAssemblyService"/> that hands out one method built in memory (<c>BasePlayer.Hurt</c>, <paramref name="instructions"/> instructions long, with a branch, a long string operand and a
/// local), for every hook. A gate holds the lookup (the viewer is then loading), <see cref="Missing"/> makes the lookup find nothing and <see cref="Failure"/> makes it throw.
/// </summary>
internal sealed class ListingGameAssemblies : IGameAssemblyService, IDisposable
{
    private readonly AssemblyDefinition _assembly;
    private readonly MethodDefinition _method;

    public ListingGameAssemblies(int instructions)
    {
        _assembly = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition("Game", new Version(1, 0)), "Game", ModuleKind.Dll);
        var module = _assembly.MainModule;
        var type = new TypeDefinition(string.Empty, "BasePlayer", TypeAttributes.Public | TypeAttributes.Class, module.TypeSystem.Object);
        module.Types.Add(type);
        _method = new MethodDefinition("Hurt", MethodAttributes.Public, module.TypeSystem.Void);
        _method.Parameters.Add(new ParameterDefinition("amount", ParameterAttributes.None, module.TypeSystem.Single));
        _method.Parameters.Add(new ParameterDefinition("reason", ParameterAttributes.None, module.TypeSystem.String));
        type.Methods.Add(_method);
        _method.Body.Variables.Add(new VariableDefinition(module.TypeSystem.Int32));
        var il = _method.Body.GetILProcessor();
        for (var i = 0; i < instructions - 1; i++)
        {
            var position = i;
            il.Append((position % 7) switch
            {
                1 => il.Create(OpCodes.Ldc_I4, position),
                3 => il.Create(OpCodes.Ldstr, "A long operand text that does not fit in the narrow panel and needs a tooltip to be read in full, number " + position),
                5 => il.Create(OpCodes.Ldarg_0),
                _ => il.Create(OpCodes.Nop),
            });
        }

        il.Append(il.Create(OpCodes.Ret));
        if (instructions > 14)
        {
            // A branch from the second instruction to the twelfth.
            _method.Body.Instructions[1] = il.Create(OpCodes.Br, _method.Body.Instructions[11]);
        }

        var offset = 0;
        foreach (var instruction in _method.Body.Instructions)
        {
            instruction.Offset = offset;
            offset += instruction.GetSize();
        }
    }

    /// <summary>
    /// The byte offset of every instruction of the method.
    /// </summary>
    public ImmutableArray<int> Offsets => [.. _method.Body.Instructions.Select(static instruction => instruction.Offset)];

    /// <summary>
    /// The size of the method's code in bytes.
    /// </summary>
    public int CodeSize => _method.Body.Instructions[^1].Offset + _method.Body.Instructions[^1].GetSize();

    /// <summary>
    /// When set, the lookup does not answer until this completes.
    /// </summary>
    public TaskCompletionSource? Gate { get; set; }

    /// <summary>
    /// When true the lookup finds no method.
    /// </summary>
    public bool Missing { get; set; }

    /// <summary>
    /// When set, the lookup throws it.
    /// </summary>
    public Exception? Failure { get; set; }

    public async ValueTask<MethodDefinition?> FindMethodAsync(string gameFolder, HookDefinition hook, CancellationToken ct)
    {
        if (Gate is { } gate)
        {
            await gate.Task.WaitAsync(ct);
        }

        if (Failure is { } failure)
        {
            throw failure;
        }

        return Missing ? null : _method;
    }

    public ValueTask<bool> HasChangedAsync(string gameFolder, CancellationToken ct) => ValueTask.FromResult(false);

    public void Invalidate(string gameFolder)
    {
    }

    public void Dispose() => _assembly.Dispose();
}

/// <summary>
/// Projects for the editor tests: a small one with a hook of every kind (and a disabled one), and a big synthetic one.
/// </summary>
internal static class EditorProjects
{
    public const string Main = "Assembly-CSharp.dll";

    public const string Other = "Rust.Global.dll";

    private static readonly MethodSignature _hurt = new(MethodExposure.Public, "System.Void", "Hurt", ["System.Single", "System.String"]);
    private static readonly MethodSignature _init = new(MethodExposure.Public, "System.Void", "Init", []);
    private static readonly MethodSignature _die = new(MethodExposure.Public, "System.Void", "Die", []);

    public static SimpleHook Simple(string name, string assembly, string type, MethodSignature? signature = null, bool disabled = false, string? category = null)
    {
        var sig = signature ?? _hurt;

        return new SimpleHook(HookId.From(assembly, type, sig, name), name, name, null, category, assembly, type, sig, "hash=", false, null, null, 0, null, disabled)
        {
            InjectionIndex = 1,
            ReturnBehavior = ReturnBehavior.ExitWhenValidType,
            ArgumentBehavior = ArgumentBehavior.All,
        };
    }

    public static ModifyHook Modify(string name, string assembly, string type, string? category = null) =>
        new(HookId.From(assembly, type, _init, name), name, name, null, category, assembly, type, _init, "hash=", false, null, null, 0, null)
        {
            InjectionIndex = 2,
            Instructions = [new InstructionData("nop", OpType.None, null, false)],
        };

    public static InitOxideHook InitOxide(string name, string assembly, string type, string? category = null) =>
        new(HookId.From(assembly, type, _init, name), name, name, null, category, assembly, type, _init, "hash=", false, null, null, 0, null)
        {
            InjectionIndex = 3,
        };

    /// <summary>
    /// One layer, two assemblies, five hooks: Simple, Modify, Initialize Oxide, a disabled Simple and a Simple in the second assembly.
    /// </summary>
    public static Project Corpus(string gameFolder) =>
        new("Rust (Oxide)", gameFolder, null,
        [
            new Layer("main", LayerRole.Custom, false, "build-1",
            [
                new Manifest(Main, [Simple("OnPlayerHurt", Main, "BasePlayer"), Modify("OnPlayerInit", Main, "BasePlayer"), InitOxide("InitOxide", Main, "ServerMgr"), Simple("OnPlayerKilled", Main, "BasePlayer", disabled: true)], [], []),
                new Manifest(Other, [Simple("OnEntitySpawned", Other, "BaseNetworkable")], [], []),
            ]),
        ]);

    /// <summary>
    /// Two assemblies, three categories and a hook without one: <c>Assembly-CSharp.dll</c> has Player (three hooks), Server (one) and no category (one), <c>Rust.Global.dll</c> has Entity (one) and
    /// its own Player (one). The categories are the grouping of the hook list.
    /// </summary>
    public static Project Categorised(string gameFolder) =>
        new("Rust (Oxide)", gameFolder, null,
        [
            new Layer("main", LayerRole.Custom, false, "build-1",
            [
                new Manifest(
                    Main,
                    [
                        Simple("OnPlayerKilled", Main, "BasePlayer", _die, category: "Player"),
                        Simple("OnPlayerHurt", Main, "BasePlayer", category: "Player"),
                        Modify("OnPlayerInit", Main, "BasePlayer", "Player"),
                        InitOxide("InitOxide", Main, "ServerMgr", "Server"),
                        Simple("OnLoose", Main, "ServerMgr"),
                    ],
                    [],
                    []),
                new Manifest(Other, [Simple("OnEntitySpawned", Other, "BaseNetworkable", category: "Entity"), Simple("OnPlayerDisconnected", Other, "BasePlayer", category: "Player")], [], []),
            ]),
        ]);

    /// <summary>
    /// One category of four hooks: <c>OnZulu</c>, <c>OnZulu [alpha]</c> and <c>OnZulu [bravo]</c> are applied to <c>BasePlayer.Hurt</c> in that order, <c>OnMike</c> is alone on <c>BasePlayer.Init</c>
    /// and calls a hook whose name sorts after the others.
    /// </summary>
    public static Project Chained(string gameFolder) =>
        new("Chained", gameFolder, null,
        [
            new Layer("main", LayerRole.Custom, false, "build-1",
            [
                new Manifest(
                    Main,
                    [
                        Simple("OnZulu [bravo]", Main, "BasePlayer", category: "Player") with { HookName = "OnZulu", Order = 2 },
                        Simple("OnZulu", Main, "BasePlayer", category: "Player") with { Order = 0 },
                        Simple("OnMike", Main, "BasePlayer", _init, category: "Player") with { HookName = "OnZzz" },
                        Simple("OnZulu [alpha]", Main, "BasePlayer", category: "Player") with { HookName = "OnZulu", Order = 1 },
                    ],
                    [],
                    []),
            ]),
        ]);

    /// <summary>
    /// Two layer files. <c>rust</c> has a flagged hook (<c>OnFlagged</c>), one that <c>custom</c> overrides (<c>OnShared</c>), a disabled one (<c>OnOff</c>) and a Modify and an Initialize Oxide hook;
    /// <c>custom</c> has the override and a hook of its own (<c>OnOwn</c>). Every Simple hook is on a method of its own type.
    /// </summary>
    public static Project Layered(string gameFolder) =>
        new("Layered", gameFolder, null,
        [
            new Layer("rust", LayerRole.Base, false, "build-1",
            [
                new Manifest(
                    Main,
                    [
                        Simple("OnFlagged", Main, "Flagged") with { Flagged = true },
                        Simple("OnShared", Main, "Shared"),
                        Simple("OnOff", Main, "Off", disabled: true),
                        Modify("OnModified", Main, "Modified"),
                        InitOxide("InitOxide", Main, "ServerMgr"),
                    ],
                    [],
                    []),
            ]),
            new Layer("custom", LayerRole.Custom, false, "build-1",
            [
                new Manifest(Main, [Simple("OnShared", Main, "Shared") with { InjectionIndex = 4 }, Simple("OnOwn", Main, "Own")], [], []),
            ]),
        ]);

    /// <summary>
    /// The Corpus, except that the layer is read-only (the hooks cannot be edited).
    /// </summary>
    public static Project ReadOnlyCorpus(string gameFolder)
    {
        var project = Corpus(gameFolder);

        return project with { Layers = project.Layers.SetItem(0, project.Layers[0] with { ReadOnly = true }) };
    }

    /// <summary>
    /// One layer with a Modify hook that has a branch operand and a Simple hook in the same method (<c>BasePlayer.Init</c>): two hooks in one method.
    /// </summary>
    public static Project BranchingMethod(string gameFolder) =>
        new("Branching", gameFolder, null,
        [
            new Layer("main", LayerRole.Custom, false, "build-1",
            [
                new Manifest(Main,
                [
                    Modify("OnPlayerInit", Main, "BasePlayer") with
                    {
                        Instructions =
                        [
                            HookEdits.NewInstruction("nop", OpType.None, null),
                            HookEdits.NewInstruction("br", OpType.Instruction, "0"),
                            HookEdits.NewInstruction("ldc_i4", OpType.Int32, "5"),
                        ],
                    },
                    Simple("OnPlayerInitDone", Main, "BasePlayer", _init),
                ],
                [],
                []),
            ]),
        ]);

    /// <summary>
    /// A project with <paramref name="count"/> Simple hooks spread over three assemblies and many types.
    /// </summary>
    public static Project Many(string gameFolder, int count)
    {
        string[] assemblies = [Main, Other, "Facepunch.Network.dll"];
        var manifests = new List<Manifest>();
        for (var a = 0; a < assemblies.Length; a++)
        {
            var hooks = new List<HookDefinition>();
            for (var i = a; i < count; i += assemblies.Length)
            {
                hooks.Add(Simple("Hook" + i.ToString("D4", System.Globalization.CultureInfo.InvariantCulture), assemblies[a], "Type" + (i / 60).ToString(System.Globalization.CultureInfo.InvariantCulture), category: "Cat" + (i / 60 % 12).ToString("D2", System.Globalization.CultureInfo.InvariantCulture)));
            }

            manifests.Add(new Manifest(assemblies[a], [.. hooks], [], []));
        }

        return new Project("Synthetic", gameFolder, null, [new Layer("main", LayerRole.Custom, false, "build-1", [.. manifests])]);
    }
}

/// <summary>
/// An editor window over a real session (from a temporary <c>.opproj</c>) and fakes for everything else, shown, themed and settled.
/// </summary>
internal sealed class EditorRig : IDisposable
{
    private EditorRig(TempDirectory temp, ProjectSession session, EditorViewModel viewModel, EditorWindow window, FakePatchRunner runner, FakeDialogService dialogs, RecordingWindowService windows, string gameFolder)
    {
        Windows = windows;
        Temp = temp;
        Session = session;
        ViewModel = viewModel;
        Window = window;
        Runner = runner;
        Dialogs = dialogs;
        GameFolder = gameFolder;
    }

    public TempDirectory Temp { get; }

    public ProjectSession Session { get; }

    public EditorViewModel ViewModel { get; }

    public EditorWindow Window { get; }

    public FakePatchRunner Runner { get; }

    public FakeDialogService Dialogs { get; }

    /// <summary>
    /// What the editor asked of the windows.
    /// </summary>
    public RecordingWindowService Windows { get; }

    /// <summary>
    /// The game folder of the project; it holds an <c>Oxide.Core.dll</c> unless the rig was made without one.
    /// </summary>
    public string GameFolder { get; }

    /// <summary>
    /// Creates the window over the project <paramref name="build"/> makes (given the game folder), themed like the application. Attach a <see cref="BindingErrorListener"/> before calling
    /// this when the bindings are to be checked. <paramref name="beforeOpen"/> is given the path of the written project file, to change what is on disk before it is opened.
    /// </summary>
    public static async Task<EditorRig> ShowAsync(
        Func<string, Project>? build = null,
        bool withOxideCore = true,
        bool show = true,
        IGameAssemblyService? assemblies = null,
        TimeProvider? clock = null,
        IClipboardService? clipboard = null,
        IDocsRunner? docsRunner = null,
        IFilePickerService? picker = null,
        IGameCodeService? code = null,
        IMethodPreviewService? previews = null,
        Action<string>? beforeOpen = null,
        IUpdateCheckService? checks = null,
        IReviewCodeService? reviewCode = null)
    {
        var temp = new TempDirectory();
        var game = temp.Combine("game");
        Directory.CreateDirectory(game);
        if (withOxideCore)
        {
            await File.WriteAllBytesAsync(Path.Combine(game, "Oxide.Core.dll"), [1, 2, 3]);
        }

        var folder = temp.Combine("project");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "game.opproj");
        await ProjectFile.SaveAsync(path, (build ?? EditorProjects.Corpus)(game), CancellationToken.None);
        beforeOpen?.Invoke(path);
        var session = await ProjectSession.OpenAsync(path, CancellationToken.None);

        var runner = new FakePatchRunner();
        var dialogs = new FakeDialogService();
        var windows = new RecordingWindowService();
        var viewModel = new EditorViewModel(session, dialogs, picker ?? new CancelledFilePicker(), windows, assemblies ?? new NoGameAssemblies(), runner, clock, clipboard, docsRunner, code: code ?? new FakeGameCode(), previews: previews, checks: checks ?? new FakeUpdateCheck(), reviewCode: reviewCode);
        var window = new EditorWindow(viewModel);
        WindowHelpers.ApplyTheme(window);
        WindowHelpers.AllowAnySize(window);
        if (show)
        {
            window.Show();
            await LauncherRig.SettleAsync(window);
        }

        return new EditorRig(temp, session, viewModel, window, runner, dialogs, windows, game);
    }

    /// <summary>
    /// The one element of type <typeparamref name="T"/> whose automation name is <paramref name="name"/>.
    /// </summary>
    public T Find<T>(string name)
        where T : DependencyObject =>
        WindowHelpers.Descendants<T>(Window).Single(element => AutomationProperties.GetName(element) == name);

    /// <summary>
    /// Opens the project settings the way the user does, with the button at the foot of the rail.
    /// </summary>
    public async Task OpenSettingsAsync()
    {
        WindowHelpers.Click(Find<Button>("Project settings"));
        await SettleAsync();
    }

    /// <summary>
    /// Lets bindings, templates and layout finish, and a hook that was sent to a picked place arrive there.
    /// </summary>
    public async Task SettleAsync()
    {
        await LauncherRig.SettleAsync(Window);
        if (ViewModel.SelectedTab?.Content is HookEditorViewModel { OriginalCode.PickCommand: { ExecutionTask: { } pick, IsRunning: true } })
        {
            await pick;
            await LauncherRig.SettleAsync(Window);
        }
    }

    public void Dispose()
    {
        Window.CloseWithoutAsking();
        Temp.Dispose();
    }
}

/// <summary>
/// A letter typed without Alt, as the keyboard sends it: what the focused control does not take as text goes on to the access keys.
/// </summary>
internal static class TextInput
{
    /// <summary>
    /// Gives <paramref name="target"/> the focus and types <paramref name="text"/> into it.
    /// </summary>
    /// <param name="target">The element to type on.</param>
    /// <param name="text">What is typed.</param>
    public static void Type(UIElement target, string text)
    {
        if (!target.Focus())
        {
            throw new InvalidOperationException("The element did not take the focus.");
        }

        _ = TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, Keyboard.FocusedElement, text));
    }
}

/// <summary>
/// Key input for the tests of the shortcuts. WPF matches a <c>KeyGesture</c> against <see cref="Keyboard.Modifiers"/>, which asks Windows for the state of the keys of the calling thread; a test
/// cannot press Ctrl, so it writes the thread's own keyboard-state table (<c>SetKeyboardState</c>: it affects nothing outside the calling thread) for the duration of the key press.
/// </summary>
internal static class KeyInput
{
    private const int _vkControl = 0x11;
    private const int _vkLeftControl = 0xA2;
    private const int _vkShift = 0x10;
    private const int _vkLeftShift = 0xA0;

    // Shift, Ctrl, Alt (either side), the Windows keys, and the left and right key of each.
    private static readonly int[] _modifierKeys = [_vkShift, _vkControl, 0x12, 0x5B, 0x5C, _vkLeftShift, 0xA1, _vkLeftControl, 0xA3, 0xA4, 0xA5];

    // The left and the right button: which of the two WPF calls the left one follows the user's setting.
    private static readonly int[] _mouseButtons = [0x01, 0x02];

    /// <summary>
    /// Raises <c>KeyDown</c> for <paramref name="key"/> on <paramref name="target"/> with Ctrl held when <paramref name="control"/> is true and Shift when <paramref name="shift"/> is; returns whether the event was handled.
    /// </summary>
    public static bool Press(UIElement target, Key key, bool control = false, bool shift = false)
    {
        var source = PresentationSource.FromVisual(target) ?? throw new InvalidOperationException("The element is not in a window.");
        var handled = false;
        WhileHeld(control, shift, () =>
        {
            // Like the input system: the tunnelling PreviewKeyDown first, and KeyDown when nobody handled that.
            var preview = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
            target.RaiseEvent(preview);
            if (preview.Handled)
            {
                handled = true;

                return;
            }

            var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key) { RoutedEvent = Keyboard.KeyDownEvent };
            target.RaiseEvent(args);
            handled = args.Handled;
        });

        return handled;
    }

    /// <summary>
    /// Runs <paramref name="input"/> with no modifier and no mouse button held, whatever the person at the machine holds: WPF asks the calling thread's key-state table for both, and a button does
    /// not click on Space while the left mouse button is down.
    /// </summary>
    /// <param name="input">Raises the input events.</param>
    public static void WithNothingHeld(Action input) => WhileHeld(control: false, shift: false, input);

    // Writes into the thread's key-state table exactly what the test holds, runs the input and puts the table back.
    private static void WhileHeld(bool control, bool shift, Action input)
    {
        var expected = (control ? ModifierKeys.Control : ModifierKeys.None) | (shift ? ModifierKeys.Shift : ModifierKeys.None);
        var saved = new byte[256];
        ApplyWaitingChanges();
        _ = GetKeyboardState(saved);
        try
        {
            // A real key that goes down or up between the write and the look at it is written over in the next round.
            for (var attempt = 1; ; attempt++)
            {
                ApplyWaitingChanges();
                var state = (byte[])saved.Clone();
                foreach (var key in _modifierKeys.Concat(_mouseButtons))
                {
                    state[key] = 0;
                }

                if (control)
                {
                    state[_vkControl] |= 0x80;
                    state[_vkLeftControl] |= 0x80;
                }

                if (shift)
                {
                    state[_vkShift] |= 0x80;
                    state[_vkLeftShift] |= 0x80;
                }

                _ = SetKeyboardState(state);
                if (Keyboard.Modifiers == expected && Mouse.LeftButton == MouseButtonState.Released && Mouse.RightButton == MouseButtonState.Released)
                {
                    break;
                }

                Assert.True(attempt < 20, $"The key state does not stay as written: the modifiers are {Keyboard.Modifiers}, not {expected}.");
            }

            input();
        }
        finally
        {
            _ = SetKeyboardState(saved);
        }
    }

    // A change of the real keyboard or mouse can wait for this thread and is applied by the next GetKeyState, over what SetKeyboardState wrote: read each key first, so that nothing waits.
    private static void ApplyWaitingChanges()
    {
        foreach (var key in _modifierKeys.Concat(_mouseButtons))
        {
            _ = GetKeyState(key);
        }
    }

    /// <summary>
    /// Posts a press of the left arrow to the message queue of the window itself (no other window gets it). Unlike <see cref="Press"/> it comes in as a key of the keyboard does, so WPF knows
    /// that the keyboard was used last, which is when it draws focus visuals. The key is handled later: wait for what it does.
    /// </summary>
    /// <param name="window">The window that has the keyboard focus.</param>
    public static void PostLeftArrow(Window window)
    {
        const int keyDown = 0x100;
        const int keyUp = 0x101;
        const int left = 0x25;
        var handle = new WindowInteropHelper(window).Handle;

        // The repeat count, the scan code and the flag of an extended key; the release also says that the key was down.
        Assert.True(PostMessage(handle, keyDown, left, 0x014B0001));
        Assert.True(PostMessage(handle, keyUp, left, unchecked((nint)0xC14B0001)));
    }

    [DllImport("user32.dll", EntryPoint = "PostMessageW")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint window, int message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern short GetKeyState(int virtualKey);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKeyboardState([Out] byte[] keyState);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetKeyboardState([In] byte[] keyState);
}
