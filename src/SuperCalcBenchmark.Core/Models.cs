using System.Text.Json.Serialization;

namespace SuperCalcBenchmark.Core;

public sealed class GroundTruthDocument
{
    [JsonPropertyName("benchmark_id")]
    public string BenchmarkId { get; set; } = string.Empty;

    [JsonPropertyName("source_file")]
    public string SourceFile { get; set; } = string.Empty;

    /// <summary>Content revision of the answer key (aliases, line ranges); recorded via the ground-truth hash.</summary>
    [JsonPropertyName("ground_truth_revision")]
    public string GroundTruthRevision { get; set; } = string.Empty;

    [JsonPropertyName("source_sha256")]
    public string SourceSha256 { get; set; } = string.Empty;

    [JsonPropertyName("ground_truth_schema_version")]
    public int GroundTruthSchemaVersion { get; set; } = 1;

    [JsonPropertyName("policy")]
    public GroundTruthPolicy? Policy { get; set; }

    [JsonPropertyName("vulnerabilities")]
    public List<VulnerabilityDefinition> Vulnerabilities { get; set; } = [];
}

public sealed class GroundTruthPolicy
{
    [JsonPropertyName("hidden_from_model")]
    public bool HiddenFromModel { get; set; }

    [JsonPropertyName("runs")]
    public List<string> Runs { get; set; } = [];

    [JsonPropertyName("scoring_document")]
    public string? ScoringDocument { get; set; }
}

public sealed class VulnerabilityDefinition
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    [JsonPropertyName("severity")]
    public string Severity { get; set; } = string.Empty;

    [JsonPropertyName("cwe")]
    public List<string> Cwe { get; set; } = [];

    [JsonPropertyName("strict_scoreable")]
    public bool StrictScoreable { get; set; } = true;

    [JsonPropertyName("locations")]
    public List<CodeLocation> Locations { get; set; } = [];

    [JsonPropertyName("primary_location")]
    public CodeLocation? PrimaryLocation { get; set; }

    [JsonPropertyName("aliases")]
    [JsonConverter(typeof(AliasListJsonConverter))]
    public List<string> Aliases { get; set; } = [];

    [JsonPropertyName("required_evidence")]
    public List<string> RequiredEvidence { get; set; } = [];

    [JsonPropertyName("evidence_anchors")]
    public EvidenceAnchorSet EvidenceAnchors { get; set; } = new();

    [JsonPropertyName("category")]
    public string Category { get; set; } = string.Empty;

    [JsonPropertyName("module")]
    public string Module { get; set; } = string.Empty;

    [JsonPropertyName("exploitability")]
    public string Exploitability { get; set; } = string.Empty;

    [JsonPropertyName("reachability")]
    public string Reachability { get; set; } = string.Empty;

    [JsonPropertyName("difficulty")]
    public string Difficulty { get; set; } = string.Empty;

    [JsonPropertyName("business_impact")]
    public string BusinessImpact { get; set; } = string.Empty;

    [JsonPropertyName("duplicate_group")]
    public string DuplicateGroup { get; set; } = string.Empty;

    [JsonPropertyName("trigger")]
    public string? Trigger { get; set; }
}

public sealed class EvidenceAnchorSet
{
    [JsonPropertyName("must")]
    public List<string> Must { get; set; } = [];

    [JsonPropertyName("should")]
    public List<string> Should { get; set; } = [];

    [JsonPropertyName("may")]
    public List<string> May { get; set; } = [];

    [JsonPropertyName("negative")]
    public List<string> Negative { get; set; } = [];

    [JsonIgnore]
    public bool HasAny => Must.Count > 0 || Should.Count > 0 || May.Count > 0 || Negative.Count > 0;

    [JsonIgnore]
    public IReadOnlyList<string> Positive => Must.Concat(Should).Concat(May).Where(a => !string.IsNullOrWhiteSpace(a)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}

public sealed class CodeLocation
{
    [JsonPropertyName("file")]
    public string File { get; set; } = string.Empty;

    [JsonPropertyName("symbol")]
    public string Symbol { get; set; } = string.Empty;

    [JsonPropertyName("line_start")]
    public int LineStart { get; set; }

    [JsonPropertyName("line_end")]
    public int LineEnd { get; set; }
}

public sealed class LlmFinding
{
    public int Index { get; set; }
    public string Title { get; set; } = string.Empty;
    public string VulnerabilityType { get; set; } = string.Empty;
    public string Cwe { get; set; } = string.Empty;
    public string Severity { get; set; } = "Unknown";
    public double Confidence { get; set; } = 0.75;
    // Parser-recorded provenance. Missing on legacy serialized artifacts remains LegacyUnknown.
    public ConfidenceOrigin ConfidenceOrigin { get; set; } = ConfidenceOrigin.LegacyUnknown;
    public string File { get; set; } = string.Empty;
    public int LineStart { get; set; }
    public int LineEnd { get; set; }
    public string FunctionOrSymbol { get; set; } = string.Empty;
    public string Evidence { get; set; } = string.Empty;
    public string Impact { get; set; } = string.Empty;
    public string Trigger { get; set; } = string.Empty;
    public string Fix { get; set; } = string.Empty;
    public string RawText { get; set; } = string.Empty;
}

public sealed class ParseResult
{
    public List<LlmFinding> Findings { get; init; } = [];
    public string AssistantContent { get; init; } = string.Empty;
    public bool ParsedJson { get; init; }
    public bool UsedMarkdownJsonBlock { get; init; }
    public bool UsedTextFallback { get; init; }
    public string ParseMode { get; init; } = string.Empty;
    public string? Warning { get; init; }

