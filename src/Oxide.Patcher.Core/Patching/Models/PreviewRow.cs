using Oxide.Patcher.Assemblies.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.Patching.Models;

/// <summary>
/// One instruction of the method with the earlier hooks applied.
/// </summary>
/// <param name="Instruction">The instruction. Its index, and those its branches name, count the rows of the preview, which is what an <see cref="IndexBase.Modified"/> index of the next hook counts.</param>
/// <param name="OriginalIndex">Its position in the untouched game method (<see cref="IndexBase.Original"/>); null for an instruction a hook inserted.</param>
/// <param name="Hook">The earlier hook that inserted it; null for an instruction of the game.</param>
public sealed record PreviewRow(ListedInstruction Instruction, int? OriginalIndex, HookId? Hook);
