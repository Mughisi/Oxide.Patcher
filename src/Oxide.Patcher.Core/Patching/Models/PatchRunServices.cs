using Microsoft.Extensions.Logging;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Verification.Il;

namespace Oxide.Patcher.Patching.Models;

/// <summary>
/// What every run of one <see cref="PatchEngine"/> shares.
/// </summary>
internal sealed record PatchRunServices(HookApplierRegistry Appliers, ModifierApplier Modifiers, FieldInjector Fields, IMethodVerifierFactory Verifiers, ILogger Logger);
