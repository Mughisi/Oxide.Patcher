using System.Collections.Immutable;
using Mono.Cecil;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Assemblies;

/// <summary>
/// Reads the <see cref="MethodSignature"/> of a Cecil method the way projects store it.
/// </summary>
public static class MethodSignatures
{
    /// <summary>
    /// Gets the signature of a method: exposure, return type and parameter types as full names.
    /// </summary>
    /// <param name="method">The method.</param>
    /// <returns>
    /// The signature. <c>protected</c> and <c>protected internal</c> both give <see cref="MethodExposure.Protected"/>;
    /// <c>internal</c> and <c>private protected</c> give <see cref="MethodExposure.Internal"/>.
    /// </returns>
    public static MethodSignature Of(MethodDefinition method)
    {
        ArgumentNullException.ThrowIfNull(method);

        MethodExposure exposure;
        if (method.IsPublic)
        {
            exposure = MethodExposure.Public;
        }
        else if (method.IsPrivate)
        {
            exposure = MethodExposure.Private;
        }
        else if (method.IsFamilyOrAssembly || method.IsFamily)
        {
            exposure = MethodExposure.Protected;
        }
        else
        {
            exposure = MethodExposure.Internal;
        }

        var parameters = ImmutableArray.CreateBuilder<string>(method.Parameters.Count);
        foreach (var parameter in method.Parameters)
        {
            parameters.Add(parameter.ParameterType.FullName);
        }

        return new MethodSignature(exposure, method.ReturnType.FullName, method.Name, parameters.MoveToImmutable());
    }
}
