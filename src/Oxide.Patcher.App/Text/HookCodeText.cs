using System.Collections.Immutable;
using System.Globalization;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;

namespace Oxide.Patcher.App.Text;

/// <summary>
/// What a hook reads as in C#, for the places where the decompiled text does not have it: the call a Simple or an Initialize Oxide hook makes, a comment for a
/// Modify hook, whose instructions have no C# of their own, and the code of a C# hook. It is a description, not decompiled code.
/// </summary>
public static class HookCodeText
{
    internal const string IndentUnit = "    ";

    private const string _interface = "Interface";

    /// <summary>
    /// The lines of a hook, without the indentation of the place they are shown at.
    /// </summary>
    /// <param name="hook">The hook.</param>
    /// <param name="scope">
    /// What the method has in scope, for the names of what the hook passes; default or empty when that is not known, and then the parameters are named <c>a0</c>.
    /// </param>
    /// <returns>The lines; blocks are indented by four spaces.</returns>
    public static ImmutableArray<string> Of(HookDefinition hook, ImmutableArray<ScopeSymbol> scope)
    {
        ArgumentNullException.ThrowIfNull(hook);

        var known = scope.IsDefault ? [] : scope;

        return hook switch
        {
            SimpleHook simple => Simple(simple, known),
            ModifyHook modify => [Comment(modify)],
            InitOxideHook => [_interface + ".Initialize();"],
            CSharpHook csharp => Code(csharp),
            _ => [],
        };
    }

    // The code as it was written, under a comment that says what of the method it takes the place of.
    private static ImmutableArray<string> Code(CSharpHook hook)
    {
        var source = hook.Source.IsDefault ? [] : hook.Source;
        var isEmpty = source.All(string.IsNullOrWhiteSpace);

        return hook.Mode switch
        {
            CSharpHookMode.Replace => [(isEmpty ? "// removes " : "// replaces ") + Count(hook.ReplaceCount) + (isEmpty ? string.Empty : " with:"), .. isEmpty ? [] : source],
            CSharpHookMode.ReplaceBody => [isEmpty ? "// replaces the whole method with nothing" : "// replaces the whole method with:", .. isEmpty ? [] : source],
            _ => isEmpty ? ["// no code"] : source,
        };
    }

    private static string Comment(ModifyHook hook)
    {
        var (removed, inserted) = (hook.RemoveCount, hook.Instructions.Length);
        if (removed <= 0)
        {
            return $"// {Count(inserted)}, no C# for {(inserted == 1 ? "it" : "them")}";
        }

        return inserted == 0
            ? $"// removes {Count(removed)}, no C# for it"
            : string.Create(CultureInfo.InvariantCulture, $"// replaces {Count(removed)} with {inserted}, no C# for it");
    }

    private static string Count(int count) =>
        string.Create(CultureInfo.InvariantCulture, $"{count} IL {(count == 1 ? "instruction" : "instructions")}");

    private static ImmutableArray<string> Simple(SimpleHook hook, ImmutableArray<ScopeSymbol> scope)
    {
        var arguments = new List<string> { Quoted(hook.HookName) };
        if (hook.Deprecation is { } deprecation)
        {
            var date = deprecation.RemovalDate;
            arguments.Add(Quoted(deprecation.ReplacementHook));
            arguments.Add(string.Create(CultureInfo.InvariantCulture, $"new DateTime({date.Year}, {date.Month}, {date.Day})"));
        }

        arguments.AddRange(Passed(hook, scope));
        var call = $"{_interface}.{(hook.Deprecation is null ? "CallHook" : "CallDeprecatedHook")}({string.Join(", ", arguments)});";
        var expression = call[..^1];
        var returns = hook.Signature.ReturnType;
        var isVoid = returns == "System.Void";

        switch (hook.ReturnBehavior)
        {
            case ReturnBehavior.ExitWhenNonNull or ReturnBehavior.ExitWhenValidType when isVoid:
                return [$"if ({expression} != null)", "{", IndentUnit + "return;", "}"];

            case ReturnBehavior.ExitWhenNonNull when returns == "System.Boolean":
                return [$"object returnvar = {call}", "if (returnvar != null)", "{", IndentUnit + "return returnvar is bool && (bool)returnvar;", "}"];

            case ReturnBehavior.ExitWhenNonNull or ReturnBehavior.ExitWhenValidType:
                return Typed(call, TypeName(returns), type => $"return ({type})returnvar;");

            case ReturnBehavior.UseArgumentString when ArgumentStringParser.ParseReturn(hook.ArgumentString).Return is { } mapping:
                if (mapping.Kind == ReturnTargetKind.Return)
                {
                    return isVoid ? [call] : Typed(call, TypeName(returns), type => $"return ({type})returnvar;");
                }

                var (token, parameter) = mapping.Kind == ReturnTargetKind.Parameter
                    ? (Token('a', mapping.Index), true)
                    : (Token('l', mapping.Index), false);
                var symbol = scope.FirstOrDefault(s => s.Token == token);
                var target = symbol?.Name ?? token;
                var targetType = symbol?.Type ?? (parameter && mapping.Index < hook.Signature.Parameters.Length ? TypeName(hook.Signature.Parameters[mapping.Index]) : "object");

                return Typed(call, targetType, type => $"{target} = ({type})returnvar;");

            default:
                return [call];
        }
    }