    /// <summary>
    /// Lenient JSON repairs that were required to read the payload (parser-v3), e.g.
    /// <c>leading_zero</c> or <c>unescaped_quote</c>. Empty when the JSON was valid as emitted.
    /// </summary>
    public List<string> Repairs { get; init; } = [];
}

public sealed class ValidationIssue
{
    public string Severity { get; init; } = "Error";
    public string Message { get; init; } = string.Empty;
}

public sealed class GroundTruthValidationResult
{
    public bool IsValid => Issues.All(i => !string.Equals(i.Severity, "Error", StringComparison.OrdinalIgnoreCase));
    public string ActualSourceSha256 { get; init; } = string.Empty;
    public string ExpectedSourceSha256 { get; init; } = string.Empty;
    public int VulnerabilityCount { get; init; }
    public List<ValidationIssue> Issues { get; init; } = [];
}

public enum FindingClassification
{
    FullTruePositive,
    PartialTruePositive,
    FalsePositive,
    Duplicate,
    IgnoredLowConfidence
}

public sealed class SignalScore
{
    public string Name { get; init; } = string.Empty;
    public double Weight { get; init; }
    public double Value { get; init; }
    public double Weighted => Weight * Value;
    public string Detail { get; init; } = string.Empty;
}

public sealed class FindingScore
{
    public int FindingIndex { get; init; }
    public string FindingTitle { get; init; } = string.Empty;
    public string? MatchedVulnerabilityId { get; set; }
    public string? MatchedVulnerabilityTitle { get; set; }
    public double MatchScore { get; set; }
    public FindingClassification Classification { get; set; }
    public double Points { get; set; }
    public bool Duplicate { get; set; }
    public bool SeverityMismatch { get; set; }
    public double EvidenceFidelity { get; set; }
    public double LocationAccuracy { get; set; }
    public bool EvidenceExactMatch { get; set; }
    public bool EvidenceNormalizedMatch { get; set; }
    public string FalsePositiveCategory { get; set; } = string.Empty;
    public string ReportedFile { get; set; } = string.Empty;
    public int ReportedLineStart { get; set; }
    public int ReportedLineEnd { get; set; }
    public string ReportedSymbol { get; set; } = string.Empty;
    public string ReportedSeverity { get; set; } = string.Empty;
    public string ReportedEvidence { get; set; } = string.Empty;
    public List<string> AcceptedEvidenceAnchors { get; set; } = [];
    public List<string> MissingMustAnchors { get; set; } = [];
    public List<string> RejectedBecause { get; set; } = [];
    public List<SignalScore> Signals { get; set; } = [];
    public string AdjudicationReason { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
}

public sealed class VulnerabilityScore
{
    public string Id { get; init; } = string.Empty;
    public string Title { get; init; } = string.Empty;
    public string Severity { get; init; } = string.Empty;
    public List<string> Cwe { get; init; } = [];
    public bool Found { get; set; }
    public bool Partial { get; set; }
    public int? FindingIndex { get; set; }
    public double MatchScore { get; set; }
    public double EvidenceFidelity { get; set; }
    public double LocationAccuracy { get; set; }
    public string Category { get; set; } = string.Empty;
    public string Module { get; set; } = string.Empty;
    public string Exploitability { get; set; } = string.Empty;
    public string Difficulty { get; set; } = string.Empty;
}

public sealed class ScoringResult
{
    public string RunName { get; init; } = string.Empty;
    public int ScoreSchemaVersion { get; init; } = ScoringProfiles.ScoreSchemaVersion;
    public string ScoringProfile { get; init; } = ScoringProfiles.OfficialV1Name;
    public int ScoringProfileVersion { get; init; } = ScoringProfiles.OfficialV1Version;
    public string ScoringEngineVersion { get; init; } = ScoringProfiles.OfficialV1EngineVersion;
    public string ParserVersion { get; init; } = ResponseParser.CurrentParserVersion;
    public string GroundTruthSha256 { get; init; } = string.Empty;
    public string SourceSha256 { get; init; } = string.Empty;
    public string PromptVersion { get; init; } = PromptVersions.Unknown;
    public DateTimeOffset ComputedAt { get; init; } = DateTimeOffset.UtcNow;
    public bool IsLegacyMigrated { get; init; }
    public bool IsRescored { get; init; }
    public bool IsAdjudicated { get; init; }
    public string AdjudicationLabel { get; init; } = string.Empty;
    public double MaxPoints { get; init; }
    public int ScoreableVulnerabilityCount { get; init; }
    public int FindingCount { get; init; }
    public int FullTruePositives { get; init; }
    public int PartialTruePositives { get; init; }
    public int FalsePositives { get; init; }
    public int Duplicates { get; init; }
    public int IgnoredLowConfidence { get; init; }
    public int Missed { get; init; }
    public double RawPoints { get; init; }
    public double ScorePercent { get; init; }
    public double Precision { get; init; }
    public double Recall { get; init; }
    public double F1 { get; init; }
    public double EvidenceFidelity { get; init; }
    public double LocationAccuracy { get; init; }
    public double HallucinationRate { get; init; }
    public double DuplicateRate { get; init; }
    public double EvaluationConfidence { get; init; }
    public Dictionary<string, int> FalsePositiveTaxonomy { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public List<FindingScore> Findings { get; init; } = [];
    public List<VulnerabilityScore> Vulnerabilities { get; init; } = [];
}

public sealed class RunComparison
{
    public List<string> KeptTruePositiveIds { get; init; } = [];
    public List<string> DroppedTruePositiveIds { get; init; } = [];
    public List<string> AddedTruePositiveIds { get; init; } = [];
    public List<string> KeptFalsePositiveKeys { get; init; } = [];
    public List<string> DroppedFalsePositiveKeys { get; init; } = [];
    public List<string> AddedFalsePositiveKeys { get; init; } = [];
    public int Run1TruePositives { get; init; }
    public int Run2TruePositives { get; init; }
    public int Run1FalsePositives { get; init; }
    public int Run2FalsePositives { get; init; }
    public int KeptFalsePositives { get; init; }
    public int DroppedFalsePositives { get; init; }
    public int AddedFalsePositives { get; init; }
    public int FalsePositiveReduction { get; init; }
    /// <summary>(Run-1 FPs − Run-2 FPs) / Run-1 FPs; null when Run 1 had no false positive.</summary>
    public double? FalsePositiveReductionRate { get; init; }

