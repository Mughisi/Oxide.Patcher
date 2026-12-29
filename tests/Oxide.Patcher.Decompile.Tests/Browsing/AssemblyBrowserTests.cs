using System.Collections.Immutable;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Decompile.Browsing;
using Oxide.Patcher.Decompile.Browsing.Models;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.Decompile.Tests.Browsing;

public class AssemblyBrowserTests
{
    private const string _game = "Game.dll";

    private const string _code = """
        using System;
        using System.Collections.Generic;

        namespace Demo.A
        {
            public interface IGreet { void Hello(string who); }

            public class Greeter : IGreet, IDisposable
            {
                private int _count;
                public const string Prefix = "hi";
                public static readonly int Max = 3;
                public string Name { get; private set; }
                public int this[int index] => index + _count;
                public event Action Changed;
                public Greeter() { }
                static Greeter() { }
                public void Hello(string who) { Changed?.Invoke(); }
                public void Hello(string who, int times) { }
                public void Refs(ref int a, out string b, in long c, List<int> d, params int?[] rest) { b = null; }
                public T Pick<T>(T value, T[] many) => value;
                public IEnumerable<int> Iterate() { yield return 1; }
                public Func<int> Capture(int x) { Func<int, int> twice = y => y * 2; return () => twice(x) + _count; }
                protected virtual void Hurt(float amount, string reason) { }
                void IDisposable.Dispose() { }
                public override string ToString() => Name;
            }

            public class Outer
            {
                public class Inner { public void Deep() { } }
                private struct Secret { public int Value; }
            }

            public sealed class Box<T> : List<T>
            {
                public T Value;
                public T Get() => Value;
                public class Lid { public T Peek() => default; }
            }

            public enum Color : byte { Red, Green }
            public delegate TResult Convert<in T, out TResult>(T value);
            public static class Util { public static int Twice(this int x) => x * 2; }
            internal readonly struct Point : IEquatable<Point> { public bool Equals(Point other) => true; }
            public abstract class Base { public abstract void Run(); }
        }

        namespace Demo.B
        {
            public class HurtBox { public void OnHurt() { } }
        }

        public class Global { }
        """;

    private static readonly byte[] _image = TestGame.Compile(_code, "Game");

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static InMemoryAssemblyStore Store(byte[]? image = null)
    {
        var store = new InMemoryAssemblyStore();
        store.Write(_game, image ?? _image);

        return store;
    }

    private static AssemblyBrowser Browser() => new(Store());

    private static async Task<TypeSummary> Describe(AssemblyBrowser browser, string type) =>
        await browser.DescribeTypeAsync(_game, type, Token) ?? throw new InvalidOperationException(type + " was not found.");

    private static async Task<ImmutableArray<MemberSummary>> Members(AssemblyBrowser browser, string type, bool generated = false) =>
        await browser.MembersAsync(_game, type, generated, Token);

    [Fact]
    public void Lists_the_assemblies_of_the_root_once_under_their_hook_names()
    {
        var store = Store();
        store.Write("Other_Original.dll", _image);
        store.Write("Game_Original.dll", _image);
        store.Write("Tool.exe", _image);
        store.Write("readme.txt", new byte[] { 1 });
        store.Write("sub/Nested.dll", _image);
        using var browser = new AssemblyBrowser(store);

        Assert.Equal(["Game.dll", "Other.dll", "Tool.exe"], browser.Assemblies());
        Assert.Equal(0, store.OpenReadCount);
    }

    [Fact]
    public async Task Managed_assemblies_leave_out_native_and_unreadable_files()
    {
        var store = Store();
        store.Write("Native.dll", new byte[] { 1, 2, 3 });
        store.Write("Empty.dll", Array.Empty<byte>());
        store.Write("Tool.exe", _image);
        store.Write("Patched.dll", new byte[] { 4 });
        store.Write("Patched_Original.dll", _image);
        store.Write("Library.dll", WithoutMetadata(_image));
        using var browser = new AssemblyBrowser(store);

        Assert.Equal(["Game.dll", "Patched.dll", "Tool.exe"], await browser.ManagedAssembliesAsync(Token));
    }

