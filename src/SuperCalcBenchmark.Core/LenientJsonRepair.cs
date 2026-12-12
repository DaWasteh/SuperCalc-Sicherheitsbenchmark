using System.Text;

namespace SuperCalcBenchmark.Core;

/// <summary>
/// Repairs the most common "almost JSON" defects produced by local LLMs so that a response
/// which clearly contains a findings payload is not silently degraded to the heuristic text
/// fallback. The pass is only applied after strict parsing failed; valid JSON is never touched.
///
/// Repairs (each reported by a stable token so archives can show what was fixed):
///   leading_zero        "line_start": 0218            -> 218
///   invalid_escape      "regex \d+" / "path \."       -> "regex \\d+"
///   raw_control_char    literal newline/tab in string -> \n / \t
///   unescaped_quote     "std::cout << "x" << y"       -> "std::cout << \"x\" << y"
///   missing_comma       "a": 1 \n "b": 2 / } {        -> inserts the comma
///   unterminated_string response cut off inside a string -> closes it
/// </summary>
public static class LenientJsonRepair
{
    public sealed record RepairResult(string Json, IReadOnlyList<string> Repairs)
    {
        public bool Changed => Repairs.Count > 0;
    }

    public static RepairResult Repair(string json)
    {
        json ??= string.Empty;
        var output = new StringBuilder(json.Length + 64);
        var repairs = new List<string>();
        var containers = new List<ContainerFrame>();
        var inString = false;
        var stringRole = StringRole.RootValue;
        var lastSignificant = '\0';

        void Note(string repair)
        {
            if (!repairs.Contains(repair, StringComparer.Ordinal))
            {
                repairs.Add(repair);
            }
        }

        void MarkObjectExpectingKey(bool expectingKey)
        {
            if (containers.Count > 0 && containers[^1].Kind == ContainerKind.Object)
            {
                var top = containers[^1];
                top.ExpectingKey = expectingKey;
                containers[^1] = top;
            }
        }

        for (var i = 0; i < json.Length; i++)
        {
            var c = json[i];

            if (inString)
            {
                if (c == '\\')
                {
                    if (i + 1 >= json.Length)
                    {
                        output.Append("\\\\");
                        Note("invalid_escape");
                        continue;
                    }

                    var next = json[i + 1];
                    if (next is '"' or '\\' or '/' or 'b' or 'f' or 'n' or 'r' or 't')
                    {
                        output.Append(c).Append(next);
                        i++;
                        continue;
                    }

                    if (next == 'u' && i + 5 < json.Length && IsHex4(json, i + 2))
                    {
                        output.Append(json, i, 6);
                        i += 5;
                        continue;
                    }

                    // Backslash followed by something JSON does not allow (\d, \., \s, \x ...).
                    // Keep the character and escape the backslash itself.
                    output.Append("\\\\");
                    Note("invalid_escape");
                    continue;
                }

                if (c == '"')
                {
                    var role = ClassifyQuote(json, i + 1, stringRole, containers);
                    if (role == QuoteRole.Closing)
                    {
                        inString = false;
                        lastSignificant = '"';
                        output.Append(c);
                        continue;
                    }

                    if (role == QuoteRole.ClosingBeforeMissingComma)
                    {
                        inString = false;
                        lastSignificant = ',';
                        output.Append(c);
                        output.Append(',');
                        MarkObjectExpectingKey(true);
                        Note("missing_comma");
                        continue;
                    }

                    output.Append("\\\"");
                    Note("unescaped_quote");
                    continue;
                }

                if (c < 0x20)
                {
                    output.Append(c switch
                    {
                        '\n' => "\\n",
                        '\r' => "\\r",
                        '\t' => "\\t",
                        '\b' => "\\b",
                        '\f' => "\\f",
                        _ => "\\u" + ((int)c).ToString("x4")
                    });
                    Note("raw_control_char");
                    continue;
                }

                output.Append(c);
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                output.Append(c);
                continue;
            }

            var startsValue = c is '"' or '{' or '[' or '-' or 't' or 'f' or 'n' || char.IsAsciiDigit(c);
            if (startsValue && NeedsSeparator(lastSignificant))
            {
                // "a": 1 <newline> "b": 2   or   } {   inside an array: the comma is missing.
                output.Append(',');
                MarkObjectExpectingKey(true);
                Note("missing_comma");
            }

            if (c == '"')
            {
                stringRole = containers.Count == 0
                    ? StringRole.RootValue
                    : containers[^1].Kind == ContainerKind.Array
                        ? StringRole.ArrayElement
                        : containers[^1].ExpectingKey
                            ? StringRole.ObjectKey
                            : StringRole.ObjectValue;
                inString = true;
                output.Append(c);
                continue;
            }

            if (c == '-' || char.IsAsciiDigit(c))
            {
                var start = i;
                var cursor = i;
                if (json[cursor] == '-')
                {
                    cursor++;
                }

                var digitsStart = cursor;
                while (cursor < json.Length && char.IsAsciiDigit(json[cursor]))
                {
                    cursor++;
                }

                var integerPart = json[digitsStart..cursor];
                if (integerPart.Length > 1 && integerPart[0] == '0')
                {
                    var trimmed = integerPart.TrimStart('0');
                    output.Append(json, start, digitsStart - start).Append(trimmed.Length == 0 ? "0" : trimmed);
                    Note("leading_zero");
                }
                else
                {
                    output.Append(json, start, cursor - start);
                }

                // Fraction and exponent belong to the same token; copy them verbatim so
                // 0.05 is never mistaken for a leading-zero integer.
                var tailStart = cursor;
                if (cursor < json.Length && json[cursor] == '.')
                {
                    cursor++;
                    while (cursor < json.Length && char.IsAsciiDigit(json[cursor]))
                    {
                        cursor++;
                    }
                }

                if (cursor < json.Length && (json[cursor] == 'e' || json[cursor] == 'E'))
                {
                    var exponent = cursor + 1;
                    if (exponent < json.Length && (json[exponent] == '+' || json[exponent] == '-'))
                    {
                        exponent++;
                    }

                    if (exponent < json.Length && char.IsAsciiDigit(json[exponent]))
                    {
                        cursor = exponent;
                        while (cursor < json.Length && char.IsAsciiDigit(json[cursor]))
                        {
                            cursor++;
                        }
                    }
                }

                output.Append(json, tailStart, cursor - tailStart);
                lastSignificant = '0';
                i = cursor - 1;
                continue;
            }

            if (char.IsAsciiLetter(c))
            {
                // true / false / null (or garbage). Consume the whole word so the comma
                // heuristic sees the literal as one value token.
                var cursor = i;
                while (cursor < json.Length && char.IsAsciiLetter(json[cursor]))
                {
                    cursor++;
                }

                output.Append(json, i, cursor - i);
                lastSignificant = 'l';
                i = cursor - 1;
                continue;
            }

            if (c == '{')
            {
                containers.Add(new ContainerFrame(ContainerKind.Object, expectingKey: true));
            }
            else if (c == '[')
            {
                containers.Add(new ContainerFrame(ContainerKind.Array, expectingKey: false));
            }
            else if (c == '}')
            {
                if (containers.Count > 0 && containers[^1].Kind == ContainerKind.Object)
                {
                    containers.RemoveAt(containers.Count - 1);
                }
            }
            else if (c == ']')
            {
                if (containers.Count > 0 && containers[^1].Kind == ContainerKind.Array)
                {
                    containers.RemoveAt(containers.Count - 1);
                }
            }
            else if (c == ':')
            {
                MarkObjectExpectingKey(false);
            }
            else if (c == ',')
            {
                MarkObjectExpectingKey(true);
            }

            lastSignificant = c;
            output.Append(c);
        }

        if (inString)
        {
            output.Append('"');
            Note("unterminated_string");
        }

        return new RepairResult(output.ToString(), repairs);
    }

