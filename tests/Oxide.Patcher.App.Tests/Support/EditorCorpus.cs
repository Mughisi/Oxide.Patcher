using System.Collections.Immutable;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.Layers;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.Projects;

namespace Oxide.Patcher.App.Support;

/// <summary>
/// A small multi-assembly, two-layer project with one hook of every kind, for the editor view-model tests. The assemblies and types need not exist:
/// the view-models never read a game folder.
/// </summary>
internal static class EditorCorpus
{
    public const string Main = "Assembly-CSharp.dll";

    public const string Other = "Rust.Global.dll";

    public static MethodSignature Hurt { get; } = new(MethodExposure.Public, "System.Void", "Hurt", ["System.Single", "System.String"]);

    public static MethodSignature Init { get; } = new(MethodExposure.Public, "System.Void", "Init", []);

    public static MethodSignature Spawn { get; } = new(MethodExposure.Public, "System.Void", "Spawn", ["System.Collections.Generic.List`1<System.String>", "BasePlayer/Inner&"]);

    public static SimpleHook Simple(string name, string assembly, string type, MethodSignature signature, string? hookName = null) =>
        new(HookId.From(assembly, type, signature, name), name, hookName ?? name, null, null, assembly, type, signature, "hash=", false, null, null, 0, null)
        {
            InjectionIndex = 1,
            ReturnBehavior = ReturnBehavior.ExitWhenValidType,
            ArgumentBehavior = ArgumentBehavior.All,
        };

    public static ModifyHook Modify(string name, string assembly, string type, MethodSignature signature) =>
        new(HookId.From(assembly, type, signature, name), name, name, null, null, assembly, type, signature, "hash=", false, null, null, 0, null)
        {
            InjectionIndex = 2,
            Instructions = [new InstructionData("nop", OpType.None, null, false)],
        };

    public static InitOxideHook InitOxide(string name, string assembly, string type, MethodSignature signature) =>
        new(HookId.From(assembly, type, signature, name), name, name, null, null, assembly, type, signature, "hash=", false, null, null, 0, null)
        {
            InjectionIndex = 3,
        };

    public static CSharpHook CSharp(string name, string assembly, string type, MethodSignature signature, params string[] source) =>
        new(HookId.From(assembly, type, signature, name), name, name, null, null, assembly, type, signature, "hash=", false, null, null, 0, null)
        {
            InjectionIndex = 0,
            Source = [.. source],
            Usings = ["Oxide.Core"],
        };

    public static SimpleHook PlayerHurt { get; } = Simple("OnPlayerHurt", Main, "BasePlayer", Hurt);

    public static ModifyHook PlayerInit { get; } = Modify("OnPlayerInit", Main, "BasePlayer", Init);

    public static InitOxideHook ServerInit { get; } = InitOxide("InitOxide", Main, "ServerMgr", Init);

    public static SimpleHook EntitySpawned { get; } = Simple("OnEntitySpawned", Other, "BaseNetworkable", Spawn);

    public static SimpleHook PlayerKilled { get; } = Simple("OnPlayerKilled", Main, "BasePlayer", Hurt);

    /// <summary>
    /// Four hooks in a base layer (two assemblies) and one in a custom layer.
    /// </summary>
    public static Project Project(string name = "Corpus") =>
        new(name, @"C:\Game\Managed", null,
        [
            new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(Main, [PlayerHurt, PlayerInit, ServerInit], [], []), new Manifest(Other, [EntitySpawned], [], [])]),
            new Layer("custom", LayerRole.Custom, false, "build-1", [new Manifest(Main, [PlayerKilled], [], [])]),
        ]);

    /// <summary>
    /// Writes <paramref name="project"/> as a <c>.opproj</c> with its layers under <paramref name="folder"/> and opens it.
    /// </summary>
    public static async Task<ProjectSession> OpenAsync(TempDirectory temp, Project? project = null, string folder = "project", CancellationToken ct = default)
    {
        Directory.CreateDirectory(temp.Combine(folder));
        var path = temp.Combine(folder, "game.opproj");
        await ProjectFile.SaveAsync(path, project ?? Project(), ct);

        return await ProjectSession.OpenAsync(path, ct);
    }

    /// <summary>
    /// Writes <paramref name="project"/> merged as one legacy <c>.opj</c> and opens that on its own.
    /// </summary>
    public static async Task<(ProjectSession Session, string Path)> OpenBareOpjAsync(TempDirectory temp, string folder = "original", string fileName = "Rust.opj", CancellationToken ct = default)
    {
        Directory.CreateDirectory(temp.Combine(folder));
        var path = temp.Combine(folder, fileName);
        await ProjectFile.ExportLegacyAsync(path, new LayerMerger().Merge(Project()), ct);

        return (await ProjectSession.OpenAsync(path, ct), path);
    }

    public static Func<Project, Project> SetIndex(HookId id, int index) =>
        project => HookEdits.UpdateSimple(project, id, hook => hook with { InjectionIndex = index });

    public static Func<Project, Project> Rename(HookId id, string hookName) =>
        project => HookEdits.UpdateSimple(project, id, hook => hook with { HookName = hookName });

    public static Func<Project, Project> Remove(HookId id) =>
        project => project with
        {
            Layers =
            [
                .. project.Layers.Select(layer => layer with
                {
                    Manifests = [.. layer.Manifests.Select(manifest => manifest with { Hooks = [.. manifest.Hooks.Where(hook => hook.Id != id)] })],
                }),
            ],
        };

    /// <summary>
    /// The hooks of the resolved project in the order the resolver returns them.
    /// </summary>
    public static ImmutableArray<ResolvedHook> Flatten(ResolvedProject resolved) => [.. resolved.Manifests.SelectMany(static manifest => manifest.Hooks)];
}
