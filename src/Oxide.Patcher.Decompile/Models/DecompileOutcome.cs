namespace Oxide.Patcher.Decompile.Models;

/// <summary>
/// How a request to decompile a method ended. Only <see cref="Ok"/> carries a method.
/// </summary>
public enum DecompileOutcome
{
    /// <summary>
    /// The method was decompiled.
    /// </summary>
    Ok,

    /// <summary>
    /// The method exists but has no managed body (abstract, interface, <c>extern</c>, P/Invoke, runtime-implemented).
    /// </summary>
    NoBody,

    /// <summary>
    /// The assembly has no such type, or the type has no such method.
    /// </summary>
    MethodNotFound,

    /// <summary>
    /// The assembly file does not exist in the game folder.
    /// </summary>
    AssemblyNotFound,

    /// <summary>
    /// The assembly could not be read or the decompiler threw.
    /// </summary>
    Failed
}
