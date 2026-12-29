using Mono.Cecil;
using Oxide.Patcher.Corpus;
using Xunit;

namespace Oxide.Patcher.Patching;

public sealed class OxideInterfaceTests
{
    private static AssemblyDefinition Core(string? source = null) =>
        AssemblyDefinition.ReadAssembly(new MemoryStream(source is null ? FakeOxideCore.Build() : CorpusCompiler.Compile(source, "Oxide.Core")));

    private static ModuleDefinition Target() =>
        AssemblyDefinition.ReadAssembly(new MemoryStream(CorpusCompiler.Compile("public class T { }", "Target"))).MainModule;

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    [InlineData(5, 6)]
    [InlineData(8, 9)]
    public void ResolveCallHook_picks_the_fixed_overload_with_one_parameter_per_argument_plus_the_name(int arguments, int parameters)
    {
        using var core = Core();
        var target = Target();

        var method = OxideInterface.Load(core).ResolveCallHook(target, arguments, deprecated: false);

        Assert.NotNull(method);
        Assert.Equal("CallHook", method.Name);
        Assert.Equal(parameters, method.Parameters.Count);
        Assert.DoesNotContain(method.Parameters, p => p.ParameterType.IsArray);
        Assert.Same(target, method.Module);
    }

    [Theory]
    [InlineData(0, 3)]
    [InlineData(2, 5)]
    public void ResolveCallHook_for_a_deprecated_hook_picks_the_overload_with_name_replacement_and_date(int arguments, int parameters)
    {
        using var core = Core();

        var method = OxideInterface.Load(core).ResolveCallHook(Target(), arguments, deprecated: true);

        Assert.NotNull(method);
        Assert.Equal("CallDeprecatedHook", method.Name);
        Assert.Equal(parameters, method.Parameters.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResolveCallHook_falls_back_to_the_array_overload_when_no_fixed_overload_fits(bool deprecated)
    {
        using var core = Core();

        var method = OxideInterface.Load(core).ResolveCallHook(Target(), 9, deprecated);

        Assert.NotNull(method);
        Assert.True(method.Parameters[^1].ParameterType.IsArray);
    }

    [Fact]
    public void ResolveCallHook_returns_null_when_no_overload_fits_and_there_is_no_array_overload()
    {
        const string source = """
            namespace Oxide.Core
            {
                public static class Interface
                {
                    public static object CallHook(string hook) { return null; }
                    public static object CallHook(string hook, object a) { return null; }
                }
            }
            """;
        using var core = Core(source);
        var oxide = OxideInterface.Load(core);

        Assert.NotNull(oxide.ResolveCallHook(Target(), 1, deprecated: false));
        Assert.Null(oxide.ResolveCallHook(Target(), 2, deprecated: false));
        Assert.Null(oxide.ResolveCallHook(Target(), 0, deprecated: true));
    }

    [Fact]
    public void An_assembly_without_the_Interface_type_has_no_overloads()
    {
        using var core = Core("namespace Oxide.Core { public class Other { } }");

        var oxide = OxideInterface.Load(core);

        Assert.False(oxide.HasCallHook);
        Assert.Null(oxide.ResolveCallHook(Target(), 0, deprecated: false));
    }

    [Fact]
    public void The_DateTime_constructor_is_imported_into_the_target()
    {
        using var core = Core();
        var target = Target();

        var constructor = OxideInterface.Load(core).ImportDateTimeConstructor(target);

        Assert.NotNull(constructor);
        Assert.Equal("System.Void System.DateTime::.ctor(System.Int32,System.Int32,System.Int32)", constructor.FullName);
    }
}
