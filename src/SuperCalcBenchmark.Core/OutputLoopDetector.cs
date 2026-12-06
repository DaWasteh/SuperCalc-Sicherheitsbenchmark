using System.Text.RegularExpressions;

namespace SuperCalcBenchmark.Core;

public sealed record RepetitionCandidate(string Kind, string Snippet, int Occurrences);

public sealed record OutputLoopDiagnostics(
    bool HasSuspectedLoop,
    string Summary,
    IReadOnlyList<RepetitionCandidate> Repetitions);

public static partial class OutputLoopDetector
{
    private const int MaxSnippetLength = 260;
    private const int MinimumRepeatedLineLength = 120;
    private const int MinimumRepeatedParagraphLength = 100;
    private const int ShingleSize = 24;
    private const int ShingleStride = 8;
    private const int MinimumRunawayListItems = 36;
    private const int MinimumRunawayListNumber = 30;
    private const int MinimumRepeatedTopicOccurrences = 3;
    private const int MinimumRepeatedTopicHeadings = 10;
    public const int DefaultStreamingWindowChars = 32_768;
    private const int MaxSuffixCyclePeriod = 1_200;
    private const int MinShortLineLength = 3;
    private const int ContentShortLineSpamCount = 40;
    private const int ExtremeReasoningLineMinLength = 80;
    private const int ExtremeReasoningLineOccurrences = 16;
    private const int ExtremeReasoningShortLineSpamCount = 80;

    private static readonly HashSet<string> TopicStopWords = new(StringComparer.Ordinal)
    {
        "about", "across", "again", "against", "also", "because", "before", "being", "between", "could", "from", "have", "into", "more", "over", "same", "should", "than", "then", "their", "there", "these", "this", "through", "under", "were", "when", "where", "which", "while", "with", "without", "would",
        "assessment", "challenge", "classification", "comprehensive", "concern", "confidence", "coverage", "critical", "detailed", "documentation", "enhanced", "enhancement", "evidence", "evolution", "finding", "findings", "framework", "function", "hardening", "immediate", "impact", "improvement", "issue", "location", "mechanism", "methodical", "mitigation", "neutralization", "optimization", "potential", "precision", "prevention", "prioritization", "recommendation", "refinement", "remediation", "resilience", "review", "risk", "security", "severity", "strategy", "system", "systematic", "systemic", "targeted", "technical", "transformation", "trigger", "vulnerability"
    };

    private static readonly HashSet<string> FindingMetadataHeadings = new(StringComparer.Ordinal)
    {
        "confidence", "constraint checklist", "constraint checklist & confidence score", "cwe", "description", "double check line numbers", "evidence", "file", "fix", "function", "impact", "json structure", "key areas to check", "line", "line end", "line start", "line-by-line analysis", "lines", "location", "mental checklist", "mental sandbox", "recommendation", "schema", "severity", "source", "title", "trigger", "type"
    };

    private sealed record ListHeading(int? Number, string Title);

