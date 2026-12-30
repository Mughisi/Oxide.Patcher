using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Authoring.References;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Models;
using Xunit;
using AssemblyDefinition = Mono.Cecil.AssemblyDefinition;
using ModuleDefinition = Mono.Cecil.ModuleDefinition;

namespace Oxide.Patcher.Authoring.Tests.References;

public class AssemblyPublicizerTests
{
    private const string _game = """
        namespace Game
        {
            internal class Secret
            {
                private int _count;
                internal string Label { get; private set; } = "";
                private Secret() { }
                private void Reset() => _count = 0;
                private sealed class Inner
                {
                    private int _depth;
                    private void Sink() => _depth++;
                }
            }

            public sealed class Sealed { }

            public static class Tools
            {
                private static int _uses;
                private static void Use() => _uses++;
            }

            public struct Point
            {
                private int _x;
                public int Read() => _x;
            }

            public class Emitter
            {
                public event System.Action? Changed;
                private void Raise() => Changed?.Invoke();
            }

            public class Item { }
        }
        """;

    private const string _library = """
        namespace Lib
        {
            public interface IPlayer { }
            public struct Handle { }
            public enum Mode { Off, On }
            public enum Wide : long { None, Huge = 1L << 40 }
            public sealed class MarkAttribute : System.Attribute
            {
                public MarkAttribute(Mode mode) { }
            }
        }
        """;

    private static readonly byte[] _image = CorpusCompiler.Compile(_game, "Game");

    [Fact]
    public void Private_members_and_types_become_public()
    {
        var publicized = AssemblyPublicizer.Publicize(_image, []);

        using var assembly = Read(publicized);
        var secret = assembly.MainModule.GetType("Game.Secret");
        var inner = secret.NestedTypes.Single(type => type.Name == "Inner");
        Assert.True(secret.IsPublic);
        Assert.True(inner.IsNestedPublic);
        Assert.All(secret.Fields.Concat(inner.Fields), field => Assert.True(field.IsPublic, field.FullName));
        Assert.All(secret.Methods.Concat(inner.Methods), method => Assert.True(method.IsPublic, method.FullName));

        CorpusCompiler.Compile(
            """
            public static class Use
            {
                public static void All()
                {
                    var secret = new Game.Secret();
                    secret._count = 1;
                    secret.Label = "x";
                    secret.Reset();
                    Game.Tools._uses++;
                }
            }
            """,
            "Use",
            publicized);
    }

    [Fact]
    public void A_sealed_class_is_unsealed_and_a_static_class_stays_static()
    {
        using var assembly = Read(AssemblyPublicizer.Publicize(_image, []));

        var tools = assembly.MainModule.GetType("Game.Tools");
        Assert.False(assembly.MainModule.GetType("Game.Sealed").IsSealed);
        Assert.False(assembly.MainModule.GetType("Game.Secret").NestedTypes.Single(type => type.Name == "Inner").IsSealed);
        Assert.True(tools.IsAbstract && tools.IsSealed);
        Assert.True(assembly.MainModule.GetType("Game.Point").IsSealed);
    }

    [Fact]
    public void An_events_backing_field_is_left_alone()
    {
        var publicized = AssemblyPublicizer.Publicize(_image, []);

        using var assembly = Read(publicized);
        var emitter = assembly.MainModule.GetType("Game.Emitter");
        Assert.True(emitter.Fields.Single(field => field.Name == "Changed").IsPrivate);
        Assert.All(emitter.Methods, method => Assert.True(method.IsPublic, method.FullName));

        CorpusCompiler.Compile("public static class Use { public static void All(Game.Emitter emitter) => emitter.Changed += () => { }; }", "Use", publicized);
    }

    [Fact]
    public void A_new_field_of_the_project_is_in_the_copy()
    {
        NewField[] fields =
        [
            Field("Armor", "System.Runtime|System.Int32"),
            Field("Spare", "Game|Game.Item"),
            Field("Renamed", "System.Runtime|System.Int32") with { AssemblyName = "Game-Server.dll" },
            Field("Doubtful", "System.Runtime|System.Int32") with { Flagged = true }
        ];

        var publicized = AssemblyPublicizer.Publicize(_image, fields);

        using var assembly = Read(publicized);
        Assert.Equal(["Armor", "Spare", "Renamed"], assembly.MainModule.GetType("Game.Item").Fields.Select(field => field.Name));
        CorpusCompiler.Compile("public static class Use { public static void All(Game.Item item) { item.Armor = 1; item.Spare = item; } }", "Use", publicized);
    }

    [Fact]
    public void A_new_field_of_a_type_from_another_assembly_is_added_through_the_resolver()
    {
        var library = CorpusCompiler.Compile(_library, "Lib");
        var store = new InMemoryAssemblyStore();
        store.Write("Lib.dll", library);

        var publicized = AssemblyPublicizer.Publicize(
            _image,
            [Field("Owner", "Lib|Lib.IPlayer"), Field("Held", "Lib|Lib.Handle")],
            new SourceAssemblyResolver(store),
            null);

        CorpusCompiler.Compile(
            "public static class Use { public static void All(Game.Item item) { item.Owner = null!; item.Held = default(Lib.Handle); } }",
            "Use",
            publicized,
            library);
    }

