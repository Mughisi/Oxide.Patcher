using Oxide.Patcher.App.Services.Platform;

namespace Oxide.Patcher.App.Fakes;

/// <summary>
/// An <see cref="IClipboardService"/> that records the text it was given and succeeds or fails as the test says.
/// </summary>
internal sealed class FakeClipboardService : IClipboardService
{
    /// <summary>
    /// What <see cref="TrySetText"/> answers.
    /// </summary>
    public bool Succeeds { get; set; } = true;

    /// <summary>
    /// Every text <see cref="TrySetText"/> was called with, in order.
    /// </summary>
    public List<string> Texts { get; } = [];

    public bool TrySetText(string text)
    {
        Texts.Add(text);

        return Succeeds;
    }
}
