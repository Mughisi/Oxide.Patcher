namespace Oxide.Patcher.Models;

/// <summary>
/// A field added to a type.
/// </summary>
/// <param name="Name">The field name.</param>
/// <param name="AssemblyName">Assembly the type is in.</param>
/// <param name="TypeName">Type the field is added to, nested types written <c>Outer/Inner</c>.</param>
/// <param name="FieldType">The field type as a fully qualified type name.</param>
/// <param name="Flagged">True when a game update changed the type and the field needs review.</param>
/// <param name="FlagReason">Why the field is flagged.</param>
public sealed record NewField(string Name, string AssemblyName, string TypeName, string FieldType, bool Flagged, string? FlagReason);
