using System.Reflection;
using System.Runtime.CompilerServices;
using Oxide.Patcher.Diagnostics;
using Xunit;

namespace Oxide.Patcher;

/// <summary>
/// <c>Core</c> has no UI dependency and keeps no state in statics, checked by reflection over the compiled assembly.
/// </summary>
public sealed class CoreArchitectureTests
{
    private static readonly Assembly _core = typeof(Diagnostic).Assembly;

    // Statics that are filled by their initialiser and never written afterwards (reviewed by hand; a new entry needs a reason).
    private static readonly HashSet<string> _reviewedConstantTables = new(StringComparer.Ordinal)
    {
        // (empty: the Windows device names moved from ProjectFile._reservedNames into a switch in Assemblies.WindowsFileNames, which holds no state)
    };

    [Fact]
    public void Core_references_no_UI_or_decompiler_assembly()
    {
        var references = _core.GetReferencedAssemblies().Select(a => a.Name ?? string.Empty).ToList();

        Assert.DoesNotContain(references, IsBanned);
        Assert.Contains("Mono.Cecil", references);
    }

    [Fact]
    public void Core_project_file_declares_no_UI_decompiler_or_front_end_package_or_project()
    {
        var project = File.ReadAllText(CoreProjectPath());

        var declared = DeclaredReferences(project);

        Assert.Contains("Mono.Cecil", declared);
        Assert.DoesNotContain(declared, IsBanned);
    }

    [Fact]
    public void The_reference_rule_flags_a_banned_package_and_a_front_end_project_in_a_project_file()
    {
        const string project = """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Mono.Cecil" />
                <PackageReference Include="ICSharpCode.Decompiler" />
                <PackageReference Include="Microsoft.CodeAnalysis.CSharp" />
                <ProjectReference Include="..\Oxide.Patcher.App\Oxide.Patcher.App.csproj" />
              </ItemGroup>
            </Project>
            """;

        var flagged = DeclaredReferences(project).Where(IsBanned).ToList();

        Assert.Equal(["ICSharpCode.Decompiler", "Microsoft.CodeAnalysis.CSharp", "Oxide.Patcher.App"], flagged);
    }

    // Prefixes of assemblies, packages and projects Core must never depend on: UI toolkits, the decompiler, Roslyn, and the front ends.
    private static readonly string[] _banned =
    [
        "WindowsBase", "PresentationFramework", "PresentationCore", "System.Windows", "System.Drawing", "Microsoft.WindowsDesktop",
        "ICSharpCode", "Microsoft.CodeAnalysis",
        "Oxide.Patcher.App", "Oxide.Patcher.Cli", "Oxide.Patcher.Web", "Oxide.Patcher.Decompile", "Oxide.Patcher.Authoring", "Oxide.Patcher.Acquire"
    ];

    private static bool IsBanned(string name) => _banned.Any(b => name.StartsWith(b, StringComparison.Ordinal));

    /// <summary>
    /// The names of every <c>PackageReference</c> and <c>ProjectReference</c> (project name without folder and extension) of a project file.
    /// </summary>
    private static List<string> DeclaredReferences(string projectXml) =>
        [.. System.Xml.Linq.XDocument.Parse(projectXml).Descendants()
            .Where(e => e.Name.LocalName is "PackageReference" or "ProjectReference")
            .Select(e => (string?)e.Attribute("Include") ?? string.Empty)
            .Select(include => ProjectName(include))];

    private static string ProjectName(string include) => include.Contains(".csproj", StringComparison.OrdinalIgnoreCase)
        ? Path.GetFileNameWithoutExtension(include.Replace('\\', '/'))
        : include;

