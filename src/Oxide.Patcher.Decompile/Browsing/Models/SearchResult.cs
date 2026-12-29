using Oxide.Patcher.Models;

namespace Oxide.Patcher.Decompile.Browsing.Models;

/// <summary>
/// One hit of a search.
/// </summary>
/// <param name="Kind">What was found; <see cref="MemberKind.NestedType"/> for a type, top-level or nested.</param>
/// <param name="AssemblyName">The assembly file name, as a hook stores it.</param>
/// <param name="TypeFullName">The Cecil full name of the declaring type of a member, or of the type itself for a type.</param>
/// <param name="Display">The C# style line of the member, or the declaration of the type.</param>
/// <param name="Signature">The signature a hook stores; only methods have one.</param>
/// <param name="Score">How well the name matches; higher is better. Only the order of the values means anything.</param>
public sealed record SearchResult(
    MemberKind Kind,
    string AssemblyName,
    string TypeFullName,
    string Display,
    MethodSignature? Signature,
    int Score);
