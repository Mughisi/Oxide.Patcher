namespace Oxide.Patcher.Decompile.Browsing.Models;

/// <summary>
/// What a member of a type is.
/// </summary>
public enum MemberKind
{
    /// <summary>
    /// A method, including constructors, operators and property and event accessors.
    /// </summary>
    Method,

    /// <summary>
    /// A field.
    /// </summary>
    Field,

    /// <summary>
    /// A property or indexer.
    /// </summary>
    Property,

    /// <summary>
    /// An event.
    /// </summary>
    Event,

    /// <summary>
    /// A type declared in a type. In a <see cref="SearchResult"/> it stands for any type, top-level ones included.
    /// </summary>
    NestedType
}
