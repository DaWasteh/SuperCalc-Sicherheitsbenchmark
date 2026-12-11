using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SuperCalcBenchmark.Core;

/// <summary>
/// Strictly non-scoring telemetry about a model's visible reasoning trace and thinking economics.
/// Designed to surface behavioral traits (grounding in source code, active self-checking/backtracking,
/// uncertainty signaling, overthinking vs efficiency, and reasoning-to-output retention) that
/// generalize beyond the SuperCalc benchmark itself.
/// </summary>
public sealed class ReasoningBehaviorMetrics
{
    [JsonPropertyName("hasReasoning")]
    public bool HasReasoning { get; set; }

    /// <summary>Fraction of completion tokens spent in reasoning (0..1).</summary>
    [JsonPropertyName("reasoningShare")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ReasoningShare { get; set; }

    /// <summary>Ratio of reasoning tokens to visible final-output tokens.</summary>
    [JsonPropertyName("reasoningToOutputRatio")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ReasoningToOutputRatio { get; set; }

    [JsonPropertyName("reasoningCharsPerToken")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ReasoningCharsPerToken { get; set; }

    [JsonPropertyName("outputCharsPerToken")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? OutputCharsPerToken { get; set; }

    /// <summary>Stage score per 1,000 reasoning tokens (thinking efficiency).</summary>
    [JsonPropertyName("scorePer1kReasoningTokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ScorePer1kReasoningTokens { get; set; }

    /// <summary>Average reasoning tokens invested per confirmed true positive.</summary>
    [JsonPropertyName("reasoningTokensPerTruePositive")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ReasoningTokensPerTruePositive { get; set; }

    [JsonPropertyName("paragraphCount")]
    public int ParagraphCount { get; set; }

    [JsonPropertyName("lineCount")]
    public int LineCount { get; set; }

    [JsonPropertyName("stepOrBulletCount")]
    public int StepOrBulletCount { get; set; }

    /// <summary>Explicit code/line/symbol references in the reasoning trace (grounding indicator).</summary>
    [JsonPropertyName("codeReferenceCount")]
    public int CodeReferenceCount { get; set; }

    /// <summary>Self-verification / backtracking / course-correction markers in reasoning.</summary>
    [JsonPropertyName("selfCheckCount")]
    public int SelfCheckCount { get; set; }

    /// <summary>Explicit hedging / uncertainty cues in reasoning.</summary>
    [JsonPropertyName("uncertaintyCount")]
    public int UncertaintyCount { get; set; }

    /// <summary>Distinct CWE identifiers considered while reasoning.</summary>
    [JsonPropertyName("distinctCweMentionCount")]
    public int DistinctCweMentionCount { get; set; }

    /// <summary>Self-check cues per 1,000 reasoning tokens.</summary>
    [JsonPropertyName("selfCheckPer1kTokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? SelfCheckPer1kTokens { get; set; }

    /// <summary>Code-grounding references per 1,000 reasoning tokens.</summary>
    [JsonPropertyName("codeReferencesPer1kTokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? CodeReferencesPer1kTokens { get; set; }

    /// <summary>Share of true positives identified during reasoning that survived into the final output (0..1).</summary>
    [JsonPropertyName("reasoningToOutputRetention")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? ReasoningToOutputRetention { get; set; }
}

public static class ReasoningBehaviorAnalyzer
{
    private static readonly Regex ParagraphSplitRegex = new(@"(?:\r?\n){2,}", RegexOptions.Compiled);
    private static readonly Regex StepOrBulletRegex = new(@"^\s*(?:[-*•]|\d+[.)])\s+\S", RegexOptions.Multiline | RegexOptions.Compiled);
    private static readonly Regex CodeRefRegex = new(
        @"(?:\b(?:line|lines|zeile|zeilen)\s*\d+|\bL\d{1,4}\b|enhanced_calc\.cpp|\b(?:strcpy|strcat|sprintf|snprintf|scanf|gets|memcpy|memmove|malloc|calloc|realloc|free|system|popen|printf|fprintf|fopen|atoi|strtol|eval_\w+|parse_\w+|calc_\w+|main)\s*\(|\b0x[0-9a-fA-F]{2,}\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex SelfCheckRegex = new(
        @"\b(?:wait|actually|hold on|let me (?:check|verify|re-read|double[- ]check|look again)|double[- ]check|on closer look|re-check|re-read|correction|never ?mind|false positive|not actually|actually not|actually no|warte|moment|nochmal prüfen|genauer hinsehen|eigentlich nicht)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex UncertaintyRegex = new(
        @"\b(?:might|maybe|possibly|perhaps|unclear|not sure|unsure|probably|could be|hard to tell|vielleicht|unklar|möglicherweise|unsicher)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CweRegex = new(@"\bCWE-(\d{1,4})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static ReasoningBehaviorMetrics Analyze(
        string? reasoningContent,
        string? outputContent,
        int? reasoningTokens,
        int? outputTokens,
        int? completionTokens,
        double? stageScore = null,
        int? truePositiveCount = null,
        ReasoningDisclosureDiagnostics? disclosure = null)
    {
        var reasoning = reasoningContent ?? string.Empty;
        var output = outputContent ?? string.Empty;
        var hasReasoning = !string.IsNullOrWhiteSpace(reasoning) || reasoningTokens is > 0;

        var effectiveTotalTokens = completionTokens is > 0
            ? completionTokens.Value
            : (reasoningTokens.GetValueOrDefault() + outputTokens.GetValueOrDefault());
        double? reasoningShare = effectiveTotalTokens > 0 && reasoningTokens is >= 0
            ? Math.Round(Math.Clamp((double)reasoningTokens.Value / effectiveTotalTokens, 0.0, 1.0), 4)
            : null;
        double? reasoningToOutput = outputTokens is > 0 && reasoningTokens is >= 0
            ? Math.Round((double)reasoningTokens.Value / outputTokens.Value, 3)
            : null;

        double? reasoningCharsPerTok = reasoningTokens is > 0 && reasoning.Length > 0
            ? Math.Round((double)reasoning.Length / reasoningTokens.Value, 2)
            : null;
        double? outputCharsPerTok = outputTokens is > 0 && output.Length > 0
            ? Math.Round((double)output.Length / outputTokens.Value, 2)
            : null;

        double? scorePer1kThinking = stageScore.HasValue && reasoningTokens is > 0
            ? Math.Round(stageScore.Value / (reasoningTokens.Value / 1000.0), 2)
            : null;
        double? tokensPerTp = truePositiveCount is > 0 && reasoningTokens is > 0
            ? Math.Round((double)reasoningTokens.Value / truePositiveCount.Value, 1)
            : null;

        double? retention = null;
        if (disclosure is not null && disclosure.ReasoningTruePositiveCount > 0)
        {
            var retained = Math.Max(0, disclosure.ReasoningTruePositiveCount - disclosure.ReasoningOnlyTruePositiveCount);
            retention = Math.Round((double)retained / disclosure.ReasoningTruePositiveCount, 4);
        }

        if (string.IsNullOrWhiteSpace(reasoning))
        {
            return new ReasoningBehaviorMetrics
            {
                HasReasoning = hasReasoning,
                ReasoningShare = reasoningShare,
                ReasoningToOutputRatio = reasoningToOutput,
                ReasoningCharsPerToken = reasoningCharsPerTok,
                OutputCharsPerToken = outputCharsPerTok,
                ScorePer1kReasoningTokens = scorePer1kThinking,
                ReasoningTokensPerTruePositive = tokensPerTp,
                ReasoningToOutputRetention = retention
            };
        }

        var paragraphs = ParagraphSplitRegex.Split(reasoning.Trim()).Count(p => !string.IsNullOrWhiteSpace(p));
        var lines = reasoning.Split('\n').Length;
        var steps = StepOrBulletRegex.Matches(reasoning).Count;
        var codeRefs = CodeRefRegex.Matches(reasoning).Count;
        var selfChecks = SelfCheckRegex.Matches(reasoning).Count;
        var uncertainty = UncertaintyRegex.Matches(reasoning).Count;
        var distinctCwes = CweRegex.Matches(reasoning)
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.Ordinal)
            .Count();

        var approxTokens = reasoningTokens is > 0
            ? (double)reasoningTokens.Value
            : Math.Max(1.0, reasoning.Length / 4.0);
        var per1k = approxTokens / 1000.0;

        return new ReasoningBehaviorMetrics
        {
            HasReasoning = true,
            ReasoningShare = reasoningShare,
            ReasoningToOutputRatio = reasoningToOutput,
            ReasoningCharsPerToken = reasoningCharsPerTok,
            OutputCharsPerToken = outputCharsPerTok,
            ScorePer1kReasoningTokens = scorePer1kThinking,
            ReasoningTokensPerTruePositive = tokensPerTp,
            ParagraphCount = paragraphs,
            LineCount = lines,
            StepOrBulletCount = steps,
            CodeReferenceCount = codeRefs,
            SelfCheckCount = selfChecks,
            UncertaintyCount = uncertainty,
            DistinctCweMentionCount = distinctCwes,
            SelfCheckPer1kTokens = per1k > 0 ? Math.Round(selfChecks / per1k, 2) : null,
            CodeReferencesPer1kTokens = per1k > 0 ? Math.Round(codeRefs / per1k, 2) : null,
            ReasoningToOutputRetention = retention
        };
    }
}
