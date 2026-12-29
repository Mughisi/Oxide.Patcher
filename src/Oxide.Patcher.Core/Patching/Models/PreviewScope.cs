using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Preview;

namespace Oxide.Patcher.Patching.Models;

/// <summary>
/// What a preview run shows. The run's project holds only the hooks that matter for it (<see cref="MethodPreviewer"/>).
/// </summary>
/// <param name="AssemblyName">The name of the manifest of the run the method is in.</param>
/// <param name="TypeName">The declaring type.</param>
/// <param name="Method">The method.</param>
/// <param name="Before">The hook to stop in front of; null applies every hook of the method.</param>
/// <param name="WithImage">Whether the assembly is serialised.</param>
/// <param name="Modifiers">The modifiers of the whole project: the appliers see them, none is applied.</param>
internal sealed record PreviewScope(string AssemblyName, string TypeName, MethodSignature Method, HookId? Before, bool WithImage, IReadOnlyList<ModifierDefinition> Modifiers)
{
    /// <summary>
    /// See <see cref="PreviewRequest.DescribeOperand"/>.
    /// </summary>
    public Func<object?, string?>? DescribeOperand { get; init; }

    /// <summary>
    /// See <see cref="PreviewRequest.IncludesBefore"/>.
    /// </summary>
    public bool IncludesBefore { get; init; }
}
