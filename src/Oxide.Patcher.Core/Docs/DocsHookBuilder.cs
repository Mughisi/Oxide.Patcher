using Mono.Cecil;
using Oxide.Patcher.Docs.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Docs;

/// <summary>
/// Builds the documentation of one hook on a method that was found.
/// </summary>
/// <param name="resolver">Resolves argument tokens.</param>
/// <param name="analyzer">Reads the arguments of a Modify hook.</param>
internal sealed class DocsHookBuilder(ArgumentResolver resolver, ModifyArgumentAnalyzer analyzer)
{
    /// <summary>
    /// Builds the documentation.
    /// </summary>
    /// <param name="hook">A Simple, Modify or C# hook.</param>
    /// <param name="method">The hooked method.</param>
    /// <returns>The documentation; when an argument refers to something the method does not have, its <see cref="DocsHook.Error"/> says what.</returns>
    public DocsHook Build(HookDefinition hook, MethodDefinition method)
    {
        var documented = Start(hook) with { MethodData = MethodDataOf(method) };

        return hook switch
        {
            SimpleHook simple => BuildSimple(simple, method, documented),
            ModifyHook modify => BuildModify(modify, method, documented),
            // What the hook passes and takes back is only written in its code, which Start has already copied.
            CSharpHook => documented,
            _ => documented with { Error = $"Hooks of kind {hook.GetType().Name} are not documented." }
        };
    }

    /// <summary>
    /// The documentation of a hook without what is read from its method: the part that comes from the hook itself.
    /// </summary>
    /// <param name="hook">The hook.</param>
    /// <returns>The documentation, to which the caller adds what it found out.</returns>
    public static DocsHook Start(HookDefinition hook)
    {
        var backtick = hook.TypeName.IndexOf('`', StringComparison.Ordinal);

        return new DocsHook
        {
            Type = hook switch
            {
                ModifyHook => DocsHookType.Modify,
                CSharpHook => DocsHookType.CSharp,
                _ => DocsHookType.Simple
            },
            Name = hook.Name,
            HookName = hook.HookName,
            HookDescription = hook.Description,
            TargetType = backtick > 0 ? hook.TypeName[..backtick] : hook.TypeName,
            Category = hook.Category,
            ReturnBehavior = hook is SimpleHook simple ? simple.ReturnBehavior : ReturnBehavior.Continue,
            Source = hook is CSharpHook csharp ? string.Join('\n', csharp.Source) : null
        };
    }

    private static DocsMethodData MethodDataOf(MethodDefinition method)
    {
        var arguments = new ArgumentMap();
        foreach (var parameter in method.Parameters)
        {
            arguments.Set(parameter.Name, TypeNames.Readable(parameter.ParameterType));
        }

        return new DocsMethodData { MethodName = method.Name, ReturnType = TypeNames.Readable(method.ReturnType), Arguments = arguments };
    }

    private DocsHook BuildSimple(SimpleHook hook, MethodDefinition method, DocsHook documented)
    {
        var arguments = new ArgumentMap();
        string? returnType = null;
        var problem = FillArguments(hook, method, arguments) ?? ReturnTypeOf(hook, method, out returnType);

        return problem is null
            ? documented with { HookParameters = arguments, ReturnTypeOverwrite = returnType }
            : documented with { Error = problem };
    }

    private string? FillArguments(SimpleHook hook, MethodDefinition method, ArgumentMap arguments)
    {
        switch (hook.ArgumentBehavior)
        {
            case ArgumentBehavior.All:
                AddThis(method, arguments);
                AddParameters(method, arguments);
                break;
            case ArgumentBehavior.JustThis:
                AddThis(method, arguments);
                break;
            case ArgumentBehavior.JustParams:
                AddParameters(method, arguments);
                break;
            case ArgumentBehavior.UseArgumentString:
                foreach (var token in SplitArgumentString(hook.ArgumentString, out _))
                {
                    if (!resolver.TryResolve(token, method, out var name, out var type, out var problem))
                    {
                        return problem;
                    }

                    arguments.AddUnique(name, type);
                }

                break;
        }

        return null;
    }

