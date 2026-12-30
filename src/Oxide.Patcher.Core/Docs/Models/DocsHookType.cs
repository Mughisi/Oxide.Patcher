namespace Oxide.Patcher.Docs.Models;

/// <summary>
/// The kind of hook a <see cref="DocsHook"/> describes. Written as a number, as the legacy <c>docs.json</c> did.
/// </summary>
public enum DocsHookType
{
    /// <summary>
    /// A Simple hook (an injected <c>Interface.CallHook</c>).
    /// </summary>
    Simple,

    /// <summary>
    /// A Modify hook (raw instructions).
    /// </summary>
    Modify,

    /// <summary>
    /// A C# hook (source compiled into the method). The legacy file has no such kind.
    /// </summary>
    CSharp
}
