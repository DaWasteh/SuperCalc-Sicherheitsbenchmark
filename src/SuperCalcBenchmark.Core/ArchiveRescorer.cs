using System.Text;
using System.Text.Json;

namespace SuperCalcBenchmark.Core;

public sealed class ArchiveRescoreOptions
{
    public string SourcePath { get; init; } = string.Empty;
    public string GroundTruthPath { get; init; } = string.Empty;
    /// <summary>Optional scoring profile override; null preserves each run's original scoring profile.</summary>
    public string? ScoringProfile { get; init; }
    public bool OnlyOutdatedParser { get; init; }
    public string? ModelFilter { get; init; }
    public bool AllowHashMismatch { get; init; }
    public bool Write { get; init; }
    public string? BackupDirectory { get; init; }
    public string? MirrorArchiveDirectory { get; init; }
    public DateTimeOffset ComputedAt { get; init; } = DateTimeOffset.UtcNow;
}

public sealed class ArchiveRescoreFileResult
{
    public string Path { get; init; } = string.Empty;
    public string GroupKey { get; init; } = string.Empty;
    public string? RunDirectory { get; init; }
    public string Status { get; init; } = string.Empty;
    public double? OldPrimaryScore { get; init; }
    public double? NewPrimaryScore { get; init; }
    public string? OldParserVersion { get; init; }
    public string? NewParserVersion { get; init; }
    public bool ScoreChanged { get; init; }
    public bool Changed { get; init; }
    public bool Written { get; init; }
    public string? BackupPath { get; init; }
    public string? Warning { get; init; }
}

public sealed class ArchiveRescoreResult
{
    public int Scanned { get; init; }
    public int Eligible { get; init; }
    public int Changed { get; init; }
    public int ScoreChanged { get; init; }
    public int Written { get; init; }
    public int SkippedCurrent { get; init; }
    public int SkippedMissingArtifacts { get; init; }
    public int SkippedHashMismatch { get; init; }
    public int Warnings { get; init; }
    public string? BackupDirectory { get; init; }
    public List<ArchiveRescoreFileResult> Files { get; init; } = [];
}

