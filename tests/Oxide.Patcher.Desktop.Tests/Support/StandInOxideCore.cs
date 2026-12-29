using Mono.Cecil;
using Mono.Cecil.Cil;

namespace Oxide.Patcher.Desktop.Tests.Support;

/// <summary>
/// An <c>Oxide.Core.dll</c> with just the methods that a Simple hook calls, so that hooks can be applied to <see cref="SampleGame"/>.
/// </summary>
internal static class StandInOxideCore
{
    private const int _maxArguments = 8;

    /// <summary>
    /// The sample game (<see cref="SampleGame.Create"/>) in a folder where hooks can be applied to it: with this file, and with the assemblies the game refers to, which are looked up when it is
    /// written.
    /// </summary>
    public static Oxide.Patcher.Models.Project CreateGame(string folder)
    {
        foreach (var name in typeof(StandInOxideCore).Assembly.GetReferencedAssemblies())
        {
            var file = System.Reflection.Assembly.Load(name).Location;
            File.Copy(file, Path.Combine(folder, Path.GetFileName(file)), overwrite: true);
        }

        Write(folder);

        return SampleGame.Create(folder);
    }

    /// <summary>
    /// Writes the file into a folder.
    /// </summary>
    public static void Write(string folder)
    {
        using var assembly = AssemblyDefinition.CreateAssembly(new AssemblyNameDefinition("Oxide.Core", new Version(2, 0)), "Oxide.Core", ModuleKind.Dll);
        var module = assembly.MainModule;
        var types = module.TypeSystem;
        var type = new TypeDefinition("Oxide.Core", "Interface", TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Abstract | TypeAttributes.Sealed, types.Object);
        module.Types.Add(type);
        for (var count = 0; count <= _maxArguments; count++)
        {
            Add("CallHook", [types.String, .. Enumerable.Repeat(types.Object, count)]);
            Add("CallDeprecatedHook", [types.String, types.String, module.ImportReference(typeof(DateTime)), .. Enumerable.Repeat(types.Object, count)]);
        }

        assembly.Write(Path.Combine(folder, "Oxide.Core.dll"));

        void Add(string name, TypeReference[] parameters)
        {
            var method = new MethodDefinition(name, MethodAttributes.Public | MethodAttributes.Static, types.Object);
            foreach (var parameter in parameters)
            {
                method.Parameters.Add(new ParameterDefinition(parameter));
            }

            method.Body.Instructions.Add(Instruction.Create(OpCodes.Ldnull));
            method.Body.Instructions.Add(Instruction.Create(OpCodes.Ret));
            type.Methods.Add(method);
        }
    }
}
