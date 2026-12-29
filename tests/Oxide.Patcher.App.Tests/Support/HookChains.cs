using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Support;

/// <summary>
/// Projects of hooks on one method that build on each other, for the tests of deleting and flagging.
/// </summary>
internal static class HookChains
{
    /// <summary>
    /// A Simple hook on <c>BasePlayer.Hurt</c> that counts the original body, so that no earlier hook moves it.
    /// </summary>
    public static SimpleHook On(string name, string? baseName = null, int order = 0) =>
        EditorCorpus.Simple(name, EditorCorpus.Main, "BasePlayer", EditorCorpus.Hurt) with { BaseHookName = baseName, Order = order, IndexBase = IndexBase.Original };

    /// <summary>
    /// The hooks A, B built on A, C built on B and so on, as many as asked.
    /// </summary>
    public static HookDefinition[] Chain(int length) =>
    [
        .. Enumerable.Range(0, length).Select(static i => On(NameAt(i), i == 0 ? null : NameAt(i - 1), i)),
    ];

    /// <summary>
    /// A project of one layer file, <c>rust</c>.
    /// </summary>
    public static Project Project(params HookDefinition[] hooks) => new("Chains", @"C:\Game\Managed", null, [Layer("rust", LayerRole.Base, hooks)]);

    /// <summary>
    /// A project of two layer files, <c>rust</c> and <c>custom</c>.
    /// </summary>
    public static Project Project(HookDefinition[] rust, HookDefinition[] custom) =>
        new("Chains", @"C:\Game\Managed", null, [Layer("rust", LayerRole.Base, rust), Layer("custom", LayerRole.Custom, custom)]);

    private static Layer Layer(string name, LayerRole role, HookDefinition[] hooks) =>
        new(name, role, false, "build-1", [new Manifest(EditorCorpus.Main, [.. hooks], [], [])]);

    private static string NameAt(int index) => ((char)('A' + index)).ToString();
}
