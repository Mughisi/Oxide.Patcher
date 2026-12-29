using Mono.Cecil;
using Oxide.Patcher.Patching.Appliers;

namespace Oxide.Patcher.Patching.Weaving;

/// <summary>
/// Resolves the type of a new field (<c>Assembly|Namespace.Type</c>, generic arguments in brackets) to a Cecil type. Shared by <see cref="FieldInjector"/>,
/// which adds the field, and the project verifier, which checks that the type still resolves.
/// </summary>
internal sealed class FieldTypeParser(Func<AssemblyDefinition, Oxide.Patcher.Assemblies.AssemblyIndex> indexFor)
{
    private const string _dll = ".dll";

    private readonly Func<AssemblyDefinition, Oxide.Patcher.Assemblies.AssemblyIndex> _indexFor = indexFor;

    private static string SimpleName(string assemblyName) =>
        assemblyName.EndsWith(_dll, StringComparison.OrdinalIgnoreCase) ? assemblyName[..^_dll.Length] : assemblyName;

    /// <summary>
    /// Parses <c>Assembly|Type</c>, optionally followed by <c>[Argument,Argument]</c>. Fails with a reason when the text is malformed or an assembly or
    /// type is not found. <paramref name="missingAssembly"/> is the simple name of the assembly that was not found, or null.
    /// </summary>
    public bool TryParse(string text, AssemblyDefinition assembly, ModuleDefinition? oxideCoreModule, out TypeReference type, out string error, out string? missingAssembly)
    {
        type = null!;
        error = string.Empty;
        missingAssembly = null;

        var open = text.IndexOf('[', StringComparison.Ordinal);
        var close = open < 0 ? -1 : ClosingBracket(text, open);
        var arguments = new List<string>();
        string[] parts;
        if (close < 0)
        {
            parts = text.Split('|');
        }
        else
        {
            arguments = SplitArguments(text[(open + 1)..close]);
            parts = text[..open].Split('|');
        }

        if (parts.Length < 2)
        {
            error = $"'{text}' is not written Assembly|TypeFullName.";

            return false;
        }

        var module = FindModule(parts[0].Trim(), assembly, oxideCoreModule);
        if (module is null)
        {
            error = $"the assembly '{parts[0]}' was not found.";
            missingAssembly = SimpleName(parts[0].Trim());

            return false;
        }

        // The name of a plain type is trimmed; that of a generic one gets the argument count appended.
        var typeName = close < 0 ? parts[1].Trim() : $"{parts[1]}`{arguments.Count}";
        var definition = _indexFor(module.Assembly).FindType(typeName);
        if (definition is null)
        {
            error = $"the type '{parts[1]}' was not found in {module.Assembly.Name.Name}.";

            return false;
        }

        var argumentTypes = new List<TypeReference>();
        foreach (var argument in arguments)
        {
            if (!TryParse(argument, assembly, oxideCoreModule, out var argumentType, out error, out missingAssembly))
            {
                return false;
            }

            argumentTypes.Add(argumentType);
        }

        if (!definition.HasGenericParameters)
        {
            type = definition;

            return true;
        }

        var generic = new GenericInstanceType(definition);
        foreach (var argumentType in argumentTypes)
        {
            generic.GenericArguments.Add(argumentType);
        }

        type = generic;

        return true;
    }

    /// <summary>
    /// The index of the bracket that closes the one at <paramref name="open"/>, or -1 when the brackets are not balanced.
    /// </summary>
    private static int ClosingBracket(string text, int open)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] == '[')
            {
                depth++;
            }
            else if (text[i] == ']' && --depth == 0)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Splits the text between the brackets at its top-level commas.
    /// </summary>
    private static List<string> SplitArguments(string text)
    {
        var depth = 0;
        var start = 0;
        var arguments = new List<string>();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '[')
            {
                depth++;
            }
            else if (text[i] == ']')
            {
                depth--;
            }
            else if (text[i] == ',' && depth == 0)
            {
                arguments.Add(text[start..i].Trim());
                start = i + 1;
            }
        }

        arguments.Add(text[start..].Trim());

        return arguments;
    }

    private static ModuleDefinition? FindModule(string assemblyName, AssemblyDefinition assembly, ModuleDefinition? oxideCoreModule)
    {
        var simpleName = SimpleName(assemblyName);
        if (string.Equals(simpleName, assembly.Name.Name, StringComparison.OrdinalIgnoreCase))
        {
            return assembly.MainModule;
        }

        if (oxideCoreModule is not null && string.Equals(simpleName, oxideCoreModule.Assembly.Name.Name, StringComparison.OrdinalIgnoreCase))
        {
            return oxideCoreModule;
        }

        try
        {
            return assembly.MainModule.AssemblyResolver.Resolve(new AssemblyNameReference(simpleName, new Version(0, 0, 0, 0))).MainModule;
        }
        catch (AssemblyResolutionException)
        {
            return null;
        }
    }
}
