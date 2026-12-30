using Oxide.Patcher.Models;

namespace Oxide.Patcher.Docs.Models;

/// <summary>
/// The documentation of one hook. The property names are those of the legacy <c>docs.json</c>; consumers of the legacy file keep working.
/// Null properties are not written.
/// </summary>
public sealed record DocsHook
{
    /// <summary>
    /// The kind of hook.
    /// </summary>
    public DocsHookType Type { get; init; }

    /// <summary>
    /// The unique hook name.
    /// </summary>
    public string? Name { get; init; }

    /// <summary>
    /// The name plugins subscribe to.
    /// </summary>
    public string? HookName { get; init; }

    /// <summary>
    /// The free text description of the hook.
    /// </summary>
    public string? HookDescription { get; init; }

    /// <summary>
    /// Argument name to readable type, in the order the plugin receives them; null when they could not be worked out, and for a C# hook, whose code says what it passes (<see cref="Source"/>).
    /// </summary>
    public IReadOnlyDictionary<string, string>? HookParameters { get; init; }

    /// <summary>
    /// The readable type of the value a plugin may return to change the result; null when the hook does not take one, and for a C# hook.
    /// </summary>
    public string? ReturnTypeOverwrite { get; init; }

    /// <summary>
    /// What happens with the value a plugin returns.
    /// </summary>
    public ReturnBehavior ReturnBehavior { get; init; } = ReturnBehavior.Continue;

    /// <summary>
    /// The target type without its generic arity, nested types written <c>Outer/Inner</c>.
    /// </summary>
    public string? TargetType { get; init; }

    /// <summary>
    /// The free text category.
    /// </summary>
    public string? Category { get; init; }

    /// <summary>
    /// The hooked method.
    /// </summary>
    public DocsMethodData? MethodData { get; init; }

    /// <summary>
    /// The decompiled code around the injected call. Never set here; the property is kept for compatibility with the files of the legacy tool.
    /// </summary>
    public string? CodeAfterInjection { get; init; }

    /// <summary>
    /// Why the hook could not be documented completely (for example its method is missing); null for a hook that is. Not part of the legacy file.
    /// </summary>
    public string? Error { get; init; }

    /// <summary>
    /// The C# code of a C# hook, lines separated by LF; null for the other kinds. Not part of the legacy file.
    /// </summary>
    public string? Source { get; init; }
}
