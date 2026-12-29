using Oxide.Patcher.Decompile.Browsing.Models;
using Oxide.Patcher.Decompile.Models;

namespace Oxide.Patcher.App.Models.Code;

/// <summary>
/// One member of a type tab.
/// </summary>
/// <param name="Kind">What the member is.</param>
/// <param name="Name">Its metadata name.</param>
/// <param name="Display">Its C# line.</param>
/// <param name="Method">The method that opening it shows: the method itself, or the first accessor of a property or event.</param>
/// <param name="TypeFullName">The Cecil full name of a nested type; otherwise null.</param>
public sealed record TypeMemberViewModel(MemberKind Kind, string Name, string Display, MethodKey? Method, string? TypeFullName);