    private string? ReturnTypeOf(SimpleHook hook, MethodDefinition method, out string? returnType)
    {
        returnType = null;
        switch (hook.ReturnBehavior)
        {
            case ReturnBehavior.ExitWhenNonNull or ReturnBehavior.ExitWhenValidType or ReturnBehavior.ModifyRefArg:
                returnType = hook.Signature.ReturnType == "System.Void" ? null : TypeNames.Transform(hook.Signature.ReturnType);
                break;
            case ReturnBehavior.UseArgumentString:
                SplitArgumentString(hook.ArgumentString, out var mapped);
                if (mapped is not null)
                {
                    if (!resolver.TryResolve(mapped, method, out _, out var type, out var problem))
                    {
                        return problem;
                    }

                    returnType = type;
                }

                break;
        }

        return null;
    }

    private static void AddThis(MethodDefinition method, ArgumentMap arguments) =>
        arguments.AddUnique("instance", TypeNames.Readable(method.DeclaringType));

    private static void AddParameters(MethodDefinition method, ArgumentMap arguments)
    {
        foreach (var parameter in method.Parameters)
        {
            var name = parameter.Name;
            if (name == "instance" && arguments.ContainsKey("instance"))
            {
                name = ArgumentResolver.TypeArgumentName(parameter.ParameterType.Name);
            }

            arguments.AddUnique(name, TypeNames.Readable(parameter.ParameterType));
        }
    }

    /// <summary>
    /// Splits an argument string as the legacy tool did: spaces removed, the text before <c>=&gt;</c> split at commas. Unknown tokens are not rejected.
    /// </summary>
    private static string[] SplitArgumentString(string? text, out string? returnValue)
    {
        returnValue = null;
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var parts = text.Replace(" ", string.Empty, StringComparison.Ordinal).Split("=>", StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return [];
        }

        returnValue = parts.Length > 1 ? parts[1] : null;

        return parts[0].Split(',');
    }

    private DocsHook BuildModify(ModifyHook hook, MethodDefinition method, DocsHook documented)
    {
        if (string.IsNullOrEmpty(hook.ArgumentOverride))
        {
            var analysis = analyzer.Analyze(hook, method);
            if (analysis.Problem is not null)
            {
                return documented with { Error = analysis.Problem };
            }

            // A tested result means a plugin may return a value; only the behaviour is worked out, not its type.
            return documented with
            {
                HookParameters = analysis.Arguments,
                ReturnBehavior = analysis.ReturnsValue ? ReturnBehavior.ExitWhenNonNull : ReturnBehavior.Continue
            };
        }

        // The author wrote the arguments and result type: 'type name, type name : returnType'.
        var (parameters, returnType) = ParseOverride(hook.ArgumentOverride);

        return documented with
        {
            HookParameters = parameters,
            ReturnTypeOverwrite = returnType,
            ReturnBehavior = returnType is null ? ReturnBehavior.Continue : ReturnBehavior.UseArgumentString
        };
    }

    private static (ArgumentMap Parameters, string? ReturnType) ParseOverride(string text)
    {
        var parameters = new ArgumentMap();
        var sides = text.Split(':');
        if (sides[0].Length > 0)
        {
            var index = 1;
            foreach (var argument in sides[0].Split(','))
            {
                var typeAndName = argument.Trim().Split(' ');
                var name = typeAndName.Length == 1 ? $"oxide_{index++}" : typeAndName[1];
                while (parameters.ContainsKey(name))
                {
                    name = $"oxide_{index++}";
                }

                parameters.Set(name, typeAndName[0]);
            }
        }

        var returnType = sides.Length == 2 && sides[1].Length > 0 ? sides[1].Trim() : null;

        return (parameters, returnType);
    }
}
