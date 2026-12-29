using System.Collections.Immutable;
using Oxide.Patcher.App.Fakes;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.App.ViewModels.Code;
using Oxide.Patcher.Decompile.Browsing.Models;
using Oxide.Patcher.Models;
using Xunit;

namespace Oxide.Patcher.App.Editor;

/// <summary>
/// The content of a type tab.
/// </summary>
public sealed class TypeInfoViewModelTests
{
    private const string _game = BrowserRig.Game;

    private static readonly MethodSignature _getName = new(MethodExposure.Public, "System.String", "get_Name", []);

    private static readonly MethodSignature _addDied = new(MethodExposure.Public, "System.Void", "add_Died", ["System.Action"]);

    private static readonly MethodSignature _explicitSetter = new(MethodExposure.Private, "System.Void", "Game.INamed.set_Id", ["System.Int32"]);

    private static async Task<(BrowserRig Rig, TypeInfoViewModel Info)> CreateAsync(string type = BrowserRig.Player)
    {
        var rig = await BrowserRig.CreateAsync();
        rig.Browser.Members[(_game, BrowserRig.Player)].AddRange(
        [
            FakeAssemblyBrowser.Method(_getName),
            FakeAssemblyBrowser.Method(_addDied),
            FakeAssemblyBrowser.Method(_explicitSetter),
            FakeAssemblyBrowser.Member(MemberKind.Field, "Health"),
            FakeAssemblyBrowser.Member(MemberKind.Property, "Name"),
            FakeAssemblyBrowser.Member(MemberKind.Property, "Game.INamed.Id"),
            FakeAssemblyBrowser.Member(MemberKind.Property, "Nothing"),
            FakeAssemblyBrowser.Member(MemberKind.Event, "Died"),
            FakeAssemblyBrowser.Member(MemberKind.NestedType, "Slot"),
        ]);
        var info = new TypeInfoViewModel(_game, type, rig.Session, rig.Code, rig.OpenedMethods.Add, (assembly, name) => rig.OpenedTypes.Add((assembly, name)));

        return (rig, info);
    }

    private static TypeMemberViewModel Member(TypeInfoViewModel info, MemberKind kind, string name) =>
        info.Members.Single(group => group.Kind == kind).Members.Single(member => member.Name == name);

    [Fact]
    public Task It_shows_the_declaration_and_the_members_grouped_by_kind() => UiThread.RunAsync(async () =>
    {
        var (rig, info) = await CreateAsync();
        using var _ = rig;
        using var __ = info;
        Assert.Equal((_game, BrowserRig.Player), (info.Assembly, info.FullName));
        Assert.Empty(rig.Browser.Calls);
        var ui = Environment.CurrentManagedThreadId;

        await info.LoadCommand.ExecuteAsync(null);

        Assert.Equal("public class Player", info.Declaration);
        Assert.Null(info.Message);
        Assert.False(info.IsLoading);
        Assert.Equal(["Methods", "Fields", "Properties", "Events", "Nested types"], info.Members.Select(group => group.Title));
        Assert.Equal(["Heal", "Update", "get_Name", "add_Died", "Game.INamed.set_Id"], info.Members[0].Members.Select(member => member.Name));
        Assert.All(rig.Browser.Calls, call => Assert.NotEqual(ui, call.Thread));
    });

    [Fact]
    public Task Members_open_their_method_or_nested_type() => UiThread.RunAsync(async () =>
    {
        var (rig, info) = await CreateAsync();
        using var _ = rig;
        using var __ = info;
        await info.LoadCommand.ExecuteAsync(null);

        info.OpenCommand.Execute(Member(info, MemberKind.Method, "Heal"));
        info.OpenCommand.Execute(Member(info, MemberKind.Property, "Name"));
        info.OpenCommand.Execute(Member(info, MemberKind.Property, "Game.INamed.Id"));
        info.OpenCommand.Execute(Member(info, MemberKind.Event, "Died"));
        info.OpenCommand.Execute(Member(info, MemberKind.NestedType, "Slot"));

        Assert.Equal(
            [BrowserRig.Heal, _getName, _explicitSetter, _addDied],
            rig.OpenedMethods.Select(key => key.Signature));
        Assert.All(rig.OpenedMethods, key => Assert.Equal((_game, BrowserRig.Player), (key.AssemblyName, key.TypeName)));
        Assert.Equal([(_game, BrowserRig.Player + "/Slot")], rig.OpenedTypes);

        // A field, and a property whose accessors are not listed, open nothing.
        Assert.False(info.OpenCommand.CanExecute(Member(info, MemberKind.Field, "Health")));
        Assert.False(info.OpenCommand.CanExecute(Member(info, MemberKind.Property, "Nothing")));
        Assert.False(info.OpenCommand.CanExecute(null));
    });

    [Fact]
    public Task A_type_that_is_not_there_is_said() => UiThread.RunAsync(async () =>
    {
        var (rig, info) = await CreateAsync("Game.Missing");
        using var _ = rig;
        using var __ = info;

        await info.LoadCommand.ExecuteAsync(null);

        Assert.Contains("Game.Missing", info.Message, StringComparison.Ordinal);
        Assert.Empty(info.Members);
        Assert.Equal(string.Empty, info.Declaration);
    });

