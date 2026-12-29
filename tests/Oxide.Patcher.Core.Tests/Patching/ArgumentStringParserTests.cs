using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Patching.Weaving;
using Xunit;

namespace Oxide.Patcher.Patching;

public sealed class ArgumentStringParserTests
{
    private static string Describe(ArgumentExpression e) =>
        e.Kind + ":" + e.Index + (e.Members.IsEmpty ? string.Empty : "." + string.Join('.', e.Members));

    private static string[] Parse(string text)
    {
        var result = ArgumentStringParser.Parse(text);
        Assert.Empty(result.Errors);

        return [.. result.Expressions.Select(Describe)];
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("=>")]
    public void An_empty_string_returns_no_expressions_and_no_errors(string? text)
    {
        var result = ArgumentStringParser.Parse(text!);

        Assert.Empty(result.Expressions);
        Assert.Empty(result.Errors);
        Assert.Null(result.Return);
    }

    [Fact]
    public void This_is_one_expression() => Assert.Equal(["This:0"], Parse("this"));

    [Fact]
    public void A_parameter_by_index_accepts_both_spellings()
    {
        Assert.Equal(["Parameter:0"], Parse("a0"));
        Assert.Equal(["Parameter:12"], Parse("p12"));
    }

    [Fact]
    public void A_local_by_index_accepts_both_spellings()
    {
        Assert.Equal(["Local:0"], Parse("l0"));
        Assert.Equal(["Local:3"], Parse("v3"));
    }

    [Fact]
    public void A_call_result_keeps_its_listing_index()
    {
        Assert.Equal(["Result:118"], Parse("r118"));
    }

    [Fact]
    public void A_member_chain_follows_the_head()
    {
        Assert.Equal(["Local:0.hitInfo"], Parse("l0.hitInfo"));
        Assert.Equal(["Parameter:0.ConnectionInfo.ClientIpAddress"], Parse("a0.ConnectionInfo.ClientIpAddress"));
        Assert.Equal(["This:0.<targetId>5__2"], Parse("this.<targetId>5__2"));
        Assert.Equal(["Local:3.ToString()"], Parse("l3.ToString()"));
    }

    [Fact]
    public void Several_expressions_are_separated_by_commas_and_whitespace_is_ignored()
    {
        Assert.Equal(["This:0", "Parameter:0"], Parse("this, a0"));
        Assert.Equal(["This:0", "Parameter:0", "Parameter:1"], Parse(" this ,\ta0 ,a 1 "));
    }

    [Fact]
    public void Tokens_are_case_insensitive()
    {
        Assert.Equal(["This:0", "Parameter:0", "Local:1.Name"], Parse("THIS, A0, L1.Name"));
    }

    [Fact]
    public void An_empty_slot_is_a_null_argument()
    {
        Assert.Equal(["Parameter:0", "Null:0", "Parameter:1"], Parse("a0,,a1"));
        Assert.Equal(["Parameter:0", "Null:0"], Parse("a0,"));
    }

    [Fact]
    public void True_false_and_null_are_literals()
    {
        Assert.Equal(["True:0", "False:0", "Null:0"], Parse("true, false, null"));
    }

    [Fact]
    public void A_return_mapping_follows_the_arrow()
    {
        var result = ArgumentStringParser.Parse("l7, this => l2");

        Assert.Empty(result.Errors);
        Assert.Equal(["Local:7", "This:0"], result.Expressions.Select(Describe));
        Assert.Equal(new ReturnMapping(ReturnTargetKind.Local, 2), result.Return);
    }

    [Theory]
    [InlineData("a0 => a1", ReturnTargetKind.Parameter, 1)]
    [InlineData("this => ret", ReturnTargetKind.Return, 0)]
    [InlineData("this => return", ReturnTargetKind.Return, 0)]
    [InlineData("this => L4", ReturnTargetKind.Local, 4)]
    public void Return_mappings_are_a_local_a_parameter_or_the_return_value(string text, ReturnTargetKind kind, int index)
    {
        var result = ArgumentStringParser.Parse(text);

        Assert.Empty(result.Errors);
        Assert.Equal(new ReturnMapping(kind, index), result.Return);
    }

    [Fact]
    public void An_arrow_with_nothing_after_it_maps_no_return_value()
    {
        var result = ArgumentStringParser.Parse("a0 =>");

        Assert.Empty(result.Errors);
        Assert.Single(result.Expressions);
        Assert.Null(result.Return);
    }

    [Fact]
    public void A_leading_arrow_gives_no_expressions_and_a_return_mapping()
    {
        // The legacy parser read "=> l2" as the argument list "l2" and no return mapping.
        var result = ArgumentStringParser.Parse("=> l2");

        Assert.Empty(result.Errors);
        Assert.Empty(result.Expressions);
        Assert.Equal(new ReturnMapping(ReturnTargetKind.Local, 2), result.Return);
    }

    [Fact]
    public void A_bad_token_returns_an_error_and_no_expressions()
    {
        var result = ArgumentStringParser.Parse("a0, x9, this");

        Assert.Empty(result.Expressions);
        var error = Assert.Single(result.Errors);
        Assert.Equal(DiagnosticCodes.InvalidArgumentToken, error.Code);
        Assert.Equal(Severity.Error, error.Severity);
        Assert.Equal(1, error.Line);
        Assert.Equal(5, error.Column);
        Assert.Contains("x9", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("attacker")]
    [InlineData("a-1")]
    [InlineData("a99999999999")]
    [InlineData("l")]
    [InlineData("r")]
    [InlineData("this.")]
    [InlineData("a0..b")]
    [InlineData("true.x")]
    public void Malformed_tokens_are_errors(string text)
    {
        var result = ArgumentStringParser.Parse(text);

        Assert.Empty(result.Expressions);
        Assert.Equal(DiagnosticCodes.InvalidArgumentToken, Assert.Single(result.Errors).Code);
    }

    [Fact]
    public void Every_bad_token_is_reported()
    {
        var result = ArgumentStringParser.Parse("foo, a0, bar");

        Assert.Empty(result.Expressions);
        Assert.Equal(2, result.Errors.Length);
    }

    [Theory]
    [InlineData("this => p0")]
    [InlineData("this => l")]
    [InlineData("this => foo")]
    [InlineData("this => l1 => l2")]
    public void A_bad_return_mapping_returns_an_error_and_no_expressions(string text)
    {
        var result = ArgumentStringParser.Parse(text);

        Assert.Empty(result.Expressions);
        Assert.Equal(DiagnosticCodes.InvalidReturnMapping, Assert.Single(result.Errors).Code);
    }

    [Fact]
    public void ParseReturn_reads_only_the_mapping_and_ignores_a_bad_argument_part()
    {
        var result = ArgumentStringParser.ParseReturn("a0, bogus => l3");

        Assert.Empty(result.Errors);
        Assert.Empty(result.Expressions);
        Assert.Equal(new ReturnMapping(ReturnTargetKind.Local, 3), result.Return);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("a0, this")]
    [InlineData("a0 =>")]
    public void ParseReturn_without_a_mapping_returns_none(string? text)
    {
        var result = ArgumentStringParser.ParseReturn(text);

        Assert.Empty(result.Errors);
        Assert.Null(result.Return);
    }

    [Fact]
    public void ParseReturn_reports_a_bad_mapping_with_its_column()
    {
        var result = ArgumentStringParser.ParseReturn("a0 => x1");

        var error = Assert.Single(result.Errors);
        Assert.Equal(DiagnosticCodes.InvalidReturnMapping, error.Code);
        Assert.Equal(7, error.Column);
    }
}
