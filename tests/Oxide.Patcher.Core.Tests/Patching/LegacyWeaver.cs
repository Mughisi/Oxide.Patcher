using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Patching.Weaving;
using Assembly = System.Reflection.Assembly;

namespace Oxide.Patcher.Patching;

/// <summary>
/// The legacy weaver, compiled at test time from <c>legacy/src/Patching/ILWeaver.cs</c> (read from the repository, never
/// copied) with its namespace renamed, and a driver that runs the same operations on it and on the new weaver.
/// </summary>
internal static class LegacyWeaver
{
    private const string _relativePath = "legacy/src/Patching/ILWeaver.cs";
    private static readonly Lazy<(Type? Type, string Why)> _type = new(Compile);

    /// <summary>
    /// The compiled legacy <c>ILWeaver</c> type, or null with the reason it is unavailable.
    /// </summary>
    public static (Type? Type, string Why) Type => _type.Value;

    private static (Type?, string) Compile()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, _relativePath)))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            return (null, $"{_relativePath} was not found above {AppContext.BaseDirectory}");
        }

        var source = File.ReadAllText(Path.Combine(directory.FullName, _relativePath))
            .Replace("namespace Oxide.Patcher.Patching", "namespace LegacyWeaving", StringComparison.Ordinal);
        var bytes = CorpusCompiler.Compile(source, "LegacyWeaving", File.ReadAllBytes(typeof(Instruction).Assembly.Location));

        return (Assembly.Load(bytes).GetType("LegacyWeaving.ILWeaver", throwOnError: true), string.Empty);
    }
}

/// <summary>
/// One weaver behind a common surface, so the differential test drives the legacy and the new one alike.
/// </summary>
internal sealed class WeaverDriver
{
    private readonly dynamic _weaver;

    private WeaverDriver(object weaver, string name)
    {
        _weaver = weaver;
        Name = name;
    }

    public string Name { get; }

    public List<Instruction> Instructions => (List<Instruction>)_weaver.Instructions;

    public List<ExceptionHandler> ExceptionHandlers => (List<ExceptionHandler>)_weaver.ExceptionHandlers;

    public int Pointer
    {
        get => (int)_weaver.Pointer;
        set => _weaver.Pointer = value;
    }

    public static WeaverDriver New(MethodBody body, ModuleDefinition module) => new(new ILWeaver(body, module), "new");

    public static WeaverDriver Legacy(Type type, MethodBody body, ModuleDefinition module) =>
        new(Activator.CreateInstance(type, body, module)!, "legacy");

    public Instruction Add(Instruction instruction) => (Instruction)_weaver.Add(instruction);

    public Instruction AddAfter(int position, Instruction instruction) => (Instruction)_weaver.AddAfter(position, instruction);

    public bool RemoveAfter(int count) => (bool)_weaver.RemoveAfter(count);

    public void Apply(MethodBody body) => _weaver.Apply(body);

    public string Listing() => (string)_weaver.ToString();

    public string Handlers() => string.Join(";", ExceptionHandlers.Select(h =>
        $"{h.HandlerType}:{At(h.TryStart)},{At(h.TryEnd)},{At(h.FilterStart)},{At(h.HandlerStart)},{At(h.HandlerEnd)}"));

    /// <summary>
    /// True when an operand points at an instruction that is not in the weaver (legacy RemoveAfter leaves these).
    /// </summary>
    public bool HasDanglingTarget()
    {
        var members = Instructions.ToHashSet();

        return Instructions.Any(i => i.Operand switch
        {
            Instruction target => !members.Contains(target),
            Instruction[] table => table.Any(t => !members.Contains(t)),
            _ => false,
        });
    }

    private string At(Instruction? instruction) => instruction is null ? "-" : Instructions.IndexOf(instruction).ToString(System.Globalization.CultureInfo.InvariantCulture);
}
