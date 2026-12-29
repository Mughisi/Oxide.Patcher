using System.Collections.Immutable;

namespace Oxide.Patcher.App.Models.Code;

/// <summary>
/// Lines only the method with a hook has.
/// </summary>
/// <param name="Before">The line of the code without the hook they stand in front of, counted from 1; one more than its lines where they come last.</param>
/// <param name="Lines">The lines, as the method with the hook is decompiled.</param>
public sealed record AddedLines(int Before, ImmutableArray<string> Lines);
