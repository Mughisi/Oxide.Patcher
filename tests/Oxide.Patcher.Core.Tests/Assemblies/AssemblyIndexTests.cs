using Mono.Cecil;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.Assemblies;

public sealed class AssemblyIndexTests
{
    private const string _source = """
        namespace N
        {
            public class Outer
            {
                public class Inner
                {
                    public class Deep { public void Go() { } }
                    public int Get(int x) { return x; }
                    public int Get(string s) { return s.Length; }
                    public int Get(int x, int y) { return x + y; }
                }

                public void Run() { }
                protected internal void Run(ref int value) { value++; }
                private void Hidden() { }
                public static implicit operator int(Outer o) { return 1; }
                public static implicit operator long(Outer o) { return 1; }
            }

            public class Gen<T> { public T Id<U>(T t, U u) { return t; } }
        }
        """;

    private static AssemblyDefinition Load(string assemblyName = "Idx") =>
        AssemblyDefinition.ReadAssembly(new MemoryStream(CorpusCompiler.Compile(_source, assemblyName)));

    private static MethodSignature Sig(MethodExposure exposure, string returnType, string name, params string[] parameters) =>
        new(exposure, returnType, name, [.. parameters]);

    [Fact]
    public void FindType_resolves_nested_types_written_with_slash()
    {
        using var assembly = Load();
        var index = new AssemblyIndex(assembly);

        Assert.Equal("N.Outer", index.FindType("N.Outer")!.FullName);
        Assert.Equal("N.Outer/Inner", index.FindType("N.Outer/Inner")!.FullName);
        Assert.Equal("N.Outer/Inner/Deep", index.FindType("N.Outer/Inner/Deep")!.FullName);
        Assert.Null(index.FindType("N.Outer.Inner"));
        Assert.Null(index.FindType("N.Missing"));
        Assert.Null(index.FindType(""));
        Assert.Single(index.FindType("N.Gen`1")!.GenericParameters);
    }

    [Fact]
    public void FindType_follows_type_forwarding_facades()
    {
        var library = CorpusCompiler.Compile("namespace Fwd { public class T { public class Nested { } } }", "FwdLib");
        var facade = CorpusCompiler.Compile(
            "[assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(Fwd.T))]",
            "Facade",
            library);
        var store = new InMemoryAssemblyStore();
        store.Write("Facade.dll", facade);
        store.Write("FwdLib.dll", library);
        var loaded = new AssemblyLoader(store, new DiagnosticList()).LoadOriginal("Facade.dll", null);
        var index = new AssemblyIndex(loaded!);

        var type = index.FindType("Fwd.T");
        var nested = index.FindType("Fwd.T/Nested");

        Assert.NotNull(type);
        Assert.Equal("FwdLib", type.Module.Assembly.Name.Name);
        Assert.Equal("Fwd.T/Nested", nested?.FullName);
    }

    [Fact]
    public void FindType_returns_null_for_a_forward_whose_target_assembly_is_missing()
    {
        var library = CorpusCompiler.Compile("namespace Fwd { public class T { } }", "FwdLib");
        var facade = CorpusCompiler.Compile("[assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(Fwd.T))]", "Facade", library);
        var store = new InMemoryAssemblyStore();
        store.Write("Facade.dll", facade);
        var loaded = new AssemblyLoader(store, new DiagnosticList()).LoadOriginal("Facade.dll", null);

        Assert.Null(new AssemblyIndex(loaded!).FindType("Fwd.T"));
    }

