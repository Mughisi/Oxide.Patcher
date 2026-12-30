using System.Text;
using System.Text.Json;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Serialization.V2;
using Xunit;

namespace Oxide.Patcher.Serialization;

public class CSharpHookFormatTests
{
    private static Layer LayerOf(params HookDefinition[] hooks) =>
        new("main", LayerRole.Base, false, null, [new Manifest("Assembly-CSharp.dll", [.. hooks], [], [])]);

    private static HookDefinition ReadOnlyHook(byte[] bytes)
    {
        var (layer, diagnostics) = OpjV2Reader.Read(bytes);
        Assert.Empty(diagnostics);

        return Assert.Single(Assert.IsType<Layer>(layer).Manifests[0].Hooks);
    }

    [Fact]
    public void A_csharp_hook_round_trips_with_its_source_one_line_per_entry()
    {
        var hook = OpjSamples.CSharp();

        var bytes = OpjV2Writer.Write(LayerOf(hook));
        var loaded = ReadOnlyHook(bytes);

        Assert.Equal(hook, loaded);
        Assert.Equal(bytes, OpjV2Writer.Write(LayerOf(loaded)));
        Assert.Contains("\"type\": \"CSharp\"", Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
        using var document = JsonDocument.Parse(bytes);
        var written = document.RootElement.GetProperty("manifests")[0].GetProperty("hooks")[0];
        Assert.Equal(hook.Source, written.GetProperty("source").EnumerateArray().Select(static line => line.GetString()));
        Assert.False(written.TryGetProperty("indexBase", out _));
    }

    [Theory]
    [InlineData(CSharpHookMode.Insert)]
    [InlineData(CSharpHookMode.Replace)]
    [InlineData(CSharpHookMode.ReplaceBody)]
    public void Every_mode_of_a_csharp_hook_round_trips(CSharpHookMode mode)
    {
        var hook = OpjSamples.CSharp() with { Mode = mode };

        Assert.Equal(hook, ReadOnlyHook(OpjV2Writer.Write(LayerOf(hook))));
    }

    [Fact]
    public void A_csharp_hook_with_empty_source_usings_and_locals_round_trips()
    {
        var hook = OpjSamples.CSharp() with { Mode = CSharpHookMode.Insert, ReplaceCount = 0, Source = default, Usings = [], Locals = default };

        Assert.Equal(hook, ReadOnlyHook(OpjV2Writer.Write(LayerOf(hook))));
    }

    [Theory]
    [InlineData("\"source\": [ 1 ]")]
    [InlineData("\"usings\": \"UnityEngine\"")]
    [InlineData("\"locals\": {}")]
    [InlineData("\"locals\": [ 1 ]")]
    [InlineData("\"locals\": [ { \"index\": 0, \"type\": \"System.Int32\" } ]")]
    [InlineData("\"locals\": [ { \"name\": \"a\", \"type\": \"System.Int32\" } ]")]
    [InlineData("\"locals\": [ { \"name\": \"a\", \"index\": 0 } ]")]
    [InlineData("\"mode\": \"Sideways\"")]
    public void A_damaged_csharp_hook_is_reported_and_skipped(string property)
    {
        var text = $$"""
            {
              "schema": 2,
              "layer": { "name": "main" },
              "manifests": [
                {
                  "assemblyName": "A.dll",
                  "hooks": [
                    {
                      "type": "CSharp",
                      "name": "H",
                      "typeName": "T",
                      "signature": { "exposure": "Public", "returnType": "System.Void", "name": "Run", "parameters": [] },
                      "injectionIndex": 0,
                      {{property}}
                    }
                  ]
                }
              ]
            }
            """;

        var (layer, diagnostics) = OpjV2Reader.Read(Encoding.UTF8.GetBytes(text));

        Assert.Empty(Assert.IsType<Layer>(layer).Manifests[0].Hooks);
        Assert.Contains(diagnostics, static d => d.Severity == Severity.Error);
    }

    [Fact]
    public void Equality_compares_source_usings_and_locals_by_content()
    {
        var one = OpjSamples.CSharp();
        var other = one with { Source = [.. one.Source.ToArray()], Usings = [.. one.Usings.ToArray()], Locals = [.. one.Locals.ToArray()] };

        Assert.Equal(one, other);
        Assert.Equal(one.GetHashCode(), other.GetHashCode());
        Assert.NotEqual(one, one with { Source = one.Source.SetItem(2, "    break;") });
        Assert.NotEqual(one, one with { Usings = one.Usings.RemoveAt(1) });
        Assert.NotEqual(one, one with { Locals = one.Locals.SetItem(0, one.Locals[0] with { Index = 3 }) });
        Assert.NotEqual(one, one with { Mode = CSharpHookMode.Insert });
        Assert.NotEqual(one, one with { ReplaceCount = 5 });
        Assert.NotEqual(one, one with { InjectionIndex = 8 });
    }
}
