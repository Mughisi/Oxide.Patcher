namespace Oxide.Patcher.Desktop.Models;

/// <summary>
/// One entry of a drop-down: a value of an enumeration and what the user reads for it.
/// </summary>
/// <typeparam name="T">The enumeration.</typeparam>
/// <param name="Value">The value.</param>
/// <param name="Label">The text.</param>
internal sealed record EnumOption<T>(T Value, string Label)
    where T : struct, Enum;
