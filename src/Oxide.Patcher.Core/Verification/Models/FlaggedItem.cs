using Oxide.Patcher.Models;
using Oxide.Patcher.Verification.Review;

namespace Oxide.Patcher.Verification.Models;

/// <summary>
/// One hook, modifier or new field that verification flagged. The verifier never changes a project: a caller that wants the flag stored writes
/// <see cref="Text"/> into the item's <c>FlagReason</c> and sets its <c>Flagged</c>.
/// </summary>
/// <param name="ItemKind">One of <see cref="FlaggedItemKinds"/>.</param>
/// <param name="Name">The item's name, see <see cref="FlaggedItemKinds"/>; with <paramref name="AssemblyName"/> and the kind it finds the item again.</param>
/// <param name="AssemblyName">The assembly the item belongs to.</param>
/// <param name="Kind">Why it was flagged.</param>
/// <param name="Text">The human-readable reason, ready to be stored as the flag reason.</param>
/// <param name="Hook">The identity of the flagged hook (<see cref="FlaggedItemKinds.Hook"/> items); null for other kinds.</param>
/// <param name="Modifier">
/// The full signature of the flagged modifier (<see cref="FlaggedItemKinds.Modifier"/> items); null for other kinds. A modifier name is not unique
/// (overloads share <c>Type::member</c>), so a caller finds the modifier by assembly, name and this signature.
/// </param>
/// <param name="CurrentHash">
/// The hash of the target method as it is now (<see cref="MethodHasher.Hash"/>), set on <see cref="FlagKind.BodyChanged"/> hook items where the
/// body could be read. Null otherwise.
/// </param>
public sealed record FlaggedItem(
    string ItemKind,
    string Name,
    string AssemblyName,
    FlagKind Kind,
    string Text,
    HookId? Hook = null,
    ModifierSignature? Modifier = null,
    string? CurrentHash = null);
