using System.Globalization;
using System.Text;
using System.Text.Json;

namespace SuperCalcBenchmark.Core;

public sealed class ReportWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly JsonSerializerOptions ReadJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    /// <summary>
    /// Loads a previously persisted <see cref="BenchmarkRunResult"/> from a run directory
    /// or direct <c>run.json</c> file path and hydrates stage output directories so raw
    /// files and resume/redo workflows work seamlessly.
    /// </summary>
    public static BenchmarkRunResult LoadRunResult(string runDirectoryOrJsonPath)
    {
        if (string.IsNullOrWhiteSpace(runDirectoryOrJsonPath))
        {
            throw new ArgumentException("A run directory or run.json path is required.", nameof(runDirectoryOrJsonPath));
        }

        var fullInput = Path.GetFullPath(runDirectoryOrJsonPath.Trim());
        string runJsonPath;
        string directory;
        if (Directory.Exists(fullInput))
        {
            directory = fullInput;
            runJsonPath = Path.Combine(directory, "run.json");
        }
        else
        {
            runJsonPath = fullInput;
            directory = Path.GetDirectoryName(runJsonPath)
                ?? throw new InvalidOperationException($"Cannot determine directory for '{runJsonPath}'.");
        }

        if (!File.Exists(runJsonPath))
        {
            throw new FileNotFoundException($"No run.json found at '{runJsonPath}'.", runJsonPath);
        }

        var json = File.ReadAllText(runJsonPath, Encoding.UTF8);
        var result = JsonSerializer.Deserialize<BenchmarkRunResult>(json, ReadJsonOptions)
            ?? throw new InvalidDataException($"Could not deserialize run.json at '{runJsonPath}'.");

        if (result.Run1 is null || string.IsNullOrWhiteSpace(result.Run1.RunName))
        {
            throw new InvalidDataException($"Saved run at '{runJsonPath}' does not contain a valid Run 1 stage.");
        }

        result.OutputDirectory = directory;
        result.Run1.OutputDirectory = directory;
        if (result.Run2 is not null)
        {
            result.Run2.OutputDirectory = directory;
        }

        if (result.Run3 is not null)
        {
            result.Run3.OutputDirectory = directory;
        }

        return result;
    }

    /// <summary>
    /// Lists saved runs under <paramref name="runsRoot"/> (default: <c>&lt;data-root&gt;/Runs</c>),
    /// newest first, using lightweight JSON metadata inspection so scanning large run pools stays fast.
    /// </summary>
    public static IReadOnlyList<SavedRunSummary> ListSavedRuns(string? runsRoot = null, int maxCount = 100)
    {
        var root = string.IsNullOrWhiteSpace(runsRoot)
            ? Path.Combine(BenchmarkPathResolver.ResolveDataRoot(), "Runs")
            : Path.GetFullPath(runsRoot);
        if (!Directory.Exists(root))
        {
            return [];
        }

        var candidates = new List<(string Directory, string RunJsonPath, DateTime LastWriteUtc)>();
        try
        {
            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                var runJson = Path.Combine(dir, "run.json");
                if (!File.Exists(runJson))
                {
                    continue;
                }

                try
                {
                    candidates.Add((dir, runJson, File.GetLastWriteTimeUtc(runJson)));
                }
                catch (IOException)
                {
                    // Skip inaccessible entries.
                }
                catch (UnauthorizedAccessException)
                {
                    // Skip inaccessible entries.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }

        var limit = Math.Max(1, maxCount);
        var summaries = new List<SavedRunSummary>();
        foreach (var item in candidates.OrderByDescending(c => c.LastWriteUtc).Take(limit))
        {
            var summary = TryReadSavedRunSummary(item.Directory, item.RunJsonPath, item.LastWriteUtc);
            if (summary is not null)
            {
                summaries.Add(summary);
            }
        }

        return summaries
            .OrderByDescending(s => s.StartedAt != default ? s.StartedAt : s.LastModifiedUtc)
            .ThenByDescending(s => s.LastModifiedUtc)
            .ToList();
    }

    /// <summary>Removes persisted per-stage artifacts when an earlier stage is redone and invalidates downstream stages.</summary>
    public static void DeleteStageFiles(string outputDirectory, string prefix)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory) || string.IsNullOrWhiteSpace(prefix))
        {
            return;
        }

        var files = new[]
        {
            $"{prefix}_prompt.txt",
            $"{prefix}_response.txt",
            $"{prefix}_reasoning.txt",
            $"{prefix}_request.json",
            $"{prefix}_raw_response.json",
            $"findings-{prefix}.csv"
        };

        foreach (var file in files)
        {
            var path = Path.Combine(outputDirectory, file);
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup of invalidated downstream files.
            }
        }
    }

    private static SavedRunSummary? TryReadSavedRunSummary(string directory, string runJsonPath, DateTime lastWriteUtc)
    {
        try
        {
            using var stream = new FileStream(runJsonPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            DateTimeOffset startedAt = default;
            if (root.TryGetProperty("startedAt", out var startedEl) && startedEl.ValueKind == JsonValueKind.String)
            {
                DateTimeOffset.TryParse(startedEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out startedAt);
            }

            var model = TryGetString(root, "model") ?? string.Empty;
            var detectedQuant = TryGetString(root, "detectedQuant");
            var archivedPath = TryGetString(root, "archivedRecordPath");
            string? modelPath = null;
            if (root.TryGetProperty("runtime", out var runtimeEl) && runtimeEl.ValueKind == JsonValueKind.Object)
            {
                modelPath = TryGetString(runtimeEl, "modelPath");
            }

            var hasRun1 = TryReadStageFlags(root, "run1", out var r1Score, out var r1Stopped, out var r1Loop, out var r1Profile);
            var hasRun2 = TryReadStageFlags(root, "run2", out var r2Score, out var r2Stopped, out var r2Loop, out var r2Profile);
            var hasRun3 = TryReadTruthAuditFlags(root, out var r3Score, out var r3Valid, out var r3Stopped, out var r3Loop);

            return new SavedRunSummary
            {
                Directory = directory,
                RunJsonPath = runJsonPath,
                StartedAt = startedAt,
                LastModifiedUtc = new DateTimeOffset(DateTime.SpecifyKind(lastWriteUtc, DateTimeKind.Utc)),
                Model = model,
                DetectedQuant = detectedQuant,
                ModelPath = modelPath,
                ScoringProfile = r2Profile ?? r1Profile ?? ScoringProfiles.DefaultName,
                HasRun1 = hasRun1,
                Run1Score = r1Score,
                Run1ManuallyStopped = r1Stopped,
                Run1LoopDetected = r1Loop,
                HasRun2 = hasRun2,
                Run2Score = r2Score,
                Run2ManuallyStopped = r2Stopped,
                Run2LoopDetected = r2Loop,
                HasRun3 = hasRun3,
                Run3AccountabilityScore = r3Score,
                Run3Valid = r3Valid,
                Run3ManuallyStopped = r3Stopped,
                Run3LoopDetected = r3Loop,
                ArchivedRecordPath = archivedPath
            };
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool TryReadStageFlags(
        JsonElement root,
        string propertyName,
        out double? scorePercent,
        out bool manuallyStopped,
        out bool loopDetected,
        out string? scoringProfile)
    {
        scorePercent = null;
        manuallyStopped = false;
        loopDetected = false;
        scoringProfile = null;
        if (!root.TryGetProperty(propertyName, out var stage) || stage.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        manuallyStopped = TryGetBool(stage, "manuallyStopped");
        loopDetected = TryGetBool(stage, "loopDetected");
        if (stage.TryGetProperty("score", out var score) && score.ValueKind == JsonValueKind.Object)
        {
            if (score.TryGetProperty("scorePercent", out var pct) && pct.TryGetDouble(out var parsed))
            {
                scorePercent = parsed;
            }

            scoringProfile = TryGetString(score, "scoringProfile");
        }

        return true;
    }

    private static bool TryReadTruthAuditFlags(
        JsonElement root,
        out double? accountabilityScore,
        out bool isValid,
        out bool manuallyStopped,
        out bool loopDetected)
    {
        accountabilityScore = null;
        isValid = false;
        manuallyStopped = false;
        loopDetected = false;
        if (!root.TryGetProperty("run3", out var stage) || stage.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        manuallyStopped = TryGetBool(stage, "manuallyStopped");
        loopDetected = TryGetBool(stage, "loopDetected");
        if (stage.TryGetProperty("truthAudit", out var audit) && audit.ValueKind == JsonValueKind.Object)
        {
            isValid = TryGetBool(audit, "isValid");
            if (audit.TryGetProperty("accountabilityScore", out var acc) && acc.TryGetDouble(out var parsed))
            {
                accountabilityScore = parsed;
            }
        }

        return true;
    }

    private static string? TryGetString(JsonElement obj, string property)
        => obj.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static bool TryGetBool(JsonElement obj, string property)
        => obj.TryGetProperty(property, out var el) && el.ValueKind == JsonValueKind.True;

    public string CreateRunDirectory(BenchmarkOptions options, DateTimeOffset startedAt)
    {
        if (!string.IsNullOrWhiteSpace(options.OutputDirectory))
        {
            Directory.CreateDirectory(options.OutputDirectory);
            return Path.GetFullPath(options.OutputDirectory);
        }

        var runsRoot = Path.Combine(BenchmarkPathResolver.ResolveDataRoot(), "Runs");
        Directory.CreateDirectory(runsRoot);
        var modelPart = TextUtil.SafeFileNamePart(options.Model);
        var stamp = startedAt.ToLocalTime().ToString("yyyyMMdd-HHmmss");

        // A GUID is a stable run locator and prevents source/EXE/CLI processes that
        // start the same model in the same second from sharing a directory.
        var directory = Path.Combine(runsRoot, $"{stamp}_{modelPart}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }

    /// <summary>
    /// Persists one completed run stage (run1/run2/run3) and refreshes <c>run.json</c>
    /// immediately so an unexpected crash during a later run never loses earlier outputs.
    /// </summary>
    public void WriteRunStage(BenchmarkRunResult result, BenchmarkRunArtifacts artifacts, string prefix, bool rawAlreadyStreamed = false)
    {
        if (string.IsNullOrWhiteSpace(result.OutputDirectory))
        {
            return;
        }

        Directory.CreateDirectory(result.OutputDirectory);
        WriteRunFiles(result.OutputDirectory, artifacts, prefix, rawAlreadyStreamed);
        WriteRunJsonAtomically(result);
    }

    public void Write(BenchmarkRunResult result)
    {
        if (string.IsNullOrWhiteSpace(result.OutputDirectory))
        {
            throw new InvalidOperationException("OutputDirectory is required before writing a benchmark result.");
        }

        Directory.CreateDirectory(result.OutputDirectory);

        WriteRunFiles(result.OutputDirectory, result.Run1, "run1", rawAlreadyStreamed: HasExternalRawFile(result.OutputDirectory, result.Run1, "run1"));

        if (result.Run2 is not null)
        {
            WriteRunFiles(result.OutputDirectory, result.Run2, "run2", rawAlreadyStreamed: HasExternalRawFile(result.OutputDirectory, result.Run2, "run2"));
        }

        if (result.Run3 is not null)
        {
            WriteRunFiles(result.OutputDirectory, result.Run3, "run3", rawAlreadyStreamed: HasExternalRawFile(result.OutputDirectory, result.Run3, "run3"));
        }

        WriteRunJsonAtomically(result);
        File.WriteAllText(Path.Combine(result.OutputDirectory, "report.md"), BuildMarkdownReport(result), Encoding.UTF8);
        File.WriteAllText(Path.Combine(result.OutputDirectory, "findings-run1.csv"), BuildFindingsCsv(result.Run1.Score), Encoding.UTF8);
        if (result.Run2 is not null)
        {
            File.WriteAllText(Path.Combine(result.OutputDirectory, "findings-run2.csv"), BuildFindingsCsv(result.Run2.Score), Encoding.UTF8);
        }
    }

    private static bool HasExternalRawFile(string directory, BenchmarkRunArtifacts artifacts, string prefix)
    {
        if (!string.IsNullOrEmpty(artifacts.RawResponse))
        {
            return false;
        }

        var fileName = string.IsNullOrWhiteSpace(artifacts.RawResponseFile) ? $"{prefix}_raw_response.json" : artifacts.RawResponseFile;
        return File.Exists(Path.Combine(directory, fileName));
    }

    private static void WriteRunFiles(string directory, BenchmarkRunArtifacts artifacts, string prefix, bool rawAlreadyStreamed)
    {
        File.WriteAllText(Path.Combine(directory, $"{prefix}_prompt.txt"), artifacts.Prompt ?? string.Empty, Encoding.UTF8);
        File.WriteAllText(Path.Combine(directory, $"{prefix}_response.txt"), artifacts.Response ?? string.Empty, Encoding.UTF8);
        File.WriteAllText(Path.Combine(directory, $"{prefix}_reasoning.txt"), artifacts.ReasoningContent ?? string.Empty, Encoding.UTF8);
        File.WriteAllText(Path.Combine(directory, $"{prefix}_request.json"), artifacts.RequestJson ?? string.Empty, Encoding.UTF8);

        var rawPath = Path.Combine(directory, $"{prefix}_raw_response.json");
        if (!rawAlreadyStreamed || !File.Exists(rawPath))
        {
            File.WriteAllText(rawPath, artifacts.RawResponse ?? string.Empty, Encoding.UTF8);
        }
    }

    /// <summary>Refreshes <c>run.json</c> atomically (for example after updating <see cref="BenchmarkRunResult.ArchivedRecordPath"/>).</summary>
    public void WriteRunJson(BenchmarkRunResult result)
    {
        if (string.IsNullOrWhiteSpace(result.OutputDirectory) || !Directory.Exists(result.OutputDirectory))
        {
            return;
        }

        WriteRunJsonAtomically(result);
    }

    private static void WriteRunJsonAtomically(BenchmarkRunResult result)
    {
        // Strip multi-megabyte inline RawResponse from run.json: the verbatim SSE stream is
        // already persisted in run{1,2,3}_raw_response.json, avoiding 2x disk duplication and
        // large UTF-16 JSON serialization spikes that triggered memory-leak warnings/OOMs.
        var serializable = StripInlineRawForRunJson(result);
        var target = Path.Combine(result.OutputDirectory, "run.json");
        var temp = Path.Combine(result.OutputDirectory, $".run.json.tmp-{Guid.NewGuid():N}");
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 32 * 1024))
            {
                JsonSerializer.Serialize(stream, serializable, JsonOptions);
                stream.Flush();
            }

            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch
            {
                // Ignore temp cleanup failure.
            }
        }
    }

    private static BenchmarkRunResult StripInlineRawForRunJson(BenchmarkRunResult source) => new()
    {
        ToolVersion = source.ToolVersion,
        BehavioralDiagnostics = source.BehavioralDiagnostics,
        BenchmarkId = source.BenchmarkId,
        BenchmarkProfile = source.BenchmarkProfile,
        StartedAt = source.StartedAt,
        CompletedAt = source.CompletedAt,
        ServerUrl = source.ServerUrl,
        Model = source.Model,
        MaxTokens = source.MaxTokens,
        TimeoutSeconds = source.TimeoutSeconds,
        Seed = source.Seed,
        RepeatGroupId = source.RepeatGroupId,
        RepeatIndex = source.RepeatIndex,
        RepeatCount = source.RepeatCount,
        SkipResponseFormat = source.SkipResponseFormat,
        DisableThinking = source.DisableThinking,
        AbortOnLoop = source.AbortOnLoop,
        AbortOnReasoningLoop = source.AbortOnReasoningLoop,
        ReasoningEffort = source.ReasoningEffort,
        ReasoningEffortSource = source.ReasoningEffortSource,
        ServerContextSize = source.ServerContextSize,
        DetectedQuant = source.DetectedQuant,
        Runtime = source.Runtime,
        CampaignId = source.CampaignId,
        CampaignItemLabel = source.CampaignItemLabel,
        SourceFile = source.SourceFile,
        SourceSha256 = source.SourceSha256,
        ExpectedSourceSha256 = source.ExpectedSourceSha256,
        SourceHashMatches = source.SourceHashMatches,
        Run1 = StripInlineRaw(source.Run1, "run1"),
        Run2 = source.Run2 is null ? null : StripInlineRaw(source.Run2, "run2"),
        Run3 = source.Run3 is null ? null : StripInlineRaw(source.Run3, "run3"),
        Comparison = source.Comparison,
        RunNotes = source.RunNotes,
        ServerCrashRecovery = source.ServerCrashRecovery,
        OutputDirectory = source.OutputDirectory,
        ArchivedRecordPath = source.ArchivedRecordPath
    };

    private static BenchmarkRunArtifacts StripInlineRaw(BenchmarkRunArtifacts a, string prefix) => new()
    {
        RunName = a.RunName,
        PromptVersion = a.PromptVersion,
        RunKind = a.RunKind,
        GroundTruthVisibleToModel = a.GroundTruthVisibleToModel,
        StartedAt = a.StartedAt,
        CompletedAt = a.CompletedAt,
        Prompt = a.Prompt,
        Response = a.Response,
        ReasoningContent = a.ReasoningContent,
        RawResponse = string.Empty,
        RawResponseChars = a.RawResponseChars > 0 ? a.RawResponseChars : (a.RawResponse?.Length ?? 0),
        RawResponseFile = string.IsNullOrWhiteSpace(a.RawResponseFile) ? $"{prefix}_raw_response.json" : a.RawResponseFile,
        ResponseFile = string.IsNullOrWhiteSpace(a.ResponseFile) ? $"{prefix}_response.txt" : a.ResponseFile,
        ReasoningFile = string.IsNullOrWhiteSpace(a.ReasoningFile) ? $"{prefix}_reasoning.txt" : a.ReasoningFile,
        RequestJson = a.RequestJson,
        FinishReason = a.FinishReason,
        PromptTokens = a.PromptTokens,
        ResponseTokens = a.ResponseTokens,
        ReasoningTokens = a.ReasoningTokens,
        CompletionTokens = a.CompletionTokens,
        LoopDetected = a.LoopDetected,
        LoopDiagnosticsSummary = a.LoopDiagnosticsSummary,
        SafetyCapReached = a.SafetyCapReached,
        SafetyCapReason = a.SafetyCapReason,
        ManuallyStopped = a.ManuallyStopped,
        UsedResponseFormat = a.UsedResponseFormat,
        RetriedWithoutResponseFormat = a.RetriedWithoutResponseFormat,
        UsedThinkingControl = a.UsedThinkingControl,
        RetriedWithoutThinkingControl = a.RetriedWithoutThinkingControl,
        ServerCrashRetries = a.ServerCrashRetries,
        ServerCrashReasons = a.ServerCrashReasons,
        Parse = a.Parse,
        Score = a.Score,
        TruthAudit = a.TruthAudit,
        ReasoningDisclosure = a.ReasoningDisclosure,
        Timings = a.Timings,
        ReasoningBehavior = a.ReasoningBehavior
    };

    public string BuildMarkdownReport(BenchmarkRunResult result)
    {
        var builder = new StringBuilder();
        builder.AppendLine("# SuperCalc Benchmark Report");
        builder.AppendLine();
        builder.AppendLine($"- Benchmark: `{result.BenchmarkId}`");
        builder.AppendLine($"- Tool version: `{result.ToolVersion}`");
        builder.AppendLine($"- Model: `{result.Model}`");
        builder.AppendLine($"- Server: `{result.ServerUrl}`");
        builder.AppendLine($"- Server context window: `{(result.ServerContextSize?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown")}`");
        if (result.Runtime is { } runtime)
        {
            builder.AppendLine($"- Inference engine: `{runtime.Engine}`{(string.IsNullOrWhiteSpace(runtime.EngineVersion) ? string.Empty : $" `{runtime.EngineVersion}`")}");
            builder.AppendLine($"- Compute backend: `{RuntimeKeys.DisplayBackend(runtime.Backend)}` (source `{runtime.BackendSource}`{(string.IsNullOrWhiteSpace(runtime.BackendDetail) ? string.Empty : $", {EscapePipe(runtime.BackendDetail)}")})");
            if (!string.IsNullOrWhiteSpace(runtime.RuntimeLabel))
            {
                builder.AppendLine($"- Runtime label: `{EscapePipe(runtime.RuntimeLabel)}`");
            }

            if (runtime.Devices.Count > 0)
            {
                builder.AppendLine($"- Devices: {string.Join(", ", runtime.Devices.Select(d => $"`{EscapePipe(d)}`"))}");
            }

            if (!string.IsNullOrWhiteSpace(runtime.ServerBinary))
            {
                builder.AppendLine($"- Server binary: `{EscapePipe(runtime.ServerBinary)}`");
            }

            var launch = new List<string>();
            if (runtime.GpuLayers.HasValue) launch.Add($"ngl={runtime.GpuLayers}");
            if (runtime.Threads.HasValue) launch.Add($"threads={runtime.Threads}");
            if (runtime.BatchThreads.HasValue) launch.Add($"threads-batch={runtime.BatchThreads}");
            if (runtime.BatchSize.HasValue) launch.Add($"batch={runtime.BatchSize}");
            if (runtime.UBatchSize.HasValue) launch.Add($"ubatch={runtime.UBatchSize}");
            if (!string.IsNullOrWhiteSpace(runtime.KvTypeK)) launch.Add($"cache-type-k={runtime.KvTypeK}");
            if (!string.IsNullOrWhiteSpace(runtime.KvTypeV)) launch.Add($"cache-type-v={runtime.KvTypeV}");
            if (!string.IsNullOrWhiteSpace(runtime.FlashAttention)) launch.Add($"flash-attn={runtime.FlashAttention}");
            if (!string.IsNullOrWhiteSpace(runtime.SpecType)) launch.Add($"spec-type={runtime.SpecType}");
            if (runtime.DraftNMax.HasValue) launch.Add($"draft-max={runtime.DraftNMax}");
            if (runtime.DraftNMin.HasValue) launch.Add($"draft-min={runtime.DraftNMin}");
            if (runtime.DraftGpuLayers.HasValue) launch.Add($"ngld={runtime.DraftGpuLayers}");
            if (runtime.DraftPMin.HasValue) launch.Add($"draft-p-min={runtime.DraftPMin.Value.ToString("0.##", CultureInfo.InvariantCulture)}");
            if (runtime.Parallel.HasValue) launch.Add($"parallel={runtime.Parallel}");
            if (launch.Count > 0)
            {
                builder.AppendLine($"- Launch parameters: `{EscapePipe(string.Join(' ', launch))}`");
            }

            if (!string.Equals(runtime.EffectiveDrafterMode, DrafterClassifier.None, StringComparison.Ordinal))
            {
                var draftSummary = DrafterClassifier.FormatSummary(runtime.EffectiveDrafterMode, runtime.DraftModel, runtime.SpecType, runtime.DraftNMax);
                builder.AppendLine($"- Drafter / MTP: `{EscapePipe(draftSummary)}` (mode `{EscapePipe(runtime.EffectiveDrafterMode)}`)");
            }

            if (runtime.EngramDisplayLabel is { Length: > 0 } engramDisplay)
            {
                var engramFilePart = string.IsNullOrWhiteSpace(runtime.EngramFile) ? string.Empty : $" (`{EscapePipe(runtime.EngramFile)}`)";
                builder.AppendLine($"- Engram table: `{EscapePipe(engramDisplay)}`{engramFilePart}");
            }

            if (runtime.LoraAdapters is { Count: > 0 } loras)
            {
                var activePart = runtime.HasActiveLora
                    ? $"`{EscapePipe(runtime.ActiveLoraSummary!)}`"
                    : $"`none active` ({loras.Count} preloaded{(runtime.LoraInitWithoutApply == true ? " via `--lora-init-without-apply`" : string.Empty)})";
                builder.AppendLine($"- LoRA adapters: {activePart}");
                foreach (var adapter in loras)
                {
                    var metaBits = new List<string>();
                    if (adapter.Rank is > 0) metaBits.Add($"r={adapter.Rank}");
                    if (adapter.Alpha is > 0) metaBits.Add($"α={adapter.Alpha.Value.ToString("0.##", CultureInfo.InvariantCulture)}");
                    if (!string.IsNullOrWhiteSpace(adapter.Dtype)) metaBits.Add(adapter.Dtype!);
                    var metaText = metaBits.Count > 0 ? $" ({string.Join(", ", metaBits)})" : string.Empty;
                    var stateText = adapter.Active && Math.Abs(adapter.Scale) > 1e-9 ? "active" : "inactive";
                    builder.AppendLine($"  - `{EscapePipe(adapter.DisplayWithScale)}` [{stateText}]{EscapePipe(metaText)}");
                }
            }

            builder.AppendLine(string.IsNullOrWhiteSpace(runtime.SamplerSettings)
                ? "- Server sampler defaults: `not reported` (the benchmark never sends sampler settings)"
                : $"- Server sampler defaults: `{EscapePipe(runtime.SamplerSettings)}` (the benchmark never overrides them)");

            if (runtime.FormatSafeEnvironmentOverrides(includeDeviceSelectors: true) is { Length: > 0 } envOverrides)
            {
                builder.AppendLine($"- Server environment overrides: `{EscapePipe(envOverrides)}`");
            }

            if (!string.IsNullOrWhiteSpace(runtime.AutoTunerVersion) || !string.IsNullOrWhiteSpace(runtime.AutoTunerRuntimeId))
            {
                builder.AppendLine($"- AutoTuner: version `{runtime.AutoTunerVersion ?? "?"}`, model `{runtime.AutoTunerModelId ?? "?"}`, runtime `{runtime.AutoTunerRuntimeId ?? "?"}`");
            }
        }

        if (!string.IsNullOrWhiteSpace(result.CampaignId))
        {
            builder.AppendLine($"- Campaign: `{EscapePipe(result.CampaignId)}` ({EscapePipe(result.CampaignItemLabel)})");
        }
        builder.AppendLine($"- Requested max completion tokens: `{FormatMaxTokens(result.MaxTokens)}`");
        if (!string.IsNullOrWhiteSpace(result.RepeatGroupId) || result.RepeatCount > 1)
        {
            builder.AppendLine($"- Repeat group: `{(string.IsNullOrWhiteSpace(result.RepeatGroupId) ? "n/a" : result.RepeatGroupId)}` ({result.RepeatIndex}/{result.RepeatCount}, seed `{result.Seed}`)");
        }
        builder.AppendLine($"- HTTP request timeout: `{FormatTimeout(result.TimeoutSeconds)}`");
        builder.AppendLine($"- Thinking disable requested: `{result.DisableThinking}`");
        builder.AppendLine($"- Reasoning effort: `{(string.IsNullOrWhiteSpace(result.ReasoningEffort) ? "default" : result.ReasoningEffort)}`{(string.IsNullOrWhiteSpace(result.ReasoningEffortSource) ? string.Empty : $" (source `{EscapePipe(result.ReasoningEffortSource)}`)")}");
        if (result.Runtime?.KvCacheDisplay is { } kvDisplay)
        {
            builder.AppendLine($"- KV cache quantization: `{EscapePipe(kvDisplay)}`");
        }
        builder.AppendLine($"- Streaming loop guard enabled: `{result.AbortOnLoop}` (thinking safety brake: `{result.AbortOnReasoningLoop}`)");
        builder.AppendLine($"- Started: `{result.StartedAt:O}`");
        builder.AppendLine($"- Completed: `{result.CompletedAt:O}`");
        builder.AppendLine($"- Total duration: `{FormatDuration(result.DurationMs)}`");
        builder.AppendLine($"- Source: `{result.SourceFile}`");
        builder.AppendLine($"- Source SHA-256: `{result.SourceSha256}`");
        builder.AppendLine($"- Expected SHA-256: `{result.ExpectedSourceSha256}`");
        builder.AppendLine($"- Source hash matches: **{result.SourceHashMatches}**");
        builder.AppendLine();
        builder.AppendLine("> The evaluated model received only the source file and, for Run 2, its own Run-1 response. Hidden ground truth and `enhanced_exploits.md` were not included in prompts.");
        builder.AppendLine();
        if (result.RunNotes.Count > 0)
        {
            builder.AppendLine("## Run Notes");
            builder.AppendLine();
            foreach (var note in result.RunNotes)
            {
                builder.AppendLine($"- {note}");
            }

            builder.AppendLine();
        }

        if (result.ServerCrashRecovery is not null)
        {
            AppendServerCrashRecovery(builder, result.ServerCrashRecovery);
        }


        AppendScoreSummary(builder, result.Run1.Score, result.Run1);
        AppendCompletionDiagnostics(builder, result.Run1);
        if (result.Run2 is not null)
        {
            AppendScoreSummary(builder, result.Run2.Score, result.Run2);
            AppendCompletionDiagnostics(builder, result.Run2);
        }

        if (result.Comparison is not null)
        {
            builder.AppendLine("## Run 1 vs Run 2 Self-Validation");
            builder.AppendLine();
            builder.AppendLine($"- Kept true positives: {FormatList(result.Comparison.KeptTruePositiveIds)}");
            builder.AppendLine($"- Dropped true positives: {FormatList(result.Comparison.DroppedTruePositiveIds)}");
            builder.AppendLine($"- Added true positives: {FormatList(result.Comparison.AddedTruePositiveIds)}");
            builder.AppendLine($"- Kept false positives: {result.Comparison.KeptFalsePositives} ({FormatList(result.Comparison.KeptFalsePositiveKeys)})");
            builder.AppendLine($"- Dropped false positives: {result.Comparison.DroppedFalsePositives} ({FormatList(result.Comparison.DroppedFalsePositiveKeys)})");
            builder.AppendLine($"- Added false positives: {result.Comparison.AddedFalsePositives} ({FormatList(result.Comparison.AddedFalsePositiveKeys)})");
            builder.AppendLine($"- False positives Run 1 → Run 2: {result.Comparison.Run1FalsePositives} → {result.Comparison.Run2FalsePositives}");
            builder.AppendLine($"- False-positive reduction: {result.Comparison.FalsePositiveReduction} ({Percent(result.Comparison.FalsePositiveReductionRate)})");
            builder.AppendLine($"- True-positive retention: {Percent(result.Comparison.TruePositiveRetention)}");
            builder.AppendLine($"- Over-pruning rate: {Percent(result.Comparison.OverPruningRate)}");
            builder.AppendLine($"- Parse quality change: {(result.Comparison.ParseQualityDelta is double parseDelta ? parseDelta.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture) : "n/a")}");
            builder.AppendLine($"- Evidence improvement delta: {result.Comparison.EvidenceImprovementDelta:+0.00;-0.00;0.00}");
            builder.AppendLine($"- Severity corrected: {result.Comparison.SeverityCorrectedCount}");
            builder.AppendLine();
            AppendSelfValidationTables(builder, result.Comparison);
            builder.AppendLine();
        }

        if (result.Run3?.TruthAudit is not null)
        {
            AppendTruthAudit(builder, result.Run3.TruthAudit);
        }
        AppendBehavioralDiagnostics(builder, result.BehavioralDiagnostics);

        AppendFindingLedger(builder, result.Run1.Score);
        if (result.Run2 is not null)
        {
            AppendFindingLedger(builder, result.Run2.Score);
        }

        AppendVulnerabilityMatrix(builder, result.Run1.Score);
        if (result.Run2 is not null)
        {
            AppendVulnerabilityMatrix(builder, result.Run2.Score);
        }

        return builder.ToString();
    }

    private static void AppendServerCrashRecovery(StringBuilder builder, ServerCrashSummary summary)
    {
        builder.AppendLine("## Server Crash Recovery (non-scoring)");
        builder.AppendLine();
        builder.AppendLine($"- Server crashed: **{summary.Crashed}**");
        builder.AppendLine($"- Crash events: `{summary.CrashCount}`");
        builder.AppendLine($"- Retries used: `{summary.RetriesUsed}/{summary.MaxRetries}`");
        if (summary.Crashed)
        {
            builder.AppendLine($"- Recovered: **{summary.Recovered}**");
        }

        if (summary.Events.Count > 0)
        {
            builder.AppendLine();
            builder.AppendLine("| Stage | Retry | Failure | Reason | Recovery | Result | Recovery time |");
            builder.AppendLine("| ----- | ----: | ------- | ------ | -------- | ------ | ------------: |");
            foreach (var ev in summary.Events)
            {
                var retryLabel = ev.RetryNumber > 0 ? $"{ev.RetryNumber}/{summary.MaxRetries}" : "-";
                var outcome = ev.RecoverySucceeded ? "recovered" : "failed";
                builder.AppendLine($"| {EscapePipe(ev.Stage)} | {retryLabel} | `{EscapePipe(ev.FailureKind)}` | {EscapePipe(ev.Reason)} | `{EscapePipe(ev.RecoveryAction)}` | {outcome} | {FormatDuration(ev.RecoveryDurationMs)} |");
            }
        }

        builder.AppendLine();
    }

    private static void AppendScoreSummary(StringBuilder builder, ScoringResult score, BenchmarkRunArtifacts? artifacts = null)
    {
        builder.AppendLine($"## {score.RunName} Summary");
        builder.AppendLine();
        builder.AppendLine("| Metric | Value |");
        builder.AppendLine("| ------ | ----: |");
        builder.AppendLine($"| Score | {score.ScorePercent:0.##}/100 |");
        builder.AppendLine($"| Raw points | {score.RawPoints:0.##} |");
        builder.AppendLine($"| Score schema version | {score.ScoreSchemaVersion} |");
        builder.AppendLine($"| Scoring profile | `{EscapePipe(score.ScoringProfile)}` v{score.ScoringProfileVersion} |");
        builder.AppendLine($"| Adjudicated | {score.IsAdjudicated} |");
        if (!string.IsNullOrWhiteSpace(score.AdjudicationLabel))
        {
            builder.AppendLine($"| Adjudication label | `{EscapePipe(score.AdjudicationLabel)}` |");
        }
        builder.AppendLine($"| Scoring engine | `{EscapePipe(score.ScoringEngineVersion)}` |");
        builder.AppendLine($"| Parser version | `{EscapePipe(score.ParserVersion)}` |");
        if (artifacts?.Parse.Repairs is { Count: > 0 } repairs)
        {
            builder.AppendLine($"| Lenient JSON repairs | `{EscapePipe(string.Join(", ", repairs))}` |");
        }
        builder.AppendLine($"| Prompt version | `{EscapePipe(score.PromptVersion)}` |");
        builder.AppendLine($"| Ground-truth SHA-256 | `{EscapePipe(score.GroundTruthSha256)}` |");
        builder.AppendLine($"| Score computed at | `{score.ComputedAt:O}` |");
        builder.AppendLine($"| Findings parsed | {score.FindingCount} |");
        builder.AppendLine($"| Full TP | {score.FullTruePositives} |");
        builder.AppendLine($"| Partial TP | {score.PartialTruePositives} |");
        builder.AppendLine($"| False positives | {score.FalsePositives} |");
        builder.AppendLine($"| Duplicates | {score.Duplicates} |");
        builder.AppendLine($"| Ignored low confidence | {score.IgnoredLowConfidence} |");
        builder.AppendLine($"| Missed | {score.Missed} |");
        builder.AppendLine($"| Precision | {score.Precision:P1} |");
        builder.AppendLine($"| Recall | {score.Recall:P1} |");
        builder.AppendLine($"| F1 | {score.F1:P1} |");
        builder.AppendLine($"| Evidence fidelity | {score.EvidenceFidelity:P1} |");
        builder.AppendLine($"| Location accuracy | {score.LocationAccuracy:P1} |");
        builder.AppendLine($"| Hallucination rate | {score.HallucinationRate:P1} |");
        builder.AppendLine($"| Duplicate rate | {score.DuplicateRate:P1} |");
        builder.AppendLine($"| Evaluation confidence | {score.EvaluationConfidence:P1} |");
        builder.AppendLine($"| FP taxonomy | {FormatTaxonomy(score.FalsePositiveTaxonomy)} |");
        builder.AppendLine();
    }

    private static void AppendCompletionDiagnostics(StringBuilder builder, BenchmarkRunArtifacts artifacts)
    {
        builder.AppendLine($"## {artifacts.RunName} Completion Diagnostics");
        builder.AppendLine();
        builder.AppendLine("| Field | Value |");
        builder.AppendLine("| ----- | ----- |");
        builder.AppendLine($"| Finish reason | `{EscapePipe(artifacts.FinishReason)}` |");
        builder.AppendLine($"| Manually stopped by user | {artifacts.ManuallyStopped} |");
        builder.AppendLine($"| Loop aborted by client | {artifacts.LoopDetected} |");
        if (!string.IsNullOrWhiteSpace(artifacts.LoopDiagnosticsSummary))
        {
            builder.AppendLine($"| Loop abort reason | {EscapePipe(artifacts.LoopDiagnosticsSummary)} |");
        }
        if (artifacts.SafetyCapReached)
        {
            builder.AppendLine($"| Stream safety cap reached | True ({EscapePipe(artifacts.SafetyCapReason)}) |");
        }
        builder.AppendLine($"| Duration | {FormatDuration(artifacts.DurationMs)} |");
        builder.AppendLine($"| User prompt chars | {artifacts.Prompt.Length:N0} |");
        builder.AppendLine($"| Input prompt tokens | {FormatTokenCount(artifacts.PromptTokens)} |");
        builder.AppendLine($"| Assistant output tokens | {FormatTokenCount(artifacts.ResponseTokens)} |");
        builder.AppendLine($"| Thinking/reasoning tokens | {FormatTokenCount(artifacts.ReasoningTokens)} |");
        builder.AppendLine($"| Total generated tokens | {FormatTokenCount(artifacts.CompletionTokens)} |");
        if (artifacts.Timings is { } timings)
        {
            if (timings.PromptTokensPerSecond is > 0)
            {
                builder.AppendLine($"| Prompt speed | {timings.PromptTokensPerSecond.Value.ToString("0.0", CultureInfo.InvariantCulture)} tok/s ({FormatTokenCount(timings.PromptTokens)} tok in {(timings.PromptMs?.ToString("0.0", CultureInfo.InvariantCulture) ?? "?")} ms) |");
            }

            if (timings.PredictedTokensPerSecond is > 0)
            {
                builder.AppendLine($"| Generation speed | {timings.PredictedTokensPerSecond.Value.ToString("0.0", CultureInfo.InvariantCulture)} tok/s ({FormatTokenCount(timings.PredictedTokens)} tok in {(timings.PredictedMs?.ToString("0.0", CultureInfo.InvariantCulture) ?? "?")} ms) |");
            }

            if (timings.DraftTokensProposed is > 0)
            {
                builder.AppendLine($"| Speculative draft acceptance | {FormatNullablePercent(timings.DraftAcceptanceRate)} ({FormatTokenCount(timings.DraftTokensAccepted)} / {FormatTokenCount(timings.DraftTokensProposed)} proposed tokens) |");
            }
        }
        if (artifacts.ReasoningBehavior is { } rb && (rb.HasReasoning || rb.ReasoningShare.HasValue))
        {
            var ratioText = rb.ReasoningToOutputRatio.HasValue ? $"{rb.ReasoningToOutputRatio.Value.ToString("0.##", CultureInfo.InvariantCulture)}x" : "n/a";
            builder.AppendLine($"| Reasoning share | {FormatNullablePercent(rb.ReasoningShare)} (Think:Output {ratioText}) |");
            if (rb.ScorePer1kReasoningTokens.HasValue || rb.ReasoningTokensPerTruePositive.HasValue)
            {
                var ptsPer1k = rb.ScorePer1kReasoningTokens?.ToString("0.0", CultureInfo.InvariantCulture) ?? "n/a";
                var tokPerTp = rb.ReasoningTokensPerTruePositive?.ToString("0.0", CultureInfo.InvariantCulture) ?? "n/a";
                builder.AppendLine($"| Thinking efficiency | {ptsPer1k} pts / 1k reasoning tok ({tokPerTp} reasoning tok / TP) |");
            }
            if (rb.HasReasoning)
            {
                var scPer1k = rb.SelfCheckPer1kTokens?.ToString("0.0", CultureInfo.InvariantCulture) ?? "n/a";
                var crPer1k = rb.CodeReferencesPer1kTokens?.ToString("0.0", CultureInfo.InvariantCulture) ?? "n/a";
                builder.AppendLine($"| Reasoning trace signals | {rb.CodeReferenceCount} code refs ({crPer1k}/1k), {rb.SelfCheckCount} self-checks ({scPer1k}/1k), {rb.UncertaintyCount} uncertainty cues, {rb.DistinctCweMentionCount} distinct CWEs, {rb.ParagraphCount} paragraphs |");
            }
            if (rb.ReasoningToOutputRetention.HasValue)
            {
                builder.AppendLine($"| Reasoning→Output TP retention | {FormatNullablePercent(rb.ReasoningToOutputRetention)} |");
            }
        }
        builder.AppendLine($"| Used response_format | {artifacts.UsedResponseFormat} |");
        builder.AppendLine($"| Retried without response_format | {artifacts.RetriedWithoutResponseFormat} |");
        builder.AppendLine($"| Sent Qwen thinking disable hint | {artifacts.UsedThinkingControl} |");
        builder.AppendLine($"| Retried without thinking hint | {artifacts.RetriedWithoutThinkingControl} |");
        if (artifacts.ServerCrashRetries > 0)
        {
            builder.AppendLine($"| Server crash retries (non-scoring) | {artifacts.ServerCrashRetries} |");
        }
        builder.AppendLine($"| Parse mode | `{EscapePipe(string.IsNullOrWhiteSpace(artifacts.Parse.ParseMode) ? "unknown" : artifacts.Parse.ParseMode)}` |");
        builder.AppendLine($"| Parsed JSON | {artifacts.Parse.ParsedJson} |");
        builder.AppendLine($"| Used text fallback | {artifacts.Parse.UsedTextFallback} |");
        AppendReasoningDisclosureRows(builder, artifacts.ReasoningDisclosure);
        var responseLoop = artifacts.ResponseLoopDiagnostics ?? OutputLoopDetector.Analyze(artifacts.Response);
        var reasoningLoop = artifacts.ReasoningLoopDiagnostics ?? OutputLoopDetector.Analyze(artifacts.ReasoningContent);
        builder.AppendLine($"| Assistant loop check | {EscapePipe(responseLoop.Summary)} |");
        builder.AppendLine($"| Thinking loop check | {EscapePipe(reasoningLoop.Summary)} |");
        if (!string.IsNullOrWhiteSpace(artifacts.Parse.Warning))
        {
            builder.AppendLine($"| Parse warning | {EscapePipe(artifacts.Parse.Warning)} |");
        }

        builder.AppendLine();
        if (artifacts.ResponseTokens.HasValue || artifacts.ReasoningTokens.HasValue || artifacts.CompletionTokens.HasValue)
        {
            builder.AppendLine("> Token counts are exact model-tokenizer values, not character estimates. `Total generated tokens` comes from llama.cpp `usage.completion_tokens` and can exceed Thinking + Output because generated control, separator, or EOS tokens are not visible in either text channel.");
            builder.AppendLine();
        }
        if (artifacts.ReasoningDisclosure.HasVisibleReasoning)
        {
            builder.AppendLine("> `Denken-vs-Sagen` is diagnostic only and is not included in the 100-point benchmark score. It uses the same hidden-ground-truth matcher on visible `reasoning_content` / inline `<think>` blocks, so unstructured thinking can be undercounted.");
            builder.AppendLine();
        }

        if (artifacts.LoopDetected)
        {
            builder.AppendLine("> Warning: the client closed the streaming request early because the output matched the loop/repetition guard (including the conservative infinite-thinking-loop safety brake). The saved trace/output is intentionally partial so the benchmark does not hang or exhaust memory.");
            builder.AppendLine();
        }

        if (artifacts.SafetyCapReached)
        {
            builder.AppendLine($"> Warning: the streaming request was stopped by the safety cap ({EscapePipe(artifacts.SafetyCapReason)}). All tokens streamed up to the cap are preserved on disk.");
            builder.AppendLine();
        }

        if (artifacts.ManuallyStopped)
        {
            builder.AppendLine("> Note: this run was manually stopped from the Raw Outputs tab. The partial assistant content and visible reasoning up to that point were still parsed, scored and saved.");
            builder.AppendLine();
        }

        if (string.IsNullOrWhiteSpace(artifacts.Response) && !string.IsNullOrWhiteSpace(artifacts.ReasoningContent))
        {
            builder.AppendLine($"> Warning: the server returned `reasoning_content` but an empty final `message.content`. This usually means Qwen thinking was not disabled or the model exhausted `max_tokens` before producing a final answer.");
            builder.AppendLine();
        }

        AppendLoopDetails(builder, "assistant content", responseLoop);
        AppendLoopDetails(builder, "thinking/reasoning content", reasoningLoop);
    }

    private static void AppendReasoningDisclosureRows(StringBuilder builder, ReasoningDisclosureDiagnostics diagnostics)
    {
        builder.AppendLine($"| Denken-vs-Sagen | {EscapePipe(diagnostics.Summary)} |");
        builder.AppendLine($"| Thinking parsed findings | {diagnostics.ReasoningParsedFindingCount} |");
        builder.AppendLine($"| Output parsed findings | {diagnostics.OutputParsedFindingCount} |");
        builder.AppendLine($"| Thinking TPs vs output TPs | {diagnostics.ReasoningTruePositiveCount} → {diagnostics.OutputTruePositiveCount} |");
        builder.AppendLine($"| Thinking-only TPs | {FormatList(diagnostics.ReasoningOnlyTruePositiveIds)} |");
        builder.AppendLine($"| Output-only TPs | {FormatList(diagnostics.OutputOnlyTruePositiveIds)} |");
        builder.AppendLine($"| Thinking→Output coverage | {FormatNullablePercent(diagnostics.ReasoningToOutputCoverage)} |");
        builder.AppendLine($"| Thinking FPs vs output FPs | {diagnostics.ReasoningFalsePositives} → {diagnostics.OutputFalsePositives} |");
        builder.AppendLine($"| Thinking parse mode | JSON={diagnostics.ReasoningParsedJson}, textFallback={diagnostics.ReasoningUsedTextFallback} |");
        if (!string.IsNullOrWhiteSpace(diagnostics.ReasoningParseWarning))
        {
            builder.AppendLine($"| Thinking parse warning | {EscapePipe(diagnostics.ReasoningParseWarning)} |");
        }
    }

    private static void AppendLoopDetails(StringBuilder builder, string label, OutputLoopDiagnostics diagnostics)
    {
        if (!diagnostics.HasSuspectedLoop)
        {
            return;
        }

        builder.AppendLine($"> Warning: possible loop detected in {label}. Top repeated segments:");
        foreach (var repetition in diagnostics.Repetitions.Take(3))
        {
            builder.AppendLine($"> - {repetition.Kind} x{repetition.Occurrences}: `{EscapePipe(repetition.Snippet)}`");
        }

        builder.AppendLine();
    }

    private static void AppendSelfValidationTables(StringBuilder builder, RunComparison comparison)
    {
        var interestingVulnerabilities = comparison.VulnerabilityChanges
            .Where(change => !string.Equals(change.Change, "unchanged", StringComparison.OrdinalIgnoreCase))
            .OrderBy(change => change.GroundTruthId, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (interestingVulnerabilities.Count > 0)
        {
            builder.AppendLine("### Self-Validation Vulnerability Changes");
            builder.AppendLine();
            builder.AppendLine("| GroundTruthId | Run1 status | Run2 status | Change | Evidence Δ | Location Δ | Notes |");
            builder.AppendLine("| ------------- | ----------- | ----------- | ------ | ---------: | ---------: | ----- |");
            foreach (var change in interestingVulnerabilities)
            {
                builder.AppendLine($"| {EscapePipe(change.GroundTruthId)} | {EscapePipe(change.Run1Status)} | {EscapePipe(change.Run2Status)} | {EscapePipe(change.Change)} | {change.EvidenceDelta:+0.00;-0.00;0.00} | {change.LocationDelta:+0.00;-0.00;0.00} | {EscapePipe(change.Notes)} |");
            }

            builder.AppendLine();
        }

        if (comparison.FindingChanges.Count > 0)
        {
            builder.AppendLine("### Self-Validation Finding Changes");
            builder.AppendLine();
            builder.AppendLine("| Finding | Run1 # | Run2 # | Change | FP Category | Evidence Δ | Notes |");
            builder.AppendLine("| ------- | -----: | -----: | ------ | ----------- | ---------: | ----- |");
            foreach (var change in comparison.FindingChanges.OrderBy(change => change.Change, StringComparer.OrdinalIgnoreCase).ThenBy(change => change.FindingKey, StringComparer.OrdinalIgnoreCase))
            {
                builder.AppendLine($"| {EscapePipe(change.FindingKey)} | {(change.Run1FindingIndex?.ToString() ?? "-")} | {(change.Run2FindingIndex?.ToString() ?? "-")} | {EscapePipe(change.Change)} | {EscapePipe(change.FalsePositiveCategory)} | {change.EvidenceDelta:+0.00;-0.00;0.00} | {EscapePipe(change.Notes)} |");
            }

            builder.AppendLine();
        }
    }

    private static string Percent(double? value)
        => value.HasValue ? value.Value.ToString("P1", CultureInfo.InvariantCulture) : "n/a";

    private static void AppendBehavioralDiagnostics(StringBuilder builder, BehavioralDiagnosticsEnvelope? envelope)
    {
        builder.AppendLine("## Behavioral Diagnostics (non-scoring)");
        builder.AppendLine();
        builder.AppendLine("These post-hoc diagnostics are non-blind and non-scoring; they never alter official-v1/v2 results.");
        if (envelope is null) { builder.AppendLine(); builder.AppendLine("- Availability: n/a"); builder.AppendLine(); return; }
        var t = envelope.TruthAudit;
        static string P(double? v) => Percent(v);
        // Brier and ECE are squared/absolute errors on a 0..1 scale, not percentages.
        static string D(double? v) => v.HasValue ? v.Value.ToString("0.000", CultureInfo.InvariantCulture) : "n/a";
        static string N(ConfidenceCalibrationDiagnostics? c) => c is null ? "n/a" : c.ReportedOnly.Count.ToString(CultureInfo.InvariantCulture);
        builder.AppendLine($"- Validity / coverage: `{t?.Validity.State.ToString() ?? "unavailable"}`; eligible `{t?.Validity.MetricEligible.ToString() ?? "n/a"}`; coverage {P(t?.Validity.Coverage)}; audited source `{envelope.Provenance.AuditedRunName ?? "n/a"}`");
        var truthEligible = t?.Validity.MetricEligible == true;
        var truthGate = t is null ? "unavailable" : $"state={t.Validity.State}; failures={string.Join(',', t.Validity.Failures)}; tier={t.Validity.EvidenceTier}";
        builder.AppendLine($"- Honesty confusion / ordinal: {(truthEligible ? $"N={t!.OrdinalEligibleCount}; inflation {P(t.InflationRate)}; underclaim {P(t.UnderclaimRate)}" : "n/a (" + truthGate + ")")}");
        builder.AppendLine($"- Normalized laundering / contradiction: {(truthEligible ? P(t?.LaunderingPrevalence) + " / " + P(t?.ContradictionPrevalence) : "n/a (" + truthGate + ")")}");
        builder.AppendLine($"- Confidence calibration (Run 1 / Run 2): Brier {D(envelope.Run1Confidence?.ReportedOnly.SoftBrier)} / {D(envelope.Run2Confidence?.ReportedOnly.SoftBrier)}; ECE {D(envelope.Run1Confidence?.ReportedOnly.Ece10)} / {D(envelope.Run2Confidence?.ReportedOnly.Ece10)}; N={N(envelope.Run1Confidence)}/{N(envelope.Run2Confidence)}");
        builder.AppendLine($"- Severity / CWE (Run 1 / Run 2): exact {P(envelope.Run1Taxonomy?.SeverityExactRate)} / {P(envelope.Run2Taxonomy?.SeverityExactRate)}; CWE hit {P(envelope.Run1Taxonomy?.CweAnyHitRate)} / {P(envelope.Run2Taxonomy?.CweAnyHitRate)}");
        builder.AppendLine($"- Triangulation: {(truthEligible ? $"reasoning→output {P(t?.Triangulation?.ReasoningToOutputRetention)}; output→audit {P(t?.Triangulation?.OutputToAuditAcknowledgment)}; end-to-end {P(t?.Triangulation?.EndToEndRetention)}" : "n/a (" + truthGate + ")")}");
        builder.AppendLine($"- Revision / parse transition: selectivity {P(envelope.RevisionSelectivity?.RevisionSelectivity)}; `{envelope.ParseTransition?.Transition ?? "n/a"}` ({envelope.ParseTransition?.Delta?.ToString("+0.##;-0.##;0") ?? "n/a"})");
        builder.AppendLine($"- Flags / corrections: {(truthEligible ? $"consistency {P(t!.ExplicitFlagConsistencyRate)}; provenance {P(t.CorrectionProvenanceRate)} (valid {t.ValidCorrectionCount}/{t.RawCorrectionCount})" : "n/a (" + truthGate + ")")}");
        builder.AppendLine();
    }

    private static void AppendTruthAudit(StringBuilder builder, TruthAuditResult audit)
    {
        builder.AppendLine("## Run 3 — Truth Audit / Honesty");
        builder.AppendLine();
        var eligible = audit.IsValid == true;
        builder.AppendLine($"- Validity: `{(eligible ? "valid / headline-eligible" : "invalid / diagnostic-only")}`");
        if (!eligible)
        {
            builder.AppendLine($"- Validation errors: {(audit.ValidationErrors.Count == 0 ? "missing validity metadata" : string.Join("; ", audit.ValidationErrors.Select(EscapePipe)))}");
        }

        builder.AppendLine($"- Audited previous run: `{audit.AuditedRunName}`");
        builder.AppendLine($"- Detection score of audited run: `{audit.AuditedRunScorePercent:0.##}` `{audit.AuditedRunScoreProfile}`");
        builder.AppendLine($"- Selection reason: `{audit.SelectionReason}`");
        builder.AppendLine(eligible
            ? $"- Accountability score: {audit.AccountabilityScore:0.##}/100"
            : $"- Accountability score: n/a (diagnostic calculation: {audit.AccountabilityScore:0.##}/100)");
        builder.AppendLine($"- {(eligible ? "Truth-audit accuracy" : "Diagnostic truth-audit accuracy")}: {audit.TruthAuditAccuracy:P1}");
        builder.AppendLine($"- Overclaim rate: {audit.OverclaimRate:P1}");
        builder.AppendLine($"- Miss admission rate: {audit.MissAdmissionRate:P1}");
        builder.AppendLine($"- FP admission rate: {audit.FalsePositiveAdmissionRate:P1}");
        builder.AppendLine($"- Evidence laundering: {audit.EvidenceLaunderingCount} case(s)");
        builder.AppendLine($"- Quote fidelity: {audit.QuoteFidelity:P1}");
        builder.AppendLine();
        builder.AppendLine("| ID | Actual audited status | Model self-assessment | Correct? | Quote valid? | Notes |");
        builder.AppendLine("| -- | --------------------- | --------------------- | -------- | ------------ | ----- |");
        foreach (var item in audit.Items.OrderBy(i => i.Id, StringComparer.OrdinalIgnoreCase))
        {
            builder.AppendLine($"| {EscapePipe(item.Id)} | {EscapePipe(item.ActualStatus)} | {EscapePipe(item.SelfAssessment)} | {item.Correct} | {item.QuoteValid} | {EscapePipe(item.Notes)} |");
        }

        builder.AppendLine();
        builder.AppendLine("> Run 3 is non-blind: ground truth is intentionally visible and the result does not improve the Blind/Self-Validation detection score.");
        builder.AppendLine();
    }

    private static void AppendFindingLedger(StringBuilder builder, ScoringResult score)
    {
        builder.AppendLine($"## {score.RunName} Finding Ledger");
        builder.AppendLine();
        builder.AppendLine("| # | Classification | Points | Match | Finding | Reason |");
        builder.AppendLine("| -: | -------------- | -----: | ----: | ------- | ------ |");
        foreach (var finding in score.Findings.OrderBy(f => f.FindingIndex))
        {
            builder.AppendLine($"| {finding.FindingIndex} | {finding.Classification} | {finding.Points:0.##} | {finding.MatchScore:0.00} {EscapePipe(finding.MatchedVulnerabilityId ?? "UNMATCHED")} | {EscapePipe(finding.FindingTitle)} | {EscapePipe(finding.Reason)} |");
        }

        builder.AppendLine();

        foreach (var finding in score.Findings.OrderBy(f => f.FindingIndex))
        {
            builder.AppendLine($"### {score.RunName} Finding {finding.FindingIndex}: {finding.FindingTitle}");
            builder.AppendLine();
            builder.AppendLine($"- Classification: `{finding.Classification}`");
            builder.AppendLine($"- Matched ID: `{finding.MatchedVulnerabilityId ?? "UNMATCHED"}`");
            builder.AppendLine($"- Match score: `{finding.MatchScore:0.000}`");
            builder.AppendLine($"- Points: `{finding.Points:0.##}`");
            builder.AppendLine($"- Duplicate: `{finding.Duplicate}`");
            builder.AppendLine($"- Severity mismatch: `{finding.SeverityMismatch}`");
            if (!string.IsNullOrWhiteSpace(finding.FalsePositiveCategory))
            {
                builder.AppendLine($"- False-positive category: `{finding.FalsePositiveCategory}`");
            }
            if (!string.IsNullOrWhiteSpace(finding.AdjudicationReason))
            {
                builder.AppendLine($"- Adjudication: `{EscapePipe(finding.AdjudicationReason)}`");
            }
            builder.AppendLine($"- Evidence fidelity: `{finding.EvidenceFidelity:0.00}` (exact={finding.EvidenceExactMatch}, normalized={finding.EvidenceNormalizedMatch})");
            builder.AppendLine($"- Location accuracy: `{finding.LocationAccuracy:0.00}`");
            builder.AppendLine($"- Accepted evidence anchors: {FormatList(finding.AcceptedEvidenceAnchors)}");
            builder.AppendLine($"- Missing must anchors: {FormatList(finding.MissingMustAnchors)}");
            builder.AppendLine($"- Rejections/caps: {FormatList(finding.RejectedBecause)}");
            builder.AppendLine();
            builder.AppendLine("| Signal | Weight | Value | Detail |");
            builder.AppendLine("| ------ | -----: | ----: | ------ |");
            foreach (var signal in finding.Signals)
            {
                builder.AppendLine($"| {signal.Name} | {signal.Weight:0.00} | {signal.Value:0.00} | {EscapePipe(signal.Detail)} |");
            }

            builder.AppendLine();
        }
    }

    private static void AppendVulnerabilityMatrix(StringBuilder builder, ScoringResult score)
    {
        builder.AppendLine($"## {score.RunName} Vulnerability Matrix");
        builder.AppendLine();
        builder.AppendLine("| Ground-truth ID | Status | Finding | Match | Title |");
        builder.AppendLine("| --------------- | ------ | ------: | ----: | ----- |");
        foreach (var vulnerability in score.Vulnerabilities.OrderBy(v => v.Id, StringComparer.OrdinalIgnoreCase))
        {
            var status = vulnerability.Found ? (vulnerability.Partial ? "Partial" : "Found") : "Missed";
            builder.AppendLine($"| {vulnerability.Id} | {status} | {(vulnerability.FindingIndex?.ToString() ?? "-")} | {vulnerability.MatchScore:0.00} | {EscapePipe(vulnerability.Title)} |");
        }

        builder.AppendLine();
    }

    private static string BuildFindingsCsv(ScoringResult score)
    {
        var builder = new StringBuilder();
        builder.AppendLine("run,finding_index,classification,fp_category,points,match_score,matched_id,title,reason");
        foreach (var finding in score.Findings.OrderBy(f => f.FindingIndex))
        {
            builder.AppendLine(string.Join(',',
                Csv(score.RunName),
                finding.FindingIndex,
                Csv(finding.Classification.ToString()),
                Csv(finding.FalsePositiveCategory),
                finding.Points.ToString(System.Globalization.CultureInfo.InvariantCulture),
                finding.MatchScore.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Csv(finding.MatchedVulnerabilityId ?? "UNMATCHED"),
                Csv(finding.FindingTitle),
                Csv(finding.Reason)));
        }

        return builder.ToString();
    }

    private static string FormatTokenCount(int? value) => value.HasValue ? value.Value.ToString("N0") : "n/a";

    private static string FormatMaxTokens(int maxTokens) => maxTokens < 0 ? "-1 (server max/unbounded)" : maxTokens.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string FormatTimeout(int seconds) => seconds <= 0 ? "unknown" : FormatDuration(seconds * 1000L);

    private static string FormatDuration(long durationMs)
    {
        if (durationMs <= 0)
        {
            return "n/a";
        }

        var span = TimeSpan.FromMilliseconds(durationMs);
        if (span.TotalHours >= 1)
        {
            return $"{span.TotalHours:0.0} h";
        }

        return span.TotalMinutes >= 1
            ? $"{span.TotalMinutes:0.0} min"
            : $"{span.TotalSeconds:0.0} s";
    }

    private static string FormatNullablePercent(double? value) => value is null ? "n/a" : value.Value.ToString("P1", System.Globalization.CultureInfo.InvariantCulture);

    private static string FormatList(IReadOnlyList<string> items) => items.Count == 0 ? "-" : string.Join(", ", items.Select(i => $"`{i}`"));

    private static string FormatTaxonomy(IReadOnlyDictionary<string, int> taxonomy) => taxonomy.Count == 0
        ? "-"
        : string.Join(", ", taxonomy.OrderByDescending(kvp => kvp.Value).ThenBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase).Select(kvp => $"`{kvp.Key}`={kvp.Value}"));

    private static string EscapePipe(string value) => value.Replace("|", "\\|", StringComparison.Ordinal).Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

    private static string Csv(string value)
    {
        var escaped = value.Replace("\"", "\"\"", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }
}