    // A valid executable image that is no .NET assembly, as a native library is: the image without its entry for the .NET header.
    private static byte[] WithoutMetadata(byte[] image)
    {
        using var reader = new PEReader(ImmutableArray.Create(image));
        var headers = reader.PEHeaders;
        var directories = headers.PEHeaderStartOffset + (headers.PEHeader!.Magic == PEMagic.PE32Plus ? 112 : 96);
        var copy = image.ToArray();
        copy.AsSpan(directories + (14 * 8), 8).Clear();
        using var check = new PEReader(ImmutableArray.Create(copy));
        Assert.False(check.HasMetadata);

        return copy;
    }

    [Fact]
    public async Task A_cancelled_request_for_the_managed_assemblies_throws()
    {
        using var browser = Browser();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await browser.ManagedAssembliesAsync(new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task The_original_copy_is_browsed_when_it_exists()
    {
        var store = Store();
        store.Write("Game_Original.dll", TestGame.Compile("public class Pristine { }", "Game"));
        using var browser = new AssemblyBrowser(store);

        var types = await browser.TypesAsync(_game, "", false, Token);

        var type = Assert.Single(types);
        Assert.Equal((_game, "Pristine"), (type.AssemblyName, type.FullName));
    }

    [Fact]
    public async Task Lists_namespaces_sorted_with_the_empty_namespace_first_when_present()
    {
        using var browser = Browser();
        using var named = new AssemblyBrowser(Store(TestGame.Compile("namespace Z { class A { void M() { var x = new[] { 1, 2, 3, 4, 5, 6, 7 }; } } } namespace B { class C { } }", "Game")));

        Assert.Equal(["", "Demo.A", "Demo.B"], await browser.NamespacesAsync(_game, Token));
        Assert.Equal(["B", "Z"], await named.NamespacesAsync(_game, Token));
    }

    [Fact]
    public async Task Lists_only_top_level_types_of_a_namespace_and_the_nested_ones_as_members()
    {
        using var browser = Browser();

        var types = await browser.TypesAsync(_game, "Demo.A", false, Token);
        var nested = (await Members(browser, "Demo.A.Outer")).Where(m => m.Kind == MemberKind.NestedType).ToList();
        var global = await browser.TypesAsync(_game, "", false, Token);

        Assert.Equal(
            ["Base", "Box<T>", "Color", "Convert<T, TResult>", "Greeter", "IGreet", "Outer", "Point", "Util"],
            types.Select(t => t.Name));
        Assert.All(types, t => Assert.False(t.IsNested));
        Assert.Equal(["Inner", "Secret"], nested.Select(m => m.Name));
        Assert.Equal(["public class Inner", "private struct Secret"], nested.Select(m => m.Display));
        Assert.Equal("Global", Assert.Single(global).FullName);
    }

    [Fact]
    public async Task A_nested_type_that_carries_a_namespace_can_be_opened_from_its_member_line()
    {
        // Some post-processors (Unity's Burst) emit nested types with a namespace; Cecil writes their full name Outer/Ns.Name.
        byte[] image;
        using (var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(TestGame.Compile("public class Host { public class Job { public void Go() { } } }", "Game"))))
        {
            assembly.MainModule.GetType("Host").NestedTypes[0].Namespace = "Odd";
            using var output = new MemoryStream();
            assembly.Write(output);
            image = output.ToArray();
        }

        using var browser = new AssemblyBrowser(Store(image));

        var nested = Assert.Single(await Members(browser, "Host"), m => m.Kind == MemberKind.NestedType);
        var type = await Describe(browser, "Host/" + nested.Name);
        var hit = Assert.Single(await browser.SearchAsync("Host.Job", 10, Token));

        Assert.Equal(("Host/Odd.Job", "Job"), (type.FullName, type.Name));
        Assert.Contains(await Members(browser, type.FullName), m => m.Name == "Go");
        Assert.Equal(type.FullName, hit.TypeFullName);
    }

    [Theory]
    [InlineData("Demo.A.Outer/Inner", "Inner", TypeKind.Class, "public class Inner")]
    [InlineData("Demo.A.Outer/Secret", "Secret", TypeKind.Struct, "private struct Secret")]
    [InlineData("Demo.A.Box`1", "Box<T>", TypeKind.Class, "public sealed class Box<T> : List<T>")]
    [InlineData("Demo.A.Box`1/Lid", "Lid", TypeKind.Class, "public class Lid")]
    [InlineData("Demo.A.IGreet", "IGreet", TypeKind.Interface, "public interface IGreet")]
    [InlineData("Demo.A.Color", "Color", TypeKind.Enum, "public enum Color : byte")]
    [InlineData("Demo.A.Convert`2", "Convert<T, TResult>", TypeKind.Delegate, "public delegate TResult Convert<in T, out TResult>(T value)")]
    [InlineData("Demo.A.Util", "Util", TypeKind.Static, "public static class Util")]
    [InlineData("Demo.A.Point", "Point", TypeKind.Struct, "internal readonly struct Point : IEquatable<Point>")]
    [InlineData("Demo.A.Base", "Base", TypeKind.Class, "public abstract class Base")]
    [InlineData("Demo.A.Greeter", "Greeter", TypeKind.Class, "public class Greeter : IGreet, IDisposable")]
    public async Task Type_kind_declaration_and_full_name_are_right_for_each_shape(string fullName, string name, TypeKind kind, string declaration)
    {
        using var browser = Browser();

        var type = await Describe(browser, fullName);

        Assert.Equal(new TypeSummary(_game, fullName, name, "Demo.A", kind, declaration, false, fullName.Contains('/')), type);
    }

    [Fact]
    public async Task An_unknown_type_assembly_or_file_that_is_no_assembly_gives_an_empty_answer()
    {
        var store = Store();
        store.Write("Native.dll", new byte[] { 1, 2, 3 });
        using var browser = new AssemblyBrowser(store);

        foreach (var assembly in new[] { "Native.dll", "Missing.dll", "../x.dll" })
        {
            Assert.Empty(await browser.NamespacesAsync(assembly, Token));
            Assert.Empty(await browser.TypesAsync(assembly, "", true, Token));
            Assert.Empty(await browser.MembersAsync(assembly, "Global", true, Token));
            Assert.Null(await browser.DescribeTypeAsync(assembly, "Global", Token));
        }

        Assert.Empty(await browser.MembersAsync(_game, "Demo.A.Nothing", true, Token));
        Assert.Null(await browser.DescribeTypeAsync(_game, "Demo.A.Nothing", Token));
        Assert.Empty(await browser.TypesAsync(_game, "Nothing", true, Token));
        Assert.NotEmpty(await browser.SearchAsync("Greeter", 10, Token));
    }

    [Fact]
    public async Task Damaged_metadata_that_only_shows_when_it_is_read_gives_an_empty_answer()
    {
        // Every signature lives in the blob heap; Cecil reads them only when a member is asked for.
        var image = (byte[])_image.Clone();
        using (var pe = new PEReader(new MemoryStream(_image)))
        {
            var metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
            image.AsSpan(pe.PEHeaders.MetadataStartOffset + metadata.GetHeapMetadataOffset(HeapIndex.Blob), metadata.GetHeapSize(HeapIndex.Blob)).Fill(0xFF);
        }

        using var browser = new AssemblyBrowser(Store(image));

        Assert.Empty(await Members(browser, "Demo.A.Greeter"));
        Assert.DoesNotContain(await browser.SearchAsync("Hello", 10, Token), r => r.Kind == MemberKind.Method);
    }

    private const string _partlyDamaged = """
        using System;
        public class Healthy { public void Ping() { } }
        public class Broken : IComparable<sbyte>
        {
            public int CompareTo(sbyte other) => 0;
            public void Work() { }
            public class Within { }
        }
        public class Host
        {
            public class BadNested : IComparable<ushort> { public int CompareTo(ushort other) => 0; }
            public class GoodNested { }
            public void Stay() { }
        }
        public enum Mixed { First, Spoiled, Last }
        public class Scrambled
        {
            public int Kept;
            public class Inside { }
            public void Scramble(long[][,] odd) { }
            public void Other() { }
        }
        """;

    [Fact]
    public async Task A_damaged_type_is_left_out_on_its_own()
    {
        var image = TestGame.Compile(_partlyDamaged, "Game");
        MetadataDamage.InterfaceSignatures(image, "Broken");
        MetadataDamage.InterfaceSignatures(image, "BadNested");
        using var browser = new AssemblyBrowser(Store(image));

        var types = await browser.TypesAsync(_game, "", false, Token);
        var host = await Members(browser, "Host");
        var broken = await Members(browser, "Broken");

        Assert.Equal(["Healthy", "Host", "Mixed", "Scrambled"], types.Select(t => t.Name));
        Assert.Null(await browser.DescribeTypeAsync(_game, "Broken", Token));
        Assert.Equal([".ctor", "Stay", "GoodNested"], host.Select(m => m.Name));
        Assert.Equal([".ctor", "CompareTo", "Work", "Within"], broken.Select(m => m.Name));
        foreach (var name in new[] { "Ping", "Stay", "Work", "Within", "GoodNested" })
        {
            Assert.Single(await browser.SearchAsync(name, 10, Token));
        }

        Assert.Empty(await browser.SearchAsync("Broken", 10, Token));
        Assert.Empty(await browser.SearchAsync("BadNested", 10, Token));
    }

    [Fact]
    public async Task A_damaged_member_is_left_out_on_its_own()
    {
        var image = TestGame.Compile(_partlyDamaged, "Game");
        MetadataDamage.Constant(image, "Spoiled");
        using var browser = new AssemblyBrowser(Store(image));

        var members = await Members(browser, "Mixed");

        Assert.Equal(["First = 0", "Last = 2"], members.Select(m => m.Display));
        Assert.Single(await browser.SearchAsync("Mixed::Last", 10, Token));
        Assert.Empty(await browser.SearchAsync("Spoiled", 10, Token));
    }

    [Fact]
    public async Task A_damaged_method_signature_keeps_what_Cecil_can_still_read()
    {
        // Cecil reads all methods of a type at once, so they go together; the fields and nested types do not.
        var image = TestGame.Compile(_partlyDamaged, "Game");
        MetadataDamage.MethodSignature(image, "Scramble");
        using var browser = new AssemblyBrowser(Store(image));

        var members = await Members(browser, "Scrambled");

        Assert.Equal(["Kept", "Inside"], members.Select(m => m.Name));
        foreach (var name in new[] { "Scrambled::Kept", "Inside", "Ping" })
        {
            Assert.Single(await browser.SearchAsync(name, 10, Token));
        }
    }

    [Fact]
    public async Task A_forwarded_type_is_found_in_the_assembly_that_defines_it()
    {
        var real = TestGame.Compile("namespace N { public class Moved { public void Go() { } } }", "Real");
        var facade = TestGame.Compile("[assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(N.Moved))]", "Facade", real);
        var store = Store();
        store.Write("Real.dll", real);
        store.Write("Facade.dll", facade);
        using var browser = new AssemblyBrowser(store);

        var type = await browser.DescribeTypeAsync("Facade.dll", "N.Moved", Token);
        var members = await browser.MembersAsync("Facade.dll", "N.Moved", false, Token);

        Assert.Equal("Real.dll", type!.AssemblyName);
        Assert.Contains(members, m => m.Name == "Go");
    }

    [Fact]
    public async Task Compiler_generated_types_and_members_are_hidden_unless_requested()
    {
        using var browser = Browser();

        var hidden = await Members(browser, "Demo.A.Greeter");
        var all = await Members(browser, "Demo.A.Greeter", generated: true);
        var generatedTypes = all.Where(m => m.Kind == MemberKind.NestedType).Select(m => m.Name).ToList();
        var color = await Members(browser, "Demo.A.Color");

        Assert.DoesNotContain(hidden, m => m.IsCompilerGenerated);
        Assert.DoesNotContain(hidden, m => m.Name.Contains('<'));
        Assert.DoesNotContain(hidden, m => m.Kind == MemberKind.Field && m.Name == "Changed");
        Assert.Contains("<>c", generatedTypes);
        Assert.Contains(generatedTypes, n => n.StartsWith("<Iterate>d__", StringComparison.Ordinal));
        Assert.Contains(generatedTypes, n => n.StartsWith("<>c__DisplayClass", StringComparison.Ordinal));
        Assert.Contains(all, m => m.Kind == MemberKind.Field && m.Name == "<Name>k__BackingField" && m.IsCompilerGenerated);
        Assert.Contains(all, m => m.Kind == MemberKind.Field && m.Name == "Changed" && m.IsCompilerGenerated);
        Assert.Equal(["Green", "Red"], color.Select(m => m.Name));

        // An auto-property's accessors are methods a hook can target.
        Assert.Contains(hidden, m => m.Name == "get_Name");
        Assert.Contains(hidden, m => m.Name == "add_Changed");

        var types = await browser.TypesAsync(_game, "", true, Token);
        Assert.Contains(types, t => t.FullName == "<Module>" && t.IsCompilerGenerated);
        var display = await Describe(browser, "Demo.A.Greeter/<>c");
        Assert.True(display.IsCompilerGenerated);
    }

    [Fact]
    public async Task Members_cover_methods_fields_properties_events_and_nested_types_as_csharp_lines()
    {
        using var browser = Browser();

        var members = await Members(browser, "Demo.A.Greeter");
        var lines = members.Select(m => m.Display).ToList();

        Assert.Contains("private int _count", lines);
        Assert.Contains("public const string Prefix", lines);
        Assert.Contains("public static readonly int Max", lines);
        Assert.Contains("public string Name { get; private set; }", lines);
        Assert.Contains("public int this[int index] { get; }", lines);
        Assert.Contains("public event Action Changed", lines);
        Assert.Contains("public Greeter()", lines);
        Assert.Contains("static Greeter()", lines);
        Assert.Contains("public void Hello(string who)", lines);
        Assert.Contains("public void Refs(ref int a, out string b, in long c, List<int> d, params int?[] rest)", lines);
        Assert.Contains("public T Pick<T>(T value, T[] many)", lines);
        Assert.Contains("protected virtual void Hurt(float amount, string reason)", lines);
        Assert.Contains("public override string ToString()", lines);
        Assert.Contains("void IDisposable.Dispose()", lines);
        Assert.Contains("public static int Twice(this int x)", (await Members(browser, "Demo.A.Util")).Select(m => m.Display));
        Assert.Contains("public abstract void Run()", (await Members(browser, "Demo.A.Base")).Select(m => m.Display));
        Assert.Contains("void Hello(string who)", (await Members(browser, "Demo.A.IGreet")).Select(m => m.Display));
        Assert.Equal(["Green = 1", "Red = 0"], (await Members(browser, "Demo.A.Color")).Select(m => m.Display));
        Assert.Contains("public T Peek()", (await Members(browser, "Demo.A.Box`1/Lid")).Select(m => m.Display));
        Assert.Equal(members.OrderBy(m => m.Kind).Select(m => m.Kind), members.Select(m => m.Kind));
        Assert.All(members, m => Assert.Equal(m.Kind == MemberKind.Method, m.Signature is not null));
    }

    [Fact]
    public async Task Member_signatures_equal_the_ones_a_hook_stores()
    {
        using var browser = Browser();
        var members = await Members(browser, "Demo.A.Greeter");

        // Written the way the .opj importer builds them: exposure, return type, name, parameter types as Cecil full names.
        MethodSignature[] stored =
        [
            new(MethodExposure.Public, "System.Void", "Hello", ["System.String"]),
            new(MethodExposure.Public, "System.Void", "Hello", ["System.String", "System.Int32"]),
            new(MethodExposure.Public, "System.Void", "Refs", ["System.Int32&", "System.String&", "System.Int64&", "System.Collections.Generic.List`1<System.Int32>", "System.Nullable`1<System.Int32>[]"]),
            new(MethodExposure.Public, "T", "Pick", ["T", "T[]"]),
            new(MethodExposure.Protected, "System.Void", "Hurt", ["System.Single", "System.String"]),
            new(MethodExposure.Public, "System.Void", ".ctor", []),
            new(MethodExposure.Private, "System.Void", "System.IDisposable.Dispose", []),
        ];

        using var assembly = AssemblyDefinition.ReadAssembly(new MemoryStream(_image));
        var index = new AssemblyIndex(assembly);
        foreach (var signature in stored)
        {
            var member = Assert.Single(members, m => signature.Equals(m.Signature));
            Assert.Equal(signature.Name, member.Name);
            Assert.NotNull(index.FindMethod("Demo.A.Greeter", member.Signature!));
        }
    }

    [Fact]
    public async Task Search_finds_types_and_members_with_the_data_a_hook_needs()
    {
        using var browser = Browser();

        var results = await browser.SearchAsync("hurt", 50, Token);
        var type = Assert.Single(await browser.SearchAsync("Box", 1, Token));

        Assert.Equal(
            ["public class HurtBox", "protected virtual void Hurt(float amount, string reason)", "public void OnHurt()"],
            results.OrderByDescending(r => r.Display.Contains("class")).Select(r => r.Display));
        var hurt = results[0];
        Assert.Equal((MemberKind.Method, _game, "Demo.A.Greeter"), (hurt.Kind, hurt.AssemblyName, hurt.TypeFullName));
        Assert.Equal(new MethodSignature(MethodExposure.Protected, "System.Void", "Hurt", ["System.Single", "System.String"]), hurt.Signature);
        Assert.Equal((MemberKind.NestedType, "Demo.A.Box`1"), (type.Kind, type.TypeFullName));
        Assert.Null(type.Signature);
    }

    [Fact]
    public async Task Search_Type_colon_colon_Member_form()
    {
        using var browser = Browser();

        var colons = await browser.SearchAsync("Greeter::Hello", 10, Token);
        var dot = await browser.SearchAsync("greeter.hello", 10, Token);

        Assert.Equal(["public void Hello(string who)", "public void Hello(string who, int times)"], colons.Select(r => r.Display));
        Assert.Equal(colons, dot);
        Assert.Equal("Demo.A.Outer/Inner", Assert.Single(await browser.SearchAsync("Outer.Inner.Deep", 10, Token)).TypeFullName);
    }

    [Fact]
    public async Task Search_leaves_out_what_the_compiler_made_and_finds_explicit_implementations_by_their_short_name()
    {
        using var browser = Browser();

        Assert.Empty(await browser.SearchAsync("DisplayClass", 10, Token));
        Assert.Empty(await browser.SearchAsync("BackingField", 10, Token));
        Assert.Empty(await browser.SearchAsync("MoveNext", 10, Token));
        Assert.Equal("void IDisposable.Dispose()", Assert.Single(await browser.SearchAsync("Greeter::Dispose", 10, Token)).Display);
    }

    [Fact]
    public async Task Search_is_case_insensitive_and_respects_the_limit()
    {
        using var browser = Browser();

        var upper = await browser.SearchAsync("HELLO", 10, Token);
        var limited = await browser.SearchAsync("hello", 2, Token);

        Assert.Equal(3, upper.Length);
        Assert.Equal(upper.Take(2), limited);
        Assert.Empty(await browser.SearchAsync("", 10, Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => browser.SearchAsync("x", -1, Token).AsTask());
    }

    [Fact]
    public async Task Search_builds_the_index_once_and_a_cancelled_search_throws_OperationCanceledException()
    {
        var files = Store();
        files.Write("Second.dll", TestGame.Compile("public class Zebra { }", "Second"));
        using var store = new BlockingSource(files);
        using var browser = new AssemblyBrowser(store);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => browser.SearchAsync("Zebra", 10, new CancellationToken(canceled: true)).AsTask());

        store.HoldNextRead();
        var cancelled = browser.SearchAsync("Zebra", 10, cancel.Token).AsTask();
        var waiting = browser.SearchAsync("Zebra", 10, Token).AsTask();
        Assert.True(store.Reading.Wait(TimeSpan.FromSeconds(30), Token));
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(TimeSpan.FromSeconds(30), Token));
        store.Release();

        Assert.Single(await waiting);
        Assert.Single(await browser.SearchAsync("Zebra", 10, Token));
        Assert.Equal(2, files.OpenReadCount);
    }

