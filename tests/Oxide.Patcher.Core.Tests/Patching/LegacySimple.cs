using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Models;
using Assembly = System.Reflection.Assembly;

namespace Oxide.Patcher.Patching;

/// <summary>
/// The legacy Simple, Modify and Initialize Oxide hook appliers and the weaver, compiled at test time from the repository's <c>legacy/</c>
/// sources (read from disk, never copied): <c>OpjData/Hooks/Simple.cs</c>, <c>Modify.cs</c>, <c>InitOxide.cs</c>, <c>Patching/ILWeaver.cs</c>,
/// <c>Patching/PatcherAssemblyResolver.cs</c>, <c>OpjData/Hooks/HookType.cs</c> and <c>Common/Extensions/CecilEx.cs</c>, plus
/// <see cref="_stubs"/> for what they need from the WinForms tool. <c>Utility.ParseArgumentString</c> is cut out of <c>Common/Utility.cs</c> by text. The compiled code is run
/// through reflection on the same Cecil objects the new code uses.
/// </summary>
internal sealed class LegacySimple
{
    private static readonly Lazy<(LegacySimple? Value, string Why)> _instance = new(Create);
    private static readonly Lock _gate = new();

    // What the legacy sources reference from the rest of the WinForms tool. Program.OxideAssembly is static there too, so runs are serialised.
    private const string _stubs = """
        using System;
        using System.Collections.Generic;
        using Mono.Cecil;
        using Oxide.Patcher.Hooks;
        using Oxide.Patcher.Patching;

        namespace Oxide.Patcher
        {
            public static class Program
            {
                public static AssemblyDefinition OxideAssembly;
                public static Project PatchProject = new Project();
                // What the legacy Patcher.PatchSingleAssembly returned: the original assembly read again, new fields injected. Set by the caller.
                public static Func<string, AssemblyDefinition> AssemblyFactory;
            }
            public class Project { public string TargetDirectory; }
            public static class PatcherForm { public static PatcherFormInstance MainForm; }
            public class PatcherFormInstance { public Project CurrentProject; }
        }

        namespace Oxide.Patcher.Docs
        {
            public static class DocsGenerator { public static string TargetDirectory; }
        }

        namespace Oxide.Patcher.Patching
        {
            public class Patcher
            {
                public Patcher() { }
                public Patcher(Project project) { PatchProject = project; }
                public AssemblyDefinition PatchSingleAssembly(string assemblyName) { return Program.AssemblyFactory(assemblyName); }
                public Project PatchProject = new Project();
                public readonly List<string> Messages = new List<string>();
                public void Log(string format, params object[] args) { Messages.Add(format); }
            }
        }

        namespace Oxide.Patcher.Views
        {
            public interface IHookSettingsControl { event Action OnSettingsChanged; }
            public class SimpleHookSettingsControl : IHookSettingsControl
            {
                public Simple Hook { get; set; }
                public event Action OnSettingsChanged { add { } remove { } }
            }
            public class ModifyHookSettingsControl : IHookSettingsControl
            {
                public Modify Hook { get; set; }
                public event Action OnSettingsChanged { add { } remove { } }
            }
            public class InitOxideHookSettingsControl : IHookSettingsControl
            {
                public InitOxide Hook { get; set; }
                public event Action OnSettingsChanged { add { } remove { } }
            }
        }

        namespace Newtonsoft.Json
        {
            public enum DefaultValueHandling { Include, Ignore }
            [AttributeUsage(AttributeTargets.All)] public class JsonConverterAttribute : Attribute { public JsonConverterAttribute(Type converterType) { } }
            [AttributeUsage(AttributeTargets.All)] public class JsonPropertyAttribute : Attribute { public DefaultValueHandling DefaultValueHandling { get; set; } }
        }

        namespace Newtonsoft.Json.Converters
        {
            public class StringEnumConverter { }
        }

        namespace Oxide.Patcher.Hooks
        {
            public abstract class Hook
            {
                public string Name { get; set; }
                public string HookName { get; set; }
                public string AssemblyName { get; set; }
                public string TypeName { get; set; }
                protected void ShowMessage(string message, string header, Oxide.Patcher.Patching.Patcher patcher) { patcher.Log(message); }
                public abstract bool ApplyPatch(Mono.Cecil.MethodDefinition original, ILWeaver weaver, Oxide.Patcher.Patching.Patcher patcher = null);
                public abstract Oxide.Patcher.Views.IHookSettingsControl CreateSettingsView();
            }
        }
        """;

    private readonly Assembly _assembly;

