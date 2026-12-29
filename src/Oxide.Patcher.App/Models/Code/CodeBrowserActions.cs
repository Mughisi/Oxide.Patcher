using Oxide.Patcher.Decompile.Models;
using Oxide.Patcher.Models;

namespace Oxide.Patcher.App.Models.Code;

/// <summary>
/// What the code browser asks the editor to do.
/// </summary>
internal sealed record CodeBrowserActions(Action<MethodKey> OpenMethod, Action<string, string> OpenType, Action<MethodKey> HookMethod, Action<HookId> OpenHook);
