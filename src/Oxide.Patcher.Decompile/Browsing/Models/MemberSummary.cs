using Oxide.Patcher.Models;

namespace Oxide.Patcher.Decompile.Browsing.Models;

/// <summary>
/// One member of a type, as the code browser shows it.
/// </summary>
/// <param name="Kind">What the member is.</param>
/// <param name="Name">
/// The metadata name (<c>.ctor</c>, <c>get_Health</c>, <c>Box`1</c>). The full name of a nested type is the outer full name, <c>/</c>,
/// and this name (which then starts with the namespace in the rare case the nested type carries one).
/// </param>
/// <param name="Display">The C# style line, for example <c>public void Hurt(float amount, string reason)</c>.</param>
/// <param name="Signature">The signature a hook stores; only methods have one.</param>
/// <param name="IsCompilerGenerated">The compiler made the member (a backing field, a lambda, a local function, a generated type).</param>
public sealed record MemberSummary(MemberKind Kind, string Name, string Display, MethodSignature? Signature, bool IsCompilerGenerated);
