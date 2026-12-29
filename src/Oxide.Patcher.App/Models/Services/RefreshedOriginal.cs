namespace Oxide.Patcher.App.Models.Services;

/// <summary>
/// One assembly whose pristine <c>_Original</c> copy was replaced by the game's current file.
/// </summary>
/// <param name="Assembly">The assembly as it was asked for, for example <c>Assembly-CSharp.dll</c>.</param>
/// <param name="BackupPath">The full path of the file that holds the previous <c>_Original</c> copy.</param>
public sealed record RefreshedOriginal(string Assembly, string BackupPath);
