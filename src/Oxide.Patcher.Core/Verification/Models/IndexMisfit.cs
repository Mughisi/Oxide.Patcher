namespace Oxide.Patcher.Verification.Models;

/// <summary>
/// An injection index that is, with what a Modify hook removes there, outside the body the hook counts, so that applying the hook there fails.
/// </summary>
/// <param name="Index">The index, counted as the hook counts.</param>
/// <param name="Problem">What is outside, in words.</param>
public sealed record IndexMisfit(int Index, string Problem);
