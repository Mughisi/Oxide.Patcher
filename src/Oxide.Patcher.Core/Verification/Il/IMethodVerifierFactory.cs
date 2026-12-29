using Oxide.Patcher.Assemblies;

namespace Oxide.Patcher.Verification.Il;

/// <summary>
/// Makes a <see cref="IMethodVerifier"/> that resolves the references of the verified assembly from one folder.
/// </summary>
public interface IMethodVerifierFactory
{
    /// <summary>
    /// Creates a verifier.
    /// </summary>
    /// <param name="references">Where the assemblies the verified assembly references are read from, by file name (<c>Name.dll</c>).</param>
    /// <returns>The verifier.</returns>
    IMethodVerifier Create(IAssemblySource references);
}