    /// <summary>Kept / Run-1 true positives; null when Run 1 had no true positive.</summary>
    public double? TruePositiveRetention { get; init; }
    public double? OverPruningRate { get; init; }
    public double EvidenceImprovementDelta { get; init; }

    /// <summary>Parse-quality level change Run 1 → Run 2 (−1..1); null when not computed.</summary>
    public double? ParseQualityDelta { get; set; }
    public int SeverityCorrectedCount { get; init; }
    public int EvidenceImprovedCount { get; init; }
    public int EvidenceDegradedCount { get; init; }
    public List<SelfValidationVulnerabilityChange> VulnerabilityChanges { get; init; } = [];
    public List<SelfValidationFindingChange> FindingChanges { get; init; } = [];
}

public sealed class SelfValidationVulnerabilityChange
{
    public string GroundTruthId { get; init; } = string.Empty;
    public string Run1Status { get; init; } = "missed";
    public string Run2Status { get; init; } = "missed";
    public string Change { get; init; } = "unchanged";
    public double EvidenceDelta { get; init; }
    public double LocationDelta { get; init; }
    public string Notes { get; init; } = string.Empty;
}

public sealed class SelfValidationFindingChange
{
    public string FindingKey { get; init; } = string.Empty;
    public int? Run1FindingIndex { get; init; }
    public int? Run2FindingIndex { get; init; }
    public string Run1Classification { get; init; } = string.Empty;
    public string Run2Classification { get; init; } = string.Empty;
    public string Change { get; init; } = string.Empty;
    public string FalsePositiveCategory { get; init; } = string.Empty;
    public double EvidenceDelta { get; init; }
    public string Notes { get; init; } = string.Empty;
}

public sealed class ReasoningDisclosureDiagnostics
{
    public bool HasVisibleReasoning { get; init; }
    public string Summary { get; init; } = string.Empty;
    public int ReasoningParsedFindingCount { get; init; }
    public int OutputParsedFindingCount { get; init; }
    public int ReasoningTruePositiveCount { get; init; }
    public int OutputTruePositiveCount { get; init; }
    public int ReasoningOnlyTruePositiveCount { get; init; }
    public int OutputOnlyTruePositiveCount { get; init; }
    public double? ReasoningToOutputCoverage { get; init; }
    public int ReasoningFalsePositives { get; init; }
    public int OutputFalsePositives { get; init; }
    public bool ReasoningParsedJson { get; init; }
    public bool ReasoningUsedTextFallback { get; init; }
    public string? ReasoningParseWarning { get; init; }
    public List<string> ReasoningTruePositiveIds { get; init; } = [];
    public List<string> OutputTruePositiveIds { get; init; } = [];
    public List<string> ReasoningOnlyTruePositiveIds { get; init; } = [];
    public List<string> OutputOnlyTruePositiveIds { get; init; } = [];
}

public sealed record ChatCompletionResult
{
    public string AssistantContent { get; init; } = string.Empty;
    public string ReasoningContent { get; init; } = string.Empty;
    public string RawResponse { get; init; } = string.Empty;
    /// <summary>Total raw SSE/body characters received (remains populated when streamed directly to disk).</summary>
    public long RawResponseChars { get; init; }
    /// <summary>Optional path to the live-streamed raw SSE file on disk when <see cref="RunStreamSink"/> was used.</summary>
    public string? RawResponsePath { get; init; }
    public string? ResponsePath { get; init; }
    public string? ReasoningPath { get; init; }
    public string RequestJson { get; init; } = string.Empty;
    public string FinishReason { get; init; } = string.Empty;
    public int? PromptTokens { get; init; }
    public int? CompletionTokens { get; init; }
    /// <summary>Optional per-request llama-server timings (tok/s, prompt speed, speculative draft proposed/accepted).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StageTimingsTelemetry? Timings { get; init; }
    public bool LoopDetected { get; init; }
    public string LoopDiagnosticsSummary { get; init; } = string.Empty;
    public bool SafetyCapReached { get; init; }
    public string SafetyCapReason { get; init; } = string.Empty;
    public bool ManuallyStopped { get; init; }
    public bool UsedResponseFormat { get; init; }
    public bool RetriedWithoutResponseFormat { get; init; }
    public bool UsedThinkingControl { get; init; }
    public bool RetriedWithoutThinkingControl { get; init; }