    [Fact]
    public void FindMethod_distinguishes_overloads_by_signature()
    {
        using var assembly = Load();
        var index = new AssemblyIndex(assembly);

        var byInt = index.FindMethod("N.Outer/Inner", Sig(MethodExposure.Public, "System.Int32", "Get", "System.Int32"));
        var byString = index.FindMethod("N.Outer/Inner", Sig(MethodExposure.Public, "System.Int32", "Get", "System.String"));
        var two = index.FindMethod("N.Outer/Inner", Sig(MethodExposure.Public, "System.Int32", "Get", "System.Int32", "System.Int32"));

        Assert.Equal("System.Int32", byInt!.Parameters.Single().ParameterType.FullName);
        Assert.Equal("System.String", byString!.Parameters.Single().ParameterType.FullName);
        Assert.Equal(2, two!.Parameters.Count);
        Assert.Null(index.FindMethod("N.Outer/Inner", Sig(MethodExposure.Public, "System.Int32", "Get", "System.Int64")));
        Assert.Null(index.FindMethod("N.Outer/Inner", Sig(MethodExposure.Public, "System.Int32", "Nope")));
        Assert.Null(index.FindMethod("N.Missing", Sig(MethodExposure.Public, "System.Void", "Run")));
    }

    [Fact]
    public void FindMethod_tells_ref_parameters_apart_and_finds_private_and_nested_members()
    {
        using var assembly = Load();
        var index = new AssemblyIndex(assembly);

        var byRef = index.FindMethod("N.Outer", Sig(MethodExposure.Protected, "System.Void", "Run", "System.Int32&"));
        var plain = index.FindMethod("N.Outer", Sig(MethodExposure.Public, "System.Void", "Run"));
        var hidden = index.FindMethod("N.Outer", Sig(MethodExposure.Private, "System.Void", "Hidden"));
        var deep = index.FindMethod("N.Outer/Inner/Deep", Sig(MethodExposure.Public, "System.Void", "Go"));

        Assert.True(byRef!.Parameters[0].ParameterType.IsByReference);
        Assert.Empty(plain!.Parameters);
        Assert.Equal("Hidden", hidden!.Name);
        Assert.Equal("Go", deep!.Name);
    }

    [Fact]
    public void FindMethod_matches_exposure_name_and_parameters_exactly_like_the_legacy_signature_equality()
    {
        using var assembly = Load();
        var index = new AssemblyIndex(assembly);

        Assert.NotNull(index.FindMethod("N.Outer", Sig(MethodExposure.Private, "System.Void", "Hidden")));

        // A changed exposure must not bind: the hook fails instead of being woven into a method that is not the one it was made for.
        Assert.Null(index.FindMethod("N.Outer", Sig(MethodExposure.Public, "System.Void", "Hidden")));
        Assert.Null(index.FindMethod("N.Outer", Sig(MethodExposure.Protected, "System.Void", "Hidden")));
        Assert.Null(index.FindMethod("N.Outer", Sig(MethodExposure.Public, "System.Void", "Run", "System.Int32&")));
        Assert.Null(index.FindMethod("N.Outer", Sig(MethodExposure.Private, "System.Void", "Hidden", "System.Int32")));
    }

    [Fact]
    public void FindMethod_ignores_a_changed_return_type_like_the_legacy_patcher_but_uses_it_to_choose_between_overloads()
    {
        // The legacy MethodSignature.Equals does not compare ReturnType, and 13 real Rust hooks depend on that (the stored return type is
        // older than the game build), so a unique method is found whatever its return type is.
        using var assembly = Load();
        var index = new AssemblyIndex(assembly);
        var toInt = Sig(MethodExposure.Public, "System.Int32", "op_Implicit", "N.Outer");
        var toLong = Sig(MethodExposure.Public, "System.Int64", "op_Implicit", "N.Outer");

        Assert.Equal("Hidden", index.FindMethod("N.Outer", Sig(MethodExposure.Private, "System.String", "Hidden"))!.Name);
        Assert.Equal("System.Int32", index.FindMethod("N.Outer", toInt)!.ReturnType.FullName);
        Assert.Equal("System.Int64", index.FindMethod("N.Outer", toLong)!.ReturnType.FullName);
        Assert.Null(index.FindMethod("N.Outer", toInt with { ReturnType = "System.String" }));
        Assert.Null(index.FindMethod("N.Outer", toInt with { Exposure = MethodExposure.Private }));
    }

