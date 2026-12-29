namespace Oxide.Patcher.Decompile.Models;

/// <summary>
/// What the syntax tree says about the code printed at a sequence point.
/// </summary>
/// <param name="Offsets">The byte offsets recorded on that code; empty when none are (a brace, a <c>break</c>, the variable of a <c>foreach</c>).</param>
/// <param name="HasInnerBranches">True when the code itself contains conditional evaluation (<c>?:</c>, <c>??</c>, <c>?.</c>, <c>&amp;&amp;</c>, <c>||</c>).</param>
/// <param name="IsJump">True when the code is nothing but a jump: <c>break</c>, <c>continue</c>, a closing brace.</param>
internal sealed record PrintedCode(HashSet<int> Offsets, bool HasInnerBranches, bool IsJump);
