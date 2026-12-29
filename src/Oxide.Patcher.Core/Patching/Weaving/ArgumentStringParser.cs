using System.Collections.Immutable;
using System.Globalization;
using Oxide.Patcher.Diagnostics;
using Oxide.Patcher.Patching.Models;

namespace Oxide.Patcher.Patching.Weaving;

/// <summary>
/// Parses the argument string of a Simple hook: a comma separated list of <c>this</c>, <c>true</c>, <c>false</c>, <c>null</c>,
/// <c>pN</c>/<c>aN</c>, <c>lN</c>/<c>vN</c> and <c>rN</c> (each optionally followed by a <c>.member</c> chain), whitespace ignored, case
/// insensitive, an empty slot meaning null, then optionally <c>=&gt; lN</c>, <c>=&gt; aN</c> or <c>=&gt; ret</c>.
/// </summary>
/// <remarks>An unknown token or a second <c>=&gt;</c> is an error.</remarks>
public static class ArgumentStringParser
{
    private const string _arrow = "=>";

    /// <summary>
    /// Parses an argument string.
    /// </summary>
    /// <param name="text">The text; null or empty gives no expressions.</param>
    /// <returns>The expressions and return mapping, or the errors (then no expressions).</returns>
    public static ParseResult Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new ParseResult([], []);
        }

        var errors = ImmutableArray.CreateBuilder<Diagnostic>();
        var first = text.IndexOf(_arrow, StringComparison.Ordinal);
        var argumentsEnd = first < 0 ? text.Length : first;
        var mapping = ReadMapping(text, first, errors);

        var expressions = ImmutableArray.CreateBuilder<ArgumentExpression>();
        if (!text.AsSpan(0, argumentsEnd).IsWhiteSpace())
        {
            var start = 0;
            while (start <= argumentsEnd)
            {
                var comma = text.IndexOf(',', start, argumentsEnd - start);
                var end = comma < 0 ? argumentsEnd : comma;
                var expression = ParseToken(text, start, end, errors);
                if (expression is not null)
                {
                    expressions.Add(expression);
                }

                start = end + 1;
            }
        }

        return errors.Count > 0
            ? new ParseResult([], errors.ToImmutable())
            : new ParseResult(expressions.ToImmutable(), [], mapping);
    }

    /// <summary>
    /// Parses only the return mapping after <c>=&gt;</c>, ignoring the argument part (which a hook that does not take its arguments from the string never reads).
    /// </summary>
    /// <param name="text">The text; null or without an arrow gives no mapping.</param>
    /// <returns>The mapping, or the errors.</returns>
    public static ParseResult ParseReturn(string? text)
    {
        var first = string.IsNullOrWhiteSpace(text) ? -1 : text.IndexOf(_arrow, StringComparison.Ordinal);
        if (first < 0)
        {
            return new ParseResult([], []);
        }

        var errors = ImmutableArray.CreateBuilder<Diagnostic>();
        var mapping = ReadMapping(text!, first, errors);

        return errors.Count > 0 ? new ParseResult([], errors.ToImmutable()) : new ParseResult([], [], mapping);
    }

    private static ReturnMapping? ReadMapping(string text, int first, ImmutableArray<Diagnostic>.Builder errors)
    {
        if (first < 0)
        {
            return null;
        }

        var returnStart = first + _arrow.Length;
        var second = text.IndexOf(_arrow, returnStart, StringComparison.Ordinal);
        if (second >= 0)
        {
            errors.Add(Error(DiagnosticCodes.InvalidReturnMapping, "An argument string can contain only one '=>'.", second + 1));

            return null;
        }

        return ReadReturnToken(text, returnStart, errors);
    }

    private static ArgumentExpression? ParseToken(string text, int start, int end, ImmutableArray<Diagnostic>.Builder errors)
    {
        var (token, column) = Strip(text, start, end);
        if (token.Length == 0)
        {
            return new ArgumentExpression(ArgumentKind.Null, 0, [], string.Empty);
        }

        var parts = token.Split('.');
        if (parts.Any(part => part.Length == 0))
        {
            errors.Add(Error(DiagnosticCodes.InvalidArgumentToken, $"'{token}' is not an argument: an empty name in the member chain.", column));

            return null;
        }

        var members = parts.Length == 1 ? [] : ImmutableArray.Create(parts, 1, parts.Length - 1);
        var head = parts[0].ToLowerInvariant();
        switch (head)
        {
            case "this":
                return new ArgumentExpression(ArgumentKind.This, 0, members, token);
            case "true" or "false" or "null":
                if (members.IsEmpty)
                {
                    var kind = head == "true" ? ArgumentKind.True : head == "false" ? ArgumentKind.False : ArgumentKind.Null;

                    return new ArgumentExpression(kind, 0, [], token);
                }

                errors.Add(Error(DiagnosticCodes.InvalidArgumentToken, $"'{token}' is not an argument: '{head}' has no members.", column));

                return null;
        }

        var indexed = head[0] switch
        {
            'p' or 'a' => ArgumentKind.Parameter,
            'l' or 'v' => ArgumentKind.Local,
            'r' => ArgumentKind.Result,
            _ => (ArgumentKind?)null,
        };
        if (indexed is not null && TryIndex(head, out var index))
        {
            return new ArgumentExpression(indexed.Value, index, members, token);
        }

        errors.Add(Error(DiagnosticCodes.InvalidArgumentToken, $"'{token}' is not an argument. Use this, true, false, null, pN, aN, lN, vN or rN with a number N, optionally followed by .member.", column));

        return null;
    }

    private static ReturnMapping? ReadReturnToken(string text, int start, ImmutableArray<Diagnostic>.Builder errors)
    {
        var (token, column) = Strip(text, start, text.Length);
        if (token.Length == 0)
        {
            return null;
        }

        var lower = token.ToLowerInvariant();
        if (lower is "ret" or "return")
        {
            return new ReturnMapping(ReturnTargetKind.Return, 0);
        }

        if ((lower[0] == 'l' || lower[0] == 'a') && TryIndex(lower, out var index))
        {
            return new ReturnMapping(lower[0] == 'l' ? ReturnTargetKind.Local : ReturnTargetKind.Parameter, index);
        }

        errors.Add(Error(DiagnosticCodes.InvalidReturnMapping, $"'{token}' is not a return mapping. Use lN, aN, ret or return.", column));

        return null;
    }

    /// <summary>
    /// Reads the digits after the first character of <paramref name="token"/>.
    /// </summary>
    private static bool TryIndex(string token, out int index)
    {
        index = 0;
        var digits = token.AsSpan(1);

        return digits.Length > 0
            && digits.IndexOfAnyExceptInRange('0', '9') < 0
            && int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out index);
    }

    /// <summary>
    /// The characters of the range without whitespace and the 1-based column of the first one.
    /// </summary>
    private static (string Token, int Column) Strip(string text, int start, int end)
    {
        var characters = new List<char>(end - start);
        var column = start + 1;
        var found = false;
        for (var i = start; i < end; i++)
        {
            if (char.IsWhiteSpace(text[i]))
            {
                continue;
            }

            if (!found)
            {
                column = i + 1;
                found = true;
            }

            characters.Add(text[i]);
        }

        return (new string([.. characters]), column);
    }

    private static Diagnostic Error(string code, string message, int column) =>
        new(code, Severity.Error, message, Line: 1, Column: column);
}