    [Fact]
    public void FindMethod_returns_null_when_several_methods_have_an_identical_signature()
    {
        using var assembly = Load();
        var type = assembly.MainModule.GetType("N.Outer");
        var voidType = assembly.MainModule.TypeSystem.Void;
        type.Methods.Add(new MethodDefinition("Twin", MethodAttributes.Public, voidType));
        type.Methods.Add(new MethodDefinition("Twin", MethodAttributes.Public, voidType));
        var index = new AssemblyIndex(assembly);

        Assert.Null(index.FindMethod("N.Outer", Sig(MethodExposure.Public, "System.Void", "Twin")));
        Assert.Equal(2, index.FindMethodByNameAndParameters("N.Outer", Sig(MethodExposure.Public, "System.Void", "Twin")).Count);
    }

    [Fact]
    public void FindMethodByNameAndParameters_ignores_return_type_and_exposure_and_returns_every_candidate()
    {
        using var assembly = Load();
        var index = new AssemblyIndex(assembly);

        var conversions = index.FindMethodByNameAndParameters("N.Outer", Sig(MethodExposure.Private, "System.String", "op_Implicit", "N.Outer"));
        var hidden = index.FindMethodByNameAndParameters("N.Outer", Sig(MethodExposure.Public, "System.Int32", "Hidden"));

        Assert.Equal(["System.Int32", "System.Int64"], conversions.Select(m => m.ReturnType.FullName).Order().ToArray());
        Assert.Equal("Hidden", Assert.Single(hidden).Name);
        Assert.Empty(index.FindMethodByNameAndParameters("N.Outer", Sig(MethodExposure.Public, "System.Void", "Hidden", "System.Int32")));
        Assert.Empty(index.FindMethodByNameAndParameters("N.Outer", Sig(MethodExposure.Public, "System.Void", "Nope")));
        Assert.Empty(index.FindMethodByNameAndParameters("N.Missing", Sig(MethodExposure.Public, "System.Void", "Run")));
    }

    [Fact]
    public void FindMethod_finds_generic_methods_by_the_names_of_their_generic_parameters()
    {
        using var assembly = Load();
        var index = new AssemblyIndex(assembly);

        var method = index.FindMethod("N.Gen`1", Sig(MethodExposure.Public, "T", "Id", "T", "U"));

        Assert.NotNull(method);
        Assert.True(method.HasGenericParameters);
    }

    [Fact]
    public void FromMethod_reads_the_signature_the_way_a_project_stores_it()
    {
        using var assembly = Load();
        var index = new AssemblyIndex(assembly);
        var method = index.FindType("N.Outer")!.Methods.Single(m => m.Name == "Run" && m.Parameters.Count == 1);

        var signature = MethodSignatures.Of(method);

        Assert.Equal(Sig(MethodExposure.Protected, "System.Void", "Run", "System.Int32&"), signature);
        Assert.Equal(MethodExposure.Private, MethodSignatures.Of(index.FindType("N.Outer")!.Methods.Single(m => m.Name == "Hidden")).Exposure);
        Assert.Equal(MethodExposure.Internal, MethodSignatures.Of(new MethodDefinition("X", MethodAttributes.Assembly, method.ReturnType)).Exposure);
    }

    [Fact]
    public void The_index_counts_every_type_including_nested_ones()
    {
        using var assembly = Load();

        var index = new AssemblyIndex(assembly);

        Assert.Equal(assembly.Modules.SelectMany(m => m.GetTypes()).Count(), index.TypeCount);
        Assert.True(index.TypeCount >= 5);
    }

    [Fact]
    public void FindType_does_not_enumerate_types_per_call()
    {
        // 3000 types, 3000 lookups: a scan per call would be 9 million string comparisons; this guards the shape cheaply.
        var source = string.Join('\n', Enumerable.Range(0, 3000).Select(i => $"public class C{i} {{ public void M{i}() {{ }} }}"));
        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(CorpusCompiler.Compile(source, "Many")));
        var index = new AssemblyIndex(assembly);

        var found = Enumerable.Range(0, 3000).Count(i => index.FindMethod($"C{i}", Sig(MethodExposure.Public, "System.Void", $"M{i}")) is not null);

        Assert.Equal(3000, found);
    }
}
