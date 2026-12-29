using System.Globalization;
using System.Text;

namespace Oxide.Patcher.Corpus;

/// <summary>
/// Builds a stand-in <c>Oxide.Core</c> assembly whose <c>Oxide.Core.Interface</c> has the
/// <c>CallHook</c> and <c>CallDeprecatedHook</c> overload shape the patch engine selects from.
/// </summary>
public static class FakeOxideCore
{
    /// <summary>
    /// The most object arguments a non-array overload accepts.
    /// </summary>
    public const int MaxObjectArguments = 8;

    /// <summary>
    /// Builds the assembly. <c>CallHook(string)</c> through <c>CallHook(string, object x8)</c> have no array
    /// parameter and are indexed by argument count (the engine orders them by parameter count);
    /// one <c>CallHook(string, params object[])</c> overload is also present. <c>CallDeprecatedHook</c> mirrors the
    /// set with leading <c>(string name, string oldName, DateTime expires, ...)</c>.
    /// </summary>
    /// <param name="withoutInitialize">True leaves out <c>Interface.Initialize()</c>, which the Initialize Oxide hook calls.</param>
    /// <param name="recording">
    /// True builds the recording variant for execution tests: every <c>CallHook</c>, <c>CallDeprecatedHook</c> and <c>Initialize</c> call
    /// adds <c>[name, arguments...]</c> to the static list <c>Interface.Calls</c> and returns the static field <c>Interface.Result</c>.
    /// False (the default) builds the IL-only stand-in whose methods return null.
    /// </param>
    /// <returns>The bytes of an assembly named <c>Oxide.Core</c>.</returns>
    public static byte[] Build(bool withoutInitialize = false, bool recording = false) => CorpusCompiler.Compile(Source(withoutInitialize, recording), "Oxide.Core");

    /// <summary>
    /// The C# source of the stand-in, for compiling it against other references (the Mono execution test).
    /// </summary>
    /// <param name="recording">See <see cref="Build"/>.</param>
    /// <returns>The source text.</returns>
    public static string Source(bool recording) => Source(false, recording);

    private static string Source(bool withoutInitialize, bool recording)
    {
        var source = new StringBuilder();
        source.AppendLine("using System;");
        source.AppendLine("namespace Oxide.Core");
        source.AppendLine("{");
        source.AppendLine("    public static class Interface");
        source.AppendLine("    {");

        if (recording)
        {
            source.AppendLine("        public static System.Collections.Generic.List<object[]> Calls = new System.Collections.Generic.List<object[]>();");
            source.AppendLine("        public static object Result;");
            source.AppendLine("        private static object Record(string name, object[] args) { var call = new object[args.Length + 1]; call[0] = name; args.CopyTo(call, 1); Calls.Add(call); return Result; }");
        }

        for (var count = 0; count <= MaxObjectArguments; count++)
        {
            var objects = string.Concat(Enumerable.Range(0, count).Select(i => ", object arg" + i.ToString(CultureInfo.InvariantCulture)));
            var array = "new object[] {" + string.Join(", ", Enumerable.Range(0, count).Select(i => "arg" + i.ToString(CultureInfo.InvariantCulture))) + "}";
            var body = recording ? "{ return Record(hook, " + array + "); }" : "{ return null; }";
            var deprecatedBody = recording ? "{ return Record(name, " + array + "); }" : "{ return null; }";
            source.AppendLine("        public static object CallHook(string hook" + objects + ") " + body);
            source.AppendLine("        public static object CallDeprecatedHook(string name, string oldName, DateTime expires" + objects + ") " + deprecatedBody);
        }

        if (!withoutInitialize)
        {
            source.AppendLine(recording ? "        public static void Initialize() { Record(\"Initialize\", new object[0]); }" : "        public static void Initialize() { }");
        }

        source.AppendLine("        public static object CallHook(string hook, params object[] args) " + (recording ? "{ return Record(hook, args); }" : "{ return null; }"));
        source.AppendLine("        public static object CallDeprecatedHook(string name, string oldName, DateTime expires, params object[] args) " + (recording ? "{ return Record(name, args); }" : "{ return null; }"));
        source.AppendLine("    }");
        source.AppendLine("}");

        return source.ToString();
    }
}
