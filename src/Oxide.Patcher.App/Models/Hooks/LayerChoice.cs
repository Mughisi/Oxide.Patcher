namespace Oxide.Patcher.App.Models.Hooks;

/// <summary>
/// One entry of the layer filter of the hook list.
/// </summary>
/// <param name="LayerIndex">The position of the layer file in the project; null for every file.</param>
/// <param name="Text">What the entry says: the file name, or <c>All layer files</c>.</param>
public sealed record LayerChoice(int? LayerIndex, string Text)
{
    /// <summary>
    /// The <see cref="Text"/>: a screen reader takes the name of an entry from here.
    /// </summary>
    /// <returns>What the entry says.</returns>
    public override string ToString() => Text;
}
