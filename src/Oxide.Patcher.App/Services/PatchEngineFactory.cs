using Microsoft.Extensions.Logging;
using Oxide.Patcher.Patching;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Verification.Il;

namespace Oxide.Patcher.App.Services;

/// <summary>
/// Builds the <see cref="PatchEngine"/> the app runs, so every runner patches with the same appliers.
/// </summary>
internal static class PatchEngineFactory
{
    /// <summary>
    /// The engine with all three hook appliers, the modifier applier, the field injector and ILVerify (<see cref="IlVerifierFactory"/>).
    /// </summary>
    /// <param name="logger">Receives the engine's log lines.</param>
    /// <returns>A new engine; no state survives from one run to the next.</returns>
    public static PatchEngine Create(ILogger<PatchEngine> logger) =>
        new(
            [new SimpleHookApplier(), new ModifyHookApplier(), new InitOxideHookApplier()],
            new ModifierApplier(),
            new FieldInjector(),
            new IlVerifierFactory(),
            logger);
}
