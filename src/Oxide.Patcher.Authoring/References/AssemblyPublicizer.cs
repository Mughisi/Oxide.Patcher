using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Appliers;

namespace Oxide.Patcher.Authoring.References;

/// <summary>
/// Makes the copy of a game assembly that snippets are compiled against, in which a snippet can name everything the game method can reach.
/// </summary>
/// <remarks>
/// <para>
/// Types, nested types, methods and fields become public and classes that are not static are unsealed. A field with the name of an event of its
/// type backs that event and keeps its accessibility, so that the name still means the event.
/// </para>
/// <para>
/// The caller passes the new fields of the assembly's manifest. Each is added as <see cref="FieldInjector"/> adds it to the patched assembly,
/// whatever assembly name the field itself carries. A field it cannot add is left out; the patch run is what reports it.
/// </para>
/// <para>
/// The copy exists only to be compiled against: it is never written to the game. An assembly the game assembly refers to does not have to be at hand.
/// </para>
/// </remarks>
public static class AssemblyPublicizer
{
    /// <summary>
    /// Makes the copy of an assembly whose new fields have types of its own or of the .NET libraries of the patcher.
    /// </summary>
    /// <param name="image">The bytes of the assembly; they are not changed.</param>
    /// <param name="newFields">The new fields of the assembly's manifest; every one is added.</param>
    /// <returns>The bytes of the copy.</returns>
    /// <exception cref="BadImageFormatException">The bytes are not a .NET assembly that can be read and copied.</exception>
    public static byte[] Publicize(byte[] image, IReadOnlyList<NewField> newFields)
    {
        // The resolver searches the current directory by default, which would make the copy depend on where the patcher was started.
        using var resolver = new DefaultAssemblyResolver();
        resolver.RemoveSearchDirectory(".");
        resolver.RemoveSearchDirectory("bin");

        return Publicize(image, newFields, resolver, null);
    }

    /// <summary>
    /// Makes the copy of an assembly, taking the types of its new fields from the assemblies of the game.
    /// </summary>
    /// <param name="image">The bytes of the assembly; they are not changed.</param>
    /// <param name="newFields">The new fields of the assembly's manifest; every one is added.</param>
    /// <param name="resolver">Finds the assemblies the game assembly and the field types refer to.</param>
    /// <param name="oxideCoreModule">The Oxide.Core module field types named <c>Oxide.Core</c> are taken from, or null when there is none (the resolver is tried).</param>
    /// <returns>The bytes of the copy.</returns>
    /// <exception cref="BadImageFormatException">The bytes are not a .NET assembly that can be read and copied.</exception>
    public static byte[] Publicize(byte[] image, IReadOnlyList<NewField> newFields, IAssemblyResolver resolver, ModuleDefinition? oxideCoreModule)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(newFields);
        ArgumentNullException.ThrowIfNull(resolver);

        using var assembly = AssemblyReading.TryRead(image, resolver, out var error, new ConstantTypeResolver(resolver))
            ?? throw new BadImageFormatException($"The assembly could not be read: {error}");

        // Cecil reads the parts of an assembly as they are needed, so damage can surface anywhere from here on, as any kind of exception.
        try
        {
            foreach (var type in assembly.MainModule.GetTypes())
            {
                MakePublic(type);
            }

            AddFields(assembly, newFields, oxideCoreModule);

            using var copy = new MemoryStream();
            assembly.Write(copy);

            return copy.ToArray();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new BadImageFormatException($"The assembly could not be copied: {ex.Message}", ex);
        }
    }

    private static void MakePublic(TypeDefinition type)
    {
        if (type.IsNested)
        {
            type.IsNestedPublic = true;
        }
        else
        {
            type.IsPublic = true;
        }

        // A static class is abstract and sealed; a struct or an enum has to stay sealed.
        if (type is { IsSealed: true, IsAbstract: false, IsValueType: false })
        {
            type.IsSealed = false;
        }

        foreach (var method in type.Methods)
        {
            method.IsPublic = true;
        }

        var events = type.Events.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var field in type.Fields)
        {
            if (!events.Contains(field.Name))
            {
                field.IsPublic = true;
            }
        }
    }

    private static void AddFields(AssemblyDefinition assembly, IReadOnlyList<NewField> newFields, ModuleDefinition? oxideCoreModule)
    {
        var injector = new FieldInjector();
        var diagnostics = new DiagnosticList();
        foreach (var field in newFields)
        {
            injector.Inject(field, assembly, oxideCoreModule, diagnostics);
        }
    }
}
