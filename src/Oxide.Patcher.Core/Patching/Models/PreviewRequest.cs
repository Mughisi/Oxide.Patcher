using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Preview;

namespace Oxide.Patcher.Patching.Models;

/// <summary>
/// What <see cref="MethodPreviewer"/> is asked to show.
/// </summary>
/// <param name="Project">
/// The merged project. The hook <paramref name="Before"/> must be in it, so a disabled hook has to be enabled first; a flagged one is in it but, as in a run, not applied.
/// </param>
/// <param name="AssemblyName">The file name of the assembly the method is in; the project may have nothing for it yet.</param>
/// <param name="TypeName">The Cecil full name of the declaring type.</param>
/// <param name="Method">The method.</param>
/// <param name="Before">The hook the preview stops in front of; null applies every hook of the method.</param>
/// <param name="WithImage">True also gives the assembly with the method as shown, for a decompiler. Writing it takes most of the time of a preview.</param>
public sealed record PreviewRequest(ResolvedProject Project, string AssemblyName, string TypeName, MethodSignature Method, HookId? Before, bool WithImage)
{
    /// <summary>
    /// What a list shows in place of the operand of an instruction the hook <see cref="Before"/> inserts (<see cref="PreviewedOwnHook.ShortOperands"/>); it gets
    /// the operand of the Cecil instruction and returns null where there is nothing shorter. Null when that is not asked for.
    /// </summary>
    public Func<object?, string?>? DescribeOperand { get; init; }

    /// <summary>
    /// True applies <see cref="Before"/> too and stops behind it: the rows and the image have it, it is the last of <see cref="MethodPreview.Earlier"/>, and there
    /// is no <see cref="MethodPreview.Own"/>. False, the default, stops in front of it.
    /// </summary>
    public bool IncludesBefore { get; init; }
}
