using Mono.Cecil;
using Oxide.Patcher.Assemblies;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Models;
using Oxide.Patcher.Patching.Models;
using Oxide.Patcher.Verification.Il;
using Oxide.Patcher.Verification.Models;

namespace Oxide.Patcher.Patching;

/// <summary>
/// The verification stage of a run (<see cref="PatchOptions.Verify"/>): before anything is written, each hooked method is verified. A method with errors
/// its unpatched version does not have gets its original body back, its hooks fail, and its assembly is serialised again.
/// </summary>
/// <remarks>
/// <para>
/// Patched methods are verified against the patched assemblies of the whole run, then the input folder. Errors are compared by code and arguments,
/// without IL offsets and metadata tokens, and counted.
/// </para>
/// <para>
/// A method that cannot be verified, or only partly because its unpatched version already has errors, keeps its hooks with a
/// <see cref="DiagnosticCodes.MethodNotVerified"/> warning. A clone whose base hook was rolled back is rolled back too, with its whole method.
/// Errors that remain after a rollback are reported as <see cref="DiagnosticCodes.VerifierErrorsRemainAfterRollback"/>.
/// </para>
/// <para>The run's token is checked before each method.</para>
/// </remarks>
internal sealed partial class PatchRun
{
    private const int _messagesShown = 3;

    private readonly List<HookedMethod> _hookedMethods = [];
    private VerificationSummary? _verification;

    // How far verification is, in assemblies, for the progress reported while methods are rolled back.
    private int _verified;
    private int _toVerify;
    private bool _rolledBackNotClean;

    /// <summary>
    /// Verifies every hooked method and rolls back the ones with new errors.
    /// </summary>
    /// <returns>The outputs, with the assemblies that had a method rolled back serialised again; null when one of those cannot be.</returns>
    private List<(string Path, byte[] Content)>? VerifyHookedMethods(LoadedAssembly[] assemblies, List<(string Path, byte[] Content)> outputs, string outputFolder)
    {
        if (_hookedMethods.Count == 0)
        {
            Summarise();

            return outputs;
        }

        var verifier = _options.Verify ? _services.Verifiers.Create(PatchedReferences(outputs, outputFolder)) : NullMethodVerifier.Instance;
        var baseline = new Baseline(this);
        var groups = _hookedMethods.GroupBy(h => h.Manifest).ToList();
        var changed = new List<int>();
        _toVerify = groups.Count;
        for (var k = 0; k < groups.Count; k++)
        {
            _ct.ThrowIfCancellationRequested();

            _verified = k;
            var manifest = groups[k].Key;
            var assembly = assemblies[manifest].Assembly!;
            var methods = groups[k].ToList();
            var rolledBack = VerifyAssembly(verifier, baseline, manifest, assembly, methods);
            if (_options.Verify)
            {
                Progress(PatchEngine.VerifyingStage, k + 1, groups.Count);
                PatchEngineLog.Verified(Logger, methods.Count, Manifests[manifest].AssemblyName, rolledBack);
            }

            if (rolledBack > 0)
            {
                changed.Add(manifest);
            }
        }

        Summarise();
        foreach (var manifest in changed)
        {
            var name = Manifests[manifest].AssemblyName;
            if (TrySerialize(assemblies[manifest].Assembly!, name) is not { } content)
            {
                return null;
            }

            var at = outputs.FindIndex(o => o.Path == outputFolder + name);
            outputs[at] = (outputFolder + name, content);
        }

        return outputs;
    }

    /// <summary>
    /// What the report says about verification; nothing when it is off.
    /// </summary>
    private void Summarise()
    {
        if (!_options.Verify)
        {
            return;
        }

        var kept = _hookedMethods.Where(m => !m.RolledBack).ToList();
        var complete = kept.Count(m => m.Checked);
        _verification = new VerificationSummary(complete, kept.Count - complete, !_rolledBackNotClean);
    }

