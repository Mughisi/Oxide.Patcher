using Oxide.Patcher.Desktop.ViewModels;

namespace Oxide.Patcher.Desktop.Models;

/// <summary>
/// One button of a <see cref="MessageDialogViewModel"/>.
/// </summary>
/// <param name="Label">What the button says.</param>
/// <param name="IsDefault">True when Enter chooses it.</param>
/// <param name="IsCancel">True when Escape, and closing the window, choose it.</param>
internal sealed record DialogChoice(string Label, bool IsDefault = false, bool IsCancel = false);
