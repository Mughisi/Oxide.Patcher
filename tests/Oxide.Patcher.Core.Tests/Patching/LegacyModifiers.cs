using System.Collections.Immutable;
using Mono.Cecil;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Models;
using Assembly = System.Reflection.Assembly;

namespace Oxide.Patcher.Patching;

/// <summary>
/// The legacy modifier code, compiled at test time from the repository's <c>legacy/</c> sources (read from disk, never copied): the methods
/// <c>ApplyModifier</c>, <c>ReplaceExposure</c> (three overloads) and the <c>Get...Definition</c> lookups of <c>Patching/Patcher.cs</c> and
/// <c>Utility.GetModifierSignature</c> of <c>Common/Utility.cs</c> are cut out of those files by text and put in a wrapper class, together with
/// the whole of <c>OpjData/Modifiers/ModifierSignature.cs</c> and <c>OpjData/Enums.cs</c>; <see cref="_stubs"/> stands in for the rest of the
/// WinForms tool. The compiled code runs through reflection on the same Cecil objects the new code uses.
/// </summary>
internal sealed class LegacyModifiers
{
    private static readonly Lazy<(LegacyModifiers? Value, string Why)> _instance = new(Create);

    private const string _stubs = """
        using System;
        using Mono.Cecil;

        namespace Oxide.Patcher.Modifiers
        {
            // The legacy Modifier is a settings-view-bound class; only its data is needed.
            public class Modifier
            {
                public string Name { get; set; }
                public string AssemblyName { get; set; }
                public string TypeName { get; set; }
                public ModifierType Type { get; set; }
                public Exposure[] TargetExposure { get; set; }
                public bool Flagged { get; set; }
                public ModifierSignature Signature { get; set; }
            }
        }

        namespace Newtonsoft.Json
        {
            [AttributeUsage(AttributeTargets.Constructor)] public class JsonConstructorAttribute : Attribute { }
        }
        """;

    private readonly Assembly _assembly;

    private LegacyModifiers(Assembly assembly) => _assembly = assembly;

    /// <summary>
    /// The compiled legacy code, or null with the reason it is unavailable.
    /// </summary>
    public static (LegacyModifiers? Value, string Why) Instance => _instance.Value;

    /// <summary>
    /// One legacy application of a modifier.
    /// </summary>
    /// <param name="Applied">False when the legacy code threw or ignored the modifier as flagged.</param>
    /// <param name="Problem">The exception text when it threw.</param>
    public sealed record Run(bool Applied, string? Problem);

