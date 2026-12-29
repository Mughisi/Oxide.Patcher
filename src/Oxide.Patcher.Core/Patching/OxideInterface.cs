using Mono.Cecil;

namespace Oxide.Patcher.Patching;

/// <summary>
/// The hook entry points of <c>Oxide.Core.Interface</c>, read with Cecil from an Oxide.Core assembly that is never loaded as code.
/// Selects the <c>CallHook</c> or <c>CallDeprecatedHook</c> overload for a number of arguments the way the legacy patcher did: the
/// static overloads without an array parameter, ordered by parameter count, indexed by argument count. When none fits it falls back to
/// the overload that takes an array.
/// </summary>
public sealed class OxideInterface
{
    private const string _interfaceName = "Oxide.Core.Interface";
    private const string _callHook = "CallHook";
    private const string _callDeprecatedHook = "CallDeprecatedHook";
    private const string _initialize = "Initialize";

    // Parameters before the arguments: the hook name, or the hook name, the replacement name and the removal date.
    private const int _hookPrefix = 1;
    private const int _deprecatedPrefix = 3;

    private readonly Overloads _hook;
    private readonly Overloads _deprecated;
    private readonly MethodDefinition? _initializeMethod;

    private OxideInterface(AssemblyDefinition assembly, Overloads hook, Overloads deprecated, MethodDefinition? initialize)
    {
        Assembly = assembly;
        _hook = hook;
        _deprecated = deprecated;
        _initializeMethod = initialize;
    }

    /// <summary>
    /// The Oxide.Core assembly this interface was read from, so hooks that name it in an operand can resolve against the same instance.
    /// </summary>
    public AssemblyDefinition Assembly { get; }

    /// <summary>
    /// True when <c>Oxide.Core.Interface</c> has exactly one static <c>Initialize</c> method, which the Initialize Oxide hook calls.
    /// </summary>
    public bool HasInitialize => _initializeMethod is not null;

    /// <summary>
    /// True when <c>Oxide.Core.Interface</c> has at least one <c>CallHook</c> overload.
    /// </summary>
    public bool HasCallHook => _hook.Fixed.Count > 0 || _hook.Array is not null;

    /// <summary>
    /// Reads the hook overloads of an Oxide.Core assembly.
    /// </summary>
    /// <param name="oxideCore">The assembly. It must stay open while the interface is used.</param>
    /// <returns>The interface; one without overloads (<see cref="HasCallHook"/> is false) when the assembly has no <c>Oxide.Core.Interface</c>.</returns>
    public static OxideInterface Load(AssemblyDefinition oxideCore)
    {
        ArgumentNullException.ThrowIfNull(oxideCore);

        var type = oxideCore.MainModule.GetType(_interfaceName);
        var methods = type is null ? [] : type.Methods.Where(m => m.IsStatic && m.HasParameters).ToList();

        // With no such method, or several, the method is left out.
        var initializers = type is null ? [] : type.Methods.Where(m => m.IsStatic && m.Name == _initialize).Take(2).ToList();

        return new OxideInterface(
            oxideCore,
            Overloads.Of(methods, _callHook, _hookPrefix),
            Overloads.Of(methods, _callDeprecatedHook, _deprecatedPrefix),
            initializers.Count == 1 ? initializers[0] : null);
    }

    /// <summary>
    /// Imports <c>Oxide.Core.Interface.Initialize</c> into a module.
    /// </summary>
    /// <param name="target">The module being patched.</param>
    /// <returns>A reference usable in <paramref name="target"/>, or null when <see cref="HasInitialize"/> is false.</returns>
    public MethodReference? ResolveInitialize(ModuleDefinition target)
    {
        ArgumentNullException.ThrowIfNull(target);

        return _initializeMethod is null ? null : target.ImportReference(_initializeMethod);
    }

    /// <summary>
    /// Finds the overload for a number of arguments, without importing it anywhere.
    /// </summary>
    /// <param name="argumentCount">The number of arguments passed after the fixed ones.</param>
    /// <param name="deprecated">True for <c>CallDeprecatedHook</c>.</param>
    /// <returns>The fixed overload with exactly that many arguments, else the array overload, else null.</returns>
    public MethodDefinition? FindCallHook(int argumentCount, bool deprecated)
    {
        if (argumentCount < 0)
        {
            return null;
        }

        var overloads = deprecated ? _deprecated : _hook;
        var parameters = argumentCount + (deprecated ? _deprecatedPrefix : _hookPrefix);

        return overloads.Fixed.FirstOrDefault(m => m.Parameters.Count == parameters) ?? overloads.Array;
    }

    /// <summary>
    /// Finds the overload for a number of arguments and imports it into a module.
    /// </summary>
    /// <param name="target">The module being patched.</param>
    /// <param name="argumentCount">The number of arguments passed after the fixed ones.</param>
    /// <param name="deprecated">True for <c>CallDeprecatedHook</c>.</param>
    /// <returns>A reference usable in <paramref name="target"/>, or null when no overload fits (see <see cref="FindCallHook"/>).</returns>
    public MethodReference? ResolveCallHook(ModuleDefinition target, int argumentCount, bool deprecated)
    {
        ArgumentNullException.ThrowIfNull(target);

        var method = FindCallHook(argumentCount, deprecated);

        return method is null ? null : target.ImportReference(method);
    }

    /// <summary>
    /// Imports the <c>DateTime</c> type the deprecated overloads take, so the date variable has the type of the parameter it is passed to.
    /// </summary>
    /// <param name="target">The module being patched.</param>
    /// <returns>The type, or null when there is no deprecated overload.</returns>
    public TypeReference? ImportDateTime(ModuleDefinition target)
    {
        ArgumentNullException.ThrowIfNull(target);

        var parameter = _deprecated.Fixed.Concat(_deprecated.Array is null ? [] : [_deprecated.Array])
            .Where(m => m.Parameters.Count >= _deprecatedPrefix)
            .Select(m => m.Parameters[_deprecatedPrefix - 1])
            .FirstOrDefault();

        return parameter is null ? null : target.ImportReference(parameter.ParameterType);
    }

    /// <summary>
    /// Builds a reference to <c>DateTime::.ctor(int, int, int)</c> on the imported <c>DateTime</c> type.
    /// </summary>
    /// <param name="target">The module being patched.</param>
    /// <returns>The constructor, or null when there is no deprecated overload.</returns>
    public MethodReference? ImportDateTimeConstructor(ModuleDefinition target)
    {
        var dateTime = ImportDateTime(target);
        if (dateTime is null)
        {
            return null;
        }

        var constructor = new MethodReference(".ctor", target.TypeSystem.Void, dateTime) { HasThis = true };
        for (var i = 0; i < 3; i++)
        {
            constructor.Parameters.Add(new ParameterDefinition(target.TypeSystem.Int32));
        }

        return constructor;
    }

    private sealed record Overloads(List<MethodDefinition> Fixed, MethodDefinition? Array)
    {
        public static Overloads Of(List<MethodDefinition> methods, string name, int prefix)
        {
            var named = methods.Where(m => m.Name == name).ToList();
            var fixedOverloads = named
                .Where(m => !m.Parameters.Any(p => p.ParameterType.IsArray))
                .OrderBy(m => m.Parameters.Count)
                .ToList();
            var array = named.Where(m => m.Parameters[^1].ParameterType.IsArray && m.Parameters.Count == prefix + 1).FirstOrDefault()
                ?? named.FirstOrDefault(m => m.Parameters[^1].ParameterType.IsArray);

            return new Overloads(fixedOverloads, array);
        }
    }
}
