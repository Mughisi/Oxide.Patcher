using System.Collections.Immutable;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services;

namespace Oxide.Patcher.App.Fakes;

/// <summary>
/// An <see cref="IOriginalsRefresher"/> that records the requests and answers from <see cref="OnRefresh"/>; without it every assembly gets a backup name in the folder
/// and nothing is written.
/// </summary>
internal sealed class FakeOriginalsRefresher : IOriginalsRefresher
{
    public Func<string, ImmutableArray<string>, CancellationToken, Task<ImmutableArray<RefreshedOriginal>>>? OnRefresh { get; set; }

    public List<(string GameFolder, ImmutableArray<string> Assemblies)> Requests { get; } = [];

    public static RefreshedOriginal Refreshed(string gameFolder, string assembly) =>
        new(assembly, Path.Combine(gameFolder, Path.GetFileNameWithoutExtension(assembly) + "_Original.20260101-000000.bak"));

    public Task<ImmutableArray<RefreshedOriginal>> RefreshAsync(string gameFolder, ImmutableArray<string> assemblies, CancellationToken ct)
    {
        Requests.Add((gameFolder, assemblies));

        return OnRefresh?.Invoke(gameFolder, assemblies, ct) ?? Task.FromResult(assemblies.Select(assembly => Refreshed(gameFolder, assembly)).ToImmutableArray());
    }
}
