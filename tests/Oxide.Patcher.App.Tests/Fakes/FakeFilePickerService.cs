using Oxide.Patcher.App.Models.Services;
using Oxide.Patcher.App.Services.Platform;

namespace Oxide.Patcher.App.Fakes;

/// <summary>
/// An <see cref="IFilePickerService"/> that records every call and answers with the next queued path (null, a cancel, when none is queued).
/// </summary>
internal sealed class FakeFilePickerService : IFilePickerService
{
    private readonly Queue<string?> _answers = new();

    /// <summary>
    /// When set, <see cref="PickOpenFileAsync"/> does not answer until this task completes (to keep a command busy).
    /// </summary>
    public Task? Gate { get; set; }

    /// <summary>
    /// When set, <see cref="PickSaveFileAsync"/> does not answer until this task completes (to keep a save or export busy).
    /// </summary>
    public Task? SaveGate { get; set; }

    public List<(string Kind, string Title, string? SuggestedName, IReadOnlyList<FileTypeFilter>? Filters)> Calls { get; } = [];

    /// <summary>
    /// Queues the answer of the next call of any kind.
    /// </summary>
    public void Answer(string? path) => _answers.Enqueue(path);

    public async ValueTask<string?> PickOpenFileAsync(string title, IReadOnlyList<FileTypeFilter> filters)
    {
        Calls.Add(("open", title, null, filters));
        if (Gate is { } gate)
        {
            await gate;
        }

        return Next();
    }

    public async ValueTask<string?> PickSaveFileAsync(string title, string suggestedName, IReadOnlyList<FileTypeFilter> filters)
    {
        Calls.Add(("save", title, suggestedName, filters));
        if (SaveGate is { } gate)
        {
            await gate;
        }

        return Next();
    }

    public ValueTask<string?> PickFolderAsync(string title)
    {
        Calls.Add(("folder", title, null, null));

        return ValueTask.FromResult(Next());
    }

    private string? Next() => _answers.Count > 0 ? _answers.Dequeue() : null;
}
