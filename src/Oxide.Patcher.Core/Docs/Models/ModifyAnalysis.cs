namespace Oxide.Patcher.Docs.Models;

/// <summary>
/// What the instructions of a Modify hook say about the plugin call: its arguments and whether a return value is used.
/// </summary>
/// <param name="Arguments">The arguments, or null when the instructions contain no <c>CallHook</c>.</param>
/// <param name="ReturnsValue">True when the result of the call is tested (<c>brtrue</c>, <c>brfalse</c>, <c>ldnull</c>) rather than dropped.</param>
/// <param name="Problem">What is wrong when an instruction refers to something the method does not have; null otherwise.</param>
internal sealed record ModifyAnalysis(ArgumentMap? Arguments, bool ReturnsValue, string? Problem);
