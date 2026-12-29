namespace Oxide.Patcher.App.Models.Hooks;

/// <summary>
/// One thing a hook at a position could pass: a row of "In scope here".
/// </summary>
/// <param name="Name">The name the code shows; the token when it shows none.</param>
/// <param name="Type">The readable type.</param>
/// <param name="Note">What it is and, for a local, where it is set or why it cannot be used.</param>
/// <param name="Token">How an argument string names it.</param>
/// <param name="IsAvailable">Whether it has its value and is in scope at the position.</param>
public sealed record ScopeRow(string Name, string Type, string Note, string Token, bool IsAvailable);