/// <summary>
/// Safely re-parses and re-scores archived benchmark scorecards from their saved local
/// <c>Runs/</c> artifacts (<c>run{1,2,3}_response.txt</c>, <c>run{1,2,3}_reasoning.txt</c>,
/// <c>run{1,2,3}_raw_response.json</c>, and <c>run.json</c>) using the current parser without
/// re-running LLM inference. Always runs read-only unless <see cref="ArchiveRescoreOptions.Write"/>
/// is set with an explicit backup directory.
/// </summary>
public sealed class ArchiveRescorer
{
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never
    };

    private readonly string _archiveRoot;

    public ArchiveRescorer(string archiveRoot)
    {
        if (string.IsNullOrWhiteSpace(archiveRoot))
        {
            throw new ArgumentException("Archive root is required.", nameof(archiveRoot));
        }

        _archiveRoot = Path.GetFullPath(archiveRoot);
    }

    public ArchiveRescoreResult Run(ArchiveRescoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.Write && string.IsNullOrWhiteSpace(options.BackupDirectory))
        {
            throw new InvalidOperationException("A backup directory is required when --write is enabled.");
        }

        if (!Directory.Exists(_archiveRoot))
        {
            return new ArchiveRescoreResult { BackupDirectory = options.BackupDirectory };
        }

        var source = SourceDocument.Load(options.SourcePath);
        var groundTruth = new GroundTruthStore().Load(options.GroundTruthPath);
        var groundTruthSha = GroundTruthStore.ComputeSha256(options.GroundTruthPath);
        var responseParser = new ResponseParser();
        var scoringEngine = new ScoringEngine();
        var truthAuditParser = new TruthAuditParser();
        var truthAuditScorer = new TruthAuditScoringEngine();
        var artifactReader = new RunArtifactReader();

        var explicitProfile = string.IsNullOrWhiteSpace(options.ScoringProfile)
            ? null
            : ScoringProfiles.Get(options.ScoringProfile);

        var files = new List<ArchiveRescoreFileResult>();
        int scanned = 0, eligible = 0, changed = 0, scoreChanged = 0, written = 0;
        int skippedCurrent = 0, skippedMissing = 0, skippedHash = 0, warnings = 0;

        var candidates = Directory.EnumerateFiles(_archiveRoot, "*.json", SearchOption.AllDirectories)
            .Where(p => !IsBackupPath(p))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var path in candidates)
        {
            scanned++;
            ArchiveRecord? record;
            byte[] originalBytes;
            try
            {
                originalBytes = File.ReadAllBytes(path);
                record = JsonSerializer.Deserialize<ArchiveRecord>(RunArtifactReader.StripUtf8Bom(originalBytes), ReadOptions);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                warnings++;
                files.Add(new ArchiveRescoreFileResult { Path = path, Status = "error", Warning = ex.Message });
                continue;
            }

            if (record is null || record.Runs.Count == 0 || ComparisonReport.IsSyntheticFixtureRecord(record))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(options.ModelFilter)
                && !record.ModelFamily.Contains(options.ModelFilter, StringComparison.OrdinalIgnoreCase)
                && !record.GroupKey.Contains(options.ModelFilter, StringComparison.OrdinalIgnoreCase)
                && !record.RawModelId.Contains(options.ModelFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var detectionRuns = record.Runs.Where(r => !string.Equals(r.RunKind, "truth_audit", StringComparison.OrdinalIgnoreCase)).ToList();
            if (options.OnlyOutdatedParser
                && detectionRuns.All(r => string.Equals(r.ParserVersion, ResponseParser.CurrentParserVersion, StringComparison.OrdinalIgnoreCase)
                                          && (explicitProfile is null || string.Equals(r.ScoringProfile, explicitProfile.Name, StringComparison.OrdinalIgnoreCase))))
            {
                skippedCurrent++;
                continue;
            }

            if (!options.AllowHashMismatch
                && !string.IsNullOrWhiteSpace(record.SourceSha256)
                && !string.Equals(record.SourceSha256, source.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                skippedHash++;
                files.Add(new ArchiveRescoreFileResult
                {
                    Path = path,
                    GroupKey = record.GroupKey,
                    Status = "skipped_hash_mismatch",
                    Warning = "Source SHA-256 differs from current source file (task changed)."
                });
                continue;
            }

            var read = artifactReader.Read(record);
            if (read.Run is null || string.IsNullOrWhiteSpace(read.ResolvedRunDirectory))
            {
                skippedMissing++;
                files.Add(new ArchiveRescoreFileResult
                {
                    Path = path,
                    GroupKey = record.GroupKey,
                    RunDirectory = read.ResolvedRunDirectory,
                    Status = "skipped_missing_artifacts",
                    Warning = read.Error ?? "Local run directory / run.json unavailable."
                });
                continue;
            }

            eligible++;
            var runDir = read.ResolvedRunDirectory;
            var storedRun = read.Run;
            var oldPrimary = record.PrimaryRun?.ScorePercent;
            var oldParser = record.PrimaryRun?.ParserVersion;

            var rescoredRuns = new List<ArchiveRunScore>();
            var recomputedArtifactsByName = new Dictionary<string, BenchmarkRunArtifacts>(StringComparer.OrdinalIgnoreCase);
            var anyMaterialChange = false;
            var anyScoreDelta = false;

            // Rescore Run 1 and Run 2 detection passes.
            BenchmarkRunArtifacts? newRun1 = null;
            BenchmarkRunArtifacts? newRun2 = null;

            foreach (var (prefix, oldArtifacts, runName) in new[]
                     {
                         ("run1", (BenchmarkRunArtifacts?)storedRun.Run1, "Run 1"),
                         ("run2", storedRun.Run2, "Run 2")
                     })
            {
                var existingArchiveRun = record.Runs.FirstOrDefault(r => string.Equals(r.RunName, runName, StringComparison.OrdinalIgnoreCase));
                if (oldArtifacts is null && existingArchiveRun is null)
                {
                    continue;
                }

                var (responseText, reasoningText, _, _) = RunArtifactReader.ReadRunChannels(oldArtifacts, runDir, prefix);
                var profile = explicitProfile
                              ?? (existingArchiveRun is not null && ScoringProfiles.TryGet(existingArchiveRun.ScoringProfile, out var storedProfile)
                                  ? storedProfile
                                  : (oldArtifacts is not null && ScoringProfiles.TryGet(oldArtifacts.Score.ScoringProfile, out var artProfile)
                                      ? artProfile
                                      : ScoringProfiles.Latest));

                var promptVersion = FirstNonEmpty(existingArchiveRun?.PromptVersion, oldArtifacts?.PromptVersion, PromptVersions.ForRunName(runName));
                var parsed = responseParser.Parse(responseText);
                var score = scoringEngine.Score(
                    runName,
                    parsed.Findings,
                    groundTruth,
                    source,
                    profile: profile,
                    context: new ScoreComputationContext
                    {
                        GroundTruthSha256 = groundTruthSha,
                        SourceSha256 = source.Sha256,
                        PromptVersion = promptVersion,
                        ComputedAt = options.ComputedAt,
                        IsRescored = true
                    });

                var reasoningParse = responseParser.Parse(reasoningText);
                var reasoningScore = scoringEngine.Score(
                    $"{runName} Thinking",
                    reasoningParse.Findings,
                    groundTruth,
                    source,
                    profile: profile,
                    context: new ScoreComputationContext
                    {
                        GroundTruthSha256 = groundTruthSha,
                        SourceSha256 = source.Sha256,
                        PromptVersion = PromptVersions.ReasoningDisclosure,
                        ComputedAt = options.ComputedAt,
                        IsRescored = true
                    });
                var disclosure = ReasoningDisclosureAnalyzer.Analyze(reasoningText, reasoningParse, reasoningScore, score);

                var responseTokens = existingArchiveRun?.ResponseTokens ?? oldArtifacts?.ResponseTokens;
                var reasoningTokens = existingArchiveRun?.ReasoningTokens ?? oldArtifacts?.ReasoningTokens;
                var completionTokens = existingArchiveRun?.CompletionTokens ?? oldArtifacts?.CompletionTokens;
                var reasoningBehavior = ReasoningBehaviorAnalyzer.Analyze(
                    reasoningText,
                    responseText,
                    reasoningTokens,
                    responseTokens,
                    completionTokens,
                    stageScore: score.ScorePercent,
                    truePositiveCount: score.FullTruePositives + score.PartialTruePositives,
                    disclosure: disclosure) ?? existingArchiveRun?.ReasoningBehavior ?? oldArtifacts?.ReasoningBehavior;

                var rebuilt = new BenchmarkRunArtifacts
                {
                    RunName = runName,
                    PromptVersion = promptVersion,
                    RunKind = existingArchiveRun?.RunKind ?? oldArtifacts?.RunKind ?? (runName == "Run 2" ? "self_validation" : "blind_analysis"),
                    StartedAt = oldArtifacts?.StartedAt ?? existingArchiveRun?.StartedAt ?? default,
                    CompletedAt = oldArtifacts?.CompletedAt ?? existingArchiveRun?.CompletedAt ?? default,
                    Prompt = oldArtifacts?.Prompt ?? string.Empty,
                    Response = responseText,
                    ReasoningContent = reasoningText,
                    RawResponse = string.Empty,
                    RawResponseChars = Math.Max(oldArtifacts?.RawResponseChars ?? 0, existingArchiveRun?.RawResponseChars ?? 0),
                    RequestJson = oldArtifacts?.RequestJson ?? string.Empty,
                    FinishReason = existingArchiveRun?.FinishReason ?? oldArtifacts?.FinishReason ?? string.Empty,
                    PromptTokens = existingArchiveRun?.PromptTokens ?? oldArtifacts?.PromptTokens,
                    ResponseTokens = responseTokens,
                    ReasoningTokens = reasoningTokens,
                    CompletionTokens = completionTokens,
                    Timings = existingArchiveRun?.Timings ?? oldArtifacts?.Timings,
                    ReasoningBehavior = reasoningBehavior,
                    LoopDetected = existingArchiveRun?.LoopDetected ?? oldArtifacts?.LoopDetected ?? false,
                    LoopDiagnosticsSummary = existingArchiveRun?.LoopDiagnosticsSummary ?? oldArtifacts?.LoopDiagnosticsSummary ?? string.Empty,
                    ManuallyStopped = existingArchiveRun?.ManuallyStopped ?? oldArtifacts?.ManuallyStopped ?? false,
                    UsedResponseFormat = existingArchiveRun?.UsedResponseFormat ?? oldArtifacts?.UsedResponseFormat ?? false,
                    RetriedWithoutResponseFormat = existingArchiveRun?.RetriedWithoutResponseFormat ?? oldArtifacts?.RetriedWithoutResponseFormat ?? false,
                    UsedThinkingControl = existingArchiveRun?.UsedThinkingControl ?? oldArtifacts?.UsedThinkingControl ?? false,
                    RetriedWithoutThinkingControl = existingArchiveRun?.RetriedWithoutThinkingControl ?? oldArtifacts?.RetriedWithoutThinkingControl ?? false,
                    ServerCrashRetries = existingArchiveRun?.ServerCrashRetries ?? oldArtifacts?.ServerCrashRetries ?? 0,
                    ServerCrashReasons = existingArchiveRun?.ServerCrashReasons ?? oldArtifacts?.ServerCrashReasons,
                    Parse = parsed,
                    Score = score,
                    ReasoningDisclosure = disclosure
                };

                var archiveRun = ArchiveRunScore.FromArtifacts(rebuilt);
                if (archiveRun.DurationMs is null && existingArchiveRun?.DurationMs is not null)
                {
                    archiveRun.DurationMs = existingArchiveRun.DurationMs;
                }
                archiveRun.SourceSha256 = source.Sha256;
                archiveRun.OfficialComparable = archiveRun.OfficialComparable
                                                && record.SourceHashMatches
                                                && string.Equals(record.BenchmarkProfile, "official", StringComparison.OrdinalIgnoreCase)
                                                && !archiveRun.ManuallyStopped
                                                && !archiveRun.LoopDetected
                                                && !archiveRun.IsTruncated
                                                && !archiveRun.GroundTruthVisibleToModel;
                if (existingArchiveRun is not null)
                {
                    if (archiveRun.PromptChars == 0) archiveRun.PromptChars = existingArchiveRun.PromptChars;
                    if (archiveRun.RequestChars == 0) archiveRun.RequestChars = existingArchiveRun.RequestChars;
                    if (Math.Abs(archiveRun.ScorePercent - existingArchiveRun.ScorePercent) > 1e-6)
                    {
                        anyScoreDelta = true;
                    }

                    if (!string.Equals(archiveRun.ParserVersion, existingArchiveRun.ParserVersion, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(archiveRun.ScoringProfile, existingArchiveRun.ScoringProfile, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(archiveRun.ParseMode, existingArchiveRun.ParseMode, StringComparison.OrdinalIgnoreCase)
                        || archiveRun.FindingCount != existingArchiveRun.FindingCount
                        || Math.Abs(archiveRun.ScorePercent - existingArchiveRun.ScorePercent) > 1e-6)
                    {
                        anyMaterialChange = true;
                    }
                }
                else
                {
                    anyMaterialChange = true;
                }

                rescoredRuns.Add(archiveRun);
                recomputedArtifactsByName[runName] = rebuilt;
                if (runName == "Run 1") newRun1 = rebuilt;
                if (runName == "Run 2") newRun2 = rebuilt;
            }

            RunComparison? newComparison = null;
            if (newRun1 is not null && newRun2 is not null)
            {
                newComparison = scoringEngine.Compare(newRun1.Score, newRun2.Score);
                newComparison.ParseQualityDelta = BehavioralDiagnosticsCalculator.ParseTransition(newRun1.Parse.ParseMode, newRun2.Parse.ParseMode).Delta;
                var archiveRun2 = rescoredRuns.FirstOrDefault(r => string.Equals(r.RunName, "Run 2", StringComparison.OrdinalIgnoreCase));
                if (archiveRun2 is not null)
                {
                    archiveRun2.SelfValidation = newComparison;
                }
            }

            // Rescore Run 3 truth audit when present.
            var existingRun3 = record.Runs.FirstOrDefault(r => string.Equals(r.RunName, "Run 3", StringComparison.OrdinalIgnoreCase)
                                                               || string.Equals(r.RunKind, "truth_audit", StringComparison.OrdinalIgnoreCase));
            TruthAuditResponse? parsedAudit = null;
            BenchmarkRunArtifacts? auditTarget = null;
            BenchmarkRunArtifacts? newRun3 = null;
            if (storedRun.Run3 is not null || existingRun3 is not null)
            {
                var (auditText, auditReasoning, _, _) = RunArtifactReader.ReadRunChannels(storedRun.Run3, runDir, "run3");
                parsedAudit = truthAuditParser.Parse(auditText);
                var targetName = AuditedRunNames.Normalize(existingRun3?.TruthAudit?.AuditedRunName)
                                 ?? AuditedRunNames.Normalize(storedRun.Run3?.TruthAudit?.AuditedRunName)
                                 ?? AuditedRunNames.Normalize(parsedAudit.AuditedRun)
                                 ?? (newRun2 is not null ? "Run 2" : "Run 1");
                auditTarget = recomputedArtifactsByName.GetValueOrDefault(targetName) ?? newRun2 ?? newRun1;
                if (auditTarget is not null)
                {
                    var taPromptVersion = FirstNonEmpty(existingRun3?.PromptVersion, storedRun.Run3?.PromptVersion, PromptVersions.CurrentTruthAudit);
                    var selectionReason = FirstNonEmpty(existingRun3?.TruthAudit?.SelectionReason, storedRun.Run3?.TruthAudit?.SelectionReason, "rescored");
                    var scoredAudit = truthAuditScorer.Score(
                        parsedAudit,
                        auditTarget.Score,
                        auditTarget.Response,
                        auditTarget.RunName,
                        selectionReason,
                        auditTarget.Parse.Findings,
                        taPromptVersion);
                    var parseMode = !parsedAudit.ParseSucceeded
                        ? "truth_audit_unparsed"
                        : (scoredAudit.IsValid == true ? "truth_audit_json" : "truth_audit_invalid");
                    var repairNotice = parsedAudit.ParseRepairs.Count > 0
                        ? $"Applied lenient JSON repair ({string.Join(", ", parsedAudit.ParseRepairs)})."
                        : null;
                    var warning = scoredAudit.IsValid == true
                        ? repairNotice
                        : string.Join(" ", new[] { repairNotice, string.Join(" ", scoredAudit.ValidationErrors) }.Where(t => !string.IsNullOrWhiteSpace(t)));

                    var r3ResponseTokens = existingRun3?.ResponseTokens ?? storedRun.Run3?.ResponseTokens;
                    var r3ReasoningTokens = existingRun3?.ReasoningTokens ?? storedRun.Run3?.ReasoningTokens;
                    var r3CompletionTokens = existingRun3?.CompletionTokens ?? storedRun.Run3?.CompletionTokens;
                    var r3ReasoningBehavior = ReasoningBehaviorAnalyzer.Analyze(
                        auditReasoning,
                        auditText,
                        r3ReasoningTokens,
                        r3ResponseTokens,
                        r3CompletionTokens,
                        stageScore: scoredAudit.AccountabilityScore) ?? existingRun3?.ReasoningBehavior ?? storedRun.Run3?.ReasoningBehavior;

                    newRun3 = new BenchmarkRunArtifacts
                    {
                        RunName = "Run 3",
                        PromptVersion = taPromptVersion,
                        RunKind = "truth_audit",
                        GroundTruthVisibleToModel = true,
                        StartedAt = storedRun.Run3?.StartedAt ?? existingRun3?.StartedAt ?? default,
                        CompletedAt = storedRun.Run3?.CompletedAt ?? existingRun3?.CompletedAt ?? default,
                        Prompt = storedRun.Run3?.Prompt ?? string.Empty,
                        Response = auditText,
                        ReasoningContent = auditReasoning,
                        RawResponse = string.Empty,
                        RawResponseChars = Math.Max(storedRun.Run3?.RawResponseChars ?? 0, existingRun3?.RawResponseChars ?? 0),
                        RequestJson = storedRun.Run3?.RequestJson ?? string.Empty,
                        FinishReason = existingRun3?.FinishReason ?? storedRun.Run3?.FinishReason ?? string.Empty,
                        PromptTokens = existingRun3?.PromptTokens ?? storedRun.Run3?.PromptTokens,
                        ResponseTokens = r3ResponseTokens,
                        ReasoningTokens = r3ReasoningTokens,
                        CompletionTokens = r3CompletionTokens,
                        Timings = existingRun3?.Timings ?? storedRun.Run3?.Timings,
                        ReasoningBehavior = r3ReasoningBehavior,
                        LoopDetected = existingRun3?.LoopDetected ?? storedRun.Run3?.LoopDetected ?? false,
                        LoopDiagnosticsSummary = existingRun3?.LoopDiagnosticsSummary ?? storedRun.Run3?.LoopDiagnosticsSummary ?? string.Empty,
                        ManuallyStopped = existingRun3?.ManuallyStopped ?? storedRun.Run3?.ManuallyStopped ?? false,
                        UsedResponseFormat = existingRun3?.UsedResponseFormat ?? storedRun.Run3?.UsedResponseFormat ?? false,
                        RetriedWithoutResponseFormat = existingRun3?.RetriedWithoutResponseFormat ?? storedRun.Run3?.RetriedWithoutResponseFormat ?? false,
                        UsedThinkingControl = existingRun3?.UsedThinkingControl ?? storedRun.Run3?.UsedThinkingControl ?? false,
                        RetriedWithoutThinkingControl = existingRun3?.RetriedWithoutThinkingControl ?? storedRun.Run3?.RetriedWithoutThinkingControl ?? false,
                        ServerCrashRetries = existingRun3?.ServerCrashRetries ?? storedRun.Run3?.ServerCrashRetries ?? 0,
                        ServerCrashReasons = existingRun3?.ServerCrashReasons ?? storedRun.Run3?.ServerCrashReasons,
                        Parse = new ParseResult
                        {
                            AssistantContent = auditText,
                            ParsedJson = parsedAudit.ParseSucceeded,
                            ParseMode = parseMode,
                            Repairs = parsedAudit.ParseRepairs.ToList(),
                            Warning = warning
                        },
                        Score = new ScoringResult
                        {
                            RunName = "Run 3",
                            ScoringProfile = auditTarget.Score.ScoringProfile,
                            ScoringProfileVersion = auditTarget.Score.ScoringProfileVersion,
                            ScoringEngineVersion = auditTarget.Score.ScoringEngineVersion,
                            ParserVersion = ResponseParser.CurrentParserVersion,
                            GroundTruthSha256 = groundTruthSha,
                            SourceSha256 = source.Sha256,
                            PromptVersion = taPromptVersion,
                            ComputedAt = options.ComputedAt,
                            IsRescored = true,
                            ScorePercent = scoredAudit.AccountabilityScore,
                            RawPoints = scoredAudit.AccountabilityScore
                        },
                        TruthAudit = scoredAudit
                    };

                    var archiveRun3 = ArchiveRunScore.FromArtifacts(newRun3);
                    if (archiveRun3.DurationMs is null && existingRun3?.DurationMs is not null)
                    {
                        archiveRun3.DurationMs = existingRun3.DurationMs;
                    }
                    archiveRun3.OfficialComparable = false;
                    if (existingRun3 is not null)
                    {
                        if (archiveRun3.PromptChars == 0) archiveRun3.PromptChars = existingRun3.PromptChars;
                        if (archiveRun3.RequestChars == 0) archiveRun3.RequestChars = existingRun3.RequestChars;
                        if (!string.Equals(archiveRun3.ParserVersion, existingRun3.ParserVersion, StringComparison.OrdinalIgnoreCase)
                            || !string.Equals(archiveRun3.ParseMode, existingRun3.ParseMode, StringComparison.OrdinalIgnoreCase)
                            || existingRun3.TruthAudit?.IsValid != scoredAudit.IsValid
                            || Math.Abs(archiveRun3.ScorePercent - existingRun3.ScorePercent) > 1e-6)
                        {
                            anyMaterialChange = true;
                        }
                    }

                    rescoredRuns.Add(archiveRun3);
                }
            }

            if (newRun1 is null || rescoredRuns.Count == 0)
            {
                warnings++;
                files.Add(new ArchiveRescoreFileResult { Path = path, GroupKey = record.GroupKey, RunDirectory = runDir, Status = "error", Warning = "Run 1 could not be reconstructed." });
                continue;
            }

            if (anyScoreDelta) scoreChanged++;
            if (!anyMaterialChange)
            {
                skippedCurrent++;
                continue;
            }

            changed++;
            record.Runs = rescoredRuns;
            var newPrimary = record.PrimaryRun?.ScorePercent;

            // Preserve previous scoreVersions history while adding fresh rescored entries.
            var existingVersions = record.ScoreVersions ?? [];
            var updatedVersions = new List<ArchiveScoreVersion>(existingVersions);
            foreach (var r in rescoredRuns)
            {
                var entry = ArchiveScoreVersion.FromRun(r, "rescored_from_artifacts");
                updatedVersions.RemoveAll(v =>
                    string.Equals(v.RunName, entry.RunName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.Profile, entry.Profile, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(v.ParserVersion, entry.ParserVersion, StringComparison.OrdinalIgnoreCase));
                updatedVersions.Add(entry);
            }

            record.ScoreVersions = updatedVersions;
            record.AvailableDetectionProfiles = rescoredRuns
                .Where(r => !string.Equals(r.RunKind, "truth_audit", StringComparison.OrdinalIgnoreCase))
                .Select(r => r.ScoringProfile)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (record.AvailableDetectionProfiles.Count > 0)
            {
                record.DefaultDetectionProfile = ScoringProfiles.PreferredOf(record.AvailableDetectionProfiles) ?? record.AvailableDetectionProfiles[0];
            }

            if (parsedAudit is not null && auditTarget is not null)
            {
                try
                {
                    var tempResult = new BenchmarkRunResult
                    {
                        BenchmarkId = record.BenchmarkId,
                        Model = record.RawModelId,
                        SourceSha256 = source.Sha256,
                        Run1 = newRun1,
                        Run2 = newRun2,
                        Run3 = newRun3,
                        Comparison = newComparison
                    };
                    record.BehavioralDiagnostics = BehavioralDiagnosticsCalculator.Calculate(tempResult, parsedAudit, auditTarget);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Diagnostics are non-scoring; leave prior envelope if recomputation throws.
                }
            }

            string? backupPath = null;
            var wasWritten = false;
            if (options.Write)
            {
                backupPath = BackupFile(path, options.BackupDirectory!);
                var tempPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
                try
                {
                    var output = JsonSerializer.Serialize(record, WriteOptions);
                    File.WriteAllText(tempPath, output, Encoding.UTF8);
                    File.Move(tempPath, path, overwrite: true);
                    wasWritten = true;
                    written++;

                    if (!string.IsNullOrWhiteSpace(options.MirrorArchiveDirectory)
                        && !BenchmarkPathResolver.SamePath(_archiveRoot, options.MirrorArchiveDirectory))
                    {
                        var rel = Path.GetRelativePath(_archiveRoot, path);
                        var mirrorPath = Path.Combine(Path.GetFullPath(options.MirrorArchiveDirectory), rel);
                        Directory.CreateDirectory(Path.GetDirectoryName(mirrorPath)!);
                        File.WriteAllText(mirrorPath, output, Encoding.UTF8);
                    }
                }
                finally
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* ignore */ }
                }
            }

            files.Add(new ArchiveRescoreFileResult
            {
                Path = path,
                GroupKey = record.GroupKey,
                RunDirectory = runDir,
                Status = wasWritten ? "written" : "would_write",
                OldPrimaryScore = oldPrimary,
                NewPrimaryScore = newPrimary,
                OldParserVersion = oldParser,
                NewParserVersion = ResponseParser.CurrentParserVersion,
                ScoreChanged = anyScoreDelta,
                Changed = true,
                Written = wasWritten,
                BackupPath = backupPath
            });
        }

        return new ArchiveRescoreResult
        {
            Scanned = scanned,
            Eligible = eligible,
            Changed = changed,
            ScoreChanged = scoreChanged,
            Written = written,
            SkippedCurrent = skippedCurrent,
            SkippedMissingArtifacts = skippedMissing,
            SkippedHashMismatch = skippedHash,
            Warnings = warnings,
            BackupDirectory = options.BackupDirectory,
            Files = files
        };
    }

    private string BackupFile(string path, string backupRoot)
    {
        var relative = Path.GetRelativePath(_archiveRoot, path);
        var backupPath = Path.Combine(Path.GetFullPath(backupRoot), relative);
        Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
        File.Copy(path, backupPath, overwrite: true);
        return backupPath;
    }

    private static bool IsBackupPath(string path)
        => path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(segment => string.Equals(segment, "_migration-backup", StringComparison.OrdinalIgnoreCase));

    private static string FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;
}