    private LegacySimple(Assembly assembly) => _assembly = assembly;

    /// <summary>
    /// The compiled legacy code, or null with the reason it is unavailable.
    /// </summary>
    public static (LegacySimple? Value, string Why) Instance => _instance.Value;

    /// <summary>
    /// One legacy application of a hook.
    /// </summary>
    /// <param name="Weaver">The legacy weaver after the hook (its lists are the real Cecil objects).</param>
    /// <param name="Applied">What <c>ApplyPatch</c> returned; false also when it threw.</param>
    /// <param name="Problem">The exception text when it threw.</param>
    /// <param name="Messages">What the legacy code reported through <c>ShowMessage</c>.</param>
    public sealed record Run(WeaverView? Weaver, bool Applied, string? Problem, IReadOnlyList<string> Messages);

    /// <summary>
    /// The parts of a legacy weaver a comparison reads.
    /// </summary>
    public sealed record WeaverView(List<Instruction> Instructions, List<VariableDefinition> Variables, List<ExceptionHandler> Handlers);

    /// <summary>
    /// Applies <paramref name="hook"/> to a fresh legacy weaver over <paramref name="method"/>'s current body, as the legacy patcher did, and
    /// optionally applies the weaver to the body (so the next hook sees the result).
    /// </summary>
    /// <param name="hook">The hook: a Simple, Modify or Initialize Oxide hook.</param>
    /// <param name="oxideCore">The Oxide.Core assembly (<c>Program.OxideAssembly</c> of the legacy tool).</param>
    /// <param name="targetDirectory">The folder the legacy code reads assemblies named by operands and base types from.</param>
    /// <param name="method">The method.</param>
    /// <param name="writeBack">True to write the weaver into the method body when the hook applied.</param>
    /// <param name="assemblyFactory">What <c>Patcher.PatchSingleAssembly</c> returns for an assembly file name (the Modify hook reads its own assembly through it); null when no hook needs it.</param>
    /// <returns>The run.</returns>
    public Run Apply(HookDefinition hook, AssemblyDefinition oxideCore, string targetDirectory, MethodDefinition method, bool writeBack, Func<string, AssemblyDefinition>? assemblyFactory = null)
    {
        var weaverType = _assembly.GetType("Oxide.Patcher.Patching.ILWeaver", throwOnError: true)!;
        var patcherType = _assembly.GetType("Oxide.Patcher.Patching.Patcher", throwOnError: true)!;
        dynamic legacyHook = CreateHook(hook);
        dynamic weaver = Activator.CreateInstance(weaverType, method.Body, method.Module)!;
        dynamic patcher = Activator.CreateInstance(patcherType)!;
        patcher.PatchProject.TargetDirectory = targetDirectory;

        bool applied;
        string? problem = null;
        lock (_gate)
        {
            var program = _assembly.GetType("Oxide.Patcher.Program", throwOnError: true)!;
            program.GetField("OxideAssembly")!.SetValue(null, oxideCore);
            program.GetField("AssemblyFactory")!.SetValue(null, assemblyFactory);
            try
            {
                applied = (bool)legacyHook.ApplyPatch(method, weaver, patcher);
            }
#pragma warning disable CA1031 // The legacy code throws many exception types for the inputs it cannot handle.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                applied = false;
                problem = ex.GetType().Name + ": " + (ex.InnerException ?? ex).Message;
            }
        }

        var messages = ((List<string>)patcher.Messages).ToArray();
        if (!applied)
        {
            return new Run(null, false, problem, messages);
        }

        if (writeBack)
        {
            weaver.Apply(method.Body);
        }

