using Mono.Cecil;

namespace Oxide.Patcher.Assemblies;

/// <summary>
/// Makes imported .NET types reference the facade assembly the module already uses (for example <c>System.Runtime</c>)
/// instead of the private core library they were read from, so the patched module still loads on Mono and CoreCLR.
/// </summary>
public sealed class FacadeImporterProvider : IMetadataImporterProvider
{
    /// <inheritdoc />
    public IMetadataImporter GetMetadataImporter(ModuleDefinition module) => new FacadeImporter(module);

    private sealed class FacadeImporter(ModuleDefinition target) : DefaultMetadataImporter(target)
    {
        private const string _privateCoreLibrary = "System.Private.CoreLib";

        private Dictionary<string, AssemblyNameReference>? _forwards;

        protected override IMetadataScope ImportScope(TypeReference type)
        {
            var source = type.Scope is ModuleDefinition definition ? definition.Assembly?.Name.Name : type.Scope?.Name;
            if (source == _privateCoreLibrary && GetForwards().TryGetValue(type.FullName, out var facade))
            {
                return facade;
            }

            return base.ImportScope(type);
        }

        /// <summary>
        /// Maps the full name of every type that a referenced facade forwards to the private core library to that facade.
        /// </summary>
        private Dictionary<string, AssemblyNameReference> GetForwards()
        {
            if (_forwards is not null)
            {
                return _forwards;
            }

            _forwards = new Dictionary<string, AssemblyNameReference>(StringComparer.Ordinal);
            foreach (var reference in module.AssemblyReferences)
            {
                if (reference.Name == _privateCoreLibrary)
                {
                    continue;
                }

                AssemblyDefinition? assembly;
                try
                {
                    assembly = module.AssemblyResolver.Resolve(reference);
                }
                catch (AssemblyResolutionException)
                {
                    continue;
                }

                if (assembly is null || !assembly.MainModule.HasExportedTypes)
                {
                    continue;
                }

                foreach (var exported in assembly.MainModule.ExportedTypes)
                {
                    if (exported.Scope.Name == _privateCoreLibrary)
                    {
                        _forwards.TryAdd(exported.FullName, reference);
                    }
                }
            }

            return _forwards;
        }
    }
}