    private enum ContainerKind
    {
        Object,
        Array
    }

    private struct ContainerFrame(ContainerKind kind, bool expectingKey)
    {
        public ContainerKind Kind = kind;
        public bool ExpectingKey = expectingKey;
    }

    private enum StringRole
    {
        RootValue,
        ObjectKey,
        ObjectValue,
        ArrayElement
    }

    private enum QuoteRole
    {
        Closing,
        ClosingBeforeMissingComma,
        Inner
    }

    /// <summary>
    /// Decides whether a quote inside a string closes it using container- and grammar-aware
    /// lookahead. Inside an object value, a quote followed by <c>]</c> or <c>:</c> (e.g. C++
    /// <c>unary_functions_["fact"]</c>), by <c>,</c> + non-key prose (e.g.
    /// <c>printf("%s", fmt)</c>), or by <c>}</c> + non-JSON code (e.g. <c>{"a"};</c>) is an
    /// unescaped inner quote rather than the end of the JSON string.
    /// </summary>
    private static QuoteRole ClassifyQuote(
        string json,
        int index,
        StringRole stringRole,
        List<ContainerFrame> containers)
    {
        index = SkipWhitespaceAndComments(json, index);
        if (index >= json.Length)
        {
            return QuoteRole.Closing;
        }

        var next = json[index];
        switch (stringRole)
        {
            case StringRole.ObjectKey:
                return next == ':' ? QuoteRole.Closing : QuoteRole.Inner;

            case StringRole.ObjectValue:
                if (next == ',')
                {
                    return IsValidAfterObjectComma(json, index + 1, containers, containers.Count - 1)
                        ? QuoteRole.Closing
                        : QuoteRole.Inner;
                }

                if (next == '}')
                {
                    return IsValidAfterContainerClose(json, index + 1, containers, containers.Count - 2)
                        ? QuoteRole.Closing
                        : QuoteRole.Inner;
                }

                if (next == '"' && LooksLikePropertyKey(json, index))
                {
                    return QuoteRole.ClosingBeforeMissingComma;
                }

                return QuoteRole.Inner;

            case StringRole.ArrayElement:
                if (next == ',')
                {
                    return IsValidAfterArrayComma(json, index + 1, containers, containers.Count - 1)
                        ? QuoteRole.Closing
                        : QuoteRole.Inner;
                }

                if (next == ']')
                {
                    return IsValidAfterContainerClose(json, index + 1, containers, containers.Count - 2)
                        ? QuoteRole.Closing
                        : QuoteRole.Inner;
                }

                if (next == '{' && LooksLikeObjectAfterValue(json, index))
                {
                    return QuoteRole.ClosingBeforeMissingComma;
                }

                return QuoteRole.Inner;

            default:
                return QuoteRole.Inner;
        }
    }