        return new Run(new WeaverView((List<Instruction>)weaver.Instructions, (List<VariableDefinition>)weaver.Variables, (List<ExceptionHandler>)weaver.ExceptionHandlers), true, null, messages);
    }

    /// <summary>
    /// The legacy hook object with the settings of <paramref name="hook"/>.
    /// </summary>
    private object CreateHook(HookDefinition hook)
    {
        switch (hook)
        {
            case SimpleHook simpleHook:
                {
                    dynamic simple = Activator.CreateInstance(_assembly.GetType("Oxide.Patcher.Hooks.Simple", throwOnError: true)!)!;
                    simple.Name = hook.Name;
                    simple.HookName = hook.HookName;
                    simple.InjectionIndex = simpleHook.InjectionIndex;
                    simple.ArgumentString = simpleHook.ArgumentString;
                    SetEnum(simple, "ReturnBehavior", "Oxide.Patcher.Hooks.ReturnBehavior", simpleHook.ReturnBehavior.ToString());
                    SetEnum(simple, "ArgumentBehavior", "Oxide.Patcher.Hooks.ArgumentBehavior", simpleHook.ArgumentBehavior.ToString());
                    if (simpleHook.Deprecation is { } deprecation)
                    {
                        dynamic status = Activator.CreateInstance(_assembly.GetType("Oxide.Patcher.Hooks.Simple+DeprecatedStatus", throwOnError: true)!)!;
                        status.ReplacementHook = deprecation.ReplacementHook;
                        status.RemovalDate = deprecation.RemovalDate;
                        simple.Deprecation = status;
                    }

                    return simple;
                }

            case ModifyHook modifyHook:
                {
                    var modifyType = _assembly.GetType("Oxide.Patcher.Hooks.Modify", throwOnError: true)!;
                    var dataType = _assembly.GetType("Oxide.Patcher.Hooks.Modify+InstructionData", throwOnError: true)!;
                    var opTypeType = _assembly.GetType("Oxide.Patcher.Hooks.Modify+OpType", throwOnError: true)!;
                    dynamic modify = Activator.CreateInstance(modifyType)!;
                    modify.Name = hook.Name;
                    modify.HookName = hook.HookName;
                    modify.AssemblyName = hook.AssemblyName;
                    modify.TypeName = hook.TypeName;
                    modify.InjectionIndex = modifyHook.InjectionIndex;
                    modify.RemoveCount = modifyHook.RemoveCount;
                    modify.ArgumentOverride = modifyHook.ArgumentOverride;
                    var list = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(dataType))!;
                    foreach (var instruction in modifyHook.Instructions)
                    {
                        dynamic data = Activator.CreateInstance(dataType)!;
                        data.OpCode = instruction.OpCode;
                        dataType.GetProperty("OpType")!.SetValue(data, Enum.Parse(opTypeType, instruction.OpType.ToString()));
                        data.Operand = instruction.Operand;
                        data.ReferencesNewInstruction = instruction.ReferencesNewInstruction;
                        list.Add(data);
                    }

                    modifyType.GetProperty("Instructions")!.SetValue(modify, list);

                    return modify;
                }

            case InitOxideHook initialize:
                {
                    dynamic init = Activator.CreateInstance(_assembly.GetType("Oxide.Patcher.Hooks.InitOxide", throwOnError: true)!)!;
                    init.Name = hook.Name;
                    init.HookName = hook.HookName;
                    init.InjectionIndex = initialize.InjectionIndex;

                    return init;
                }

            default:
                throw new NotSupportedException("The legacy tool has no " + hook.GetType().Name + ".");
        }
    }

    private void SetEnum(object target, string property, string typeName, string member)
    {
        var type = _assembly.GetType(typeName, throwOnError: true)!;
        target.GetType().GetProperty(property)!.SetValue(target, Enum.Parse(type, member));
    }

    private static (LegacySimple?, string) Create()
    {
        var root = FindRepositoryRoot();
        if (root is null)
        {
            return (null, "the legacy folder was not found above " + AppContext.BaseDirectory);
        }

        string Read(string relativePath) => File.ReadAllText(Path.Combine(root, "legacy", "src", relativePath));
        var utility = Read("Common/Utility.cs");
        var start = utility.IndexOf("public static string[] ParseArgumentString", StringComparison.Ordinal);
        var open = utility.IndexOf('{', start);
        var depth = 0;
        var end = open;
        for (; end < utility.Length; end++)
        {
            depth += utility[end] == '{' ? 1 : utility[end] == '}' ? -1 : 0;
            if (depth == 0)
            {
                break;
            }
        }

        var utilitySource = "using System; namespace Oxide.Patcher.Common { public static class Utility { " + utility[start..(end + 1)] + " } }";
        string[] sources =
        [
            Read("OpjData/Hooks/Simple.cs"),
            Read("OpjData/Hooks/Modify.cs"),
            Read("OpjData/Hooks/InitOxide.cs"),
            Read("Patching/ILWeaver.cs"),
            Read("Patching/PatcherAssemblyResolver.cs"),
            Read("OpjData/Hooks/HookType.cs"),
            Read("Common/Extensions/CecilEx.cs"),
            utilitySource,
            _stubs,
        ];
        var bytes = CorpusCompiler.Compile(sources, "LegacySimple", File.ReadAllBytes(typeof(Instruction).Assembly.Location));

        return (new LegacySimple(Assembly.Load(bytes)), string.Empty);
    }

    private static string? FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "legacy", "src", "OpjData", "Hooks", "Simple.cs")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName;
    }
}
