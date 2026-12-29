using Mono.Cecil;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Text;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Corpus;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// The short form of an operand, as the IL list and the "Where" card show it: the member and its parameters without assembly and namespace.
/// </summary>
public sealed class ShortOperandTests
{
    private const string _source = """
        using System;
        using System.Collections.Generic;

        namespace Game.Items
        {
            public struct Slot
            {
                public sealed class Box
                {
                }
            }

            public class Player
            {
                public List<string> names;

                public void All(int count, Slot[] slots)
                {
                    names = new List<string>();
                    names.Add("Assembly|Type|Member");
                    Take(ref count, slots, new int[2, 2]);
                    Pick<Slot.Box>(null);
                    object type = typeof(Dictionary<string, Slot.Box[]>);
                    Console.WriteLine(count);
                }

                public void Take(ref int count, Slot[] slots, int[,] grid)
                {
                }

                public T Pick<T>(T value) => value;
            }
        }
        """;

    [Fact]
    public void An_operand_of_a_member_or_a_type_is_shortened_and_any_other_stays()
    {
        using var stream = new MemoryStream(CorpusCompiler.Compile(_source, "Game"));
        using var assembly = AssemblyDefinition.ReadAssembly(stream);
        var method = assembly.MainModule.GetType("Game.Items.Player").Methods.Single(static candidate => candidate.Name == "All");
        var listed = MethodListing.Read(method);
        var rows = method.Body.Instructions
            .Select((instruction, index) => new ListedInstructionRow(listed[index], ShortOperand.Of(instruction.Operand)))
            .ToList();

        Assert.Equal(
            [
                "List<string>.ctor()",
                "names",
                "names",
                "\"Assembly|Type|Member\"",
                "Add(string)",
                "int[,].ctor(int, int)",
                "Take(int&, Slot[], int[,])",
                "Pick<Slot.Box>(Slot.Box)",
                "Dictionary<string, Slot.Box[]>",
                "GetTypeFromHandle(RuntimeTypeHandle)",
                "WriteLine(int)",
            ],
            rows.Where(static row => row.Operand.Contains('|', StringComparison.Ordinal)).Select(static row => row.ShortOperand));

        // What needs no shortening is what the listing wrote; the full form is kept as it was.
        Assert.All(rows.Where(static row => !row.Operand.Contains('|', StringComparison.Ordinal)), static row => Assert.Equal(row.Operand, row.ShortOperand));
        var full = rows.First(static row => row.ShortOperand == "List<string>.ctor()").Operand;
        Assert.Contains("System.Collections.Generic.List`1[", full, StringComparison.Ordinal);
        Assert.EndsWith("|System.String]|.ctor()", full, StringComparison.Ordinal);
    }
}
