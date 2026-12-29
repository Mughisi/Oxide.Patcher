using System.Collections.Concurrent;
using Mono.Cecil;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Assemblies;

/// <summary>
/// Finds types and methods of one assembly by name. Types are indexed when the index is created, and the methods of a type when it is first asked for.
/// </summary>
public sealed class AssemblyIndex
{
    private readonly Dictionary<string, TypeDefinition> _types = new(StringComparer.Ordinal);
    private readonly Lazy<Dictionary<string, ExportedType>> _exported;
    private readonly ConcurrentDictionary<TypeDefinition, Dictionary<string, List<MethodDefinition>>> _methods = new();

    /// <summary>
    /// Indexes every type of every module of an assembly, nested types included.
    /// </summary>
    /// <param name="assembly">The assembly. It must stay open while the index is used.</param>
    public AssemblyIndex(AssemblyDefinition assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        foreach (var module in assembly.Modules)
        {
            foreach (var type in module.GetTypes())
            {
                TypeCount++;
                _types.TryAdd(type.FullName, type);
            }
        }

        _exported = new Lazy<Dictionary<string, ExportedType>>(() => IndexExportedTypes(assembly));
    }

    /// <summary>
    /// The number of types in the assembly, nested types included.
    /// </summary>
    public int TypeCount { get; }

    /// <summary>
    /// Finds a type. A type that is not defined in the assembly but forwarded by it (a facade) is looked up in the assembly it is forwarded to.
    /// </summary>
    /// <param name="cecilFullName">The Cecil full name; nested types are written <c>Outer/Inner</c>.</param>
    /// <returns>The type, or null when it does not exist or its forward cannot be resolved.</returns>
    public TypeDefinition? FindType(string cecilFullName)
    {
        if (string.IsNullOrEmpty(cecilFullName))
        {
            return null;
        }

        if (_types.TryGetValue(cecilFullName, out var type))
        {
            return type;
        }

        return FindForwardedType(cecilFullName);
    }

    /// <summary>
    /// Follows a type forward. A nested type is found through the forward of its outermost type.
    /// </summary>
    private TypeDefinition? FindForwardedType(string cecilFullName)
    {
        var nestedPath = cecilFullName.Split('/');
        if (!_exported.Value.TryGetValue(nestedPath[0], out var exported))
        {
            return null;
        }

        TypeDefinition? type;
        try
        {
            type = exported.Resolve();
        }
        catch (AssemblyResolutionException)
        {
            return null;
        }

        for (var i = 1; i < nestedPath.Length && type is not null; i++)
        {
            var name = nestedPath[i];
            type = type.NestedTypes.FirstOrDefault(nested => nested.Name == name);
        }

        return type;
    }

    /// <summary>
    /// Finds the method of a type whose exposure, name and parameter types all equal those of <paramref name="signature"/>, as the legacy patcher did.
    /// The return type only chooses between otherwise equal overloads (existing hooks depend on that);
    /// use <see cref="FindMethodByNameAndParameters"/> to find a method whose exposure changed.
    /// </summary>
    /// <param name="typeName">The Cecil full name of the declaring type.</param>
    /// <param name="signature">The signature to look for.</param>
    /// <returns>
    /// The method, or null when the type does not exist, no method matches, or several still match after the return type was considered
    /// (the last case can be told apart by counting <see cref="FindMethodByNameAndParameters"/>).
    /// </returns>
    public MethodDefinition? FindMethod(string typeName, MethodSignature signature)
    {
        ArgumentNullException.ThrowIfNull(signature);

        var matches = FindMethodByNameAndParameters(typeName, signature)
            .Where(method => MethodSignatures.Of(method).Exposure == signature.Exposure)
            .ToList();
        if (matches.Count <= 1)
        {
            return matches.FirstOrDefault();
        }

        var sameReturnType = matches.Where(method => method.ReturnType.FullName == signature.ReturnType).ToList();

        return sameReturnType.Count == 1 ? sameReturnType[0] : null;
    }

    /// <summary>
    /// Finds the methods of a type with the name and parameter types of <paramref name="signature"/>, ignoring return type and exposure.
    /// </summary>
    /// <param name="typeName">The Cecil full name of the declaring type.</param>
    /// <param name="signature">The signature whose name and parameter types are looked for.</param>
    /// <returns>Every matching method; empty when the type or the name is unknown.</returns>
    public IReadOnlyList<MethodDefinition> FindMethodByNameAndParameters(string typeName, MethodSignature signature)
    {
        ArgumentNullException.ThrowIfNull(signature);

        var type = FindType(typeName);
        if (type is null || !MethodsOf(type).TryGetValue(signature.Name, out var named))
        {
            return [];
        }

        return named.Where(method => ParametersMatch(method, signature)).ToList();
    }

    private Dictionary<string, List<MethodDefinition>> MethodsOf(TypeDefinition type) =>
        _methods.GetOrAdd(type, static t =>
        {
            var byName = new Dictionary<string, List<MethodDefinition>>(StringComparer.Ordinal);
            foreach (var method in t.Methods)
            {
                if (!byName.TryGetValue(method.Name, out var list))
                {
                    byName[method.Name] = list = [];
                }

                list.Add(method);
            }

            return byName;
        });

    private static bool ParametersMatch(MethodDefinition method, MethodSignature signature)
    {
        if (method.Parameters.Count != signature.Parameters.Length)
        {
            return false;
        }

        for (var i = 0; i < method.Parameters.Count; i++)
        {
            if (method.Parameters[i].ParameterType.FullName != signature.Parameters[i])
            {
                return false;
            }
        }

        return true;
    }

    private static Dictionary<string, ExportedType> IndexExportedTypes(AssemblyDefinition assembly)
    {
        var exported = new Dictionary<string, ExportedType>(StringComparer.Ordinal);
        foreach (var module in assembly.Modules)
        {
            if (!module.HasExportedTypes)
            {
                continue;
            }

            foreach (var type in module.ExportedTypes)
            {
                exported.TryAdd(type.FullName, type);
            }
        }

        return exported;
    }
}
