using System.Collections.Immutable;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Verification.Models;

namespace Oxide.Patcher.Verification.Il;

/// <summary>
/// The verifier used when verification is off: it finds nothing, so the engine keeps every woven method as it is.
/// </summary>
public sealed class NullMethodVerifier : IMethodVerifier, IMethodVerifierFactory
{
    private NullMethodVerifier()
    {
    }

    /// <summary>
    /// The one instance.
    /// </summary>
    public static NullMethodVerifier Instance { get; } = new();

    /// <inheritdoc/>
    public ImmutableArray<VerifierError> Verify(AssemblyDefinition assembly, IEnumerable<MethodDefinition> methods, CancellationToken ct = default) => [];

    /// <inheritdoc/>
    public IMethodVerifier Create(IAssemblySource references) => this;
}
