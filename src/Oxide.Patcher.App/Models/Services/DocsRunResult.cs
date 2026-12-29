namespace Oxide.Patcher.App.Models.Services;

/// <summary>
/// The outcome of a docs run.
/// </summary>
/// <param name="OutputPath">The full path of the file that was written.</param>
/// <param name="HookCount">How many hooks the file describes.</param>
/// <param name="HooksWithErrors">How many of them could not be documented completely (their entry has an error).</param>
/// <param name="Problems">How many Error diagnostics the generation reported.</param>
/// <param name="Elapsed">How long the run took.</param>
public sealed record DocsRunResult(string OutputPath, int HookCount, int HooksWithErrors, int Problems, TimeSpan Elapsed);
