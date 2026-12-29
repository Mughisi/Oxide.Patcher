namespace Oxide.Patcher.Decompile.Browsing.Models;

/// <summary>
/// What a type is, as C# would declare it.
/// </summary>
public enum TypeKind
{
    /// <summary>
    /// A class that is not static and not a delegate.
    /// </summary>
    Class,

    /// <summary>
    /// An interface.
    /// </summary>
    Interface,

    /// <summary>
    /// A struct.
    /// </summary>
    Struct,

    /// <summary>
    /// An enum.
    /// </summary>
    Enum,

    /// <summary>
    /// A delegate type.
    /// </summary>
    Delegate,

    /// <summary>
    /// A static class.
    /// </summary>
    Static
}