    [Fact]
    public void A_new_field_of_an_Oxide_Core_type_is_added_from_the_given_module()
    {
        var library = CorpusCompiler.Compile("namespace Oxide.Core.Libraries.Covalence { public interface IPlayer { } }", "Oxide.Core");
        using var oxideCore = ModuleDefinition.ReadModule(new MemoryStream(library));

        var publicized = AssemblyPublicizer.Publicize(
            _image,
            [Field("IPlayer", "Oxide.Core|Oxide.Core.Libraries.Covalence.IPlayer")],
            new SourceAssemblyResolver(new InMemoryAssemblyStore()),
            oxideCore);

        CorpusCompiler.Compile("public static class Use { public static void All(Game.Item item) => item.IPlayer = null!; }", "Use", publicized, library);
    }

    [Fact]
    public void A_new_field_that_cannot_be_added_is_left_out()
    {
        var publicized = AssemblyPublicizer.Publicize(
            _image,
            [Field("Missing", "Nowhere|Nowhere.Thing"), Field("Lost", "System.Runtime|System.Int32") with { TypeName = "Game.Gone" }]);

        using var assembly = Read(publicized);
        Assert.Empty(assembly.MainModule.GetType("Game.Item").Fields);
    }

    [Fact]
    public void A_field_type_is_not_looked_for_in_the_current_directory()
    {
        var name = "Stray" + Guid.NewGuid().ToString("N");
        var file = Path.Combine(Environment.CurrentDirectory, name + ".dll");
        File.WriteAllBytes(file, CorpusCompiler.Compile("public class Thing { }", name));
        try
        {
            using var assembly = Read(AssemblyPublicizer.Publicize(_image, [Field("Stray", name + "|Thing")]));

            Assert.Empty(assembly.MainModule.GetType("Game.Item").Fields);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void An_assembly_whose_references_are_not_at_hand_can_be_copied()
    {
        var library = CorpusCompiler.Compile(_library, "Lib");
        var image = CorpusCompiler.Compile(
            """
            namespace Game
            {
                [Lib.Mark(Lib.Mode.On)]
                internal class User
                {
                    private const Lib.Mode _default = Lib.Mode.On;
                    private Lib.Handle _handle;
                    private void Set([Lib.Mark(Lib.Mode.On)] Lib.Mode mode = Lib.Mode.On, Lib.Wide wide = Lib.Wide.Huge, Lib.Mode? maybe = Lib.Mode.On) { }
                }
            }
            """,
            "Game",
            library);

        var publicized = AssemblyPublicizer.Publicize(image, []);

        using var assembly = Read(publicized);
        var user = assembly.MainModule.GetType("Game.User");
        Assert.Equal(1, user.Fields.Single(field => field.Name == "_default").Constant);
        Assert.Equal([1, 1L << 40, 1], user.Methods.Single(method => method.Name == "Set").Parameters.Select(parameter => parameter.Constant));
        CorpusCompiler.Compile("public static class Use { public static void All(Game.User user) => user.Set(); }", "Use", publicized, library);
    }

    [Fact]
    public void The_input_bytes_are_not_changed()
    {
        var image = _image.ToArray();

        var publicized = AssemblyPublicizer.Publicize(image, [Field("Armor", "System.Runtime|System.Int32")]);

        Assert.Equal(_image, image);
        Assert.NotEqual(_image, publicized);
    }

    [Fact]
    public void Bytes_that_are_no_assembly_are_refused() =>
        Assert.Throws<BadImageFormatException>(() => AssemblyPublicizer.Publicize([1, 2, 3], []));

    [Fact]
    public void An_assembly_that_is_damaged_past_its_tables_is_refused_the_same_way()
    {
        var image = WithABrokenMethodBody();
        using (Read(image))
        {
        }

        var refused = Assert.Throws<BadImageFormatException>(() => AssemblyPublicizer.Publicize(image, []));

        Assert.NotNull(refused.InnerException);
    }

    /// <summary>
    /// The game with the header of one method body overwritten: Cecil opens it and fails only when it reads that body.
    /// </summary>
    private static byte[] WithABrokenMethodBody()
    {
        using var reader = new PEReader(new MemoryStream(_image));
        var metadata = reader.GetMetadataReader();
        var address = metadata.MethodDefinitions
            .Select(handle => metadata.GetMethodDefinition(handle).RelativeVirtualAddress)
            .First(rva => rva != 0);
        var section = reader.PEHeaders.SectionHeaders.Single(s => address >= s.VirtualAddress && address < s.VirtualAddress + s.VirtualSize);

        var image = _image.ToArray();
        image[address - section.VirtualAddress + section.PointerToRawData] = 0;

        return image;
    }

    private static NewField Field(string name, string fieldType) => new(name, "Game.dll", "Game.Item", fieldType, false, null);

    private static AssemblyDefinition Read(byte[] image) => AssemblyDefinition.ReadAssembly(new MemoryStream(image));
}
