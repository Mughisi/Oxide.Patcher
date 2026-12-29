using System.Collections.Immutable;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.App.Models.Services;

/// <summary>
/// One method with the hooks before a given one applied: its instructions and its decompiled code.
/// </summary>
/// <param name="Preview">
/// The instructions and what became of the hooks; the offsets of the rows are those of the code, and there is no image. Null when the method cannot be shown.
/// </param>
/// <param name="Code">The method decompiled from the patched assembly; its statements count the rows of <paramref name="Preview"/>. Null when there is none.</param>
/// <param name="Problem">Why <paramref name="Preview"/> or <paramref name="Code"/> is missing; null when both are there.</param>
public sealed record PreviewedMethod(MethodPreview? Preview, DecompiledMethod? Code, string? Problem)
{
    /// <summary>
    /// The <c>this</c>, parameters and locals of the method as shown, the locals the earlier hooks added among them; empty without <see cref="Code"/>.
    /// </summary>
    public ImmutableArray<ScopeSymbol> Symbols { get; init; } = [];

    /// <summary>
    /// For each row, its operand as a list shows it, or null where that is the listing's own; empty without <see cref="Code"/>.
    /// </summary>
    public ImmutableArray<string?> ShortOperands { get; init; } = [];
}
