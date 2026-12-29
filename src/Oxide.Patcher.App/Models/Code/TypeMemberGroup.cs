using System.Collections.Immutable;
using Oxide.Patcher.Decompile.Browsing.Models;

namespace Oxide.Patcher.App.Models.Code;

/// <summary>
/// The members of one kind of a type tab.
/// </summary>
/// <param name="Title">The heading.</param>
/// <param name="Kind">The kind of the members.</param>
/// <param name="Members">The members, by name.</param>
public sealed record TypeMemberGroup(string Title, MemberKind Kind, ImmutableArray<TypeMemberViewModel> Members);
