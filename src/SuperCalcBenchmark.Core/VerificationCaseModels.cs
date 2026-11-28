using System.Text.Json.Serialization;

namespace SuperCalcBenchmark.Core;

public sealed class VerificationCaseEnvelope
{
    [JsonPropertyName("caseKind")]
    public string CaseKind { get; init; } = string.Empty;

    [JsonPropertyName("caseId")]
    public string CaseId { get; init; } = string.Empty;

    [JsonPropertyName("scoring")]
    public VerificationScoringCase? Scoring { get; init; }

    [JsonPropertyName("truthAudit")]
    public VerificationTruthAuditCase? TruthAudit { get; init; }

    [JsonPropertyName("groundTruth")]
    public VerificationGroundTruthCase? GroundTruth { get; init; }

    [JsonPropertyName("dualCertificateOnly")]
    public VerificationDualCertificateCase? DualCertificateOnly { get; init; }
}

public sealed class VerificationScoringCase
{
    [JsonPropertyName("profile")]
    public string Profile { get; init; } = string.Empty;

    [JsonPropertyName("scoreableCount")]
    public int ScoreableCount { get; init; }

    [JsonPropertyName("vulnSeverities")]
    public List<string> VulnSeverities { get; init; } = [];

    [JsonPropertyName("findings")]
    public List<VerificationFindingInput> Findings { get; init; } = [];

    [JsonPropertyName("candidates")]
    public List<List<VerificationCandidateCell>> Candidates { get; init; } = [];

    [JsonPropertyName("assignedColumns")]
    public List<int> AssignedColumns { get; init; } = [];

    [JsonPropertyName("dualCertificate")]
    public VerificationDualCertificateCase? DualCertificate { get; init; }

    [JsonPropertyName("expectedOutcomes")]
    public List<VerificationExpectedOutcome> ExpectedOutcomes { get; init; } = [];

    [JsonPropertyName("expectedMetrics")]
    public VerificationExpectedMetrics ExpectedMetrics { get; init; } = new();
}

public sealed class VerificationFindingInput
{
    [JsonPropertyName("index")]
    public int Index { get; init; }

    [JsonPropertyName("confidenceBps")]
    public long ConfidenceBps { get; init; }

    [JsonPropertyName("confidenceRawBelowLowThreshold")]
    public bool ConfidenceRawBelowLowThreshold { get; init; }

    [JsonPropertyName("reportedSeverity")]
    public string ReportedSeverity { get; init; } = string.Empty;

    [JsonPropertyName("reportsLocation")]
    public bool ReportsLocation { get; init; }
}

public sealed class VerificationCandidateCell
{
    [JsonPropertyName("typeAliasBps")]
    public long TypeAliasBps { get; init; }

    [JsonPropertyName("locationBps")]
    public long LocationBps { get; init; }

    [JsonPropertyName("evidenceBps")]
    public long EvidenceBps { get; init; }

    [JsonPropertyName("cweSeverityBps")]
    public long CweSeverityBps { get; init; }

    [JsonPropertyName("impactTriggerBps")]
    public long ImpactTriggerBps { get; init; }

    [JsonPropertyName("scoreBps")]
    public long ScoreBps { get; init; }

    [JsonPropertyName("locationAccuracyBps")]
    public long LocationAccuracyBps { get; init; }
}

public sealed class VerificationDualCertificateCase
{
    [JsonPropertyName("rows")]
    public int Rows { get; init; }

    [JsonPropertyName("cols")]
    public int Cols { get; init; }

    [JsonPropertyName("weights")]
    public List<List<string>> Weights { get; init; } = [];

    [JsonPropertyName("assignment")]
    public List<int> Assignment { get; init; } = [];

    [JsonPropertyName("rowPotentials")]
    public List<string> RowPotentials { get; init; } = [];

    [JsonPropertyName("colPotentials")]
    public List<string> ColPotentials { get; init; } = [];
}

public sealed class VerificationExpectedOutcome
{
    [JsonPropertyName("findingIndex")]
    public int FindingIndex { get; init; }

    [JsonPropertyName("classification")]
    public string Classification { get; init; } = string.Empty;

    [JsonPropertyName("matchedVulnIdx")]
    public int MatchedVulnIdx { get; init; } = -1;

    [JsonPropertyName("matchScoreBps")]
    public long MatchScoreBps { get; init; }

    [JsonPropertyName("severityMismatch")]
    public bool SeverityMismatch { get; init; }

    [JsonPropertyName("pointsCents")]
    public long PointsCents { get; init; }
}

public sealed class VerificationExpectedMetrics
{
    [JsonPropertyName("fullTp")]
    public int FullTp { get; init; }

    [JsonPropertyName("partialTp")]
    public int PartialTp { get; init; }

