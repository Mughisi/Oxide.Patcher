using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Models.Editing;

/// <summary>
/// A hook at one place: which hook it is, the method body and the instructions it covers. Equal keys mean that a context fingerprint taken for one fits the other.
/// </summary>
/// <param name="Id">The hook.</param>
/// <param name="Assembly">The assembly it targets.</param>
/// <param name="Type">The type it targets.</param>
/// <param name="Signature">The method it targets, as text, so that equality is by value.</param>
/// <param name="Index">The injection index.</param>
/// <param name="Base">The body the index counts in.</param>
/// <param name="AnchorLength">How many instructions the hook covers.</param>
/// <param name="MsilHash">Hash of the method body the hook is made for: the same method of another game build has another one.</param>
public sealed record HookPositionKey(HookId Id, string Assembly, string Type, string Signature, int Index, IndexBase Base, int AnchorLength, string MsilHash);