    /// <summary>
    /// Applies <paramref name="modifier"/> to <paramref name="assembly"/> with the legacy code.
    /// </summary>
    /// <param name="modifier">The modifier.</param>
    /// <param name="assembly">The assembly to change.</param>
    /// <returns>What the legacy code did.</returns>
    public Run Apply(ModifierDefinition modifier, AssemblyDefinition assembly)
    {
        var patcherType = _assembly.GetType("LegacyModifiers.LegacyPatcher", throwOnError: true)!;
        dynamic patcher = Activator.CreateInstance(patcherType)!;
        dynamic legacy = CreateModifier(modifier);
        try
        {
            patcher.Run(legacy, assembly);

            return new Run(modifier is { Flagged: false }, null);
        }
#pragma warning disable CA1031 // The legacy code throws many exception types for the inputs it cannot handle.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            return new Run(false, ex.GetType().Name + ": " + (ex.InnerException ?? ex).Message);
        }
    }

    private object CreateModifier(ModifierDefinition modifier)
    {
        var exposureType = _assembly.GetType("Oxide.Patcher.Exposure", throwOnError: true)!;
        Array Exposures(ImmutableArray<Exposure> values)
        {
            var array = Array.CreateInstance(exposureType, values.IsDefault ? 0 : values.Length);
            for (var i = 0; i < array.Length; i++)
            {
                array.SetValue(Enum.Parse(exposureType, values[i].ToString()), i);
            }

            return array;
        }

        var signatureType = _assembly.GetType("Oxide.Patcher.Modifiers.ModifierSignature", throwOnError: true)!;
        var signature = Activator.CreateInstance(
            signatureType,
            Exposures(modifier.Signature.Exposure),
            modifier.Signature.FullTypeName,
            modifier.Signature.Name,
            modifier.Signature.Parameters.IsDefault ? [] : modifier.Signature.Parameters.ToArray())!;

        var modifierType = _assembly.GetType("Oxide.Patcher.Modifiers.Modifier", throwOnError: true)!;
        dynamic legacy = Activator.CreateInstance(modifierType)!;
        legacy.Name = modifier.Name;
        legacy.AssemblyName = modifier.AssemblyName;
        legacy.TypeName = modifier.TypeName;
        legacy.Flagged = modifier.Flagged;
        modifierType.GetProperty("Type")!.SetValue(legacy, Enum.Parse(_assembly.GetType("Oxide.Patcher.ModifierType", throwOnError: true)!, modifier.Type.ToString()));
        modifierType.GetProperty("TargetExposure")!.SetValue(legacy, Exposures(modifier.TargetExposure));
        modifierType.GetProperty("Signature")!.SetValue(legacy, signature);

        return legacy;
    }

    private static (LegacyModifiers?, string) Create()
    {
        var root = FindRepositoryRoot();
        if (root is null)
        {
            return (null, "the legacy folder was not found above " + AppContext.BaseDirectory);
        }

        string Read(string relativePath) => File.ReadAllText(Path.Combine(root, "legacy", "src", relativePath));

        // From the start of a member (its marker text) up to, not including, the marker of the next one.
        static string Cut(string text, string from, string? until)
        {
            var start = text.IndexOf(from, StringComparison.Ordinal);
            var end = until is null ? text.LastIndexOf('}') : text.IndexOf(until, start, StringComparison.Ordinal);
            if (start < 0 || end < 0)
            {
                throw new InvalidOperationException("The legacy source no longer has the expected shape around " + from);
            }

            return text[start..end];
        }

        var patcher = Read("Patching/Patcher.cs");
        var applyModifier = Cut(patcher, "private void ApplyModifier(", "private MethodDefinition GetMethodDefinition(AssemblyDefinition assemblyDefinition, string typeName, MethodSignature signature)");

        // The lookups from the ModifierSignature overload of GetMethodDefinition to the end of the class body (the class and namespace close after it).
        var lookups = patcher[patcher.IndexOf("private MethodDefinition GetMethodDefinition(AssemblyDefinition assemblyDefinition, string typeName, ModifierSignature signature)", StringComparison.Ordinal)..];
        lookups = lookups[..lookups.LastIndexOf('}')];
        lookups = lookups[..lookups.LastIndexOf('}')];

        var wrapper = $$"""
            using System;
            using System.IO;
            using System.Linq;
            using Mono.Cecil;
            using Oxide.Patcher;
            using Oxide.Patcher.Common;
            using Oxide.Patcher.Modifiers;
            using FieldAttributes = Mono.Cecil.FieldAttributes;
            using MethodAttributes = Mono.Cecil.MethodAttributes;
            using TypeAttributes = Mono.Cecil.TypeAttributes;

            namespace LegacyModifiers
            {
                public class LegacyPatcher
                {
                    public int Problems;
                    private void Log(string format, params object[] args) { }
                    private void LogProblem(string format, params object[] args) { Problems++; }
                    private void WriteToLog(string line) { }
                    public void Run(Modifier modifier, AssemblyDefinition assembly) { ApplyModifier(modifier, assembly); }

            {{applyModifier}}
            {{lookups}}
                }
            }
            """;

        var utility = Read("Common/Utility.cs");
        var signatures = Cut(utility, "public static ModifierSignature GetModifierSignature(MemberReference memberRef)", "public static string[] ParseArgumentString");
        var utilitySource = "using System; using Mono.Cecil; using Oxide.Patcher.Modifiers; namespace Oxide.Patcher.Common { public static class Utility { public static string TransformType(string old) { return old; }\n"
            + signatures + "\n} }";

        string[] sources =
        [
            Read("OpjData/Enums.cs"),
            Read("OpjData/Modifiers/ModifierSignature.cs"),
            utilitySource,
            wrapper,
            _stubs,
        ];

        var bytes = CorpusCompiler.Compile(sources, "LegacyModifiers", File.ReadAllBytes(typeof(AssemblyDefinition).Assembly.Location));

        return (new LegacyModifiers(Assembly.Load(bytes)), string.Empty);
    }

    private static string? FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "legacy", "src", "Patching", "Patcher.cs")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName;
    }
}