    private static bool IsValidAfterObjectComma(string json, int index, List<ContainerFrame> containers, int objectDepth)
    {
        index = SkipWhitespaceAndComments(json, index);
        if (index >= json.Length)
        {
            return true;
        }

        var next = json[index];
        if (next == '"' && LooksLikePropertyKey(json, index))
        {
            return true;
        }

        if (next == '}')
        {
            return IsValidAfterContainerClose(json, index + 1, containers, objectDepth - 1);
        }

        return false;
    }

    private static bool IsValidAfterArrayComma(string json, int index, List<ContainerFrame> containers, int arrayDepth)
    {
        index = SkipWhitespaceAndComments(json, index);
        if (index >= json.Length)
        {
            return true;
        }

        var next = json[index];
        if (next == ']')
        {
            return IsValidAfterContainerClose(json, index + 1, containers, arrayDepth - 1);
        }

        if (next is '"' or '{' or '[')
        {
            return true;
        }

        if (next == '-' || char.IsAsciiDigit(next))
        {
            var end = ConsumeJsonNumber(json, index);
            if (end <= index)
            {
                return false;
            }

            end = SkipWhitespaceAndComments(json, end);
            return end >= json.Length || json[end] is ',' or ']';
        }

        if (MatchesJsonLiteral(json, index, "true", out var literalEnd)
            || MatchesJsonLiteral(json, index, "false", out literalEnd)
            || MatchesJsonLiteral(json, index, "null", out literalEnd))
        {
            literalEnd = SkipWhitespaceAndComments(json, literalEnd);
            return literalEnd >= json.Length || json[literalEnd] is ',' or ']';
        }

        return false;
    }

