using System.Collections.Immutable;

namespace Oxide.Patcher.Patching.Models;

/// <summary>
/// One argument of an argument string.
/// </summary>
/// <param name="Kind">What it names.</param>
/// <param name="Index">The index for <see cref="ArgumentKind.Parameter"/>, <see cref="ArgumentKind.Local"/> and <see cref="ArgumentKind.Result"/>; 0 otherwise.</param>
/// <param name="Members">The member chain after the head (<c>a0.player.name</c> gives <c>player</c>, <c>name</c>); empty when there is none. Method calls keep their <c>()</c>.</param>
/// <param name="Text">The token as written, whitespace removed.</param>
public sealed record ArgumentExpression(ArgumentKind Kind, int Index, ImmutableArray<string> Members, string Text);