    /// <summary>
    /// Verifies the hooked methods of one assembly; rolls back those with new errors and the clones that build on them.
    /// </summary>
    /// <returns>The number of methods rolled back.</returns>
    private int VerifyAssembly(IMethodVerifier verifier, Baseline baseline, int manifest, AssemblyDefinition assembly, List<HookedMethod> methods)
    {
        var patched = TryVerify(verifier, assembly, methods);
        if (patched is null)
        {
            return 0;
        }

        var suspects = new List<(HookedMethod Method, List<VerifierError> Errors)>();
        foreach (var method in methods)
        {
            var errors = patched[method.Name];
            if (errors.FirstOrDefault(e => e.Code == VerifierError.NotVerifiedCode) is { } notVerified)
            {
                WarnNotVerified(method, notVerified.Message);
            }
            else if (errors.Count > 0)
            {
                suspects.Add((method, errors));
            }
            else
            {
                method.Checked = true;
            }
        }

        var failures = new List<Failure>();
        foreach (var (method, errors) in suspects)
        {
            if (baseline.ErrorsOf(manifest, method) is not { } before)
            {
                continue; // warned inside: the original could not be verified
            }

            var fresh = NewErrors(errors, before);
            if (fresh.Count == 0)
            {
                WarnPartlyVerified(method, before.Count);
                continue;
            }

            failures.Add(new Failure(method, before, fresh));
        }

        if (failures.Count == 0)
        {
            return 0;
        }

        Attribute(verifier, assembly, failures);
        foreach (var failure in failures)
        {
            RollBack(failure.Method, DiagnosticCodes.VerifierRejectedMethod, failure.ReasonFor, failure.CausedBy);
        }

        var rolledBack = failures.Select(f => f.Method).ToList();
        RollBackClones(methods, rolledBack);
        ReportRemainingErrors(verifier, baseline, manifest, assembly, failures, rolledBack);

        return rolledBack.Count;
    }

    /// <summary>
    /// Runs the verifier over some methods; a verifier that throws leaves them not verified, with a warning each.
    /// </summary>
    /// <returns>The errors of each method (by <see cref="HookedMethod.Name"/>), or null when the verifier failed.</returns>
    private ErrorsByMethod? TryVerify(IMethodVerifier verifier, AssemblyDefinition assembly, List<HookedMethod> methods)
    {
        if (Verify(verifier, assembly, methods, out var problem) is { } errors)
        {
            return errors;
        }

        foreach (var method in methods)
        {
            WarnNotVerified(method, problem!);
        }

        return null;
    }