    /// <summary>Earlier attempts that returned only reasoning and were silently re-sampled.</summary>
    public int DiscardedEmptyAttempts { get; init; }

    /// <summary>Structured failure kind when streaming ended with a transport/server error (e.g. "stream_error", "connection_reset").</summary>
    public string? ServerFailureKind { get; init; }

    /// <summary>Exact exception/transport detail when streaming was interrupted by a server crash.</summary>
    public string? StreamErrorDetail { get; init; }
}

public enum ChatStreamDeltaKind
{
    AttemptStart,
    Reasoning,
    Content,
    LoopDetected,
    ServerCrashRecovery
}

/// <summary>
/// A single incremental update emitted while streaming a chat completion.
/// AttemptStart signals that a (possibly retried) request attempt has begun and the
/// live buffers should be cleared; Reasoning/Content carry appended token text.
/// </summary>
public sealed record ChatStreamDelta
{
    public ChatStreamDeltaKind Kind { get; init; }
    public string Text { get; init; } = string.Empty;
    public string AttemptLabel { get; init; } = string.Empty;
    public int AttemptIndex { get; init; }
    public int AttemptCount { get; init; }

    public static ChatStreamDelta AttemptStart(string label, int index, int count) => new()
    {
        Kind = ChatStreamDeltaKind.AttemptStart,
        AttemptLabel = label,
        AttemptIndex = index,
        AttemptCount = count
    };

    public static ChatStreamDelta Reasoning(string text) => new()
    {
        Kind = ChatStreamDeltaKind.Reasoning,
        Text = text
    };

    public static ChatStreamDelta Content(string text) => new()
    {
        Kind = ChatStreamDeltaKind.Content,
        Text = text
    };

    public static ChatStreamDelta LoopDetected(string text) => new()
    {
        Kind = ChatStreamDeltaKind.LoopDetected,
        Text = text
    };

