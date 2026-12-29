namespace Oxide.Patcher.Assemblies.Models;

/// <summary>
/// Something of a method that an argument string or a Modify instruction can refer to, as <see cref="MethodListing.Symbols"/> lists it.
/// </summary>
/// <param name="Kind">What it is.</param>
/// <param name="Token">How an argument string names it: <c>this</c>, <c>a0</c>, <c>l1</c>.</param>
/// <param name="Name">Its name; null when the assembly has none, as for a local.</param>
/// <param name="Type">Its readable type.</param>
public sealed record ScopeSymbol(ScopeKind Kind, string Token, string? Name, string Type)
{
    /// <summary>
    /// True for an <c>out</c> parameter, which a Simple hook does not pass.
    /// </summary>
    public bool IsOut { get; init; }
}
