using Oxide.Patcher.Patching.Weaving;

namespace Oxide.Patcher.Patching.Models;

/// <summary>
/// What <see cref="InjectionIndexResolver.Resolve"/> found: the index into the weaver, or why there is none.
/// </summary>
/// <param name="Index">The injection index counted against the weaver's current instructions; meaningful only when <paramref name="Code"/> is null.</param>
/// <param name="Code">The diagnostic code of the problem, or null when the index is usable.</param>
/// <param name="Message">What is wrong with the index, or null when it is usable.</param>
internal readonly record struct InjectionIndexResolution(int Index, string? Code, string? Message)
{
    /// <summary>
    /// True when <see cref="Index"/> points at an instruction of the weaver.
    /// </summary>
    public bool Succeeded => Code is null;
}
