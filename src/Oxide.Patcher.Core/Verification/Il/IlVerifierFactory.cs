using Oxide.Patcher.Assemblies;

namespace Oxide.Patcher.Verification.Il;

/// <summary>
/// Makes <see cref="IlVerifier"/> instances.
/// </summary>
public sealed class IlVerifierFactory : IMethodVerifierFactory
{
    /// <inheritdoc/>
    public IMethodVerifier Create(IAssemblySource references) => new IlVerifier(references);
}
