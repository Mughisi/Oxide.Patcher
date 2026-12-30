using Mono.Cecil;

namespace Oxide.Patcher.Authoring.Compiling;

/// <summary>
/// What C# says about members that are read from an assembly.
/// </summary>
internal static class CecilFacts
{
    /// <summary>
    /// True for a C# <c>static class</c>.
    /// </summary>
    public static bool IsStaticClass(this TypeDefinition type) => type is { IsAbstract: true, IsSealed: true };

    /// <summary>
    /// True when the method returns nothing.
    /// </summary>
    public static bool ReturnsVoid(this MethodDefinition method) =>
        CSharpTypeName.WithoutModifiers(method.ReturnType).MetadataType == MetadataType.Void;

    /// <summary>
    /// True for an <c>in</c> or <c>ref readonly</c> parameter.
    /// </summary>
    public static bool IsReadOnlyReference(this ParameterDefinition parameter) =>
        parameter.HasCustomAttributes && parameter.CustomAttributes.Any(attribute => attribute.AttributeType.FullName
            is "System.Runtime.CompilerServices.IsReadOnlyAttribute" or "System.Runtime.CompilerServices.RequiresLocationAttribute");
}