    [Fact]
    public async Task Invalidate_rebuilds_from_the_source()
    {
        var store = Store(TestGame.Compile("public class Before { }", "Game"));
        using var browser = new AssemblyBrowser(store);
        Assert.Equal("Before", Assert.Single(await browser.TypesAsync(_game, "", false, Token)).Name);
        Assert.Single(await browser.SearchAsync("Before", 10, Token));
        Assert.Equal([_game], browser.Assemblies());

        store.Write(_game, TestGame.Compile("public class After { }", "Game"));
        store.Write("Added.dll", TestGame.Compile("public class Extra { }", "Added"));
        Assert.Single(await browser.SearchAsync("Before", 10, Token));
        browser.Invalidate();

        Assert.Equal(["Added.dll", _game], browser.Assemblies());
        Assert.Equal("After", Assert.Single(await browser.TypesAsync(_game, "", false, Token)).Name);
        Assert.Empty(await browser.SearchAsync("Before", 10, Token));
        Assert.Single(await browser.SearchAsync("After", 10, Token));
        Assert.Single(await browser.SearchAsync("Extra", 10, Token));
    }

    [Theory]
    [InlineData(nameof(IAssemblyBrowser.NamespacesAsync))]
    [InlineData(nameof(IAssemblyBrowser.TypesAsync))]
    [InlineData(nameof(IAssemblyBrowser.MembersAsync))]
    [InlineData(nameof(IAssemblyBrowser.DescribeTypeAsync))]
    public async Task A_cancelled_browse_request_throws_while_it_reads_and_while_it_waits(string operation)
    {
        using var store = new BlockingSource(Store());
        using var browser = new AssemblyBrowser(store);
        using var reading = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var queued = CancellationTokenSource.CreateLinkedTokenSource(Token);

        Task Request(CancellationToken ct) => operation switch
        {
            nameof(IAssemblyBrowser.NamespacesAsync) => browser.NamespacesAsync(_game, ct).AsTask(),
            nameof(IAssemblyBrowser.TypesAsync) => browser.TypesAsync(_game, "Demo.A", false, ct).AsTask(),
            nameof(IAssemblyBrowser.MembersAsync) => browser.MembersAsync(_game, "Demo.A.Greeter", false, ct).AsTask(),
            _ => browser.DescribeTypeAsync(_game, "Demo.A.Greeter", ct).AsTask()
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Request(new CancellationToken(canceled: true)));

        store.HoldNextRead();
        var first = Request(reading.Token);
        Assert.True(store.Reading.Wait(TimeSpan.FromSeconds(30), Token));
        var second = Request(queued.Token);

        await queued.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(TimeSpan.FromSeconds(30), Token));
        await reading.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.WaitAsync(TimeSpan.FromSeconds(30), Token));

        store.Release();
        await Request(Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
    }

    [Fact]
    public async Task A_request_running_during_Invalidate_finishes_with_what_it_read_and_the_next_one_reads_again()
    {
        var files = Store(TestGame.Compile("public class Before { }", "Game"));
        using var store = new BlockingSource(files);
        using var browser = new AssemblyBrowser(store);
        async Task<string> TypeName() => Assert.Single(await browser.TypesAsync(_game, "", false, Token)).Name;

        store.HoldNextRead();
        var old = TypeName();
        Assert.True(store.Reading.Wait(TimeSpan.FromSeconds(30), Token));
        files.Write(_game, TestGame.Compile("public class After { }", "Game"));
        browser.Invalidate();

        Assert.Equal("After", await TypeName().WaitAsync(TimeSpan.FromSeconds(30), Token));
        Assert.False(old.IsCompleted);
        store.Release();

        Assert.Equal("Before", await old.WaitAsync(TimeSpan.FromSeconds(30), Token));
        Assert.Equal("After", await TypeName());
    }

    [Fact]
    public async Task An_index_being_built_during_Invalidate_is_not_used_for_the_new_files()
    {
        var files = Store(TestGame.Compile("public class Before { }", "Game"));
        using var store = new BlockingSource(files);
        using var browser = new AssemblyBrowser(store);
        async Task<string[]> Search() => [.. (await browser.SearchAsync("e", 10, Token)).Select(r => r.TypeFullName)];

        store.HoldNextRead();
        var old = Search();
        Assert.True(store.Reading.Wait(TimeSpan.FromSeconds(30), Token));
        files.Write(_game, TestGame.Compile("public class After { }", "Game"));
        browser.Invalidate();

        Assert.Equal(["After"], await Search().WaitAsync(TimeSpan.FromSeconds(30), Token));
        Assert.False(old.IsCompleted);
        store.Release();

        Assert.Equal(["Before"], await old.WaitAsync(TimeSpan.FromSeconds(30), Token));
        Assert.Equal(["After"], await Search());
    }

    [Fact]
    public async Task Concurrent_calls_are_safe()
    {
        using var browser = Browser();
        var expectedTypes = await Browser().TypesAsync(_game, "Demo.A", true, Token);
        var expectedHits = await Browser().SearchAsync("e", 100, Token);
        var expectedMembers = await Browser().MembersAsync(_game, "Demo.A.Greeter", true, Token);

        await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(
            async () =>
            {
                Assert.Equal(expectedTypes, await browser.TypesAsync(_game, "Demo.A", true, Token));
                Assert.Equal(expectedHits, await browser.SearchAsync("e", 100, Token));
                Assert.Equal(expectedMembers.Select(m => m.Display), (await browser.MembersAsync(_game, "Demo.A.Greeter", true, Token)).Select(m => m.Display));
                if (i % 4 == 0)
                {
                    browser.Invalidate();
                }
            },
            Token)));
    }

    [Fact]
    public async Task A_disposed_browser_takes_no_new_request()
    {
        var browser = Browser();
        browser.Dispose();

        Assert.Throws<ObjectDisposedException>(() => browser.Assemblies());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => browser.TypesAsync(_game, "", false, Token).AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => browser.SearchAsync("x", 1, Token).AsTask());
        browser.Invalidate();
        browser.Dispose();
    }

    /// <summary>
    /// A source that can hold back one read. The held read has the content of the moment it was asked for.
    /// </summary>
    private sealed class BlockingSource(IAssemblySource inner) : IAssemblySource, IDisposable
    {
        private readonly ManualResetEventSlim _open = new(true);
        private int _holdNext;

        public ManualResetEventSlim Reading { get; } = new(false);

        public void HoldNextRead()
        {
            _open.Reset();
            Volatile.Write(ref _holdNext, 1);
        }

        public void Release() => _open.Set();

        public void Dispose()
        {
            _open.Dispose();
            Reading.Dispose();
        }

        public bool Exists(string relativePath) => inner.Exists(relativePath);

        public Stream OpenRead(string relativePath)
        {
            var stream = inner.OpenRead(relativePath);
            if (Interlocked.Exchange(ref _holdNext, 0) == 1)
            {
                Reading.Set();
                Assert.True(_open.Wait(TimeSpan.FromSeconds(60)));
            }

            return stream;
        }

        public IEnumerable<string> EnumerateFiles(string searchPattern) => inner.EnumerateFiles(searchPattern);
    }
}