    private static bool IsValidAfterContainerClose(string json, int index, List<ContainerFrame> containers, int parentDepth)
    {
        index = SkipWhitespaceAndComments(json, index);
        if (index >= json.Length)
        {
            return true;
        }

        if (parentDepth < 0)
        {
            return false;
        }

        var next = json[index];
        if (containers[parentDepth].Kind == ContainerKind.Object)
        {
            if (next == ',')
            {
                return IsValidAfterObjectComma(json, index + 1, containers, parentDepth);
            }

            if (next == '}')
            {
                return IsValidAfterContainerClose(json, index + 1, containers, parentDepth - 1);
            }

            return next == '"' && LooksLikePropertyKey(json, index);
        }

        if (next == ',')
        {
            return IsValidAfterArrayComma(json, index + 1, containers, parentDepth);
        }

        if (next == ']')
        {
            return IsValidAfterContainerClose(json, index + 1, containers, parentDepth - 1);
        }

        return next == '{' && LooksLikeObjectAfterValue(json, index);
    }

    private static int SkipWhitespaceAndComments(string json, int index)
    {
        while (index < json.Length)
        {
            if (char.IsWhiteSpace(json[index]))
            {
                index++;
                continue;
            }

            if (index + 1 < json.Length && json[index] == '/')
            {
                if (json[index + 1] == '/')
                {
                    index += 2;
                    while (index < json.Length && json[index] != '\n')
                    {
                        index++;
                    }

                    continue;
                }

                if (json[index + 1] == '*')
                {
                    var close = json.IndexOf("*/", index + 2, StringComparison.Ordinal);
                    index = close < 0 ? json.Length : close + 2;
                    continue;
                }
            }

            break;
        }

        return index;
    }

    private static int ConsumeJsonNumber(string json, int index)
    {
        var cursor = index;
        if (cursor < json.Length && json[cursor] == '-')
        {
            cursor++;
        }

        var digitsStart = cursor;
        while (cursor < json.Length && char.IsAsciiDigit(json[cursor]))
        {
            cursor++;
        }

        if (cursor == digitsStart)
        {
            return index;
        }

        if (cursor < json.Length && json[cursor] == '.')
        {
            cursor++;
            while (cursor < json.Length && char.IsAsciiDigit(json[cursor]))
            {
                cursor++;
            }
        }

        if (cursor < json.Length && (json[cursor] == 'e' || json[cursor] == 'E'))
        {
            var exp = cursor + 1;
            if (exp < json.Length && (json[exp] == '+' || json[exp] == '-'))
            {
                exp++;
            }

            if (exp < json.Length && char.IsAsciiDigit(json[exp]))
            {
                cursor = exp;
                while (cursor < json.Length && char.IsAsciiDigit(json[cursor]))
                {
                    cursor++;
                }
            }
        }

        return cursor;
    }

    private static bool MatchesJsonLiteral(string json, int index, string literal, out int end)
    {
        end = index;
        if (index + literal.Length > json.Length
            || !json.AsSpan(index, literal.Length).SequenceEqual(literal.AsSpan()))
        {
            return false;
        }

        var after = index + literal.Length;
        if (after < json.Length && (char.IsAsciiLetterOrDigit(json[after]) || json[after] == '_'))
        {
            return false;
        }

        end = after;
        return true;
    }

    private static bool LooksLikePropertyKey(string json, int quoteIndex)
    {
        var cursor = quoteIndex + 1;
        var length = 0;
        while (cursor < json.Length && json[cursor] != '"' && json[cursor] != '\n' && json[cursor] != '\r' && length < 80)
        {
            cursor++;
            length++;
        }

        if (cursor >= json.Length || json[cursor] != '"' || length == 0)
        {
            return false;
        }

        cursor = SkipWhitespaceAndComments(json, cursor + 1);
        return cursor < json.Length && json[cursor] == ':';
    }

    private static bool LooksLikeObjectAfterValue(string json, int braceIndex)
    {
        var cursor = SkipWhitespaceAndComments(json, braceIndex + 1);
        return cursor < json.Length && json[cursor] == '"' && LooksLikePropertyKey(json, cursor);
    }

    // A value token directly after a closed string, closed container, number, or literal
    // means a comma was dropped. ':' , '{' '[' and ',' legitimately precede values.
    private static bool NeedsSeparator(char lastSignificant)
        => lastSignificant is '"' or '}' or ']' or '0' or 'l';

    private static bool IsHex4(string json, int index)
    {
        for (var offset = 0; offset < 4; offset++)
        {
            if (!char.IsAsciiHexDigit(json[index + offset]))
            {
                return false;
            }
        }

        return true;
    }
}
