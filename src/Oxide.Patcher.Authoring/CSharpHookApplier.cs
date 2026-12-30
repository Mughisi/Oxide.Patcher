using System.Runtime.CompilerServices;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Authoring.Compiling;
using Oxide.Patcher.Authoring.Importing;
using Oxide.Patcher.Authoring.References;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;
using Oxide.Patcher.Verification.Review;

namespace Oxide.Patcher.Authoring;

/// <summary>
/// Applies <see cref="CSharpHook"/>s: compiles the code against the game as it was shipped and weaves the result into the method.
/// </summary>
/// <remarks>
/// <para>
/// Each local of the hook has to be where the hook says, with the type it says, whether the code uses it or not: another number or type means that the
/// method was changed, and the code would then read some other local. Where only the hash of the method is another one, the hook is applied with a warning. Code that replaces the whole method uses none of them, so there they do not count.
/// </para>
/// <para>
/// Any failure (Oxide.Core is missing, a local moved, the code has an error, or it cannot stand at its place) is a failed result with a diagnostic, and leaves the weaver untouched.
/// </para>
/// <para>
/// The references are read once per <see cref="AssemblyLoader"/>. One instance may serve several runs at the same time.
/// </para>
/// </remarks>
public sealed class CSharpHookApplier : IHookApplier
{
    private readonly ConditionalWeakTable<AssemblyLoader, GameCompilers> _compilers = [];

    /// <inheritdoc />
    public Type HookType => typeof(CSharpHook);

