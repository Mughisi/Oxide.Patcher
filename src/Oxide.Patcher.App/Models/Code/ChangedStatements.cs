using System.Collections.Immutable;

namespace Oxide.Patcher.App.Models.Code;

/// <summary>
/// The statements a hook changes, as lines: which lines of the code go, and what stands in their place with the hook.
/// </summary>
/// <param name="FirstLine">
/// The first line of the code that changes, counted from 1. Where no line goes, the line the new ones stand in front of.
/// </param>
/// <param name="Struck">How many lines of the code change; 0 where the hook only adds statements. A remark of the decompiler among them does not change.</param>
/// <param name="Added">What these lines read as with the hook, with their indentation; in front of them, the remarks the decompiler only has with the hook.</param>
public sealed record ChangedStatements(int FirstLine, int Struck, ImmutableArray<string> Added)
{
    /// <summary>
    /// Where <see cref="Added"/> stands in the code of the method with the hook: its line numbers, counted from 1.
    /// </summary>
    public ImmutableArray<int> AddedAt { get; init; } = [];

    /// <summary>
    /// Whether this is everything that reads differently as one block: it can then hold lines that are not of the statements the hook changes.
    /// </summary>
    public bool IsBlock { get; init; }
}