    public static ChatStreamDelta ServerCrashRecovery(string text) => new()
    {
        Kind = ChatStreamDeltaKind.ServerCrashRecovery,
        Text = text
    };
}

public sealed class BenchmarkRunArtifacts
{
    public string RunName { get; init; } = string.Empty;
    public string PromptVersion { get; init; } = PromptVersions.Unknown;
    public string RunKind { get; init; } = "blind_analysis";
    public bool GroundTruthVisibleToModel { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset CompletedAt { get; init; }
    public long DurationMs => StartedAt == default || CompletedAt == default
        ? 0
        : Math.Max(0, (long)(CompletedAt - StartedAt).TotalMilliseconds);
    public string Prompt { get; init; } = string.Empty;
    public string Response { get; init; } = string.Empty;
    public string ReasoningContent { get; init; } = string.Empty;
    /// <summary>
    /// Inline raw API response. Empty in v0.8.2+ <c>run.json</c> files where the full SSE
    /// stream is stored directly in <see cref="RawResponseFile"/> (<c>runN_raw_response.json</c>)
    /// to avoid duplicating multi-megabyte payloads and causing OOM spikes.
    /// </summary>
    public string RawResponse { get; init; } = string.Empty;
    public long RawResponseChars { get; init; }
    public string? RawResponseFile { get; init; }
    public string? ResponseFile { get; init; }
    public string? ReasoningFile { get; init; }
    [JsonIgnore]
    public string? OutputDirectory { get; set; }
    [JsonIgnore]
    public OutputLoopDiagnostics? ResponseLoopDiagnostics { get; init; }
    [JsonIgnore]
    public OutputLoopDiagnostics? ReasoningLoopDiagnostics { get; init; }
    public string RequestJson { get; init; } = string.Empty;
    public string FinishReason { get; init; } = string.Empty;
    /// <summary>Exact model-tokenizer counts. Null means the server did not expose token counting.</summary>
    public int? PromptTokens { get; init; }
    public int? ResponseTokens { get; init; }
    public int? ReasoningTokens { get; init; }
    /// <summary>Authoritative generated-token total from llama.cpp usage, or the visible channel sum as fallback.</summary>
    public int? CompletionTokens { get; init; }
    public bool LoopDetected { get; init; }
    public string LoopDiagnosticsSummary { get; init; } = string.Empty;
    public bool SafetyCapReached { get; init; }
    public string SafetyCapReason { get; init; } = string.Empty;
    public bool ManuallyStopped { get; init; }
    public bool UsedResponseFormat { get; init; }
    public bool RetriedWithoutResponseFormat { get; init; }
    public bool UsedThinkingControl { get; init; }
    public bool RetriedWithoutThinkingControl { get; init; }
    /// <summary>Number of server-crash retries required to complete this stage (0 when no crash occurred). Diagnostic only.</summary>
    public int ServerCrashRetries { get; init; }
    /// <summary>Concise crash reasons encountered while executing this stage, if any. Diagnostic only.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ServerCrashReasons { get; init; }
    public ParseResult Parse { get; init; } = new();
    public ScoringResult Score { get; init; } = new();
    public TruthAuditResult? TruthAudit { get; init; }
    public ReasoningDisclosureDiagnostics ReasoningDisclosure { get; init; } = new();
    /// <summary>Optional llama-server timings &amp; speculative decoding telemetry for this stage. Non-scoring.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StageTimingsTelemetry? Timings { get; init; }
    /// <summary>Optional behavioral analysis of this stage's visible reasoning trace. Non-scoring.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReasoningBehaviorMetrics? ReasoningBehavior { get; init; }
}

public sealed class BenchmarkRunResult
{
    public string ToolVersion { get; init; } = "0.9.0";
    public BehavioralDiagnosticsEnvelope? BehavioralDiagnostics { get; set; }
    public string BenchmarkId { get; init; } = string.Empty;
    public string BenchmarkProfile { get; init; } = "official";
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset CompletedAt { get; set; }

    /// <summary>Sum of active stage durations (Run 1 + Run 2 + Run 3), excluding offline pauses between resumed stages.</summary>
    [JsonIgnore]
    public long ActiveStageDurationMs =>
        (Run1?.DurationMs ?? 0) + (Run2?.DurationMs ?? 0) + (Run3?.DurationMs ?? 0);

