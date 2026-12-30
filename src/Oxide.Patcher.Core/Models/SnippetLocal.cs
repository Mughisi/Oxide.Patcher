namespace Oxide.Patcher.Models;

/// <summary>
/// A local of the target method that the code of a <see cref="CSharpHook"/> uses by name.
/// </summary>
/// <param name="Name">The name the code uses.</param>
/// <param name="Index">The number of the local in the method body.</param>
/// <param name="Type">The type of the value the name stands for.</param>
/// <param name="Field">Set when a lambda or local function captures the local: the field that holds it, in the object or struct that local <paramref name="Index"/> holds.</param>
public sealed record SnippetLocal(string Name, int Index, string Type, string? Field = null);
