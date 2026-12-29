using System.Windows;
using System.Windows.Controls;

namespace Oxide.Patcher.Desktop.Controls;

/// <summary>
/// A grid that says, before it measures, how much room it has, for rows whose limits depend on it. Its own size does not say that: rows with minimums are as high as they ask.
/// </summary>
internal sealed class RoomAwareGrid : Grid
{
    /// <summary>
    /// Raised at the start of each measure, with the room there is.
    /// </summary>
    public event EventHandler<Size>? Measuring;

    /// <inheritdoc />
    protected override Size MeasureOverride(Size constraint)
    {
        Measuring?.Invoke(this, constraint);

        return base.MeasureOverride(constraint);
    }
}
