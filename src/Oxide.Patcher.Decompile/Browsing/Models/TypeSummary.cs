namespace Oxide.Patcher.Decompile.Browsing.Models;

/// <summary>
/// One type of an assembly, as the code browser shows it.
/// </summary>
/// <param name="AssemblyName">The assembly file name as it was asked for; a type found through a forward carries the name of the assembly that defines it.</param>
/// <param name="FullName">The Cecil full name, nested types written <c>Outer/Inner</c>: the form hooks store.</param>
/// <param name="Name">The C# name without namespace and enclosing types, with its own type parameters, for example <c>Box&lt;T&gt;</c>.</param>
/// <param name="Namespace">The namespace, empty for the global one; a nested type has the namespace of its outermost type.</param>
/// <param name="Kind">What the type is.</param>
/// <param name="Declaration">The C# header, for example <c>public sealed class BasePlayer : BaseCombatEntity, IFoo</c>; type constraints are left out.</param>
/// <param name="IsCompilerGenerated">The compiler made the type (its name, or that of an enclosing type, has angle brackets).</param>
/// <param name="IsNested">The type is declared inside another type.</param>
public sealed record TypeSummary(
    string AssemblyName,
    string FullName,
    string Name,
    string Namespace,
    TypeKind Kind,
    string Declaration,
    bool IsCompilerGenerated,
    bool IsNested);
