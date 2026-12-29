namespace Oxide.Patcher.Decompile.Models;

/// <summary>
/// The outcome of decompiling one method: data, never an exception, for everything that can go wrong with a game's assemblies.
/// </summary>
/// <param name="Outcome">How the request ended.</param>
/// <param name="Message">A plain sentence for the user explaining a result other than <see cref="DecompileOutcome.Ok"/>; null for Ok.</param>
/// <param name="Method">The decompiled method; non-null only for <see cref="DecompileOutcome.Ok"/>.</param>
public sealed record DecompileResult(DecompileOutcome Outcome, string? Message, DecompiledMethod? Method);
