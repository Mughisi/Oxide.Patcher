using System.Collections.Immutable;
using Mono.Cecil;
using Oxide.Patcher.Models;
using Oxide.Patcher.Verification.Models;

namespace Oxide.Patcher.Verification.Review;

/// <summary>
/// Proposes methods that may be a removed hooked method under another name, type or signature.
/// </summary>
public interface ICandidateFinder
{
    /// <summary>
    /// Lists candidate methods for <paramref name="hook"/> in <paramref name="assembly"/>, best first.
    /// </summary>
    /// <param name="hook">The hook whose method is no longer found.</param>
    /// <param name="assembly">The new build of the hook's assembly.</param>
    /// <returns>The candidates, best first, in a deterministic order; empty when there is none.</returns>
    ImmutableArray<MethodCandidate> Find(HookDefinition hook, AssemblyDefinition assembly);
}
