using System.Reflection;
using System.Runtime.Versioning;
using System.Xml.Linq;
using Xunit;

namespace Oxide.Patcher.App.Tests;

/// <summary>
/// Guards the layering: Core is UI-free, App (view-models) is WPF-free, only Desktop knows WPF.
/// </summary>
public class ArchitectureTests
{
    private const string _appAssemblyName = "Oxide.Patcher.App";

    // Assemblies (exact names) the view-model layer must never reference, plus everything starting with UIAutomation.
    private static readonly string[] _bannedAssemblies = ["PresentationFramework", "PresentationCore", "WindowsBase", "System.Xaml", "System.Windows.Forms"];

    private static readonly string[] _bannedAssemblyPrefixes = ["UIAutomation"];

    [Fact]
    public void App_references_no_WPF_assemblies()
    {
        var app = Assembly.Load(new AssemblyName(_appAssemblyName));

        // Walk the closure of our own and third-party references (the framework's own assemblies are not followed, but
        // every reference name, framework ones included, is checked).
        var inspected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var referenced = new List<string>();
        var pending = new Queue<Assembly>();
        pending.Enqueue(app);

        while (pending.Count > 0)
        {
            var assembly = pending.Dequeue();
            if (!inspected.Add(assembly.GetName().Name!))
            {
                continue;
            }

            foreach (var reference in assembly.GetReferencedAssemblies())
            {
                referenced.Add(reference.Name!);
                if (!IsFrameworkAssembly(reference.Name!) && !IsBanned(reference.Name!))
                {
                    pending.Enqueue(Assembly.Load(reference));
                }
            }
        }

        // The walk must have really inspected the App assembly and followed its references: an empty walk would pass vacuously.
        Assert.Contains(_appAssemblyName, inspected);
        Assert.NotEmpty(referenced);
        Assert.Contains("Oxide.Patcher.Core", inspected);

        // View-models derive from ObservableObject, so the compiler records the Toolkit as a reference of App.
        Assert.Contains("CommunityToolkit.Mvvm", inspected);

        Assert.Empty(FindBanned(referenced));
    }

    [Fact]
    public void The_banned_assembly_check_flags_WPF_and_WinForms_and_UI_Automation_assemblies_and_nothing_else()
    {
        var found = FindBanned(
        [
            "PresentationFramework",
            "WindowsBase",
            "System.Windows.Forms",
            "UIAutomationClient",
            "System.Runtime",
            "Oxide.Patcher.Core",
            "CommunityToolkit.Mvvm",
        ]);

        Assert.Equal(["PresentationFramework", "WindowsBase", "System.Windows.Forms", "UIAutomationClient"], found);
        Assert.Equal(["PresentationCore", "System.Xaml"], FindBanned(["PresentationCore", "System.Xaml", "System.Runtime"]));
        Assert.Empty(FindBanned([]));
    }

    [Fact]
    public void App_targets_net10_0_and_Core_does_not_reference_App()
    {
        var target = typeof(ArchitectureTests).Assembly.GetCustomAttribute<TargetFrameworkAttribute>();
        Assert.Equal(".NETCoreApp,Version=v10.0", target?.FrameworkName);

        var app = Assembly.Load(new AssemblyName(_appAssemblyName));
        Assert.Equal(".NETCoreApp,Version=v10.0", app.GetCustomAttribute<TargetFrameworkAttribute>()?.FrameworkName);
        Assert.Null(app.GetCustomAttribute<SupportedOSPlatformAttribute>());

        var appProject = ReadProject("src/Oxide.Patcher.App/Oxide.Patcher.App.csproj");
        Assert.DoesNotContain("UseWPF", appProject.Xml, StringComparison.Ordinal);
        Assert.DoesNotContain("UseWindowsForms", appProject.Xml, StringComparison.Ordinal);
        Assert.DoesNotContain("-windows", appProject.Xml, StringComparison.Ordinal);
        Assert.Contains(appProject.ProjectReferences, reference => reference.EndsWith("Oxide.Patcher.Core.csproj", StringComparison.Ordinal));

        var coreProject = ReadProject("src/Oxide.Patcher.Core/Oxide.Patcher.Core.csproj");
        Assert.DoesNotContain(coreProject.ProjectReferences, reference => reference.Contains("Oxide.Patcher.App", StringComparison.Ordinal));
        Assert.DoesNotContain(coreProject.ProjectReferences, reference => reference.Contains("Oxide.Patcher.Desktop", StringComparison.Ordinal));

        var coreAssembly = typeof(Oxide.Patcher.Diagnostics.Severity).Assembly;
        Assert.DoesNotContain(coreAssembly.GetReferencedAssemblies(), reference => reference.Name!.StartsWith("Oxide.Patcher.App", StringComparison.Ordinal));
        Assert.DoesNotContain(coreAssembly.GetReferencedAssemblies(), reference => reference.Name!.StartsWith("Oxide.Patcher.Desktop", StringComparison.Ordinal));
    }

    /// <summary>
    /// Returns the names (in input order) of the assemblies the application layer must not reference.
    /// </summary>
    private static List<string> FindBanned(IEnumerable<string> assemblyNames) =>
        assemblyNames.Where(IsBanned).ToList();

    private static bool IsBanned(string name) =>
        _bannedAssemblies.Contains(name, StringComparer.OrdinalIgnoreCase)
        || _bannedAssemblyPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

    private static bool IsFrameworkAssembly(string name) =>
        name.StartsWith("System.", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)
        || name is "System" or "mscorlib" or "netstandard";

    private static (string Xml, IReadOnlyList<string> ProjectReferences) ReadProject(string relativePath)
    {
        var path = Path.Combine(FindRepositoryRoot(), relativePath);
        var xml = File.ReadAllText(path);
        var references = XDocument.Parse(xml)
            .Descendants("ProjectReference")
            .Select(element => (string?)element.Attribute("Include") ?? string.Empty)
            .ToList();

        return (xml, references);
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Oxide.Patcher.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException($"Oxide.Patcher.slnx was not found above {AppContext.BaseDirectory}.");
    }
}
