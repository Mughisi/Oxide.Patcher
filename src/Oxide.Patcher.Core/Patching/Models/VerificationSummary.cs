using Oxide.Patcher.Diagnostics;

namespace Oxide.Patcher.Patching.Models;

/// <summary>
/// How much of the hooked methods of a run ILVerify could speak for.
/// </summary>
/// <param name="Checked">The methods that keep their hooks, were checked completely and have no error.</param>
/// <param name="NotFullyChecked">The methods that keep their hooks and were not checked, or only partly; each has a <see cref="DiagnosticCodes.MethodNotVerified"/> warning.</param>
/// <param name="RolledBackMethodsAreClean">True when every method that got its original code back was checked again and has no new error.</param>
public sealed record VerificationSummary(int Checked, int NotFullyChecked, bool RolledBackMethodsAreClean);