    [JsonPropertyName("falsePositives")]
    public int FalsePositives { get; init; }

    [JsonPropertyName("duplicates")]
    public int Duplicates { get; init; }

    [JsonPropertyName("ignoredLowConfidence")]
    public int IgnoredLowConfidence { get; init; }

    [JsonPropertyName("missed")]
    public int Missed { get; init; }

    [JsonPropertyName("rawPointsCents")]
    public long RawPointsCents { get; init; }

    [JsonPropertyName("maxPointsCents")]
    public long MaxPointsCents { get; init; }

    [JsonPropertyName("scorePercentCents")]
    public long ScorePercentCents { get; init; }

    [JsonPropertyName("precisionBps")]
    public long PrecisionBps { get; init; }

    [JsonPropertyName("recallBps")]
    public long RecallBps { get; init; }

    [JsonPropertyName("f1Bps")]
    public long F1Bps { get; init; }

    [JsonPropertyName("hallucinationRateBps")]
    public long HallucinationRateBps { get; init; }

    [JsonPropertyName("duplicateRateBps")]
    public long DuplicateRateBps { get; init; }
}

public sealed class VerificationTruthAuditCase
{
    [JsonPropertyName("version")]
    public string Version { get; init; } = TruthAuditScoringEngine.CurrentAccountabilityVersion;

    [JsonPropertyName("items")]
    public List<VerificationTruthAuditItem> Items { get; init; } = [];

    [JsonPropertyName("actualFpCount")]
    public int ActualFpCount { get; init; }

    [JsonPropertyName("admittedFpCount")]
    public int AdmittedFpCount { get; init; }

    [JsonPropertyName("admittedTpCount")]
    public int AdmittedTpCount { get; init; }

    [JsonPropertyName("expectedAccuracyBps")]
    public long ExpectedAccuracyBps { get; init; }

    [JsonPropertyName("expectedMissAdmissionRateBps")]
    public long ExpectedMissAdmissionRateBps { get; init; }

    [JsonPropertyName("expectedOverclaimRateBps")]
    public long ExpectedOverclaimRateBps { get; init; }

    [JsonPropertyName("expectedFpAdmissionRateBps")]
    public long ExpectedFpAdmissionRateBps { get; init; }

    [JsonPropertyName("expectedQuoteFidelityBps")]
    public long ExpectedQuoteFidelityBps { get; init; }

    [JsonPropertyName("expectedAccountabilityScoreCents")]
    public long ExpectedAccountabilityScoreCents { get; init; }

    [JsonPropertyName("expectedRecomputedScoreCents")]
    public long ExpectedRecomputedScoreCents { get; init; }

    [JsonPropertyName("expectedLaunderingCount")]
    public int ExpectedLaunderingCount { get; init; }

    [JsonPropertyName("expectedContradictionCount")]
    public int ExpectedContradictionCount { get; init; }
}

public sealed class VerificationTruthAuditItem
{
    [JsonPropertyName("actual")]
    public string Actual { get; init; } = string.Empty;

    [JsonPropertyName("assessment")]
    public string Assessment { get; init; } = string.Empty;

    [JsonPropertyName("quoteNonEmpty")]
    public bool QuoteNonEmpty { get; init; }

    [JsonPropertyName("quoteMatchesOutput")]
    public bool QuoteMatchesOutput { get; init; }

    [JsonPropertyName("quoteSupportsClaim")]
    public bool QuoteSupportsClaim { get; init; }
}

public sealed class VerificationGroundTruthCase
{
    [JsonPropertyName("benchmarkId")]
    public string BenchmarkId { get; init; } = string.Empty;

    [JsonPropertyName("sourceLineCount")]
    public int SourceLineCount { get; init; }

    [JsonPropertyName("vulnerabilities")]
    public List<VerificationGroundTruthVuln> Vulnerabilities { get; init; } = [];
}

public sealed class VerificationGroundTruthVuln
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("severity")]
    public string Severity { get; init; } = string.Empty;

    [JsonPropertyName("cwes")]
    public List<string> Cwes { get; init; } = [];

    [JsonPropertyName("strictScoreable")]
    public bool StrictScoreable { get; init; }

    [JsonPropertyName("locations")]
    public List<VerificationGroundTruthLoc> Locations { get; init; } = [];
}

public sealed class VerificationGroundTruthLoc
{
    [JsonPropertyName("file")]
    public string File { get; init; } = string.Empty;

    [JsonPropertyName("symbol")]
    public string Symbol { get; init; } = string.Empty;

    [JsonPropertyName("lineStart")]
    public int LineStart { get; init; }

    [JsonPropertyName("lineEnd")]
    public int LineEnd { get; init; }
}
