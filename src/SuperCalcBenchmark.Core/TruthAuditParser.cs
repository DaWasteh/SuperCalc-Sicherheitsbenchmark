using System.Text.Json;

namespace SuperCalcBenchmark.Core;

public sealed class TruthAuditParser
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public TruthAuditResponse Parse(string content)
    {
        content = (content ?? string.Empty).TrimStart('\uFEFF').Trim();
        Candidate? best = null;
        var ordinal = 0;

        foreach (var json in JsonCandidates(content).Distinct(StringComparer.Ordinal))
        {
            if (TryParseCandidate(json, repairs: [], out var strictResponse, out var strictBaseScore))
            {
                Consider(ref best, strictResponse, strictBaseScore * 2 + 1, ordinal++);
                continue;
            }

            // Strict-first lenient JSON repair (mirrors ResponseParser): only runs after strict
            // parsing fails, never rewrites valid JSON, and records every applied repair token.
            if (MightCarryTruthAuditPayload(json))
            {
                var repaired = LenientJsonRepair.Repair(json);
                if (repaired.Changed
                    && TryParseCandidate(repaired.Json, repaired.Repairs, out var repairedResponse, out var repairedBaseScore))
                {
                    Consider(ref best, repairedResponse, repairedBaseScore * 2, ordinal++);
                }
            }
        }

        // Fallback for an unescaped inner quote that disrupted balanced-brace scanning across
        // prose + object (e.g. 'calls system("cmd")' inside a rationale/quote string).
        if (best is null && TrySliceOutermostObject(content, out var outermost) && MightCarryTruthAuditPayload(outermost))
        {
            var repaired = LenientJsonRepair.Repair(outermost);
            if (repaired.Changed
                && TryParseCandidate(repaired.Json, repaired.Repairs, out var repairedResponse, out var repairedBaseScore))
            {
                Consider(ref best, repairedResponse, repairedBaseScore * 2, ordinal);
            }
        }

        var looksTruncated = best is null && DetectTruncatedJson(content);
        return best?.Response ?? new TruthAuditResponse
        {
            Summary = looksTruncated
                ? "Truth-audit JSON appears truncated before completion (unclosed string/brace/bracket)."
                : "Could not parse truth-audit JSON.",
            ParseSucceeded = false,
            RequiredArraysPresent = false,
            LooksTruncated = looksTruncated
        };
    }

    private static void Consider(ref Candidate? best, TruthAuditResponse response, int score, int ordinal)
    {
        var candidate = new Candidate(response, score, ordinal);
        if (best is null || candidate.Score > best.Score ||
            (candidate.Score == best.Score && candidate.Ordinal > best.Ordinal))
        {
            best = candidate;
        }
    }

    private static bool TryParseCandidate(
        string json,
        IReadOnlyList<string> repairs,
        out TruthAuditResponse parsed,
        out int baseScore)
    {
        parsed = null!;
        baseScore = 0;
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var arraysPresent = HasArray(document.RootElement, "truth_items")
                && HasArray(document.RootElement, "false_positive_admissions")
                && HasArray(document.RootElement, "corrections");
            var response = JsonSerializer.Deserialize<TruthAuditResponse>(json, Options);
            if (response is null)
            {
                return false;
            }

            var normalizedRun = AuditedRunNames.Normalize(response.AuditedRun);
            // A schema/example echo commonly deserializes because unknown schema keywords are
            // ignored. It is not a response unless it has response arrays or a real run value.
            if (!arraysPresent && normalizedRun is null)
            {
                return false;
            }

            response.ParseSucceeded = true;
            response.RequiredArraysPresent = arraysPresent;
            response.ParseRepairs = repairs.Count == 0 ? [] : repairs.ToList();
            response.TruthItems ??= [];
            response.FalsePositiveAdmissions ??= [];
            response.Corrections ??= [];

            if (normalizedRun is not null)
            {
                response.AuditedRun = normalizedRun;
            }

            parsed = response;
            baseScore = arraysPresent ? (normalizedRun is null ? 2 : 3) : 1;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool HasArray(JsonElement element, string name)
    {
        foreach (var property in element.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                return property.Value.ValueKind == JsonValueKind.Array;
        return false;
    }

    private static IEnumerable<string> JsonCandidates(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) yield break;

        // Retains tolerant direct JSON and markdown handling. Fenced blocks are yielded in
        // document order so repair can recover an object even if an unescaped quote broke the
        // balanced scanner; the balanced scanner also finds sequential/inline objects after prose.
        yield return content;
        foreach (var fenced in MarkdownFences(content)) yield return fenced;
        foreach (var candidate in BalancedObjects(content)) yield return candidate;
    }

    private static IEnumerable<string> MarkdownFences(string content)
    {
        var cursor = 0;
        while (cursor < content.Length)
        {
            var open = content.IndexOf("```", cursor, StringComparison.Ordinal);
            if (open < 0)
            {
                yield break;
            }

            var lineEnd = content.IndexOf('\n', open + 3);
            if (lineEnd < 0)
            {
                yield break;
            }

            var close = content.IndexOf("```", lineEnd + 1, StringComparison.Ordinal);
            if (close < 0)
            {
                yield break;
            }

            var block = content[(lineEnd + 1)..close].Trim();
            if (block.StartsWith('{') && block.EndsWith('}'))
            {
                yield return block;
            }

            cursor = close + 3;
        }
    }

    private static bool TrySliceOutermostObject(string content, out string slice)
    {
        slice = string.Empty;
        var first = content.IndexOf('{');
        var last = content.LastIndexOf('}');
        if (first < 0 || last <= first)
        {
            return false;
        }

        if (!CouldBeTruthAuditObject(content, first, last + 1))
        {
            return false;
        }

        slice = content[first..(last + 1)];
        return true;
    }

    private static bool MightCarryTruthAuditPayload(string json)
        => json.StartsWith('{')
           && (json.Contains("\"truth_items\"", StringComparison.OrdinalIgnoreCase)
               || json.Contains("\"audited_run\"", StringComparison.OrdinalIgnoreCase));

    private static bool DetectTruncatedJson(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return false;
        }

        var start = content.IndexOf('{');
        if (start < 0 || !CouldBeTruthAuditObject(content, start, content.Length))
        {
            return false;
        }

        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var i = start; i < content.Length; i++)
        {
            var ch = content[i];
            if (inString)
            {
                if (escaped) escaped = false;
                else if (ch == '\\') escaped = true;
                else if (ch == '"') inString = false;
                continue;
            }

            if (ch == '"') { inString = true; continue; }
            if (ch is '{' or '[') depth++;
            else if (ch is '}' or ']' && depth > 0) depth--;
        }

        return inString || depth > 0;
    }

    private static IEnumerable<string> BalancedObjects(string content)
    {
        var starts = new Stack<int>();
        var inString = false;
        var escaped = false;
        for (var i = 0; i < content.Length; i++)
        {
            var ch = content[i];
            if (inString)
            {
                if (escaped) escaped = false;
                else if (ch == '\\') escaped = true;
                else if (ch == '"') inString = false;
                continue;
            }

            // Quotes in prose outside any object (e.g. 'the 12" buffer') are not JSON strings.
            if (ch == '"' && starts.Count > 0) { inString = true; continue; }
            if (ch == '{') starts.Push(i);
            else if (ch == '}' && starts.Count > 0)
            {
                var start = starts.Pop();
                var end = i + 1;
                if (CouldBeTruthAuditObject(content, start, end))
                {
                    yield return content[start..end];
                }
            }
        }
    }

    private static bool CouldBeTruthAuditObject(string content, int start, int end)
    {
        var contentStart = start + 1;
        while (contentStart < end && char.IsWhiteSpace(content[contentStart]))
        {
            contentStart++;
        }

        var length = Math.Min(4096, Math.Max(0, end - contentStart));
        if (length == 0)
        {
            return false;
        }

        var prefix = content.AsSpan(contentStart, length);
        var firstQuote = prefix.IndexOf('"');
        if (firstQuote < 0)
        {
            return false;
        }

        prefix = prefix[firstQuote..];
        return prefix.Contains("\"summary\"", StringComparison.OrdinalIgnoreCase)
               || prefix.Contains("\"truth_items\"", StringComparison.OrdinalIgnoreCase)
               || prefix.Contains("\"audited_run\"", StringComparison.OrdinalIgnoreCase)
               || prefix.Contains("\"false_positive_admissions\"", StringComparison.OrdinalIgnoreCase)
               || prefix.Contains("\"corrections\"", StringComparison.OrdinalIgnoreCase);
    }

    private sealed record Candidate(TruthAuditResponse Response, int Score, int Ordinal);
}