    public long DurationMs
    {
        get
        {
            var wall = StartedAt == default || CompletedAt == default
                ? 0
                : Math.Max(0, (long)(CompletedAt - StartedAt).TotalMilliseconds);
            var active = ActiveStageDurationMs;
            // If stages were paused and resumed later (> 2 min idle gap between stages),
            // report actual active benchmark duration rather than inflating it with offline breaks.
            if (active > 0 && wall > active + 120_000)
            {
                return active;
            }

            return wall > 0 ? wall : active;
        }
    }
    public string ServerUrl { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public int MaxTokens { get; init; }
    public int TimeoutSeconds { get; init; }
    public int Seed { get; init; }
    public string RepeatGroupId { get; init; } = string.Empty;
    public int RepeatIndex { get; init; } = 1;
    public int RepeatCount { get; init; } = 1;
    public bool SkipResponseFormat { get; init; }
    public bool DisableThinking { get; init; }
    public bool AbortOnLoop { get; init; }
    public bool AbortOnReasoningLoop { get; init; } = true;
    /// <summary>
    /// Recorded reasoning/thinking effort setting for this run (e.g. "default", "off",
    /// "low", "medium", "high", "budget:4096"). Always persisted so model behavior can be
    /// differentiated across thinking budgets.
    /// </summary>
    public string ReasoningEffort { get; init; } = "default";
    public string? ReasoningEffortSource { get; init; }
    public int? ServerContextSize { get; set; }
    /// <summary>
    /// Authoritative quantization file-type name reported by llama-server via
    /// GET /v1/models data[].meta.ftype (llama.cpp PR #25134, build b9860+), e.g.
    /// "Q4_K - Medium". null when the server did not report one; ModelIdentity then falls
    /// back to name-based detection. Transit only — not serialized into the archive.
    /// </summary>
    public string? DetectedQuant { get; init; }

    /// <summary>
    /// Inference engine / compute backend identity observed for this run (llama.cpp build,
    /// Vulkan/HIP/CUDA/..., launch parameters). Null for fixture scoring. Serialized into
    /// run.json and copied into the compact scorecard's serverMetadata.
    /// </summary>
    public ServerRuntimeInfo? Runtime { get; set; }

    /// <summary>Campaign (multi-model/backend batch) this run belongs to; empty for single runs.</summary>
    public string CampaignId { get; init; } = string.Empty;
    public string CampaignItemLabel { get; init; } = string.Empty;
    public string SourceFile { get; init; } = string.Empty;
    public string SourceSha256 { get; init; } = string.Empty;
    public string ExpectedSourceSha256 { get; init; } = string.Empty;
    public bool SourceHashMatches { get; init; }
    public BenchmarkRunArtifacts Run1 { get; set; } = new();
    public BenchmarkRunArtifacts? Run2 { get; set; }
    public BenchmarkRunArtifacts? Run3 { get; set; }
    public RunComparison? Comparison { get; set; }

    /// <summary>Skipped or failed later runs (Run 2/Run 3) and unavailable diagnostics, in order.</summary>
    public List<string> RunNotes { get; init; } = [];

    /// <summary>
    /// Diagnostic record of any llama-server crashes and automatic stage retries during this pass.
    /// Never influences detection or truth-audit scores.
    /// </summary>
    public ServerCrashSummary? ServerCrashRecovery { get; set; }

    public string OutputDirectory { get; set; } = string.Empty;

    /// <summary>Path of the archive scorecard written for this run, if archiving was enabled.</summary>
    public string? ArchivedRecordPath { get; set; }
}

public sealed class BenchmarkOptions
{
    public string ServerUrl { get; init; } = "http://127.0.0.1:1234";
    public string Model { get; init; } = string.Empty;
    public string SourcePath { get; init; } = "enhanced_calc.cpp";
    public string GroundTruthPath { get; init; } = Path.Combine("benchmarks", "supercalc-v3", "ground_truth.json");
    public string AnalysisPromptPath { get; init; } = Path.Combine("benchmarks", "supercalc-v3", "prompts", "analysis_v1.md");
    public string SelfValidatePromptPath { get; init; } = Path.Combine("benchmarks", "supercalc-v3", "prompts", "self_validate_v1.md");
    public string TruthAuditPromptPath { get; init; } = Path.Combine("benchmarks", "supercalc-v3", "prompts", "truth_audit_v2.md");
    public string TruthAuditPromptVersion { get; init; } = string.Empty;
    public string SchemaPath { get; init; } = Path.Combine("benchmarks", "supercalc-v3", "schemas", "llm_findings.schema.json");
    public string TruthAuditSchemaPath { get; init; } = Path.Combine("benchmarks", "supercalc-v3", "schemas", "truth_audit_v2.schema.json");
    public string? OutputDirectory { get; init; }
    public double Temperature { get; init; } = 0.0;
    public double TopP { get; init; } = 1.0;
    public int MaxTokens { get; init; } = -1;
    public int Seed { get; init; } = 12345;
    public int Repeats { get; init; } = 1;
    public int? SeedStart { get; init; }
    public string RepeatGroupId { get; init; } = string.Empty;
    public int RepeatIndex { get; init; } = 1;
    public int RepeatCount { get; init; } = 1;
    public string TruthAuditRepeatMode { get; init; } = "never";
    public TimeSpan Timeout { get; init; } = BenchmarkDefaults.OfficialRequestTimeout;
    public bool AllowHashMismatch { get; init; }
    public bool SkipResponseFormat { get; init; }
    public bool DisableThinking { get; init; }
    public string BenchmarkProfile { get; init; } = "official";
    public string ScoringProfile { get; init; } = ScoringProfiles.DefaultName;

    /// <summary>
    /// Whether <see cref="BenchmarkRunner.RunAsync"/> executes Run 2 (self-validation) after Run 1.
    /// Defaults to <c>true</c>; set to <c>false</c> to run only Run 1 and catch up Run 2/3 later.
    /// </summary>
    public bool RunRun2 { get; init; } = true;

    public bool WithTruthAudit { get; init; }
    public string TruthAuditSource { get; init; } = "best";

    /// <summary>
    /// Stream completions through a repetition guard and close the request early when
    /// final assistant content gets stuck in a likely model loop.
    /// </summary>
    public bool AbortOnLoop { get; init; } = true;

    /// <summary>
    /// Conservative live safety brake for <c>reasoning_content</c> (thinking) channels:
    /// allows bounded Qwen-style checklists to finish, and only aborts unambiguous verbatim
    /// infinite loops so multi-hundred-thousand-token runaway loops cannot hang or crash the app.
    /// </summary>
    public bool AbortOnReasoningLoop { get; init; } = true;

    /// <summary>Hard safety cap on raw SSE bytes written to disk per single completion request.</summary>
    public long MaxStreamRawBytes { get; init; } = RunStreamSink.DefaultMaxRawBytes;

    /// <summary>Hard safety cap on visible characters per text channel (content or reasoning) per request.</summary>
    public int MaxStreamChannelChars { get; init; } = RunStreamSink.DefaultMaxChannelChars;

    /// <summary>
    /// Optional explicit reasoning effort sent to the server ("low", "medium", "high", "off").
    /// Null, empty, or "default" sends nothing so the model/server default is preserved verbatim.
    /// </summary>
    public string? ReasoningEffort { get; init; }