    private static ImmutableArray<string> Typed(string call, string type, Func<string, string> then) =>
        [$"object returnvar = {call}", $"if (returnvar is {type})", "{", IndentUnit + then(type), "}"];

    private static IEnumerable<string> Passed(SimpleHook hook, ImmutableArray<ScopeSymbol> scope)
    {
        if (hook.ArgumentBehavior == ArgumentBehavior.UseArgumentString)
        {
            var text = hook.ArgumentString;
            var arrow = text?.IndexOf("=>", StringComparison.Ordinal) ?? -1;
            var parsed = ArgumentStringParser.Parse(arrow < 0 ? text : text![..arrow]);

            // A string that does not parse is shown as it was typed: the hook will not apply, and the editor says why.
            return parsed.Errors.IsEmpty
                ? parsed.Expressions.Select(expression => Spelled(expression, scope))
                : [(arrow < 0 ? text! : text![..arrow]).Trim()];
        }

        var passed = new List<string>();
        var takesThis = hook.ArgumentBehavior is ArgumentBehavior.All or ArgumentBehavior.JustThis;
        if (takesThis && (scope.IsEmpty || scope.Any(static symbol => symbol.Kind == ScopeKind.This)))
        {
            passed.Add("this");
        }

        if (hook.ArgumentBehavior is ArgumentBehavior.All or ArgumentBehavior.JustParams)
        {
            // As the engine does, the out parameters are left out. Without a scope nothing says which those are.
            passed.AddRange(scope.IsEmpty
                ? Enumerable.Range(0, hook.Signature.Parameters.Length).Select(static i => Token('a', i))
                : scope.Where(static symbol => symbol.Kind == ScopeKind.Parameter && !symbol.IsOut).Select(static symbol => symbol.Name ?? symbol.Token));
        }

        return passed;
    }

    private static string Spelled(ArgumentExpression expression, ImmutableArray<ScopeSymbol> scope)
    {
        var head = expression.Kind switch
        {
            ArgumentKind.This => "this",
            ArgumentKind.True => "true",
            ArgumentKind.False => "false",
            ArgumentKind.Null => "null",
            ArgumentKind.Parameter => Named(Token('a', expression.Index)),
            ArgumentKind.Local => Named(Token('l', expression.Index)),
            _ => Token('r', expression.Index),
        };

        return expression.Members.IsEmpty ? head : head + "." + string.Join(".", expression.Members);

        string Named(string token) => scope.FirstOrDefault(symbol => symbol.Token == token)?.Name ?? token;
    }

    private static string Token(char letter, int index) => string.Create(CultureInfo.InvariantCulture, $"{letter}{index}");

    private static string Quoted(string? text) => "\"" + (text ?? string.Empty).Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static string TypeName(string fullName) => fullName switch
    {
        "System.Boolean" => "bool",
        "System.Byte" => "byte",
        "System.Char" => "char",
        "System.Decimal" => "decimal",
        "System.Double" => "double",
        "System.Int16" => "short",
        "System.Int32" => "int",
        "System.Int64" => "long",
        "System.Object" => "object",
        "System.SByte" => "sbyte",
        "System.Single" => "float",
        "System.String" => "string",
        "System.UInt16" => "ushort",
        "System.UInt32" => "uint",
        "System.UInt64" => "ulong",
        _ => fullName[(fullName.LastIndexOf('.') + 1)..].Replace('/', '.'),
    };
}
