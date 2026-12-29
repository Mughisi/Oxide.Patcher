using System.Collections.Immutable;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.Text;
using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// What a hook reads as where its code is not part of the decompiled text.
/// </summary>
public sealed class HookCodeTextTests
{
    private static readonly ImmutableArray<ScopeSymbol> _scope =
    [
        new(ScopeKind.This, "this", "this", "Player"),
        new(ScopeKind.Parameter, "a0", "amount", "int"),
        new(ScopeKind.Local, "l0", null, "float"),
    ];

    private static MethodSignature Returns(string type) => new(MethodExposure.Public, type, "Heal", ["System.Int32"]);

    private static SimpleHook Simple(string returns, ArgumentBehavior arguments, ReturnBehavior result = ReturnBehavior.Continue, string? text = null) =>
        CorpusGame.Simple("OnX", Returns(returns)) with { ArgumentBehavior = arguments, ReturnBehavior = result, ArgumentString = text };

    private static ModifyHook Modify(int remove, int insert) =>
        new(HookId.From(CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal, "M"), "M", "M", null, null, CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal, "hash", false, null, null, 0, null)
        {
            InjectionIndex = 0,
            RemoveCount = remove,
            Instructions = [.. Enumerable.Repeat(new InstructionData("nop", OpType.None, null, false), insert)],
        };

    private static string[] Lines(HookDefinition hook, ImmutableArray<ScopeSymbol> scope = default) => [.. HookCodeText.Of(hook, scope.IsDefault ? _scope : scope)];

    [Fact]
    public void A_Simple_hook_reads_as_its_call()
    {
        Assert.Equal(["Interface.CallHook(\"OnX\");"], Lines(Simple("System.Void", ArgumentBehavior.None)));
        Assert.Equal(["Interface.CallHook(\"OnX\", this);"], Lines(Simple("System.Void", ArgumentBehavior.JustThis)));
        Assert.Equal(["Interface.CallHook(\"OnX\", amount);"], Lines(Simple("System.Void", ArgumentBehavior.JustParams)));
        Assert.Equal(["Interface.CallHook(\"OnX\", this, amount);"], Lines(Simple("System.Void", ArgumentBehavior.All)));
        Assert.Equal(
            ["if (Interface.CallHook(\"OnX\", this) != null)", "{", "    return;", "}"],
            Lines(Simple("System.Void", ArgumentBehavior.JustThis, ReturnBehavior.ExitWhenNonNull)));
    }

    [Fact]
    public void An_out_parameter_is_not_passed()
    {
        ImmutableArray<ScopeSymbol> scope =
        [
            new(ScopeKind.Parameter, "a0", "amount", "int"),
            new(ScopeKind.Parameter, "a1", "result", "int&") { IsOut = true },
        ];

        Assert.Equal(["Interface.CallHook(\"OnX\", amount);"], Lines(Simple("System.Void", ArgumentBehavior.JustParams), scope));

        // A method whose parameters are all out passes none; it is not one whose parameters are unknown.
        Assert.Equal(["Interface.CallHook(\"OnX\");"], Lines(Simple("System.Void", ArgumentBehavior.JustParams), [scope[1]]));
    }

    [Fact]
    public void A_static_method_passes_no_this()
    {
        ImmutableArray<ScopeSymbol> scope = [new(ScopeKind.Parameter, "a0", "amount", "int")];

        Assert.Equal(["Interface.CallHook(\"OnX\", amount);"], Lines(Simple("System.Void", ArgumentBehavior.All), scope));
        Assert.Equal(["Interface.CallHook(\"OnX\");"], Lines(Simple("System.Void", ArgumentBehavior.JustThis), scope));
    }

    [Fact]
    public void An_exit_with_a_value_returns_it()
    {
        Assert.Equal(
            ["object returnvar = Interface.CallHook(\"OnX\");", "if (returnvar is int)", "{", "    return (int)returnvar;", "}"],
            Lines(Simple("System.Int32", ArgumentBehavior.None, ReturnBehavior.ExitWhenValidType)));
        Assert.Equal(
            ["object returnvar = Interface.CallHook(\"OnX\");", "if (returnvar != null)", "{", "    return returnvar is bool && (bool)returnvar;", "}"],
            Lines(Simple("System.Boolean", ArgumentBehavior.None, ReturnBehavior.ExitWhenNonNull)));
    }

    [Fact]
    public void An_argument_string_names_what_it_passes_and_where_the_result_goes()
    {
        Assert.Equal(
            ["Interface.CallHook(\"OnX\", this.health, amount, l0, null, true);"],
            Lines(Simple("System.Void", ArgumentBehavior.UseArgumentString, text: "this.health, a0, l0, , true")));
        Assert.Equal(
            ["object returnvar = Interface.CallHook(\"OnX\", amount);", "if (returnvar is float)", "{", "    l0 = (float)returnvar;", "}"],
            Lines(Simple("System.Void", ArgumentBehavior.UseArgumentString, ReturnBehavior.UseArgumentString, "a0 => l0")));
        Assert.Equal(
            ["object returnvar = Interface.CallHook(\"OnX\");", "if (returnvar is int)", "{", "    return (int)returnvar;", "}"],
            Lines(Simple("System.Int32", ArgumentBehavior.None, ReturnBehavior.UseArgumentString, "=> ret")));

        // Without a mapping the result is not used.
        Assert.Equal(["Interface.CallHook(\"OnX\");"], Lines(Simple("System.Void", ArgumentBehavior.None, ReturnBehavior.UseArgumentString)));
    }

    [Fact]
    public void A_deprecated_hook_reads_as_the_deprecated_call()
    {
        var hook = Simple("System.Void", ArgumentBehavior.JustThis) with { Deprecation = new Deprecation("OnY", new DateTime(2027, 1, 31)) };

        Assert.Equal(["Interface.CallDeprecatedHook(\"OnX\", \"OnY\", new DateTime(2027, 1, 31), this);"], Lines(hook));
    }

    [Fact]
    public void The_own_hook_of_an_IL_hook_reads_as_a_comment()
    {
        Assert.Equal(["// 6 IL instructions, no C# for them"], Lines(Modify(0, 6)));
        Assert.Equal(["// 1 IL instruction, no C# for it"], Lines(Modify(0, 1)));
        Assert.Equal(["// replaces 1 IL instruction with 1, no C# for it"], Lines(Modify(1, 1)));
        Assert.Equal(["// removes 2 IL instructions, no C# for it"], Lines(Modify(2, 0)));
    }

    [Fact]
    public void The_Initialize_Oxide_hook_reads_as_its_call()
    {
        var hook = new InitOxideHook(HookId.From(CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal, "I"), "I", "InitOxide", null, null, CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal, "hash", false, null, null, 0, null)
        {
            InjectionIndex = 0,
        };

        Assert.Equal(["Interface.Initialize();"], Lines(hook));
    }
}
