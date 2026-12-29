using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Fakes;

/// <summary>
/// An <see cref="IMethodPreviewService"/> that records the requests and hands them to <see cref="OnPreview"/>; a test uses that to answer with the real service, to
/// keep a preview pending or to fail it. Without it every preview is a problem.
/// </summary>
internal sealed class FakeMethodPreviewService : IMethodPreviewService
{
    public Func<ProjectSession, string, MethodKey, HookId?, CancellationToken, ValueTask<PreviewedMethod>>? OnPreview { get; set; }

    public List<(MethodKey Method, HookId? Before, CancellationToken Token)> Requests { get; } = [];

    /// <summary>
    /// Answers <see cref="WeaveAsync"/>; without it there is nothing to weave.
    /// </summary>
    public Func<ProjectSession, string, MethodKey, HookId, CancellationToken, ValueTask<PreviewedMethod>>? OnWeave { get; set; }

    public List<(MethodKey Method, HookId Before)> Weaves { get; } = [];

    public ValueTask<PreviewedMethod> WeaveAsync(ProjectSession session, string gameFolder, MethodKey method, HookId before, CancellationToken ct)
    {
        Weaves.Add((method, before));

        return OnWeave?.Invoke(session, gameFolder, method, before, ct) ?? ValueTask.FromResult(new PreviewedMethod(null, null, "No preview."));
    }

    /// <summary>
    /// Answers <see cref="PreviewThroughAsync"/>; without it there is nothing to show.
    /// </summary>
    public Func<ProjectSession, string, MethodKey, HookId, CancellationToken, ValueTask<PreviewedMethod>>? OnPreviewThrough { get; set; }

    public int Throughs { get; private set; }

    public ValueTask<PreviewedMethod> PreviewThroughAsync(ProjectSession session, string gameFolder, MethodKey method, HookId hook, CancellationToken ct)
    {
        Throughs++;

        return OnPreviewThrough?.Invoke(session, gameFolder, method, hook, ct) ?? ValueTask.FromResult(new PreviewedMethod(null, null, "No preview."));
    }

    public ValueTask<PreviewedMethod> PreviewAsync(ProjectSession session, string gameFolder, MethodKey method, HookId? before, CancellationToken ct)
    {
        Requests.Add((method, before, ct));

        return OnPreview?.Invoke(session, gameFolder, method, before, ct) ?? ValueTask.FromResult(new PreviewedMethod(null, null, "No preview."));
    }
}