    public static OutputLoopDiagnostics Analyze(string? text, int maxCandidates = 5)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new OutputLoopDiagnostics(false, "empty output", Array.Empty<RepetitionCandidate>());
        }

        var candidates = new List<RepetitionCandidate>();
        AddRepeatedLines(text, candidates);
        AddRepeatedParagraphs(text, candidates);
        AddRepeatedWordShingles(text, candidates);
        AddRepeatedEnumeratedTopics(text, candidates);
        AddConsecutiveSuffixCycle(text, minRepeats: 8, minTotalChars: 480, minShortTokenRepeats: 80, candidates);
        AddRepeatedShortLines(text, minimumOccurrences: ContentShortLineSpamCount, minimumDominanceRatio: 0.60, candidates);

        var ordered = candidates
            .GroupBy(candidate => $"{candidate.Kind}\n{candidate.Snippet}", StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(candidate => candidate.Occurrences).First())
            .OrderByDescending(candidate => CandidateWeight(candidate))
            .ThenBy(candidate => candidate.Kind, StringComparer.Ordinal)
            .Take(Math.Max(1, maxCandidates))
            .ToList();

        var suspected = ordered.Any(IsStrongCandidate)
            || (text.Length >= 20_000 && ordered.Any(candidate => candidate.Occurrences >= 3 && candidate.Snippet.Length >= 100));

        var summary = BuildSummary(text, ordered, suspected);
        return new OutputLoopDiagnostics(suspected, summary, ordered);
    }

    /// <summary>
    /// Constant-time (O(window)) live analysis over the trailing portion of a growing stream.
    /// Avoids O(N^2) allocations and regex scans on multi-hundred-kilobyte outputs.
    /// </summary>
    public static OutputLoopDiagnostics AnalyzeStreamingWindow(string? text, int maxWindowChars = DefaultStreamingWindowChars, int maxCandidates = 5)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new OutputLoopDiagnostics(false, "empty output", Array.Empty<RepetitionCandidate>());
        }

        var window = SliceTail(text, maxWindowChars);
        return Analyze(window, maxCandidates);
    }

    /// <summary>
    /// Ultra-conservative loop detector dedicated to live <c>reasoning_content</c> (thinking).
    /// Legitimate reasoning models frequently revisit bounded checklists or re-verify candidate
    /// lists several times; this method ignores moderate repetition and only flags unambiguous
    /// degenerate loops (e.g. verbatim back-to-back cycles or >=16 identical long lines in 32 KB).
    /// </summary>
    public static OutputLoopDiagnostics AnalyzeExtremeReasoningLoop(string? text, int maxWindowChars = DefaultStreamingWindowChars, int maxCandidates = 3)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return new OutputLoopDiagnostics(false, "empty output", Array.Empty<RepetitionCandidate>());
        }

        var window = SliceTail(text, maxWindowChars);
        var candidates = new List<RepetitionCandidate>();

        // 1. Exact back-to-back periodic cycle at the tail of the stream.
        AddConsecutiveSuffixCycle(window, minRepeats: 16, minTotalChars: 2_400, minShortTokenRepeats: 200, candidates);

        // 2. Identical normalized long line repeated >= 16 times inside the trailing 32 KB window.
        var longLines = window.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .Select(NormalizeWhitespace)
            .Where(line => line.Length >= ExtremeReasoningLineMinLength);
        AddGroupedCandidates(longLines, "extreme repeated thinking line", ExtremeReasoningLineOccurrences, candidates);

        // 3. Identical paragraph (>= 100 chars) repeated >= 12 times inside the trailing 32 KB window.
        var paragraphs = ParagraphSplitter().Split(window)
            .Select(NormalizeWhitespace)
            .Where(paragraph => paragraph.Length >= MinimumRepeatedParagraphLength);
        AddGroupedCandidates(paragraphs, "extreme repeated thinking paragraph", minimumOccurrences: 12, candidates);

        // 4. Short-line spam dominating >= 60% of trailing lines (>= 80 identical lines).
        AddRepeatedShortLines(SliceTail(window, 16_384), ExtremeReasoningShortLineSpamCount, minimumDominanceRatio: 0.60, candidates);

        var ordered = candidates
            .GroupBy(candidate => $"{candidate.Kind}\n{candidate.Snippet}", StringComparer.Ordinal)
            .Select(group => group.OrderByDescending(candidate => candidate.Occurrences).First())
            .OrderByDescending(CandidateWeight)
            .Take(Math.Max(1, maxCandidates))
            .ToList();

        var suspected = ordered.Count > 0;
        var summary = BuildSummary(window, ordered, suspected);
        return new OutputLoopDiagnostics(suspected, summary, ordered);
    }

    public static string SliceTail(string text, int maxWindowChars)
    {
        if (maxWindowChars <= 0 || text.Length <= maxWindowChars)
        {
            return text;
        }

        return text[^maxWindowChars..];
    }

    private static void AddRepeatedLines(string text, List<RepetitionCandidate> candidates)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .Select(NormalizeWhitespace)
            .Where(line => line.Length >= MinimumRepeatedLineLength);

        AddGroupedCandidates(lines, "repeated line", minimumOccurrences: 4, candidates);
    }

    private static void AddRepeatedParagraphs(string text, List<RepetitionCandidate> candidates)
    {
        var paragraphs = ParagraphSplitter().Split(text)
            .Select(NormalizeWhitespace)
            .Where(paragraph => paragraph.Length >= MinimumRepeatedParagraphLength);

        AddGroupedCandidates(paragraphs, "repeated paragraph", minimumOccurrences: 3, candidates);
    }

    private static void AddRepeatedWordShingles(string text, List<RepetitionCandidate> candidates)
    {
        var tokens = Tokenizer().Matches(text)
            .Select(match => match.Value.ToLowerInvariant())
            .ToList();

        if (tokens.Count < ShingleSize * 2)
        {
            return;
        }

        var shingles = new Dictionary<string, int>(StringComparer.Ordinal);
        var tokenArray = tokens.ToArray();
        for (var index = 0; index <= tokenArray.Length - ShingleSize; index += ShingleStride)
        {
            var shingle = string.Join(' ', tokenArray, index, ShingleSize);
            shingles[shingle] = shingles.TryGetValue(shingle, out var count) ? count + 1 : 1;
        }

        foreach (var group in shingles.Where(pair => pair.Value >= 6))
        {
            candidates.Add(new RepetitionCandidate("repeated 24-token span", Truncate(group.Key), group.Value));
        }
    }

    private static void AddConsecutiveSuffixCycle(
        string text,
        int minRepeats,
        int minTotalChars,
        int minShortTokenRepeats,
        List<RepetitionCandidate> candidates)
    {
        var trimmed = text.TrimEnd();
        if (trimmed.Length < Math.Min(minTotalChars, minShortTokenRepeats))
        {
            return;
        }

        var tail = trimmed.Length > 16_384 ? trimmed.AsSpan(trimmed.Length - 16_384) : trimmed.AsSpan();
        var maxPeriod = Math.Min(MaxSuffixCyclePeriod, tail.Length / 4);
        var bestPeriod = 0;
        var bestRepeats = 0;
        var bestCovered = 0;

        for (var period = 1; period <= maxPeriod; period++)
        {
            // Fast mismatch reject on the last and first character of the candidate period.
            var lastIdx = tail.Length - 1;
            if (tail[lastIdx] != tail[lastIdx - period] || tail[lastIdx - period + 1] != tail[lastIdx - (2 * period) + 1])
            {
                continue;
            }

            var unit = tail.Slice(tail.Length - period, period);
            var repeats = 1;
            var cursor = tail.Length - (2 * period);
            while (cursor >= 0 && tail.Slice(cursor, period).SequenceEqual(unit))
            {
                repeats++;
                cursor -= period;
            }

            var requiredRepeats = period < 16 ? Math.Max(minRepeats, minShortTokenRepeats) : minRepeats;
            var covered = repeats * period;
            if (repeats < requiredRepeats)
            {
                continue;
            }

            if (period >= 16 && covered < minTotalChars)
            {
                continue;
            }

            if (period < 16 && covered < Math.Min(minTotalChars, minShortTokenRepeats))
            {
                continue;
            }

            // Ignore pure whitespace repetitions (handled cleanly by trimming / normal padding).
            var hasNonWhitespace = false;
            for (var k = 0; k < unit.Length; k++)
            {
                if (!char.IsWhiteSpace(unit[k]))
                {
                    hasNonWhitespace = true;
                    break;
                }
            }

            if (!hasNonWhitespace)
            {
                continue;
            }

            if (covered > bestCovered || (covered == bestCovered && period < bestPeriod))
            {
                bestPeriod = period;
                bestRepeats = repeats;
                bestCovered = covered;
                // Shortest strong cycle covering most of the tail is already unambiguous.
                if (bestCovered >= tail.Length * 3 / 4)
                {
                    break;
                }
            }
        }

        if (bestPeriod > 0)
        {
            var snippet = Truncate(tail.Slice(tail.Length - bestPeriod, bestPeriod).ToString());
            if (snippet.Length > 0)
            {
                candidates.Add(new RepetitionCandidate("consecutive suffix cycle", snippet, bestRepeats));
            }
        }
    }

    private static void AddRepeatedShortLines(
        string text,
        int minimumOccurrences,
        double minimumDominanceRatio,
        List<RepetitionCandidate> candidates)
    {
        var nonEmptyLines = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n')
            .Select(NormalizeWhitespace)
            .Where(line => line.Length >= MinShortLineLength)
            .ToList();

        if (nonEmptyLines.Count < minimumOccurrences)
        {
            return;
        }

        var top = nonEmptyLines
            .GroupBy(line => line, StringComparer.Ordinal)
            .Select(group => (Line: group.Key, Count: group.Count()))
            .OrderByDescending(entry => entry.Count)
            .FirstOrDefault();

        if (top.Count >= minimumOccurrences
            && (top.Count / (double)nonEmptyLines.Count) >= minimumDominanceRatio
            && !IsBenignStructuralLine(top.Line))
        {
            candidates.Add(new RepetitionCandidate("repeated short line spam", Truncate(top.Line), top.Count));
        }
    }

    private static bool IsBenignStructuralLine(string line)
        => line.All(ch => ch is '-' or '=' or '*' or '#' or '_');

    private static void AddGroupedCandidates(
        IEnumerable<string> snippets,
        string kind,
        int minimumOccurrences,
        List<RepetitionCandidate> candidates)
    {
        foreach (var group in snippets.GroupBy(snippet => snippet, StringComparer.Ordinal).Where(group => group.Count() >= minimumOccurrences))
        {
            candidates.Add(new RepetitionCandidate(kind, Truncate(group.Key), group.Count()));
        }
    }

    private static void AddRepeatedEnumeratedTopics(string text, List<RepetitionCandidate> candidates)
    {
        var headings = ExtractListHeadings(text);
        if (headings.Count == 0)
        {
            return;
        }

        var maxNumber = headings
            .Where(heading => heading.Number.HasValue)
            .Select(heading => heading.Number!.Value)
            .DefaultIfEmpty(0)
            .Max();

        var eligibleHeadings = SelectRunawayEligibleHeadings(headings, maxNumber);
        if (eligibleHeadings.Count == 0)
        {
            return;
        }

        var headingTopics = eligibleHeadings
            .Select(heading => ExtractTopicKeys(heading.Title).ToHashSet(StringComparer.Ordinal))
            .Where(topics => topics.Count > 0)
            .ToList();

        if (headingTopics.Count == 0)
        {
            return;
        }

        var topicCounts = headingTopics
            .SelectMany(topics => topics)
            .GroupBy(topic => topic, StringComparer.Ordinal)
            .Select(group => new { Topic = group.Key, Count = group.Count() })
            .Where(topic => topic.Count >= MinimumRepeatedTopicOccurrences)
            .OrderByDescending(topic => topic.Count)
            .ThenBy(topic => topic.Topic, StringComparer.Ordinal)
            .ToList();

        if (topicCounts.Count == 0)
        {
            return;
        }

        var repeatedTopicSet = topicCounts.Select(topic => topic.Topic).ToHashSet(StringComparer.Ordinal);
        var repeatedTopicHeadingCount = headingTopics.Count(topics => topics.Overlaps(repeatedTopicSet));
        if (repeatedTopicHeadingCount < MinimumRepeatedTopicHeadings)
        {
            return;
        }

        var snippet = string.Join(", ", topicCounts.Take(8).Select(topic => topic.Topic));
        candidates.Add(new RepetitionCandidate("runaway enumerated topic cycle", snippet, repeatedTopicHeadingCount));
    }

    private static IReadOnlyList<ListHeading> SelectRunawayEligibleHeadings(IReadOnlyList<ListHeading> headings, int maxNumber)
    {
        // Reasoning models often build several bounded numbered lists (checklist,
        // candidate findings, final selection, mental sandbox) and naturally repeat
        // the same vulnerability topics. That is progress, not a runaway list. Only
        // treat numbered headings as a runaway cycle when the numbering itself grows
        // past the threshold. Bullet-only loops still use the aggregate item count.
        if (maxNumber >= MinimumRunawayListNumber)
        {
            return headings.Where(heading => heading.Number.HasValue).ToList();
        }

        var bulletHeadings = headings.Where(heading => !heading.Number.HasValue).ToList();
        return bulletHeadings.Count >= MinimumRunawayListItems
            ? bulletHeadings
            : [];
    }

    private static List<ListHeading> ExtractListHeadings(string text)
    {
        var headings = new List<ListHeading>();
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n');

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var numberedMatch = NumberedHeading().Match(line);
            int? number = null;
            string rest;
            if (numberedMatch.Success)
            {
                rest = numberedMatch.Groups["rest"].Value;
                if (int.TryParse(numberedMatch.Groups["number"].Value, out var parsedNumber))
                {
                    number = parsedNumber;
                }
            }
            else
            {
                var bulletMatch = BulletHeading().Match(line);
                if (!bulletMatch.Success)
                {
                    continue;
                }

                rest = bulletMatch.Groups["rest"].Value;
            }

            var title = ExtractHeadingTitle(rest);
            if (title.Length >= 3 && !LooksLikeJsonOrSchemaLine(title) && !LooksLikeFindingMetadataHeading(title))
            {
                headings.Add(new ListHeading(number, title));
            }
        }

        return headings;
    }

    private static string ExtractHeadingTitle(string rest)
    {
        var value = rest.Trim();
        var boldMatch = BoldTitle().Match(value);
        if (boldMatch.Success)
        {
            return NormalizeWhitespace(boldMatch.Groups["title"].Value.Trim());
        }

        value = value.Trim('*', '`', '_', ' ', '\t');
        var separator = FindTitleSeparator(value);
        if (separator > 0)
        {
            value = value[..separator];
        }

        value = NormalizeWhitespace(value);
        return value.Length <= MaxSnippetLength ? value : value[..MaxSnippetLength];
    }

    private static int FindTitleSeparator(string value)
    {
        var candidates = new[]
        {
            value.IndexOf(':', StringComparison.Ordinal),
            value.IndexOf(" — ", StringComparison.Ordinal),
            value.IndexOf(" – ", StringComparison.Ordinal),
            value.IndexOf(" - ", StringComparison.Ordinal)
        };

        return candidates
            .Where(index => index > 0 && index <= 160)
            .DefaultIfEmpty(-1)
            .Min();
    }

    private static bool LooksLikeJsonOrSchemaLine(string title)
    {
        var trimmed = title.TrimStart();
        return trimmed.StartsWith('{')
            || trimmed.StartsWith('}')
            || trimmed.StartsWith('[')
            || trimmed.StartsWith(']')
            || trimmed.StartsWith('"')
            || trimmed.Contains("\":", StringComparison.Ordinal);
    }

    private static bool LooksLikeFindingMetadataHeading(string title)
    {
        var normalized = NormalizeWhitespace(title)
            .Trim('`', '*', '_', ' ', '\t')
            .ToLowerInvariant();

        return FindingMetadataHeadings.Contains(normalized)
            || normalized.StartsWith("line ", StringComparison.Ordinal)
            || normalized.StartsWith("lines ", StringComparison.Ordinal)
            || normalized.StartsWith("cwe-", StringComparison.Ordinal)
            || normalized.StartsWith("cwe ", StringComparison.Ordinal);
    }

    private static IEnumerable<string> ExtractTopicKeys(string title)
    {
        foreach (Match match in TopicTokenizer().Matches(title))
        {
            var topic = NormalizeTopicToken(match.Value);
            if (topic.Length >= 5 && !TopicStopWords.Contains(topic))
            {
                yield return topic;
            }
        }
    }

    private static string NormalizeTopicToken(string value)
    {
        var token = value.Trim('_', '-', '.', ':', '/', '\\').ToLowerInvariant();
        if (token.Any(char.IsDigit))
        {
            return string.Empty;
        }

        if (token.EndsWith("ies", StringComparison.Ordinal) && token.Length > 5)
        {
            token = token[..^3] + "y";
        }
        else if (token.EndsWith("sses", StringComparison.Ordinal) && token.Length > 6)
        {
            token = token[..^2];
        }
        else if (token.EndsWith('s') && token.Length > 5)
        {
            token = token[..^1];
        }

        return token;
    }

    private static string BuildSummary(string text, IReadOnlyList<RepetitionCandidate> ordered, bool suspected)
    {
        var textInfo = $"{text.Length:N0} chars";
        if (ordered.Count == 0)
        {
            return $"No repeated loop-sized segments found ({textInfo}).";
        }

        var top = ordered[0];
        var prefix = suspected ? "Suspected loop" : "Repetition observed, below loop threshold";
        return $"{prefix}: {top.Kind} x{top.Occurrences} ({textInfo}).";
    }

    private static bool IsStrongCandidate(RepetitionCandidate candidate)
    {
        return candidate.Kind switch
        {
            "repeated line" => candidate.Occurrences >= 4 && candidate.Snippet.Length >= 120,
            "repeated paragraph" => candidate.Occurrences >= 3 && candidate.Snippet.Length >= 140,
            "repeated 24-token span" => candidate.Occurrences >= 6 && candidate.Snippet.Length >= 140,
            "runaway enumerated topic cycle" => candidate.Occurrences >= MinimumRepeatedTopicHeadings,
            "consecutive suffix cycle" => candidate.Occurrences >= 8,
            "repeated short line spam" => candidate.Occurrences >= ContentShortLineSpamCount,
            "extreme repeated thinking line" => candidate.Occurrences >= ExtremeReasoningLineOccurrences,
            "extreme repeated thinking paragraph" => candidate.Occurrences >= 12,
            _ => candidate.Occurrences >= 6 && candidate.Snippet.Length >= 140
        };
    }

    private static int CandidateWeight(RepetitionCandidate candidate)
    {
        return candidate.Occurrences * Math.Min(candidate.Snippet.Length, MaxSnippetLength);
    }

    private static string NormalizeWhitespace(string value)
    {
        return WhitespaceNormalizer().Replace(value.Trim(), " ");
    }

    private static string Truncate(string value)
    {
        var normalized = NormalizeWhitespace(value);
        return normalized.Length <= MaxSnippetLength
            ? normalized
            : normalized[..MaxSnippetLength] + "…";
    }

    [GeneratedRegex(@"(?:\r?\n\s*){2,}", RegexOptions.CultureInvariant)]
    private static partial Regex ParagraphSplitter();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceNormalizer();

    [GeneratedRegex(@"[\p{L}\p{N}_#.:/\\-]+|[{}\[\](),;:=+*<>-]", RegexOptions.CultureInvariant)]
    private static partial Regex Tokenizer();

    [GeneratedRegex(@"^\s*(?<number>\d{1,4})[.)]\s+(?<rest>.+?)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex NumberedHeading();

    [GeneratedRegex(@"^\s*[-*+]\s+(?<rest>.+?)\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex BulletHeading();

    [GeneratedRegex(@"^\*{1,2}(?<title>[^*]{3,160})\*{1,2}", RegexOptions.CultureInvariant)]
    private static partial Regex BoldTitle();

    [GeneratedRegex(@"\p{L}[\p{L}\p{N}_-]*", RegexOptions.CultureInvariant)]
    private static partial Regex TopicTokenizer();
}
