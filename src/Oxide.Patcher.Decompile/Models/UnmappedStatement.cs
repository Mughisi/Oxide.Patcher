namespace Oxide.Patcher.Decompile.Models;

/// <summary>
/// A statement of the decompiled text that has no place in the method's own instructions, so no hook can be put on it.
/// </summary>
/// <param name="StartLine">The first line in the decompiled text, counted from 1.</param>
/// <param name="EndLine">The last line, inclusive.</param>
/// <param name="Reason">A plain sentence for the user that says why, for example that the code of a lambda is in another method.</param>
public sealed record UnmappedStatement(int StartLine, int EndLine, string Reason);
