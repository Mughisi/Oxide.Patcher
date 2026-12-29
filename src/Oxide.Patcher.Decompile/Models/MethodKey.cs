using Oxide.Patcher.Models;

namespace Oxide.Patcher.Decompile.Models;

/// <summary>
/// Identifies one method of a game folder the way a hook does: the assembly file name, the Cecil full name of the declaring type
/// (nested types written <c>Outer/Inner</c>) and the method signature.
/// </summary>
/// <param name="AssemblyName">The assembly file name exactly as the hook stores it, for example <c>Assembly-CSharp.dll</c>. The session reads <c>X_Original.dll</c> when it exists and <c>X.dll</c> otherwise (the rule of <c>AssemblyLoader</c>).</param>
/// <param name="TypeName">The Cecil full name of the declaring type.</param>
/// <param name="Signature">The method signature; see <c>AssemblyIndex.FindMethod</c> for how it is matched.</param>
public readonly record struct MethodKey(string AssemblyName, string TypeName, MethodSignature Signature)
{
    /// <summary>
    /// Gets the key of the method a hook targets.
    /// </summary>
    /// <param name="hook">The hook.</param>
    /// <returns>The key of the hook's assembly, type and signature.</returns>
    public static MethodKey Of(HookDefinition hook)
    {
        ArgumentNullException.ThrowIfNull(hook);

        return new MethodKey(hook.AssemblyName, hook.TypeName, hook.Signature);
    }
}