    /// <inheritdoc />
    public HookResult Apply(HookDefinition hook, HookApplyContext context)
    {
        ArgumentNullException.ThrowIfNull(hook);
        ArgumentNullException.ThrowIfNull(context);

        if (hook is not CSharpHook csharp)
        {
            return Failed(hook, context, DiagnosticCodes.UnsupportedHookConfiguration, $"The C# hook applier cannot apply a {hook.GetType().Name}.");
        }

        try
        {
            return Weave(csharp, context);
        }
        catch (AssemblyResolutionException ex)
        {
            return Failed(hook, context, DiagnosticCodes.ReferenceResolutionFailed, $"An assembly the hook needs could not be resolved: {ex.Message}");
        }
#pragma warning disable CA1031 // A bug in the patcher must fail this hook, not the whole run; it gets its own code so it is not mistaken for bad input.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            return Failed(hook, context, DiagnosticCodes.InternalError, $"Internal error while applying the hook: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private HookResult Weave(CSharpHook hook, HookApplyContext context)
    {
        if (context.Oxide is null)
        {
            return Failed(hook, context, DiagnosticCodes.OxideCoreUnavailable, "Oxide.Core.dll is missing, and C# code is compiled against it.");
        }

        var weaver = context.Weaver;
        var method = context.Method;
        var index = 0;
        if (hook.Mode != CSharpHookMode.ReplaceBody)
        {
            var resolution = InjectionIndexResolver.Resolve(weaver, method, IndexBase.Modified, hook.InjectionIndex);
            if (!resolution.Succeeded)
            {
                return Failed(hook, context, resolution.Code!, resolution.Message!);
            }

            index = resolution.Index;
        }

        // Code that takes the place of the whole body cannot use its locals. One that is still there is declared all the same, for the message to code that tries.
        var locals = hook.Locals;
        if (FindMovedLocal(hook, context) is { } moved)
        {
            if (hook.Mode == CSharpHookMode.ReplaceBody)
            {
                locals = [];
            }
            else
            {
                return Failed(hook, context, DiagnosticCodes.SnippetLocalMoved, moved);
            }
        }

        if (_compilers.GetValue(context.Loader, static loader => new GameCompilers(loader)).For(context, out var unusable) is not { } compiler)
        {
            return Failed(hook, context, DiagnosticCodes.ReferenceResolutionFailed, unusable!);
        }

        using var compiled = compiler.Compile(new SnippetRequest(method, hook.Mode, hook.Source, hook.Usings, locals));
        if (compiled.Diagnostics.FirstOrDefault(static diagnostic => diagnostic.IsError) is { } error)
        {
            var (code, reason) = Describe(error);

            return Failed(hook, context, code, reason);
        }

        weaver.Pointer = index;
        weaver.OriginalPointer = index;
        var imported = hook.Mode switch
        {
            CSharpHookMode.Insert => SnippetImporter.Import(weaver, method, compiled, locals),
            CSharpHookMode.Replace => SnippetImporter.Replace(weaver, method, compiled, locals, hook.ReplaceCount),
            CSharpHookMode.ReplaceBody => SnippetImporter.ReplaceBody(weaver, method, compiled, locals),
            _ => new ImportResult(null, $"The hook has an unknown mode ({hook.Mode})."),
        };

        if (imported.Problem is { } problem)
        {
            return Failed(hook, context, DiagnosticCodes.SnippetNotSupported, problem);
        }

        WarnOfChangedMethod(hook, context);

        return new HookResult(hook.Id, hook.Name, HookOutcome.Applied, null);
    }

    // The number and type of a local do not tell one variable from another of the same type, so in a changed method the code may use the wrong one.
    // The method still has the body the game shipped: what earlier hooks added is only in the weaver.
    private static void WarnOfChangedMethod(CSharpHook hook, HookApplyContext context)
    {
        if (!HookAnchors.ReadsLocals(hook) || string.IsNullOrEmpty(hook.MsilHash)
            || string.Equals(MethodHasher.Hash(context.Method), hook.MsilHash, StringComparison.Ordinal))
        {
            return;
        }

        context.Diagnostics.Report(new Diagnostic(
            DiagnosticCodes.SnippetLocalsUnchecked,
            Severity.Warning,
            $"Hook '{hook.Name}': the method changed since the hook was made, and the code reads {HookAnchors.LocalsOf(hook)}. Check that each is still the same variable.",
            hook.Id,
            hook.AssemblyName));
    }

    /// <summary>
    /// Says which local of the hook is not the one the code was written for, or returns null.
    /// </summary>
    private static string? FindMovedLocal(CSharpHook hook, HookApplyContext context)
    {
        var variables = context.Method.HasBody ? context.Method.Body.Variables : [];
        foreach (var local in hook.Locals.IsDefault ? [] : hook.Locals)
        {
            var problem = $"The local '{local.Name}' is not where the hook says: ";
            if (local.Index < 0 || local.Index >= variables.Count)
            {
                return $"{problem}the method has no local number {local.Index}. The method was probably changed by a game update.";
            }

            // A hook that replaces the whole body brings its own locals, which take the numbers of the method's.
            if (local.Index >= context.Weaver.Variables.Count || context.Weaver.Variables[local.Index] != variables[local.Index])
            {
                return $"The local '{local.Name}' is gone: an earlier hook replaced the whole body of the method.";
            }

            var type = variables[local.Index].VariableType;
            var place = $"local number {local.Index}";
            if (local.Field is not null)
            {
                if (CapturedField.Find(type, local.Field) is not { } field)
                {
                    return $"{problem}{place} is a {type.FullName}, which has no field '{local.Field}'. The method was probably changed by a game update.";
                }

                type = field.Type;
                place = $"the field '{local.Field}' of {place}";
            }

            if (local.Type != type.FullName && local.Type != CSharpTypeName.WithoutModifiers(type).FullName)
            {
                return $"{problem}{place} is a {type.FullName}, not a {local.Type}. The method was probably changed by a game update.";
            }
        }

        return null;
    }

    private static (string Code, string Reason) Describe(SnippetDiagnostic error) => error.Code switch
    {
        SnippetCodes.UnsupportedTarget => (DiagnosticCodes.SnippetNotSupported, error.Message),
        SnippetCodes.UnsupportedCode => (DiagnosticCodes.SnippetNotSupported, $"The C# code cannot be used, line {error.Line}: {error.Message}"),
        SnippetCodes.InvalidUsing or SnippetCodes.InvalidLocal => (DiagnosticCodes.SnippetDoesNotCompile, $"The C# code does not compile: {error.Message}"),
        SnippetCodes.InvalidCode => (DiagnosticCodes.SnippetDoesNotCompile, $"The C# code does not compile, line {error.Line}: {error.Message}"),
        _ => (DiagnosticCodes.SnippetDoesNotCompile, $"The C# code does not compile, line {error.Line}: {error.Message} ({error.Code})"),
    };

    private static HookResult Failed(HookDefinition hook, HookApplyContext context, string code, string reason)
    {
        context.Diagnostics.Report(new Diagnostic(code, Severity.Error, $"Hook '{hook.Name}': {reason}", hook.Id, hook.AssemblyName));

        return new HookResult(hook.Id, hook.Name, HookOutcome.Failed, reason);
    }
}
