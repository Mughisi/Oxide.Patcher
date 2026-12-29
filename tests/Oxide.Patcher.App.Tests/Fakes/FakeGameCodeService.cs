using Oxide.Patcher.App.Services;
using Oxide.Patcher.Decompile.Browsing;
using Oxide.Patcher.Decompile.Models;

namespace Oxide.Patcher.App.Fakes;

/// <summary>
/// An <see cref="IGameCodeService"/> that answers from callbacks (every method is not found and there is no browser by default) and records the
/// calls. <see cref="OnDecompileAsync"/>, when set, takes over the whole request: a test uses it to keep one pending and to see its token.
/// </summary>
internal sealed class FakeGameCodeService : IGameCodeService
{
    public Func<string, MethodKey, DecompileResult>? OnDecompile { get; set; }

    public Func<string, MethodKey, CancellationToken, ValueTask<DecompileResult>>? OnDecompileAsync { get; set; }

    public Func<string, IAssemblyBrowser?>? OnBrowserFor { get; set; }

    public List<(string GameFolder, MethodKey Key)> Decompilations { get; } = [];

    public List<string> BrowserRequests { get; } = [];

    public List<string> Invalidations { get; } = [];

    /// <summary>
    /// Answers <see cref="HasChangedAsync"/>; nothing changed by default.
    /// </summary>
    public Func<string, CancellationToken, ValueTask<bool>>? OnHasChangedAsync { get; set; }

    /// <summary>
    /// Called by <see cref="Invalidate"/> before the listeners are told.
    /// </summary>
    public Action<string>? OnInvalidate { get; set; }

    public ValueTask<bool> HasChangedAsync(string gameFolder, CancellationToken ct) => OnHasChangedAsync?.Invoke(gameFolder, ct) ?? ValueTask.FromResult(false);

    public ValueTask<DecompileResult> DecompileAsync(string gameFolder, MethodKey key, CancellationToken ct)
    {
        Decompilations.Add((gameFolder, key));
        if (OnDecompileAsync is { } decompileAsync)
        {
            return decompileAsync(gameFolder, key, ct);
        }

        ct.ThrowIfCancellationRequested();

        return ValueTask.FromResult(OnDecompile?.Invoke(gameFolder, key) ?? new DecompileResult(DecompileOutcome.MethodNotFound, "The method does not exist.", null));
    }

    public IAssemblyBrowser? BrowserFor(string gameFolder)
    {
        BrowserRequests.Add(gameFolder);

        return OnBrowserFor?.Invoke(gameFolder);
    }

    public event EventHandler<string>? Invalidated;

    /// <summary>
    /// How many listen to <see cref="Invalidated"/>.
    /// </summary>
    public int ListenerCount => Invalidated?.GetInvocationList().Length ?? 0;

    public void Invalidate(string gameFolder)
    {
        Invalidations.Add(gameFolder);
        OnInvalidate?.Invoke(gameFolder);
        Invalidated?.Invoke(this, gameFolder);
    }
}
