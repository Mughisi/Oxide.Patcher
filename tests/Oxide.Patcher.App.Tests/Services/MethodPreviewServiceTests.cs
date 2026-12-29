using System.Globalization;
using Oxide.Patcher.App.Editing;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Xunit;

namespace Oxide.Patcher.App.Services;

public sealed class MethodPreviewServiceTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly GameCodeService _code = new();
    private readonly MethodPreviewService _service;

    public MethodPreviewServiceTests() => _service = new MethodPreviewService(_code);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static MethodKey Heal => new(CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal);

    public void Dispose()
    {
        _service.Dispose();
        _code.Dispose();
        _temp.Dispose();
    }

    private static SimpleHook Hook(string name, int order = 0, int index = 0) =>
        CorpusGame.Simple(name, CorpusGame.Heal, index) with { Order = order, IndexBase = IndexBase.Original };

    private async Task<(ProjectSession Session, string Folder)> OpenAsync(params HookDefinition[] hooks)
    {
        var folder = _temp.Combine("game");
        CorpusGame.Write(folder);
        var project = new Project("Preview", folder, null, [new Layer("base", LayerRole.Base, false, "build-1", [new Manifest(CorpusGame.AssemblyFile, [.. hooks], [], [])])]);
        var session = await EditorCorpus.OpenAsync(_temp, project, "project", Token);

        return (session, folder);
    }

    private static void Edit(ProjectSession session, HookId id, Func<SimpleHook, SimpleHook> edit) =>
        session.Apply("edit", project => HookEdits.UpdateSimple(project, id, edit));

    private async Task<PreviewedMethod> PreviewAsync(ProjectSession session, string folder, HookId? before)
    {
        var previewed = await _service.PreviewAsync(session, folder, Heal, before, Token);
        Assert.Null(previewed.Problem);
        Assert.NotNull(previewed.Preview);
        Assert.NotNull(previewed.Code);

        return previewed;
    }

    [Fact]
    public async Task The_code_is_that_of_the_patched_image()
    {
        var earlier = Hook("OnEarlier");
        var own = Hook("OnOwn", order: 1);
        var (session, folder) = await OpenAsync(earlier, own);

        var previewed = await PreviewAsync(session, folder, own.Id);

        Assert.Contains("CallHook(\"OnEarlier\"", previewed.Code!.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("OnOwn", previewed.Code.Text, StringComparison.Ordinal);
        var rows = previewed.Preview!.Rows;
        Assert.Equal(rows.Length, previewed.Code.InstructionCount);
        Assert.Contains(rows, row => row.Hook == earlier.Id);

        // The offsets of the rows are those of the image, so a row is found in the code by either.
        Assert.All(rows, row => Assert.Equal(row.Instruction.Index, previewed.Code.InstructionIndexOf(row.Instruction.Offset)));
        Assert.Equal(rows.Length, previewed.ShortOperands.Length);
        Assert.Contains(previewed.ShortOperands, operand => operand?.StartsWith("CallHook(", StringComparison.Ordinal) == true);
        Assert.Contains(previewed.Symbols, symbol => symbol.Token == "a0");
        Assert.Equal(HookOutcome.Applied, Assert.Single(previewed.Preview.Earlier).Outcome);
        Assert.Null(previewed.Preview.Image);
    }

    [Fact]
    public async Task Without_a_hook_to_stop_at_every_hook_is_in_the_code()
    {
        var (session, folder) = await OpenAsync(Hook("OnEarlier"), Hook("OnLast", order: 1));

        var previewed = await PreviewAsync(session, folder, before: null);

        Assert.Contains("OnEarlier", previewed.Code!.Text, StringComparison.Ordinal);
        Assert.Contains("OnLast", previewed.Code.Text, StringComparison.Ordinal);
        Assert.Null(previewed.Preview!.Own);
    }

    [Fact]
    public async Task Moving_the_hook_does_not_decompile_again()
    {
        var own = Hook("OnOwn", order: 1);
        var (session, folder) = await OpenAsync(Hook("OnEarlier"), own);
        var first = await PreviewAsync(session, folder, own.Id);

        Edit(session, own.Id, hook => hook with { InjectionIndex = 3, HookName = "OnMoved" });
        var second = await PreviewAsync(session, folder, own.Id);

        Assert.Equal(1, _service.DecompileCount);
        Assert.Same(first.Code, second.Code);
        Assert.Equal(first.Preview!.Rows, second.Preview!.Rows);
        Assert.Equal(HookOutcome.Applied, second.Preview.Own!.Outcome);
    }

    [Fact]
    public async Task Changing_an_earlier_hook_does()
    {
        var earlier = Hook("OnEarlier");
        var own = Hook("OnOwn", order: 1);
        var (session, folder) = await OpenAsync(earlier, own);
        _ = await PreviewAsync(session, folder, own.Id);

        Edit(session, earlier.Id, hook => hook with { HookName = "OnRenamed" });
        var renamed = await PreviewAsync(session, folder, own.Id);

        Assert.Equal(2, _service.DecompileCount);
        Assert.Contains("OnRenamed", renamed.Code!.Text, StringComparison.Ordinal);

        // And back: that code is still remembered.
        session.Undo();
        var back = await PreviewAsync(session, folder, own.Id);

        Assert.Equal(2, _service.DecompileCount);
        Assert.Contains("OnEarlier", back.Code!.Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_disabled_hook_sees_what_it_would_see_enabled(bool disabled, bool flagged)
    {
        var own = Hook("OnOwn", order: 1);
        var (session, folder) = await OpenAsync(Hook("OnEarlier"), own, Hook("OnLater", order: 2));
        var enabled = await PreviewAsync(session, folder, own.Id);

        Edit(session, own.Id, hook => hook with { Disabled = disabled, Flagged = flagged });
        var previewed = await PreviewAsync(session, folder, own.Id);

        Assert.Equal(enabled.Preview!.Rows, previewed.Preview!.Rows);
        Assert.Equal(HookOutcome.Applied, previewed.Preview.Own!.Outcome);
        Assert.DoesNotContain("OnLater", previewed.Code!.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Invalidated_game_files_drop_the_cache()
    {
        var own = Hook("OnOwn", order: 1);
        var (session, folder) = await OpenAsync(Hook("OnEarlier"), own);
        _ = await PreviewAsync(session, folder, own.Id);

        _code.Invalidate(_temp.Combine("elsewhere"));
        _ = await PreviewAsync(session, folder, own.Id);
        Assert.Equal(1, _service.DecompileCount);

        _code.Invalidate(folder);
        _ = await PreviewAsync(session, folder, own.Id);
        Assert.Equal(2, _service.DecompileCount);
    }

    [Fact]
    public async Task The_cache_holds_the_last_16_methods()
    {
        var earlier = Hook("OnEarlier");
        var own = Hook("OnOwn", order: 1);
        var (session, folder) = await OpenAsync(earlier, own);
        async Task PreviewNamedAsync(int number)
        {
            var name = "On" + number.ToString(CultureInfo.InvariantCulture);
            if (HookEdits.Find(session.Project, earlier.Id)!.Value.Hook.HookName != name)
            {
                Edit(session, earlier.Id, hook => hook with { HookName = name });
            }

            _ = await PreviewAsync(session, folder, own.Id);
        }

        for (var number = 0; number <= 16; number++)
        {
            await PreviewNamedAsync(number);
        }

        Assert.Equal(17, _service.DecompileCount);
        await PreviewNamedAsync(1);
        Assert.Equal(17, _service.DecompileCount);
        await PreviewNamedAsync(0);
        Assert.Equal(18, _service.DecompileCount);
    }

    [Fact]
    public async Task The_game_folder_is_never_written()
    {
        var own = Hook("OnOwn", order: 1);
        var (session, folder) = await OpenAsync(Hook("OnEarlier"), own);
        var before = Snapshot(folder);

        _ = await PreviewAsync(session, folder, own.Id);
        _ = await PreviewAsync(session, folder, before: null);

        Assert.Equal(before, Snapshot(folder));
    }

    [Fact]
    public async Task An_existing_Original_copy_does_not_hide_the_patched_image()
    {
        var own = Hook("OnOwn", order: 1);
        var (session, folder) = await OpenAsync(Hook("OnEarlier"), own);
        File.Copy(Path.Combine(folder, CorpusGame.AssemblyFile), Path.Combine(folder, "Game_Original.dll"));

        var previewed = await PreviewAsync(session, folder, own.Id);

        Assert.Contains("CallHook(\"OnEarlier\"", previewed.Code!.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_folder_or_method_that_is_not_there_is_a_problem()
    {
        var own = Hook("OnOwn");
        var (session, folder) = await OpenAsync(own);

        var missingFolder = await _service.PreviewAsync(session, _temp.Combine("nowhere"), Heal, own.Id, Token);
        var missingMethod = await _service.PreviewAsync(session, folder, Heal with { TypeName = "Game.Nobody" }, before: null, Token);

        Assert.Null(missingFolder.Code);
        Assert.NotNull(missingFolder.Problem);
        Assert.Null(missingMethod.Code);
        Assert.NotNull(missingMethod.Problem);
    }

    [Fact]
    public async Task A_cancelled_preview_throws()
    {
        var (session, folder) = await OpenAsync(Hook("OnEarlier"));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _service.PreviewAsync(session, folder, Heal, before: null, cts.Token).AsTask());
    }

    private static List<(string Name, long Length, DateTime Written)> Snapshot(string folder) =>
        [.. new DirectoryInfo(folder).GetFiles("*", SearchOption.AllDirectories).OrderBy(file => file.FullName, StringComparer.Ordinal).Select(file => (file.Name, file.Length, file.LastWriteTimeUtc))];
}
