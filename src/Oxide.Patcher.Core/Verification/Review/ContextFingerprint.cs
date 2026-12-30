using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Mono.Cecil;
using Oxide.Patcher.Verification.Models;

namespace Oxide.Patcher.Verification.Review;

/// <summary>
/// The fingerprint of the normalised instructions around a hook's injection point, so that the point can be found again in a body that changed.
/// <see cref="MethodHasher.Fingerprint"/> covers a whole body instead.
/// </summary>
/// <remarks>
/// <para>
/// The window is <see cref="WindowBefore"/> instructions before the anchor, the anchor, and <see cref="WindowAfter"/> after it. The anchor is the instruction at
/// the injection index, or every instruction a Modify hook removes or a C# hook replaces. C# code that replaces the whole method has the instruction
/// at its index as well, which says nothing about the rest of the method: the review compares the hash of the method for it instead. Each instruction is a token (see <see cref="ContextTokens"/>);
/// slots before the first instruction are <c>^</c>, after the last <c>$</c>.
/// </para>
/// <para>
/// The text is <c>ctx1;before;anchor;after;</c> followed by the tokens in body order, separated by <c>;</c>, for example
/// <c>ctx1;3;1;3;nop;call:1f2e3d4c;nop;call:9a8b7c6d;nop;call:0a1b2c3d;nop</c>. It is kept as text because re-anchoring scores partial matches
/// slot by slot (<see cref="AnchorScoring"/>).
/// </para>
/// </remarks>
public static class ContextFingerprint
{
    /// <summary>
    /// The number of instructions before the anchor in the window.
    /// </summary>
    public const int WindowBefore = 3;

    /// <summary>
    /// The number of instructions after the anchor in the window.
    /// </summary>
    public const int WindowAfter = 3;

    private const string _version = "ctx1";

    /// <summary>
    /// The fingerprint of the window of <paramref name="method"/>'s body around <paramref name="injectionIndex"/>, with a one-instruction anchor.
    /// </summary>
    /// <param name="method">The method, its body as it is.</param>
    /// <param name="injectionIndex">The index of the anchor instruction.</param>
    /// <returns>The fingerprint.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="injectionIndex"/> is not the index of an instruction of the body.</exception>
    public static string Compute(MethodDefinition method, int injectionIndex) => Compute(AnchorBody.Of(method), injectionIndex);

    /// <summary>
    /// The fingerprint of the window of <paramref name="body"/> around <paramref name="injectionIndex"/>.
    /// </summary>
    /// <param name="body">The instructions the index counts against.</param>
    /// <param name="injectionIndex">The index of the first anchor instruction.</param>
    /// <param name="anchorLength">How many instructions form the anchor: 1, or the number of instructions a Modify hook removes or a C# hook replaces when that is more; 1 as well for C# code that replaces the whole method.</param>
    /// <returns>The fingerprint.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="injectionIndex"/> is not the index of an instruction, or <paramref name="anchorLength"/> is below 1.</exception>
    public static string Compute(AnchorBody body, int injectionIndex, int anchorLength = 1) => Compute(body, injectionIndex, anchorLength, WindowBefore);

    /// <summary>
    /// The widest side (instructions before, and after, the anchor) <see cref="ComputeDistinct"/> widens a window to.
    /// </summary>
    public const int MaxWindow = 12;

    /// <summary>
    /// The fingerprint of the narrowest window around <paramref name="injectionIndex"/> (from <see cref="WindowBefore"/>/<see cref="WindowAfter"/> up to
    /// <see cref="MaxWindow"/> on each side) that every other position of <paramref name="body"/> matches at least
    /// <see cref="AnchorScoring.MinimumMargin"/> worse than a perfect match. This is what is stamped on a hook.
    /// </summary>
    /// <param name="body">The instructions the index counts against.</param>
    /// <param name="injectionIndex">The index of the first anchor instruction.</param>
    /// <param name="anchorLength">How many instructions form the anchor.</param>
    /// <returns>The fingerprint; <c>ctx1;N;anchor;N;...</c> with N the width used.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="injectionIndex"/> is not the index of an instruction, or <paramref name="anchorLength"/> is below 1.</exception>
    /// <remarks>
    /// The <see cref="MaxWindow"/> window is stamped even when it is not distinct; the review then reports the hook as Ambiguous.
    /// </remarks>
    public static string ComputeDistinct(AnchorBody body, int injectionIndex, int anchorLength = 1)
    {
        var width = WindowBefore;
        var fingerprint = Compute(body, injectionIndex, anchorLength, width);
        while (width < MaxWindow && !IsDistinct(fingerprint, body.Tokens, injectionIndex))
        {
            width++;
            fingerprint = Compute(body, injectionIndex, anchorLength, width);
        }

        return fingerprint;
    }

    private static bool IsDistinct(string fingerprint, string[] tokens, int injectionIndex)
    {
        if (!TryParse(fingerprint, out var window))
        {
            return true; // never: Compute writes a readable fingerprint
        }

        for (var position = 0; position < tokens.Length; position++)
        {
            if (position != injectionIndex && !AnchorScoring.HasMargin(1.0, AnchorScoring.Match(window, tokens, position)))
            {
                return false;
            }
        }

        return true;
    }

    private static string Compute(AnchorBody body, int injectionIndex, int anchorLength, int width)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentOutOfRangeException.ThrowIfNegative(injectionIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(injectionIndex, body.Instructions.Count);
        ArgumentOutOfRangeException.ThrowIfLessThan(anchorLength, 1);

        var tokens = body.Tokens;
        var text = width.ToString(CultureInfo.InvariantCulture);
        var parts = new List<string>(4 + width + anchorLength + width) { _version, text, anchorLength.ToString(CultureInfo.InvariantCulture), text };
        for (var i = injectionIndex - width; i < injectionIndex + anchorLength + width; i++)
        {
            parts.Add(i < 0 ? ContextTokens.Start : i >= tokens.Length ? ContextTokens.End : tokens[i]);
        }

        return string.Join(';', parts);
    }

    /// <summary>
    /// Tells whether <paramref name="fingerprint"/> is a context fingerprint this version reads.
    /// </summary>
    /// <param name="fingerprint">The stored value, or null.</param>
    /// <returns>True when it can be used for re-anchoring.</returns>
    public static bool IsReadable([NotNullWhen(true)] string? fingerprint) => TryParse(fingerprint, out _);

    /// <summary>
    /// Reads a fingerprint into its window.
    /// </summary>
    internal static bool TryParse([NotNullWhen(true)] string? fingerprint, [NotNullWhen(true)] out ContextWindow? window)
    {
        window = null;
        if (string.IsNullOrEmpty(fingerprint))
        {
            return false;
        }

        var parts = fingerprint.Split(';');
        if (parts.Length < 4 || parts[0] != _version ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var before) ||
            !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var anchor) ||
            !int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var after) ||
            anchor < 1 || parts.Length != 4 + before + anchor + after || parts.Skip(4).Any(string.IsNullOrEmpty))
        {
            return false;
        }

        var tokens = parts.AsSpan(4);
        var beforeTokens = tokens[..before].ToArray();
        Array.Reverse(beforeTokens);
        window = new ContextWindow([.. beforeTokens], [.. tokens.Slice(before, anchor)], [.. tokens[(before + anchor)..]]);

        return true;
    }
}