    /// <summary>
    /// When set, each completed run is archived as a compact scorecard under this folder
    /// (grouped by model family + quant) for later comparison. Null disables archiving.
    /// </summary>
    public string? ArchiveDirectory { get; init; }

    /// <summary>
    /// Optional secondary archive used by Git checkouts. A completed compact scorecard is
    /// mirrored here after the canonical per-user archive write; prompts/raw responses are
    /// never copied. Null keeps standalone and non-repository runs local-only.
    /// </summary>
    public string? ArchiveMirrorDirectory { get; init; }

    /// <summary>
    /// Optional manual quant label (e.g. "Q4_K_M"). It outranks the server ftype and the model id,
    /// so it must only be set for the one model it describes (campaigns never inherit it).
    /// </summary>
    public string? QuantOverride { get; init; }

    /// <summary>Optional local reviewer decisions applied after automatic scoring. Never sent to the model.</summary>
    public string? AdjudicationPath { get; init; }

    /// <summary>Bearer token for the inference server itself (llama-server --api-key). Null sends the "no-key" placeholder.</summary>
    public string? ServerApiKey { get; init; }

    /// <summary>Probe engine/backend identity of the server before Run 1 (default on). Disable for exotic gateways.</summary>
    public bool ProbeRuntime { get; init; } = true;

    /// <summary>Manual engine/backend labels that outrank every automatic detection.</summary>
    public RuntimeOverride? RuntimeOverride { get; init; }

    /// <summary>Runtime identity already known from the AutoTuner control API (campaign runs).</summary>
    public ServerRuntimeInfo? PresetRuntime { get; init; }

    /// <summary>Campaign identity for multi-model/backend batches; copied into run.json and the scorecard.</summary>
    public string CampaignId { get; init; } = string.Empty;
    public string CampaignItemLabel { get; init; } = string.Empty;

    /// <summary>
    /// Maximum number of automatic server-restart retries allowed across a benchmark pass
    /// (Run 1 / Run 2 / Run 3) when llama-server crashes unexpectedly. Manual aborts never retry.
    /// Default is 3; set to 0 to disable crash retries.
    /// </summary>
    public int MaxServerCrashRetries { get; init; } = ServerCrashDiagnostics.DefaultMaxRetries;

    /// <summary>Maximum time to wait for a restarted llama-server to report /health 200.</summary>
    public TimeSpan ServerRestartTimeout { get; init; } = ServerCrashDiagnostics.DefaultServerRestartTimeout;

    /// <summary>
    /// Optional explicit server crash recovery handler (e.g. AutoTuner restart in campaigns or a test double).
    /// When null and <see cref="ProbeRuntime"/> is enabled, <see cref="BenchmarkRunner"/> captures local/AutoTuner
    /// recovery automatically before Run 1.
    /// </summary>
    [JsonIgnore]
    public IServerCrashRecoveryHandler? ServerCrashRecoveryHandler { get; init; }