    private static TypeSummary Declared(string declaration) =>
        FakeAssemblyBrowser.Summary(_game, BrowserRig.Player, "Player", "Game") with { Declaration = declaration };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task A_read_that_the_changed_files_supersede_is_cancelled_and_not_shown(bool membersPending) => UiThread.RunAsync(async () =>
    {
        var (rig, info) = await CreateAsync();
        using var _ = rig;
        using var __ = info;
        var description = new TaskCompletionSource<TypeSummary?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var members = new TaskCompletionSource<ImmutableArray<MemberSummary>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var token = CancellationToken.None;
        var request = membersPending ? $"members {_game} {BrowserRig.Player}" : $"describe {_game} {BrowserRig.Player}";
        if (membersPending)
        {
            rig.Browser.OnMembers = (_, ct) =>
            {
                token = ct;

                return new ValueTask<ImmutableArray<MemberSummary>>(members.Task);
            };
        }
        else
        {
            rig.Browser.OnDescribe = (_, ct) =>
            {
                token = ct;

                return new ValueTask<TypeSummary?>(description.Task);
            };
        }

        var first = info.LoadCommand.ExecuteAsync(null);
        await BrowserRig.WaitAsync(() => rig.Browser.CountOf(request) == 1);
        Assert.True(info.IsLoading);
        rig.Browser.OnDescribe = null;
        rig.Browser.OnMembers = null;

        rig.Code.Invalidate(rig.GameFolder);
        await BrowserRig.WaitAsync(() => !info.IsLoading);
        description.SetResult(Declared("public class Old"));
        members.SetResult([FakeAssemblyBrowser.Member(MemberKind.Field, "Old")]);
        await first;

        Assert.True(token.IsCancellationRequested);
        Assert.Equal("public class Player", info.Declaration);
        Assert.Equal(5, info.Members.Length);
    });

    [Fact]
    public Task Dispose_cancels_the_read_in_flight() => UiThread.RunAsync(async () =>
    {
        var (rig, info) = await CreateAsync();
        using var _ = rig;
        var description = new TaskCompletionSource<TypeSummary?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var token = CancellationToken.None;
        rig.Browser.OnDescribe = (_, ct) =>
        {
            token = ct;

            return new ValueTask<TypeSummary?>(description.Task);
        };
        var loading = info.LoadCommand.ExecuteAsync(null);
        await BrowserRig.WaitAsync(() => rig.Browser.CountOf($"describe {_game} {BrowserRig.Player}") == 1);

        info.Dispose();

        // Asked before the load is awaited: a read that was not cancelled never ends.
        Assert.True(token.IsCancellationRequested);
        await loading;
        description.SetResult(Declared("public class Late"));

        Assert.Equal(string.Empty, info.Declaration);
        Assert.Null(info.Message);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task A_read_that_fails_is_said_and_takes_the_old_content_away(bool membersFail) => UiThread.RunAsync(async () =>
    {
        var (rig, info) = await CreateAsync();
        using var _ = rig;
        using var __ = info;
        await info.LoadCommand.ExecuteAsync(null);
        if (membersFail)
        {
            rig.Browser.OnMembers = (_, _) => throw new IOException("the share\r\nis gone");
        }
        else
        {
            rig.Browser.OnDescribe = (_, _) => throw new IOException("the share\r\nis gone");
        }

        await info.LoadCommand.ExecuteAsync(null);

        Assert.Contains("the share is gone", info.Message, StringComparison.Ordinal);
        Assert.Equal(string.Empty, info.Declaration);
        Assert.Empty(info.Members);
        Assert.False(info.IsLoading);
    });

    [Fact]
    public Task A_compiler_generated_type_shows_the_members_the_compiler_made() => UiThread.RunAsync(async () =>
    {
        var (rig, info) = await CreateAsync("Game.<>c");
        using var _ = rig;
        using var __ = info;
        rig.Browser.Types[(_game, "Game")].Add(FakeAssemblyBrowser.Summary(_game, "Game.<>c", "<>c", "Game", generated: true));
        rig.Browser.Members[(_game, "Game.<>c")] = [FakeAssemblyBrowser.Method(_getName, generated: true)];

        await info.LoadCommand.ExecuteAsync(null);

        Assert.Equal("get_Name", Assert.Single(Assert.Single(info.Members).Members).Name);
    });

    [Fact]
    public Task It_reads_again_when_the_game_files_or_the_folder_change_until_it_is_disposed() => UiThread.RunAsync(async () =>
    {
        var (rig, info) = await CreateAsync();
        using var _ = rig;
        await info.LoadCommand.ExecuteAsync(null);
        Assert.Equal(1, rig.Code.ListenerCount);

        rig.Code.Invalidate(rig.GameFolder);
        await BrowserRig.WaitAsync(() => !info.IsLoading);
        Assert.Equal(2, rig.Browser.CountOf($"describe {_game} {BrowserRig.Player}"));

        rig.Session.Apply("folder", project => project with { TargetDirectory = string.Empty });
        await BrowserRig.WaitAsync(() => !info.IsLoading);
        Assert.Contains("no game folder", info.Message, StringComparison.Ordinal);
        Assert.Empty(info.Members);

        info.Dispose();
        info.Dispose();
        rig.Session.Undo();
        Assert.Equal(0, rig.Code.ListenerCount);
        Assert.Equal(2, rig.Browser.CountOf($"describe {_game} {BrowserRig.Player}"));
    });
}
