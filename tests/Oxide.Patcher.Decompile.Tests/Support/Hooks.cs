using Oxide.Patcher.Models;

namespace Oxide.Patcher.Decompile.Tests;

/// <summary>
/// Hand-built hooks of the corpus method a test looks at. Only what the code view reads differs between them: kind, name, order and position.
/// </summary>
internal static class Hooks
{
    private static readonly MethodSignature _signature = new(MethodExposure.Public, "System.Void", "Method", []);

    public static SimpleHook Simple(int index, IndexBase indexBase = IndexBase.Original, string name = "Simple", int order = 0, string? hookName = null) =>
        new(Id(name), name, hookName ?? "On" + name, null, null, "Game.dll", "Sample", _signature, "hash", false, null, null, order, null)
        {
            InjectionIndex = index,
            IndexBase = indexBase,
        };

    public static ModifyHook Modify(int index, IndexBase indexBase = IndexBase.Original, string name = "Modify", int order = 0) =>
        new(Id(name), name, "On" + name, null, null, "Game.dll", "Sample", _signature, "hash", false, null, null, order, null)
        {
            InjectionIndex = index,
            IndexBase = indexBase,
        };

    public static InitOxideHook InitOxide(int index, IndexBase indexBase = IndexBase.Original, string name = "Init", int order = 0) =>
        new(Id(name), name, "On" + name, null, null, "Game.dll", "Sample", _signature, "hash", false, null, null, order, null)
        {
            InjectionIndex = index,
            IndexBase = indexBase,
        };

    /// <summary>
    /// A kind of hook that carries no injection index.
    /// </summary>
    public static HookDefinition WithoutIndex() => new NoIndexHook(Id("Other"), "Other", "OnOther", _signature);

    private static HookId Id(string name) => HookId.From("Game.dll", "Sample", _signature, name);

    private sealed record NoIndexHook(HookId Id, string Name, string HookName, MethodSignature Signature)
        : HookDefinition(Id, Name, HookName, null, null, "Game.dll", "Sample", Signature, "hash", false, null, null, 0, null);
}