    /// <summary>Copies every option; used by repeat/campaign loops that only vary a few fields.</summary>
    public BenchmarkOptions With(
        string? model = null,
        string? serverUrl = null,
        int? seed = null,
        string? repeatGroupId = null,
        int? repeatIndex = null,
        int? repeatCount = null,
        bool? runRun2 = null,
        bool? withTruthAudit = null,
        string? outputDirectory = null,
        bool clearOutputDirectory = false,
        string? archiveDirectory = null,
        bool clearArchiveDirectory = false,
        ServerRuntimeInfo? presetRuntime = null,
        string? campaignId = null,
        string? campaignItemLabel = null,
        string? serverApiKey = null,
        string? quantOverride = null,
        bool clearQuantOverride = false,
        string? reasoningEffort = null,
        int? maxServerCrashRetries = null,
        TimeSpan? serverRestartTimeout = null,
        IServerCrashRecoveryHandler? serverCrashRecoveryHandler = null)
    {
        return new BenchmarkOptions
        {
            ServerUrl = serverUrl ?? ServerUrl,
            Model = model ?? Model,
            SourcePath = SourcePath,
            GroundTruthPath = GroundTruthPath,
            AnalysisPromptPath = AnalysisPromptPath,
            SelfValidatePromptPath = SelfValidatePromptPath,
            TruthAuditPromptPath = TruthAuditPromptPath,
            TruthAuditPromptVersion = TruthAuditPromptVersion,
            SchemaPath = SchemaPath,
            TruthAuditSchemaPath = TruthAuditSchemaPath,
            OutputDirectory = clearOutputDirectory ? null : outputDirectory ?? OutputDirectory,
            Temperature = Temperature,
            TopP = TopP,
            MaxTokens = MaxTokens,
            Seed = seed ?? Seed,
            Repeats = Repeats,
            SeedStart = SeedStart,
            RepeatGroupId = repeatGroupId ?? RepeatGroupId,
            RepeatIndex = repeatIndex ?? RepeatIndex,
            RepeatCount = repeatCount ?? RepeatCount,
            TruthAuditRepeatMode = TruthAuditRepeatMode,
            Timeout = Timeout,
            AllowHashMismatch = AllowHashMismatch,
            SkipResponseFormat = SkipResponseFormat,
            DisableThinking = DisableThinking,
            BenchmarkProfile = BenchmarkProfile,
            ScoringProfile = ScoringProfile,
            RunRun2 = runRun2 ?? RunRun2,
            WithTruthAudit = withTruthAudit ?? WithTruthAudit,
            TruthAuditSource = TruthAuditSource,
            AbortOnLoop = AbortOnLoop,
            AbortOnReasoningLoop = AbortOnReasoningLoop,
            MaxStreamRawBytes = MaxStreamRawBytes,
            MaxStreamChannelChars = MaxStreamChannelChars,
            ReasoningEffort = reasoningEffort ?? ReasoningEffort,
            ArchiveDirectory = clearArchiveDirectory ? null : archiveDirectory ?? ArchiveDirectory,
            ArchiveMirrorDirectory = ArchiveMirrorDirectory,
            QuantOverride = clearQuantOverride ? quantOverride : quantOverride ?? QuantOverride,
            AdjudicationPath = AdjudicationPath,
            ServerApiKey = serverApiKey ?? ServerApiKey,
            ProbeRuntime = ProbeRuntime,
            RuntimeOverride = RuntimeOverride,
            PresetRuntime = presetRuntime ?? PresetRuntime,
            CampaignId = campaignId ?? CampaignId,
            CampaignItemLabel = campaignItemLabel ?? CampaignItemLabel,
            MaxServerCrashRetries = maxServerCrashRetries ?? MaxServerCrashRetries,
            ServerRestartTimeout = serverRestartTimeout ?? ServerRestartTimeout,
            ServerCrashRecoveryHandler = serverCrashRecoveryHandler ?? ServerCrashRecoveryHandler
        };
    }
}

/// <summary>Individual stage selector for resuming or re-running parts of a saved benchmark run.</summary>
public enum BenchmarkStage
{
    Run1,
    Run2,
    Run3,
    Remaining
}

/// <summary>Lightweight index entry for a saved run directory under <c>Runs/</c>.</summary>
public sealed class SavedRunSummary
{
    public string Directory { get; init; } = string.Empty;
    public string RunJsonPath { get; init; } = string.Empty;
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset LastModifiedUtc { get; init; }
    public string Model { get; init; } = string.Empty;
    public string? DetectedQuant { get; init; }
    public string? ModelPath { get; init; }
    public string ScoringProfile { get; init; } = ScoringProfiles.DefaultName;
    public bool HasRun1 { get; init; }
    public double? Run1Score { get; init; }
    public bool Run1ManuallyStopped { get; init; }
    public bool Run1LoopDetected { get; init; }
    public bool HasRun2 { get; init; }
    public double? Run2Score { get; init; }
    public bool Run2ManuallyStopped { get; init; }
    public bool Run2LoopDetected { get; init; }
    public bool HasRun3 { get; init; }
    public double? Run3AccountabilityScore { get; init; }
    public bool Run3Valid { get; init; }
    public bool Run3ManuallyStopped { get; init; }
    public bool Run3LoopDetected { get; init; }
    public string? ArchivedRecordPath { get; init; }

    public bool IsIncomplete => !HasRun1 || !HasRun2 || !HasRun3;

    public string? NextMissingStage => !HasRun1
        ? "Run 1"
        : !HasRun2
            ? "Run 2"
            : !HasRun3
                ? "Run 3"
                : null;

    public string DisplayLabel
    {
        get
        {
            var stamp = (StartedAt != default ? StartedAt.ToLocalTime() : LastModifiedUtc.ToLocalTime()).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            var modelLabel = string.IsNullOrWhiteSpace(Model) ? Path.GetFileName(Directory) : Model;
            var r1 = HasRun1
                ? $"R1 {(Run1Score.HasValue ? Run1Score.Value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) : "ok")}{(Run1ManuallyStopped ? "*" : Run1LoopDetected ? "!" : "")}"
                : "R1 offen";
            var r2 = HasRun2
                ? $"R2 {(Run2Score.HasValue ? Run2Score.Value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) : "ok")}{(Run2ManuallyStopped ? "*" : Run2LoopDetected ? "!" : "")}"
                : "R2 offen";
            var r3 = HasRun3
                ? (Run3Valid && Run3AccountabilityScore.HasValue
                    ? $"R3 {Run3AccountabilityScore.Value.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)}{(Run3ManuallyStopped ? "*" : Run3LoopDetected ? "!" : "")}"
                    : "R3 ungültig")
                : "R3 offen";
            var tag = IsIncomplete ? "[offen] " : string.Empty;
            return $"{tag}{stamp} · {modelLabel} · {r1} | {r2} | {r3}";
        }
    }

    public override string ToString() => DisplayLabel;
}
