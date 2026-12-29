using Mono.Cecil;
using Oxide.Patcher.App.Models.Code;
using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Support;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Corpus;
using Oxide.Patcher.Decompile.Mapping;
using Oxide.Patcher.Decompile.Models;
using Xunit;

namespace Oxide.Patcher.App.Services;

public sealed class ReviewCodeServiceTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly GameCodeService _code = new();
    private readonly ReviewCodeService _service;

    public ReviewCodeServiceTests() => _service = new ReviewCodeService(_code);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static MethodKey Update => new(CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Update);

    private static MethodKey Heal => new(CorpusGame.AssemblyFile, CorpusGame.TypeName, CorpusGame.Heal);

    public void Dispose()
    {
        _service.Dispose();
        _code.Dispose();
        _temp.Dispose();
    }

    // A game that was updated: the folder has the new build, and the old one is kept beside it under a backup name.
    private (string Folder, string Old) UpdatedGame()
    {
        var folder = _temp.Combine("game");
        CorpusGame.Write(folder);
        var old = Path.Combine(folder, "Game_Original.20261229-120000.bak");
        File.Copy(Path.Combine(folder, CorpusGame.AssemblyFile), old);
        CorpusGame.WriteUpdatedBuild(folder);

        return (folder, old);
    }

    private Task<ReviewCode> LoadAsync(string folder, string? old, int? proposedIndex = null, MethodKey? key = null) =>
        _service.LoadAsync(folder, old, key ?? Update, proposedIndex, Token).AsTask();

    private static IEnumerable<string> TextsOf(ReviewCode code, DiffKind kind) => code.Lines.Where(line => line.Kind == kind).Select(line => line.Text.Trim());

    private async Task<string> NewTextAsync(string folder)
    {
        var result = await _code.DecompileAsync(folder, Update, Token);

        return result.Method!.Text.TrimEnd('\n');
    }

    [Fact]
    public async Task The_old_and_the_new_code_are_compared()
    {
        var (folder, old) = UpdatedGame();
        var before = _temp.Snapshot();

        var code = await LoadAsync(folder, old);

        Assert.Null(code.Note);
        Assert.Null(code.ProposedLine);
        Assert.Equal(["Health--;"], TextsOf(code, DiffKind.Added));
        Assert.Empty(TextsOf(code, DiffKind.Removed));
        Assert.Contains("Health++;", TextsOf(code, DiffKind.Same));
        Assert.Equal(before, _temp.Snapshot());

        // The old build is neither served as the code of the game folder nor taken for it.
        Assert.Contains("Health--;", await NewTextAsync(folder), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_old_code_is_not_what_was_already_read_of_the_game_folder()
    {
        var (folder, old) = UpdatedGame();
        var text = await NewTextAsync(folder);

        var code = await LoadAsync(folder, old);

        Assert.Equal(["Health--;"], TextsOf(code, DiffKind.Added));
        Assert.Equal(text, await NewTextAsync(folder));
    }

    [Fact]
    public async Task The_proposed_index_maps_to_its_line()
    {
        var (folder, old) = UpdatedGame();
        var method = (await _code.DecompileAsync(folder, Update, Token)).Method!;
        using var resolver = new SourceAssemblyResolver(new DiskAssemblyStore(folder));
        using var assembly = AssemblyDefinition.ReadAssembly(
            new MemoryStream(File.ReadAllBytes(Path.Combine(folder, CorpusGame.AssemblyFile))), new ReaderParameters { AssemblyResolver = resolver });
        var listed = MethodListing.Read(new AssemblyIndex(assembly).FindMethod(CorpusGame.TypeName, CorpusGame.Update)!);
        var index = listed.First(instruction => instruction.OpCode == "stfld").Index + 1;

        var code = await LoadAsync(folder, old, index);

        Assert.Equal(HookCodeMapper.PlaceAt(index, method, listed).Line, code.ProposedLine);
        Assert.Equal("Health++;", code.Lines.Single(line => line.Line == code.ProposedLine).Text.Trim());
        Assert.Null(code.Note);

        Assert.Null((await LoadAsync(folder, old, listed.Length)).ProposedLine);
        Assert.Null((await LoadAsync(folder, old, -1)).ProposedLine);

        // One instruction further the position is no longer where the statement starts, which is said, also beside what else is missing.
        var inside = await LoadAsync(folder, old, index + 1);

        Assert.Equal(code.ProposedLine, inside.ProposedLine);
        Assert.Equal("The position is inside this statement.", inside.Note);

        var alone = await LoadAsync(folder, null, index + 1);

        Assert.Contains("old build is not available", alone.Note, StringComparison.Ordinal);
        Assert.Contains("The position is inside this statement.", alone.Note, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_method_the_new_build_does_not_have_is_shown_as_removed()
    {
        var (folder, old) = UpdatedGame();
        var source = """
            namespace Game
            {
                public class Player
                {
                    public int Health;
                    public void Update() { Health++; }
                }
            }
            """;
        File.WriteAllBytes(Path.Combine(folder, CorpusGame.AssemblyFile), CorpusCompiler.Compile(source, "Game", FakeOxideCore.Build()));

        var code = await LoadAsync(folder, old, 0, Heal);

        Assert.StartsWith("The new build has no such method.", code.Note, StringComparison.Ordinal);
        Assert.Null(code.ProposedLine);
        Assert.All(code.Lines, line => Assert.Equal((DiffKind.Removed, (int?)null), (line.Kind, line.Line)));
        Assert.Contains("Health += amount;", TextsOf(code, DiffKind.Removed));

        // Without the old code there is nothing to show.
        var without = await LoadAsync(folder, null, 0, Heal);

        Assert.Empty(without.Lines);
        Assert.False(string.IsNullOrWhiteSpace(without.Note));
    }

    [Fact]
    public async Task A_method_of_the_old_build_that_cannot_be_decompiled_leaves_the_old_build_in_use()
    {
        var (folder, old) = UpdatedGame();
        _ = await LoadAsync(folder, old);
        var session = Assert.Single(_service.OldSessions);
        session.BeforeDecompileAsync = (_, _) => throw new InvalidOperationException("No luck.");

        var code = await LoadAsync(folder, old, key: Heal);

        Assert.StartsWith("This method of the old build could not be shown:", code.Note, StringComparison.Ordinal);
        Assert.Contains("No luck.", code.Note, StringComparison.Ordinal);
        Assert.NotEmpty(code.Lines);
        Assert.All(code.Lines, line => Assert.Equal(DiffKind.Same, line.Kind));
        Assert.Same(session, Assert.Single(_service.OldSessions));
    }

    [Fact]
    public async Task Without_an_old_file_the_new_code_is_shown_with_a_note()
    {
        var (folder, old) = UpdatedGame();
        _ = await LoadAsync(folder, old);
        File.Delete(old);
        var text = await NewTextAsync(folder);

        foreach (var missing in new[] { null, old, _temp.Combine("nowhere", "Game.bak") })
        {
            var code = await LoadAsync(folder, missing, 0);

            Assert.Contains("old build is not available", code.Note, StringComparison.Ordinal);
            Assert.All(code.Lines, line => Assert.Equal(DiffKind.Same, line.Kind));
            Assert.Equal(text, string.Join('\n', code.Lines.Select(line => line.Text)));
            Assert.Equal(Enumerable.Range(1, code.Lines.Length).Cast<int?>(), code.Lines.Select(line => line.Line));
            Assert.NotNull(code.ProposedLine);
        }
    }

    [Theory]
    [InlineData("damaged")]
    [InlineData("locked")]
    public async Task An_old_file_that_cannot_be_read_gives_a_note_until_it_can(string how)
    {
        var (folder, old) = UpdatedGame();
        var image = File.ReadAllBytes(old);
        FileStream? held = null;
        if (how == "locked")
        {
            Assert.SkipUnless(OperatingSystem.IsWindows(), "A file that is held open can be read elsewhere.");
            held = new FileStream(old, FileMode.Open, FileAccess.Read, FileShare.None);
        }
        else
        {
            File.WriteAllBytes(old, image[..200]);
        }

        using (held)
        {
            var code = await LoadAsync(folder, old);

            Assert.Contains("old build is not available", code.Note, StringComparison.Ordinal);
            Assert.NotEmpty(code.Lines);
            Assert.All(code.Lines, line => Assert.Equal(DiffKind.Same, line.Kind));
        }

        File.WriteAllBytes(old, image);
        var again = await LoadAsync(folder, old);

        Assert.Null(again.Note);
        Assert.Equal(["Health--;"], TextsOf(again, DiffKind.Added));
    }

    [Fact]
    public async Task An_undecompilable_method_gives_a_note_not_an_exception()
    {
        var (folder, old) = UpdatedGame();
        var gone = Update with { TypeName = "Game.Gone" };

        foreach (var (where, key) in new[] { (folder, gone), (_temp.Combine("nowhere"), Update), (string.Empty, Update) })
        {
            var code = await LoadAsync(where, old, 0, key);

            Assert.False(string.IsNullOrWhiteSpace(code.Note));
            Assert.Empty(code.Lines);
            Assert.Null(code.ProposedLine);
        }
    }

    [Fact]
    public async Task The_old_build_is_read_again_after_the_game_folder_is_forgotten()
    {
        var (folder, old) = UpdatedGame();
        _ = await LoadAsync(folder, old);
        File.Copy(Path.Combine(folder, CorpusGame.AssemblyFile), old, overwrite: true);

        // Kept until the folder is forgotten, as the code of the folder is.
        Assert.Equal(["Health--;"], TextsOf(await LoadAsync(folder, old), DiffKind.Added));

        _code.Invalidate(folder);

        Assert.Empty(TextsOf(await LoadAsync(folder, old), DiffKind.Added));
    }

    [Fact]
    public async Task Honours_a_cancelled_token()
    {
        var (folder, old) = UpdatedGame();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await _service.LoadAsync(folder, old, Update, null, cancelled.Token));
    }
}