    /// <summary>
    /// The errors of some methods, or null with what the verifier threw.
    /// </summary>
    private ErrorsByMethod? Verify(IMethodVerifier verifier, AssemblyDefinition assembly, IEnumerable<HookedMethod> methods, out string? problem)
    {
        problem = null;
        try
        {
            return new ErrorsByMethod(verifier.Verify(assembly, methods.Select(m => m.Method), _ct).ToLookup(e => e.Method, StringComparer.Ordinal));
        }
        catch (OperationCanceledException) when (_ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // The verifier is a collaborator: whatever it throws leaves the methods not verified, it never ends the run.
        catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
        {
            problem = $"the verifier failed: {ex.GetType().Name}: {ex.Message}";

            return null;
        }
    }

    /// <summary>
    /// The errors of <paramref name="after"/> that <paramref name="before"/> does not have, compared by key and counted.
    /// </summary>
    private static List<VerifierError> NewErrors(IEnumerable<VerifierError> after, IEnumerable<VerifierError> before)
    {
        var remaining = before.GroupBy(e => e.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var fresh = new List<VerifierError>();
        foreach (var error in after)
        {
            if (remaining.TryGetValue(error.Key, out var count) && count > 0)
            {
                remaining[error.Key] = count - 1;
            }
            else
            {
                fresh.Add(error);
            }
        }

        return fresh;
    }

    /// <summary>
    /// Gives a method its original body back and fails every hook that was applied to it, naming the hook at fault when it is known.
    /// </summary>
    private void RollBack(HookedMethod method, string code, Func<HookDefinition, string> reasonFor, HookId? causedBy)
    {
        method.Rollback.Restore();
        method.RolledBack = true;
        foreach (var index in method.Results)
        {
            if (_hookResults[index].Outcome != HookOutcome.Applied)
            {
                continue;
            }

            var hook = _hooksById[_hookResults[index].Id];
            var reason = reasonFor(hook);
            var result = Fail(hook, code, reason) with { CausedBy = causedBy };
            _hookResults[index] = result;
            PatchEngineLog.Hook(Logger, result.Outcome, hook.Name, method.Method.DeclaringType.FullName, method.Method.Name, reason);
            Progress(PatchEngine.VerifyingStage, _verified, _toVerify, result);
        }
    }

    /// <summary>
    /// Rolls back, until none is left, every method of the assembly that holds an applied hook whose base hook is no longer applied.
    /// </summary>
    private void RollBackClones(List<HookedMethod> methods, List<HookedMethod> rolledBack)
    {
        var resultByName = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var index in methods.SelectMany(m => m.Results))
        {
            resultByName.TryAdd(_hookResults[index].Name, index);
        }

        bool again;
        do
        {
            again = false;
            foreach (var method in methods.Where(m => !m.RolledBack))
            {
                var broken = method.Results
                    .Select(index => _hooksById[_hookResults[index].Id])
                    .FirstOrDefault(hook => hook.BaseHookName is { } baseName && resultByName.TryGetValue(baseName, out var at) && _hookResults[at].Outcome != HookOutcome.Applied);
                if (broken is null)
                {
                    continue;
                }

                var reason = $"Not applied because '{broken.BaseHookName}', the base hook of '{broken.Name}', failed verification, so {ShortName(method.Method)} keeps its original code.";
                RollBack(method, DiagnosticCodes.BaseHookNotApplied, _ => reason, _hookResults[resultByName[broken.BaseHookName!]].Id);
                rolledBack.Add(method);
                again = true;
            }
        }
        while (again);
    }

    /// <summary>
    /// A rolled back method that still has new errors was broken by something other than its hooks. Attribution has already verified some methods
    /// without their hooks; the others are verified here.
    /// </summary>
    private void ReportRemainingErrors(IMethodVerifier verifier, Baseline baseline, int manifest, AssemblyDefinition assembly, List<Failure> failures, List<HookedMethod> rolledBack)
    {
        var broken = failures.Where(f => f.InvalidWithoutHooks is not null).Select(f => (f.Method, Errors: f.InvalidWithoutHooks!)).ToList();
        var notChecked = rolledBack.Where(m => !failures.Any(f => f.Method == m && f.VerifiedWithoutHooks)).ToList();
        if (notChecked.Count > 0)
        {
            var after = TryVerify(verifier, assembly, notChecked);
            _rolledBackNotClean |= after is null;
            foreach (var method in after is null ? [] : notChecked)
            {
                var errors = after![method.Name];
                if (errors.FirstOrDefault(e => e.Code == VerifierError.NotVerifiedCode) is { } notVerified)
                {
                    WarnNotVerified(method, notVerified.Message);
                    _rolledBackNotClean = true;
                }
                else if (errors.Count > 0)
                {
                    if (baseline.ErrorsOf(manifest, method) is not { } before)
                    {
                        _rolledBackNotClean = true;
                    }
                    else if (NewErrors(errors, before) is { Count: > 0 } fresh)
                    {
                        broken.Add((method, fresh));
                    }
                }
            }
        }

        _rolledBackNotClean |= broken.Count > 0;
        foreach (var (method, fresh) in broken)
        {
            _otherProblems++;
            var message = $"{method.Name} still has {fresh.Count} error(s) its unpatched version does not have after its hooks were rolled back, so something else (a modifier) made it invalid: "
                + string.Join("; ", fresh.Take(_messagesShown).Select(VerifierMessages.Explain));
            Report(DiagnosticCodes.VerifierErrorsRemainAfterRollback, Severity.Error, message, HookOf(method), Manifests[manifest].AssemblyName);
            PatchEngineLog.Problem(Logger, message);
        }
    }

    private void WarnNotVerified(HookedMethod method, string reason)
    {
        var message = method.RolledBack
            ? $"{method.Name} could not be verified after its hooks were rolled back: {reason}"
            : $"{method.Name} was not verified, its hooks are kept: {reason}";
        Report(DiagnosticCodes.MethodNotVerified, Severity.Warning, message, HookOf(method), Manifests[method.Manifest].AssemblyName);
        PatchEngineLog.Warning(Logger, message);
    }

    /// <summary>
    /// A method without new errors whose unpatched version has errors: ILVerify may have stopped before checking all of it.
    /// </summary>
    private void WarnPartlyVerified(HookedMethod method, int baselineErrors)
    {
        var message = $"{method.Name} was only partially verified, its hooks are kept: the unpatched method already has {baselineErrors} error(s), "
            + "and ILVerify does not check what follows some of them";
        Report(DiagnosticCodes.MethodNotVerified, Severity.Warning, message, HookOf(method), Manifests[method.Manifest].AssemblyName);
        PatchEngineLog.Warning(Logger, message);
    }

    /// <summary>
    /// The hook a diagnostic about a method names: its only hook, or its first one.
    /// </summary>
    private HookId? HookOf(HookedMethod method) => method.Results.Count > 0 ? _hookResults[method.Results[0]].Id : null;

    /// <summary>
    /// The folder the patched methods are verified against: the patched assemblies of this run by file name, Oxide.Core as <c>Oxide.Core.dll</c>
    /// when the project reads it from another path, then the input.
    /// </summary>
    private OverlaySource PatchedReferences(List<(string Path, byte[] Content)> outputs, string outputFolder)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var manifest in Manifests)
        {
            if (outputs.FirstOrDefault(o => o.Path == outputFolder + manifest.AssemblyName) is { Content: { } content })
            {
                files.TryAdd(Path.GetFileName(manifest.AssemblyName), content);
            }
        }

        if (_project.Project.OxideCorePath is { } path && !string.Equals(path, _defaultOxideCore, StringComparison.OrdinalIgnoreCase) && _input.Exists(path))
        {
            try
            {
                using var stream = _input.OpenRead(path);
                files.TryAdd(_defaultOxideCore, AssemblyReading.ReadAll(stream));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Left out: ILVerify then reports the methods that call into Oxide.Core as not verified.
            }
        }

