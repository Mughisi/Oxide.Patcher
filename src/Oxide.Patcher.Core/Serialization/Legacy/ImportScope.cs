using Oxide.Patcher.Models;

namespace Oxide.Patcher.Serialization.Legacy;

/// <summary>
/// One failing-or-not parse of a hook, modifier or field; remembers who it is for messages.
/// </summary>
internal sealed class ImportScope(string code, string subject, string? assembly)
{
    public string Code { get; } = code;

    /// <summary>
    /// For example <c>hook 'OnThing'</c>.
    /// </summary>
    public string Subject { get; set; } = subject;

    public string? Assembly { get; set; } = assembly;

    public HookId? Hook { get; set; }

    public bool Failed { get; set; }
}
