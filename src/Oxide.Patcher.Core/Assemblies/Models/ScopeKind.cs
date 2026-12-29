namespace Oxide.Patcher.Assemblies.Models;

/// <summary>
/// What a <see cref="ScopeSymbol"/> is.
/// </summary>
public enum ScopeKind
{
    /// <summary>
    /// The instance of an instance method.
    /// </summary>
    This,

    /// <summary>
    /// A parameter of the method.
    /// </summary>
    Parameter,

    /// <summary>
    /// A local of the method's body.
    /// </summary>
    Local,
}