        return new OverlaySource(files, _input);
    }

    /// <summary>
    /// A method that hooks were written into: its manifest, the copy of its original body, and the results of its applied hooks.
    /// </summary>
    private sealed class HookedMethod(int manifest, MethodRollback rollback, List<int> results, List<HookDefinition> hooks, InstructionOwners owners)
    {
        public int Manifest { get; } = manifest;

        public MethodRollback Rollback { get; } = rollback;

        public MethodDefinition Method => Rollback.Method;

        /// <summary>
        /// The Cecil full name as it is now, which is how verifier errors name their method.
        /// </summary>
        public string Name => Rollback.Method.FullName;

        /// <summary>
        /// Indexes into the run's hook results of the hooks applied to the method.
        /// </summary>
        public List<int> Results { get; } = results;

        /// <summary>
        /// The hooks applied to the method, in the order they were woven (that of <see cref="Results"/>).
        /// </summary>
        public List<HookDefinition> Hooks { get; } = hooks;

        /// <summary>
        /// Which hook inserted which instruction of the woven body; empty when the run does not verify and the method only has catch blocks, if any.
        /// </summary>
        public InstructionOwners Owners { get; } = owners;

        public bool RolledBack { get; set; }

        /// <summary>
        /// True when the method as woven was verified and has no error at all.
        /// </summary>
        public bool Checked { get; set; }
    }

    /// <summary>
    /// Errors by method name; a method without errors has an empty list.
    /// </summary>
    private sealed class ErrorsByMethod(ILookup<string, VerifierError> errors)
    {
        public List<VerifierError> this[string method] => [.. errors[method]];
    }

    /// <summary>
    /// The errors of the unpatched methods, computed on first use per assembly: the pristine copy is read again through a loader of its own (so
    /// the run's cache and diagnostics are untouched) and verified against the input folder.
    /// </summary>
    private sealed class Baseline(PatchRun run)
    {
        private readonly Dictionary<int, AssemblyDefinition?> _assemblies = [];
        private readonly Dictionary<HookedMethod, List<VerifierError>?> _errors = [];
        private AssemblyLoader? _loader;
        private IMethodVerifier? _verifier;

        /// <summary>
        /// The errors of the unpatched version of a method, or null (with a warning) when it could not be verified.
        /// </summary>
        public List<VerifierError>? ErrorsOf(int manifest, HookedMethod method)
        {
            if (_errors.TryGetValue(method, out var known))
            {
                return known;
            }

            var errors = Compute(manifest, method, out var problem);
            if (errors is null)
            {
                run.WarnNotVerified(method, "its unpatched version could not be verified to compare with: " + problem);
            }

            _errors[method] = errors;

            return errors;
        }

        private List<VerifierError>? Compute(int manifest, HookedMethod method, out string? problem)
        {
            problem = null;
            _loader ??= new AssemblyLoader(run._input, new DiagnosticList());
            _verifier ??= run._services.Verifiers.Create(run._input);
            if (!_assemblies.TryGetValue(manifest, out var assembly))
            {
                assembly = _loader.LoadOriginal(run.Manifests[manifest].AssemblyName, null);
                _assemblies[manifest] = assembly;
            }

            if (assembly is null)
            {
                problem = "the pristine assembly could not be read again.";

                return null;
            }

            if (assembly.MainModule.LookupToken(method.Rollback.OriginalToken) is not MethodDefinition original)
            {
                problem = "the method is not in the pristine assembly.";

                return null;
            }

            List<VerifierError> errors;
            try
            {
                errors = [.. _verifier.Verify(assembly, [original], run._ct)];
            }
            catch (OperationCanceledException) when (run._ct.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // The verifier is a collaborator: whatever it throws leaves the method not verified.
            catch (Exception ex) when (ex is not OutOfMemoryException)
#pragma warning restore CA1031
            {
                problem = $"the verifier failed: {ex.GetType().Name}: {ex.Message}";

                return null;
            }

            if (errors.FirstOrDefault(e => e.Code == VerifierError.NotVerifiedCode) is { } notVerified)
            {
                problem = notVerified.Message;

                return null;
            }

            return errors;
        }
    }

    /// <summary>
    /// Files given by name and content in front of another source.
    /// </summary>
    private sealed class OverlaySource(Dictionary<string, byte[]> files, IAssemblySource fallback) : IAssemblySource
    {
        public bool Exists(string relativePath) => files.ContainsKey(relativePath) || fallback.Exists(relativePath);

        public Stream OpenRead(string relativePath) =>
            files.TryGetValue(relativePath, out var content) ? new MemoryStream(content, writable: false) : fallback.OpenRead(relativePath);

        public IEnumerable<string> EnumerateFiles(string searchPattern) => fallback.EnumerateFiles(searchPattern);
    }
}
