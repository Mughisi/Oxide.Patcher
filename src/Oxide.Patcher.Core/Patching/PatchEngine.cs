using Microsoft.Extensions.Logging;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Layers.Models;
using Oxide.Patcher.Patching.Appliers;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Verification.Il;

namespace Oxide.Patcher.Patching;

/// <summary>
/// Patches the assemblies of a resolved project, in the same order of work as the legacy tool so that the output matches it.
/// </summary>
/// <remarks>
/// <para>
/// Order: new fields are added to all assemblies first, so hooks can use them; then, assembly by assembly, hooks are woven, returns left inside
/// protected blocks are moved out, and modifiers are applied last (hooks find their method by its vanilla exposure). Nothing is written until every assembly is serialised.
/// </para>
/// <para>
/// A failed hook leaves nothing in the method. A clone whose base hook was not applied fails; a clone that fails leaves its base applied.
/// </para>
/// <para>
/// With <see cref="PatchOptions.Verify"/>, a method with new verification errors gets its original body back before anything is written.
/// </para>
/// <para>
/// Cancellation is honoured until the first file is written. When a write fails, files already written are taken back if the output can be read; a
/// write-only output is never deleted from. The run is sequential, and its diagnostics list is not shared between threads.
/// </para>
/// <para>
/// The caller checks that the target folder exists before it creates a disk store for input and output, since a disk store creates its folder on the first write.
/// </para>
/// </remarks>
public sealed class PatchEngine
{
    /// <summary>
    /// The progress stage in which the assemblies (and Oxide.Core) are read.
    /// </summary>
    public const string LoadingStage = "Loading";

    /// <summary>
    /// The progress stage in which the new fields are added.
    /// </summary>
    public const string FieldsStage = "Fields";

    /// <summary>
    /// The progress stage in which the hooks are applied; one step per hook.
    /// </summary>
    public const string HooksStage = "Hooks";

    /// <summary>
    /// The progress stage in which the modifiers are applied.
    /// </summary>
    public const string ModifiersStage = "Modifiers";

    /// <summary>
    /// The progress stage in which hooked methods are verified, one step per assembly with hooks; only with <see cref="PatchOptions.Verify"/>.
    /// It comes after serialisation and before any file is written.
    /// </summary>
    public const string VerifyingStage = "Verifying";

    /// <summary>
    /// The progress stage in which the patched assemblies are serialised and written.
    /// </summary>
    public const string WritingStage = "Writing";

    private readonly HookApplierRegistry _appliers;
    private readonly ModifierApplier _modifiers;
    private readonly FieldInjector _fields;
    private readonly IMethodVerifierFactory _verifiers;
    private readonly ILogger<PatchEngine> _logger;

    /// <summary>
    /// Creates an engine that verifies with ILVerify (<see cref="IlVerifierFactory"/>) when <see cref="PatchOptions.Verify"/> is on.
    /// </summary>
    /// <param name="hookAppliers">One applier per hook kind (see <see cref="HookApplierRegistry.Create"/>).</param>
    /// <param name="modifiers">Applies the access modifiers.</param>
    /// <param name="fields">Adds the new fields.</param>
    /// <param name="logger">Receives one line per hook, and per assembly and stage.</param>
    public PatchEngine(IReadOnlyList<IHookApplier> hookAppliers, ModifierApplier modifiers, FieldInjector fields, ILogger<PatchEngine> logger)
        : this(hookAppliers, modifiers, fields, new IlVerifierFactory(), logger)
    {
    }

    /// <summary>
    /// Creates an engine.
    /// </summary>
    /// <param name="hookAppliers">One applier per hook kind (see <see cref="HookApplierRegistry.Create"/>).</param>
    /// <param name="modifiers">Applies the access modifiers.</param>
    /// <param name="fields">Adds the new fields.</param>
    /// <param name="verifiers">
    /// Makes the verifier of the hooked methods when <see cref="PatchOptions.Verify"/> is on; when it is off the engine uses
    /// <see cref="NullMethodVerifier"/> and never calls this.
    /// </param>
    /// <param name="logger">Receives one line per hook, and per assembly and stage.</param>
    public PatchEngine(IReadOnlyList<IHookApplier> hookAppliers, ModifierApplier modifiers, FieldInjector fields, IMethodVerifierFactory verifiers, ILogger<PatchEngine> logger)
    {
        ArgumentNullException.ThrowIfNull(hookAppliers);
        ArgumentNullException.ThrowIfNull(modifiers);
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(verifiers);
        ArgumentNullException.ThrowIfNull(logger);

        _appliers = HookApplierRegistry.Create(hookAppliers);
        _modifiers = modifiers;
        _fields = fields;
        _verifiers = verifiers;
        _logger = logger;
    }

    /// <summary>
    /// Patches the assemblies of <paramref name="project"/>.
    /// </summary>
    /// <param name="project">The merged project; its hooks are applied in their resolved order.</param>
    /// <param name="options">Dry run, modifiers, output folder.</param>
    /// <param name="input">Where the game's assemblies, their <c>_Original</c> copies and Oxide.Core are read from.</param>
    /// <param name="output">
    /// Where the patched assemblies and the new <c>_Original</c> copies are written (the copies go to the output, not to <paramref name="input"/>);
    /// normally the same folder as <paramref name="input"/>. In place, the input's <c>X.dll</c> is only replaced by the patched output, never
    /// by anything else.
    /// </param>
    /// <param name="progress">Receives the stage and the count of items done, and each hook's outcome as it is known (<see cref="PatchProgress.Hook"/>).</param>
    /// <param name="ct">Cancels the run before anything is written.</param>
    /// <returns>The report: one result per hook, modifier and new field, the diagnostics, and the number of problems.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled before writing started; nothing was written.</exception>
    public Task<PatchReport> PatchAsync(ResolvedProject project, PatchOptions options, IAssemblySource input, IAssemblySink output,
        IProgress<PatchProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        var run = new PatchRun(new PatchRunServices(_appliers, _modifiers, _fields, _verifiers, _logger), project, options, input, output, progress, ct);

        return Task.Run(run.Execute, ct);
    }
}
