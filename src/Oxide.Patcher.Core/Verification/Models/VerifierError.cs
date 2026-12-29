namespace Oxide.Patcher.Verification.Models;

/// <summary>
/// One error the IL verifier found in one method.
/// </summary>
/// <param name="Method">The Cecil full name of the method (<c>ReturnType Type::Name(Parameters)</c>).</param>
/// <param name="Code">
/// The verifier's error code, for example <c>StackUnexpected</c>, or <see cref="NotVerifiedCode"/> when the method could not be
/// verified at all (a reference that cannot be loaded, an error inside the verifier).
/// </param>
/// <param name="Message">The verifier's message with its arguments.</param>
public sealed record VerifierError(string Method, string Code, string Message)
{
    /// <summary>
    /// The code of the error a verifier gives a method it could not verify at all; the message says why.
    /// </summary>
    public const string NotVerifiedCode = "NotVerified";

    /// <summary>
    /// The arguments of the error that describe what is wrong, without IL offsets and metadata tokens (which change when a hook inserts
    /// instructions or imports references). Two errors with the same <see cref="Code"/> and arguments are the same error before and after
    /// patching.
    /// </summary>
    public string Arguments { get; init; } = string.Empty;

    /// <summary>
    /// The offset in the method's IL of the instruction the error is at, when the verifier names one.
    /// </summary>
    public int? ILOffset { get; init; }

    /// <summary>
    /// The type the verifier found where it expected <see cref="Expected"/>, as it writes it, when the error is about a type.
    /// </summary>
    public string? Found { get; init; }

    /// <summary>
    /// The type the verifier expected, as it writes it, when the error is about a type.
    /// </summary>
    public string? Expected { get; init; }

    /// <summary>
    /// The comparison key of the error: its code and its offset-free arguments.
    /// </summary>
    public string Key => Code + "|" + Arguments;
}