    /// <summary>
    /// The Core project file in the repository, found by walking up from the test assembly.
    /// </summary>
    private static string CoreProjectPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Oxide.Patcher.Core", "Oxide.Patcher.Core.csproj");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException("src/Oxide.Patcher.Core/Oxide.Patcher.Core.csproj was not found above " + AppContext.BaseDirectory);
    }

    [Fact]
    public void Core_types_hold_no_mutable_static_state()
    {
        var mutableStatics = FindMutableStatics(_core.GetTypes(), _reviewedConstantTables);

        Assert.True(mutableStatics.Count == 0, string.Join("; ", mutableStatics));
    }

    // The self-tests below keep the rule from going blind: each shape of mutable static state must be found in a sample type.
    [Fact]
    public void The_static_state_rule_finds_a_static_auto_property_with_a_setter()
    {
        var found = FindMutableStatics([typeof(Samples.StaticAutoProperty)], []);

        Assert.Contains(found, f => f.Contains(nameof(Samples.StaticAutoProperty.Counter), StringComparison.Ordinal));
    }

    [Fact]
    public void The_static_state_rule_finds_a_static_field_a_static_array_and_a_static_collection()
    {
        var found = FindMutableStatics([typeof(Samples.StaticFields)], []);

        Assert.Contains(found, f => f.Contains(nameof(Samples.StaticFields.Plain), StringComparison.Ordinal));
        Assert.Contains(found, f => f.Contains(nameof(Samples.StaticFields.Bytes), StringComparison.Ordinal));
        Assert.Contains(found, f => f.Contains(nameof(Samples.StaticFields.Names), StringComparison.Ordinal));
    }

    [Fact]
    public void The_static_state_rule_accepts_constants_and_read_only_properties_and_ignores_compiler_cache_fields()
    {
        var found = FindMutableStatics([typeof(Samples.StaticImmutable), .. typeof(Samples.StaticImmutable).GetNestedTypes(BindingFlags.NonPublic)], []);

        Assert.Empty(found);
    }

    [Fact]
    public void The_static_state_rule_honours_the_reviewed_allow_list_by_name()
    {
        var name = $"{typeof(Samples.StaticFields).FullName}.{nameof(Samples.StaticFields.Bytes)}";

        var found = FindMutableStatics([typeof(Samples.StaticFields)], new HashSet<string>(StringComparer.Ordinal) { name });

        Assert.DoesNotContain(found, f => f.Contains(nameof(Samples.StaticFields.Bytes), StringComparison.Ordinal));
    }

    /// <summary>
    /// Every non-constant static of <paramref name="types"/>: a writable field, a writable auto-property (its backing field), a read-only field that holds
    /// an array or a mutable collection. Only the compiler's own cache and closure fields (names starting <c>&lt;&gt;</c>) and generated types are skipped.
    /// </summary>
    private static List<string> FindMutableStatics(IEnumerable<Type> types, HashSet<string> allowList)
    {
        const BindingFlags all = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var found = new List<string>();
        foreach (var type in types.Where(t => !IsGeneratedType(t)))
        {
            foreach (var field in type.GetFields(all).Where(f => !f.IsLiteral && !f.Name.StartsWith("<>", StringComparison.Ordinal)))
            {
                var name = $"{type.FullName}.{field.Name}";
                if (allowList.Contains(name))
                {
                    continue;
                }

                var writable = !field.IsInitOnly && !IsInitOnlyPropertyBackingField(type, field);
                if (writable || field.FieldType.IsArray || IsMutableCollection(field.FieldType))
                {
                    found.Add($"{name}: {field.FieldType.Name}");
                }
            }
        }

        return found;
    }

    /// <summary>
    /// The backing field of a static auto-property whose only setter is <c>init</c> (not assignable after construction).
    /// </summary>
    private static bool IsInitOnlyPropertyBackingField(Type type, FieldInfo field)
    {
        const string suffix = ">k__BackingField";
        if (!field.Name.StartsWith('<') || !field.Name.EndsWith(suffix, StringComparison.Ordinal))
        {
            return false;
        }

        var property = type.GetProperty(field.Name[1..^suffix.Length], BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        var setter = property?.SetMethod;

        return setter is null || setter.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit));
    }

    private static bool IsGeneratedType(Type type) =>
        type.Name.StartsWith('<') ||
        type.GetCustomAttribute<CompilerGeneratedAttribute>() is not null ||
        type.GetCustomAttribute<System.CodeDom.Compiler.GeneratedCodeAttribute>() is not null ||
        (type.DeclaringType is { } outer && IsGeneratedType(outer));

    private static bool IsMutableCollection(Type type)
    {
        var definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;

        return definition == typeof(List<>) || definition == typeof(Dictionary<,>) || definition == typeof(HashSet<>) ||
               definition == typeof(Queue<>) || definition == typeof(Stack<>) || definition == typeof(System.Text.StringBuilder) ||
               (definition.Namespace == "System.Collections.Concurrent");
    }

    /// <summary>
    /// Sample shapes for the self-tests of the rule; they are not Core types.
    /// </summary>
    private static class Samples
    {
        internal static class StaticAutoProperty
        {
            internal static int Counter { get; set; }
        }

        internal static class StaticFields
        {
            internal static int Plain = 1;
            internal static readonly byte[] Bytes = [1, 2, 3];
            internal static readonly List<string> Names = [];
        }

        internal static class StaticImmutable
        {
            internal const int Constant = 1;
            internal static readonly string Text = "text";
            internal static readonly IReadOnlyList<int> Numbers = [1, 2];

            internal static int ReadOnly { get; } = 2;

            // The compiler caches this lambda in a static field of a generated nested class.
            internal static Func<int> Lambda() => () => 1;
        }
    }
}
