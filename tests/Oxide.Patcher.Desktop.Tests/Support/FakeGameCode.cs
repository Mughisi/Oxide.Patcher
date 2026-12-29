using System.Collections.Immutable;
using System.Globalization;
using Oxide.Patcher.App.Services;
using Oxide.Patcher.Decompile.Browsing;
using Oxide.Patcher.Decompile.Models;

namespace Oxide.Patcher.Desktop.Tests.Support;

/// <summary>
/// An <see cref="IGameCodeService"/> that answers every request with <see cref="Result"/> (no method is found by default); a gate holds the requests.
/// </summary>
internal sealed class FakeGameCode : IGameCodeService
{
    /// <summary>
    /// What every request answers.
    /// </summary>
    public DecompileResult Result { get; set; } = new(DecompileOutcome.MethodNotFound, "The code of this method is not there.", null);

    /// <summary>
    /// When set, a request does not answer until this completes.
    /// </summary>
    public TaskCompletionSource? Gate { get; set; }

    /// <summary>
    /// How often the files of a folder were forgotten.
    /// </summary>
    public int Invalidations { get; private set; }

    public event EventHandler<string>? Invalidated;

    /// <summary>
    /// The code browser of every folder; none by default.
    /// </summary>
    public IAssemblyBrowser? Browser { get; set; }

    /// <summary>
    /// A service that has the code of the method of <paramref name="assemblies"/>.
    /// </summary>
    public static FakeGameCode For(ListingGameAssemblies assemblies) => new() { Result = new DecompileResult(DecompileOutcome.Ok, null, CodeOf(assemblies)) };

    /// <summary>
    /// Code for the method of <paramref name="assemblies"/>: a header and a brace, then one statement a line for every four instructions (see <see cref="LineOf"/>), then a brace.
    /// </summary>
    public static DecompiledMethod CodeOf(ListingGameAssemblies assemblies)
    {
        var offsets = assemblies.Offsets;
        var lines = new List<string> { "public void Hurt(float amount, string reason)", "{" };
        var statements = ImmutableArray.CreateBuilder<StatementSpan>();
        for (var start = 0; start < offsets.Length; start += 4)
        {
            var end = Math.Min(start + 4, offsets.Length);
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"\tStep({start});"));
            statements.Add(new StatementSpan(lines.Count, lines.Count, offsets[start], end < offsets.Length ? offsets[end] : assemblies.CodeSize, start, end, start));
        }

        lines.Add("}");

        return new DecompiledMethod(string.Join('\n', lines), statements.ToImmutable(), [], offsets, assemblies.CodeSize);
    }

    /// <summary>
    /// The line of the statement an instruction belongs to in <see cref="CodeOf"/>.
    /// </summary>
    public static int LineOf(int instruction) => 3 + (instruction / 4);

    public async ValueTask<DecompileResult> DecompileAsync(string gameFolder, MethodKey key, CancellationToken ct)
    {
        if (Gate is { } gate)
        {
            await gate.Task.WaitAsync(ct);
        }

        return Result;
    }

    public IAssemblyBrowser? BrowserFor(string gameFolder) => Browser;

    public ValueTask<bool> HasChangedAsync(string gameFolder, CancellationToken ct) => ValueTask.FromResult(false);

    public void Invalidate(string gameFolder)
    {
        Invalidations++;
        Invalidated?.Invoke(this, gameFolder);
    }
}
