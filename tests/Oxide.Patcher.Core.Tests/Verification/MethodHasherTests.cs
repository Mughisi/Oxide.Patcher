using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Verification.Review;
using Xunit;

namespace Oxide.Patcher.Verification;

/// <summary>
/// The method hash (the legacy value) and the structural fingerprint.
/// </summary>
public sealed class MethodHasherTests
{
    private const string _source = """
        using System;
        public class Subject
        {
            public static int Fixed() { return 1; }

            public string Mixed(int x, float f, double d, string s)
            {
                var text = "line1\nline2 \u0130I";
                try
                {
                    switch (x)
                    {
                        case 0: return text + f.ToString();
                        case 1: return s + d;
                        case 2: return "two";
                    }
                    if (f > 1.5f) { return "big " + 2.25 + 'c'; }
                }
                catch (Exception e) { return e.Message; }
                finally { x++; }
                return "done" + (-0.5f) + 1e300;
            }

            public void Other() { }
        }
        """;

    private static MethodDefinition Method(byte[] image, string name)
    {
        var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(image));

        return assembly.MainModule.GetType("Subject").Methods.Single(m => m.Name == name);
    }

    private static T UnderCulture<T>(string culture, Func<T> action)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try
        {
            return action();
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Hash_is_stable_across_CRLF_and_culture()
    {
        var method = Method(CorpusCompiler.Compile(_source, "HashCorpus"), "Mixed");

        var invariant = UnderCulture(string.Empty, () => MethodHasher.Hash(method));
        var turkish = UnderCulture("tr-TR", () => MethodHasher.Hash(method));
        var german = UnderCulture("de-DE", () => MethodHasher.Hash(method));

        Assert.Equal(invariant, turkish);
        Assert.Equal(invariant, german);

        // Cecil prints numbers with the invariant culture itself, which is what makes the hash culture-independent (the corpus method has float and
        // double constants: "1.5", not "1,5"). The text hashed has CRLF line ends whatever the platform's newline is, so a project hashed on Windows matches on Linux.
        var listing = string.Concat(method.Body.Instructions.Select(i => i.ToString().Replace("\n", "\\n", StringComparison.Ordinal) + "\r\n"));
        Assert.Contains("\"line1\\nline2", listing, StringComparison.Ordinal);
        Assert.Equal(invariant, Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(listing))));
    }

    /// <summary>
    /// A method built instruction by instruction with Cecil and written and read back, so offsets are real and no compiler's code generation is involved.
    /// </summary>
    private static MethodDefinition HandBuilt()
    {
        var module = ModuleDefinition.CreateModule("HandBuilt", ModuleKind.Dll);
        var type = new TypeDefinition("N", "T", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed, module.TypeSystem.Object);
        var method = new MethodDefinition("Fixed", MethodAttributes.Public | MethodAttributes.Static, module.TypeSystem.Int32);
        var il = method.Body.GetILProcessor();
        var end = il.Create(OpCodes.Ldloc_0);
        method.Body.Variables.Add(new VariableDefinition(module.TypeSystem.Int32));
        il.Emit(OpCodes.Nop);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Stloc_0);
        il.Emit(OpCodes.Br_S, end);
        il.Append(end);
        il.Emit(OpCodes.Ret);
        type.Methods.Add(method);
        module.Types.Add(type);
        var bytes = new MemoryStream();
        module.Write(bytes);
        bytes.Position = 0;

        return AssemblyDefinition.ReadAssembly(bytes).MainModule.GetType("N.T").Methods.Single();
    }

    [Fact]
    public void Hash_of_a_fixed_method_equals_the_committed_snapshot_value()
    {
        var method = HandBuilt();

        // The value is the Base64 SHA-256 of this listing with CRLF line ends, computed independently of the production code and cross-checked against
        // the legacy ILWeaver.Hash in the next test and against the stored MsilHash values of the real Rust project in ProjectVerifierRealDataTests.
        Assert.Equal(
            "IL_0000: nop\r\nIL_0001: ldc.i4.1\r\nIL_0002: stloc.0\r\nIL_0003: br.s IL_0005\r\nIL_0005: ldloc.0\r\nIL_0006: ret\r\n",
            string.Concat(method.Body.Instructions.Select(i => i + "\r\n")));
        Assert.Equal("dEtW/wA/VhquMX091LDFgC4UTQsdujkqUNc4gdnAw9U=", MethodHasher.Hash(method));
    }

    [Fact]
    public void Hash_is_blind_to_local_type_and_handler_only_changes_while_Fingerprint_sees_them()
    {
        var image = CorpusCompiler.Compile(_source, "BlindCorpus");
        var original = Method(image, "Mixed");
        var hash = MethodHasher.Hash(original);
        var fingerprint = MethodHasher.Fingerprint(original);

        var locals = Method(image, "Mixed");
        locals.Body.Variables[0].VariableType = locals.Module.TypeSystem.Int64;
        Assert.Equal(hash, MethodHasher.Hash(locals));
        Assert.NotEqual(fingerprint, MethodHasher.Fingerprint(locals));

        var handlers = Method(image, "Mixed");
        handlers.Body.ExceptionHandlers[0].CatchType = handlers.Module.TypeSystem.Object;
        Assert.Equal(hash, MethodHasher.Hash(handlers));
        Assert.NotEqual(fingerprint, MethodHasher.Fingerprint(handlers));
    }

    [Fact]
    public void Hash_equals_the_legacy_ILWeaver_Hash_for_every_method_of_the_corpus()
    {
        var (legacy, why) = LegacyWeaver.Type;
        Assert.SkipWhen(legacy is null, why);
        var image = CorpusCompiler.Compile(_source, "HashCorpus");
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(image));

        var compared = 0;
        foreach (var method in assembly.MainModule.GetType("Subject").Methods.Where(m => m.HasBody))
        {
            dynamic weaver = Activator.CreateInstance(legacy!, method.Body, method.Module)!;
            var expected = (string)weaver.Hash;
            Assert.Equal(expected, UnderCulture(string.Empty, () => MethodHasher.Hash(method)));
            compared++;
        }

        Assert.True(compared >= 3);
    }

    [Fact]
    public void Hash_of_a_method_without_a_body_is_empty_and_does_not_throw()
    {
        var image = CorpusCompiler.Compile("public abstract class Shape { public abstract void Draw(); }", "NoBody");
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(image));
        var draw = assembly.MainModule.GetType("Shape").Methods.Single(m => m.Name == "Draw");

        Assert.Equal(string.Empty, MethodHasher.Hash(draw));
        Assert.Equal(string.Empty, MethodHasher.Fingerprint(draw));
    }

    [Fact]
    public void Fingerprint_ignores_offsets_and_tokens_but_changes_when_an_instruction_changes()
    {
        var method = Method(CorpusCompiler.Compile(_source, "FingerprintCorpus"), "Mixed");
        var fingerprint = MethodHasher.Fingerprint(method);
        var hash = MethodHasher.Hash(method);

        // Offsets: shift every instruction, as a recompile that adds code before a method would for the offsets that count from the method start.
        foreach (var instruction in method.Body.Instructions)
        {
            instruction.Offset += 100;
        }

        Assert.Equal(fingerprint, MethodHasher.Fingerprint(method));
        Assert.NotEqual(hash, MethodHasher.Hash(method)); // the hash keeps offsets: it is the legacy value

        // Tokens: the same method under another metadata token.
        method.MetadataToken = new MetadataToken(TokenType.Method, method.MetadataToken.RID + 41);
        Assert.Equal(fingerprint, MethodHasher.Fingerprint(method));

        // A real change moves the fingerprint: another constant, another opcode, another operand, another branch target.
        var changes = new List<Action<MethodBody>>
        {
            body => body.Instructions.First(i => i.OpCode == OpCodes.Ldc_I4_1).OpCode = OpCodes.Ldc_I4_2,
            body => body.Instructions.First(i => i.OpCode == OpCodes.Ldstr).Operand = "changed",
            body => body.Instructions.Insert(0, Instruction.Create(OpCodes.Nop)),
            body =>
            {
                var branch = body.Instructions.First(i => i.Operand is Instruction && i.OpCode.Code is Code.Br or Code.Br_S or Code.Brfalse or Code.Brfalse_S or Code.Brtrue or Code.Brtrue_S);
                branch.Operand = body.Instructions[^1];
            },
        };
        foreach (var change in changes)
        {
            var copy = Method(CorpusCompiler.Compile(_source, "FingerprintCorpus"), "Mixed");
            change(copy.Body);
            Assert.NotEqual(MethodHasher.Fingerprint(Method(CorpusCompiler.Compile(_source, "FingerprintCorpus"), "Mixed")), MethodHasher.Fingerprint(copy));
        }
    }

    [Fact]
    public void Fingerprint_is_the_same_for_the_method_in_two_builds_whose_tokens_and_member_references_differ()
    {
        // Build B puts an unrelated method and type before the subject, so the method's metadata token, its MethodRef rows and its call tokens move.
        const string before = "public class Aaa { public int A() { return 1; } }\n";
        const string subject = """
            public class Subject
            {
                int count;
                public int Run(int x)
                {
                    System.Console.WriteLine("run");
                    var list = new System.Collections.Generic.List<int>();
                    for (var i = 0; i < x; i++) { list.Add(i * 2); }
                    count += list.Count;
                    return count > 10 ? count : -count;
                }
            }
            """;
        var buildA = Method(CorpusCompiler.Compile(subject, "BuildCorpus"), "Run");
        var buildB = Method(CorpusCompiler.Compile(before + subject, "BuildCorpus"), "Run");

        Assert.NotEqual(buildA.MetadataToken, buildB.MetadataToken);
        Assert.Equal(MethodHasher.Fingerprint(buildA), MethodHasher.Fingerprint(buildB));
    }

    [Fact]
    public void Fingerprint_is_stable_across_culture()
    {
        var method = Method(CorpusCompiler.Compile(_source, "FingerprintCorpus"), "Mixed");

        Assert.Equal(
            UnderCulture(string.Empty, () => MethodHasher.Fingerprint(method)),
            UnderCulture("tr-TR", () => MethodHasher.Fingerprint(method)));
    }
}
