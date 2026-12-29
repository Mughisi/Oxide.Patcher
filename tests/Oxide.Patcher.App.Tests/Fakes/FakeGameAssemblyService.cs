using Mono.Cecil;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Fakes;

/// <summary>
/// An <see cref="IGameAssemblyService"/> that answers from a callback (null for every method by default) and records the lookups and the invalidations.
/// <see cref="OnFindAsync"/>, when set, takes over the whole lookup: a test uses it to keep a lookup pending and to see its token.
/// </summary>
internal sealed class FakeGameAssemblyService : IGameAssemblyService
{
    public Func<string, HookDefinition, MethodDefinition?>? OnFind { get; set; }

    public Func<string, HookDefinition, CancellationToken, ValueTask<MethodDefinition?>>? OnFindAsync { get; set; }

    public List<(string GameFolder, HookDefinition Hook)> Lookups { get; } = [];

    public List<string> Invalidations { get; } = [];

    /// <summary>
    /// Answers <see cref="HasChangedAsync"/>; nothing changed by default.
    /// </summary>
    public Func<string, CancellationToken, ValueTask<bool>>? OnHasChangedAsync { get; set; }

    /// <summary>
    /// Called by <see cref="Invalidate"/> after it was recorded.
    /// </summary>
    public Action<string>? OnInvalidate { get; set; }

    public List<string> ChangeChecks { get; } = [];

    public ValueTask<MethodDefinition?> FindMethodAsync(string gameFolder, HookDefinition hook, CancellationToken ct)
    {
        Lookups.Add((gameFolder, hook));
        if (OnFindAsync is { } findAsync)
        {
            return findAsync(gameFolder, hook, ct);
        }

        ct.ThrowIfCancellationRequested();

        return ValueTask.FromResult(OnFind?.Invoke(gameFolder, hook));
    }

    public void Invalidate(string gameFolder)
    {
        Invalidations.Add(gameFolder);
        OnInvalidate?.Invoke(gameFolder);
    }

    public ValueTask<bool> HasChangedAsync(string gameFolder, CancellationToken ct)
    {
        ChangeChecks.Add(gameFolder);

        return OnHasChangedAsync?.Invoke(gameFolder, ct) ?? ValueTask.FromResult(false);
    }
}
