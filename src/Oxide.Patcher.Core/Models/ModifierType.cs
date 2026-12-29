namespace Oxide.Patcher.Models;

/// <summary>
/// Kind of member or type a modifier changes. Numeric values match the legacy file.
/// </summary>
public enum ModifierType
{
    /// <summary>
    /// A field.
    /// </summary>
    Field,

    /// <summary>
    /// A method.
    /// </summary>
    Method,

    /// <summary>
    /// A property.
    /// </summary>
    Property,

    /// <summary>
    /// A type.
    /// </summary>
    Type
}
