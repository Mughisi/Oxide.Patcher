using Mono.Cecil;

namespace Oxide.Patcher.Authoring.Importing;

/// <summary>
/// What an instruction reads or sets: a local, a field of a local that is a struct at any depth, or a captured local in an object the compiler made.
/// </summary>
/// <param name="Local">The number of the local, or <see cref="InClosure"/>.</param>
/// <param name="Path">The full names of the fields that lead to the place, each followed by a semicolon; empty for the whole local.</param>
internal readonly record struct LocalUse(int Local, string Path = "")
{
    /// <summary>
    /// The number for a captured local in an object, which no local of the method is.
    /// </summary>
    public const int InClosure = -1;

    /// <summary>
    /// A captured local, by the field of the closure class that holds it.
    /// </summary>
    public static LocalUse Captured(FieldReference field) => new(InClosure, $"{field.DeclaringType.GetElementType().FullName}::{field.Name};");

    /// <summary>
    /// Every captured local a closure class holds.
    /// </summary>
    public static LocalUse AllCapturedIn(TypeDefinition closure) => new(InClosure, closure.FullName + "::");

    /// <summary>
    /// A field of this place.
    /// </summary>
    public LocalUse Of(FieldReference field) => this with { Path = Path + field.FullName + ";" };

    /// <summary>
    /// Whether this is the same place as another or has it as a part.
    /// </summary>
    public bool Covers(LocalUse other) => Local == other.Local && other.Path.StartsWith(Path, StringComparison.Ordinal);
}
