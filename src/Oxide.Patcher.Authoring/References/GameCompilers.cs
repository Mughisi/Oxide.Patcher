using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Authoring.Compiling;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.Authoring.References;

/// <summary>
/// The compilers for the game assemblies of one loader. Each is made once: reading a game folder and copying a game assembly take far longer than compiling a hook.
/// </summary>
/// <param name="loader">The loader the hooked assemblies come from.</param>
internal sealed class GameCompilers(AssemblyLoader loader)
{
    private readonly Lock _gate = new();
    private readonly Dictionary<AssemblyDefinition, (SnippetCompiler? Compiler, string? Problem)> _compilers = new(ReferenceEqualityComparer.Instance);
    private List<byte[]>? _references;

    /// <summary>
    /// The compiler for the code of hooks in the assembly of a context.
    /// </summary>
    /// <param name="context">A context with Oxide.Core; the first one of an assembly gives the new fields.</param>
    /// <param name="problem">Why there is none.</param>
    /// <returns>The compiler, or null when the assembly cannot be compiled against.</returns>
    public SnippetCompiler? For(HookApplyContext context, out string? problem)
    {
        lock (_gate)
        {
            if (!_compilers.TryGetValue(context.Assembly, out var known))
            {
                known = Create(context);
                _compilers[context.Assembly] = known;
            }

            problem = known.Problem;

            return known.Compiler;
        }
    }

    private (SnippetCompiler? Compiler, string? Problem) Create(HookApplyContext context)
    {
        var name = context.Assembly.MainModule.Name;
        if (loader.ImageOf(context.Assembly) is not { } image)
        {
            return (null, $"C# code cannot be compiled against '{name}': its original file is not known.");
        }

        try
        {
            var oxideCore = context.Oxide?.Assembly;
            var target = AssemblyPublicizer.Publicize(image, context.NewFields, loader.Resolver, oxideCore?.MainModule);
            _references ??= [.. loader.ReadReferences()];

            // The first of two assemblies with one name counts, and the project can name an Oxide.Core outside the game folder.
            IEnumerable<byte[]> others = oxideCore is not null && loader.ImageOf(oxideCore) is { } oxideImage ? _references.Prepend(oxideImage) : _references;

            return (new SnippetCompiler(SnippetReferences.Create(target, others)), null);
        }
        catch (BadImageFormatException ex)
        {
            return (null, $"C# code cannot be compiled against '{name}': {ex.Message}");
        }
    }
}
