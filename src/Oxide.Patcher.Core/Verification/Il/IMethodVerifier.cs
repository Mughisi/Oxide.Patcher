using System.Collections.Immutable;
using Mono.Cecil;
using Oxide.Patcher.Verification.Models;

namespace Oxide.Patcher.Verification.Il;

/// <summary>
/// Checks the IL of some methods of an assembly. The patch engine depends on this, not on a particular verifier.
/// </summary>
public interface IMethodVerifier
{
    /// <summary>
    /// Verifies <paramref name="methods"/> of <paramref name="assembly"/> as the assembly is now (in memory).
    /// </summary>
    /// <param name="assembly">The assembly; it is serialised to verify it and is not changed.</param>
    /// <param name="methods">Methods of <paramref name="assembly"/>.</param>
    /// <param name="ct">Checked before each method, so verifying a large assembly can be cancelled part way.</param>
    /// <returns>
    /// Every error found, in method order; empty when all are valid. A method that cannot be verified at all gets one error with the code
    /// <see cref="VerifierError.NotVerifiedCode"/>. Expected problems (a missing reference) never throw.
    /// </returns>
    ImmutableArray<VerifierError> Verify(AssemblyDefinition assembly, IEnumerable<MethodDefinition> methods, CancellationToken ct = default);
}
