using Oxide.Patcher.Models;

namespace Oxide.Patcher.Serialization;

/// <summary>
/// A method as the hooks of one assembly name it. The return type is not part of it: it only tells overloads apart that differ in nothing else.
/// </summary>
/// <param name="Type">The declaring type.</param>
/// <param name="Signature">Exposure, name and parameters.</param>
internal readonly record struct HookedMethod(string Type, string Signature)
{
    public static HookedMethod Of(HookDefinition hook)
    {
        var parameters = hook.Signature.Parameters.IsDefault ? [] : hook.Signature.Parameters;

        return new HookedMethod(hook.TypeName, string.Join('\u001f', [hook.Signature.Exposure.ToString(), hook.Signature.Name, .. parameters]));
    }
}
