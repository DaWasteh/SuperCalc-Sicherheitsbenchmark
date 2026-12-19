using System.Text.Json;

namespace SuperCalcBenchmark.Core;

public sealed class BenchmarkRunner
{
    private const string ToolVersion = "0.9.0";

    private readonly GroundTruthStore _groundTruthStore;
    private readonly PromptBuilder _promptBuilder;
    private readonly ResponseParser _responseParser;
    private readonly ScoringEngine _scoringEngine;
    private readonly TruthAuditParser _truthAuditParser;
    private readonly TruthAuditScoringEngine _truthAuditScoringEngine;
    private readonly ReportWriter _reportWriter;
    private readonly Func<BenchmarkOptions, LlamaCppClient> _clientFactory;

    public BenchmarkRunner(
        GroundTruthStore? groundTruthStore = null,
        PromptBuilder? promptBuilder = null,
        ResponseParser? responseParser = null,
        ScoringEngine? scoringEngine = null,
        TruthAuditParser? truthAuditParser = null,
        TruthAuditScoringEngine? truthAuditScoringEngine = null,
        ReportWriter? reportWriter = null,
        Func<BenchmarkOptions, LlamaCppClient>? clientFactory = null)
    {
        _groundTruthStore = groundTruthStore ?? new GroundTruthStore();
        _promptBuilder = promptBuilder ?? new PromptBuilder();
        _responseParser = responseParser ?? new ResponseParser();
        _scoringEngine = scoringEngine ?? new ScoringEngine();
        _truthAuditParser = truthAuditParser ?? new TruthAuditParser();
        _truthAuditScoringEngine = truthAuditScoringEngine ?? new TruthAuditScoringEngine();
        _reportWriter = reportWriter ?? new ReportWriter();
        _clientFactory = clientFactory ?? (options => new LlamaCppClient(options.Timeout, apiKey: options.ServerApiKey));
    }

    public async Task<BenchmarkRunResult> RunAsync(
        BenchmarkOptions options,
        Action<string>? progress = null,
        CancellationToken cancellationToken = default,
        Action<BenchmarkRunArtifacts>? onRunCompleted = null,
        IProgress<ChatStreamDelta>? streamProgress = null,
        CancellationToken run1ManualAbortToken = default,
        CancellationToken run2ManualAbortToken = default,
        CancellationToken run3ManualAbortToken = default)
    {
        if (string.IsNullOrWhiteSpace(options.Model))
        {
            throw new ArgumentException("BenchmarkOptions.Model is required for a full LLM run.");
        }

        progress?.Invoke("Loading source and hidden ground truth...");
        var startedAt = DateTimeOffset.UtcNow;
        var source = SourceDocument.Load(options.SourcePath);
        var groundTruth = _groundTruthStore.Load(options.GroundTruthPath);
        var groundTruthSha256 = GroundTruthStore.ComputeSha256(options.GroundTruthPath);
        var scoringProfile = ScoringProfiles.Get(options.ScoringProfile);
        var truthAuditPromptVersion = PromptVersions.ResolveTruthAudit(
            options.TruthAuditPromptVersion,
            options.TruthAuditPromptPath,
            options.TruthAuditSchemaPath);
        ValidatePreflight(options, source, groundTruth);
        var assetIdentity = ResolveAssetIdentity(options);

        AutoTunerStatus? discoveredStatus = null;
        string? discoveredVersion = null;
        if (options.ProbeRuntime && LocalProcessInspector.IsLoopback(options.ServerUrl))
        {
            (discoveredStatus, discoveredVersion) = await TryDiscoverMatchingAutoTunerStatusAsync(options.ServerUrl, cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(options.ServerApiKey) && !string.IsNullOrWhiteSpace(discoveredStatus?.BackendApiKey))
            {
                options = options.With(serverApiKey: discoveredStatus.BackendApiKey);
            }
        }

        using var initialClient = _clientFactory(options);
        progress?.Invoke("Reading server context window...");
        var serverContextSize = await initialClient.GetServerContextSizeAsync(options.ServerUrl, cancellationToken).ConfigureAwait(false);

        // Ask llama-server for the authoritative file type (PR #25134, b9860+) so the archive
        // no longer has to guess the quant from the model file name. Best-effort: if the
        // server is unreachable or omits meta.ftype, ModelIdentity falls back to name detection.
        string? serverFtype = null;
        try
        {
            serverFtype = await initialClient.GetModelFtypeAsync(options.ServerUrl, options.Model, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(serverFtype))
            {
                progress?.Invoke($"Server reports model file type: {serverFtype}");
            }
        }
        catch
        {
            // Quant detection must never block a run; name-based fallback covers this.
        }

        // Identify the engine (llama.cpp/vLLM/...) and compute backend (Vulkan/HIP/CUDA/...)
        // that will answer. Metadata only: it is archived per scorecard so backend cohorts
        // can be compared, and it never influences parsing or scoring.
        ServerRuntimeInfo? presetRuntime = options.PresetRuntime;
        if (presetRuntime is null && discoveredStatus is not null)
        {
            presetRuntime = discoveredStatus.ToRuntimeInfo(discoveredVersion);
        }

        ServerRuntimeInfo? runtime = presetRuntime;
        if (options.ProbeRuntime)
        {
            try
            {
                progress?.Invoke("Detecting inference engine and backend...");
                using var probe = new ServerRuntimeProbe(timeout: TimeSpan.FromSeconds(8), apiKey: options.ServerApiKey);
                runtime = await probe.ProbeAsync(options.ServerUrl, options.RuntimeOverride, presetRuntime, inspectLocalProcess: true, cancellationToken).ConfigureAwait(false);
                progress?.Invoke("Runtime: " + runtime.Summary());
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                progress?.Invoke($"Runtime detection skipped ({ex.Message}).");
            }
        }
        else if (options.RuntimeOverride is { IsEmpty: false })
        {
            runtime = ServerRuntimeProbe.Compose(options.RuntimeOverride, presetRuntime, new ServerRuntimeProbe.ObservedFacts(), null);
        }

        var recoveryHandler = options.ServerCrashRecoveryHandler;
        if (recoveryHandler is null && options.ProbeRuntime && options.MaxServerCrashRetries > 0)
        {
            try
            {
                recoveryHandler = await AutoSingleRunServerCrashRecoveryHandler.CaptureAsync(
                    options.ServerUrl,
                    options.ServerApiKey,
                    runtime,
                    options.ServerRestartTimeout,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                progress?.Invoke($"Server crash-recovery capture skipped ({ex.Message}).");
            }
        }

        using var crashState = new CrashRecoveryState(
            initialClient,
            _clientFactory,
            options,
            runtime,
            recoveryHandler);

        var (reasoningEffort, reasoningEffortSource) = ServerRuntimeProbe.ResolveEffectiveReasoningEffort(options, runtime);

        var result = new BenchmarkRunResult
        {
            ToolVersion = ToolVersion,
            BenchmarkId = groundTruth.BenchmarkId,
            // Custom prompts, schema or answer key produce a result that is not comparable with
            // official runs; it is labelled instead of silently entering official comparisons.
            BenchmarkProfile = assetIdentity.CustomAssets && string.Equals(options.BenchmarkProfile, "official", StringComparison.OrdinalIgnoreCase)
                ? "custom-assets"
                : options.BenchmarkProfile,
            StartedAt = startedAt,
            ServerUrl = options.ServerUrl,
            Model = options.Model,
            Runtime = runtime,
            CampaignId = options.CampaignId,
            CampaignItemLabel = options.CampaignItemLabel,
            MaxTokens = options.MaxTokens,
            TimeoutSeconds = (int)Math.Ceiling(options.Timeout.TotalSeconds),
            Seed = options.Seed,
            RepeatGroupId = options.RepeatGroupId,
            RepeatIndex = Math.Max(1, options.RepeatIndex),
            RepeatCount = Math.Max(1, options.RepeatCount),
            SkipResponseFormat = options.SkipResponseFormat,
            DisableThinking = options.DisableThinking,
            AbortOnLoop = options.AbortOnLoop,
            AbortOnReasoningLoop = options.AbortOnReasoningLoop,
            ReasoningEffort = reasoningEffort,
            ReasoningEffortSource = reasoningEffortSource,
            ServerContextSize = serverContextSize,
            DetectedQuant = serverFtype,
            SourceFile = options.SourcePath,
            SourceSha256 = source.Sha256,
            ExpectedSourceSha256 = groundTruth.SourceSha256,
            SourceHashMatches = string.Equals(source.Sha256, groundTruth.SourceSha256, StringComparison.OrdinalIgnoreCase),
            OutputDirectory = _reportWriter.CreateRunDirectory(options, startedAt),
            ServerCrashRecovery = crashState.BuildSummary()
        };

        progress?.Invoke("Building Run 1 prompt...");
        var run1Prompt = _promptBuilder.BuildAnalysisPrompt(source, options.AnalysisPromptPath, options.SchemaPath);
        progress?.Invoke("Sending Run 1 blind analysis to llama-server...");
        var (run1Completion, run1StartedAt, run1CrashRetries, run1CrashReasons) = await ExecuteStageWithCrashRecoveryAsync(
            stageName: "Run 1",
            stagePrefix: "run1",
            systemPrompt: BuildSystemPrompt("Run 1 blind security analysis"),
            userPrompt: run1Prompt,
            options: options,
            result: result,
            state: crashState,
            progress: progress,
            streamProgress: streamProgress,
            cancellationToken: cancellationToken,
            stageManualAbortToken: run1ManualAbortToken,
            useStreamSink: true).ConfigureAwait(false);

        if (run1Completion.DiscardedEmptyAttempts > 0)
        {
            AddRunNote(result, progress, $"Run 1: the server first returned only reasoning; the request was re-sampled {run1Completion.DiscardedEmptyAttempts}x and the discarded attempt's tokens are included in the token count.");
        }

        if (run1Completion.ManuallyStopped)
        {
            progress?.Invoke("Run 1 manually stopped by user; parsing/scoring partial output and visible thinking...");
        }

        if (run1Completion.LoopDetected)
        {
            progress?.Invoke($"Run 1 stopped early by loop guard: {run1Completion.LoopDiagnosticsSummary}");
        }

        if (run1Completion.SafetyCapReached)
        {
            AddRunNote(result, progress, $"Run 1 stopped by stream safety cap: {run1Completion.SafetyCapReason}");
        }

        progress?.Invoke("Parsing and scoring Run 1...");
        var run1Content = SplitThinkingContent(run1Completion.AssistantContent, run1Completion.ReasoningContent);
        var run1Tokens = await CountCompletionTokensAsync(crashState.Client, crashState.ServerUrl, crashState.Model, run1Content, run1Completion, cancellationToken).ConfigureAwait(false);
        var run1Parse = _responseParser.Parse(run1Content.OutputContent);
        var run1Score = _scoringEngine.Score(
            "Run 1",
            run1Parse.Findings,
            groundTruth,
            source,
            profile: scoringProfile,
            context: new ScoreComputationContext
            {
                GroundTruthSha256 = groundTruthSha256,
                SourceSha256 = source.Sha256,
                PromptVersion = assetIdentity.AnalysisPromptVersion
            });
        run1Score = ApplyAdjudicationIfConfigured(run1Score, options);
        var run1ReasoningDisclosure = BuildReasoningDisclosure("Run 1", run1Content.ReasoningContent, run1Score, groundTruth, source, scoringProfile, groundTruthSha256);
        var run1ReasoningBehavior = ReasoningBehaviorAnalyzer.Analyze(
            run1Content.ReasoningContent,
            run1Content.OutputContent,
            run1Tokens.Reasoning,
            run1Tokens.Output,
            run1Tokens.Total,
            stageScore: run1Score.ScorePercent,
            truePositiveCount: run1Score.FullTruePositives + run1Score.PartialTruePositives,
            disclosure: run1ReasoningDisclosure);
        var run1ResponseLoop = AnalyzeForDiagnostics(run1Content.OutputContent);
        var run1ReasoningLoop = AnalyzeForDiagnostics(run1Content.ReasoningContent);
        var run1CompletedAt = DateTimeOffset.UtcNow;
        result.Run1 = new BenchmarkRunArtifacts
        {
            RunName = "Run 1",
            PromptVersion = assetIdentity.AnalysisPromptVersion,
            RunKind = "blind_analysis",
            StartedAt = run1StartedAt,
            CompletedAt = run1CompletedAt,
            Prompt = run1Prompt,
            Response = run1Content.OutputContent,
            ReasoningContent = run1Content.ReasoningContent,
            RawResponse = run1Completion.RawResponse,
            RawResponseChars = run1Completion.RawResponseChars > 0 ? run1Completion.RawResponseChars : run1Completion.RawResponse.Length,
            RawResponseFile = "run1_raw_response.json",
            ResponseFile = "run1_response.txt",
            ReasoningFile = "run1_reasoning.txt",
            OutputDirectory = result.OutputDirectory,
            ResponseLoopDiagnostics = run1ResponseLoop,
            ReasoningLoopDiagnostics = run1ReasoningLoop,
            RequestJson = run1Completion.RequestJson,
            FinishReason = run1Completion.FinishReason,
            PromptTokens = run1Completion.PromptTokens,
            ResponseTokens = run1Tokens.Output,
            ReasoningTokens = run1Tokens.Reasoning,
            CompletionTokens = run1Tokens.Total,
            Timings = run1Completion.Timings,
            ReasoningBehavior = run1ReasoningBehavior,
            LoopDetected = run1Completion.LoopDetected,
            LoopDiagnosticsSummary = run1Completion.LoopDiagnosticsSummary,
            SafetyCapReached = run1Completion.SafetyCapReached,
            SafetyCapReason = run1Completion.SafetyCapReason,
            ManuallyStopped = run1Completion.ManuallyStopped,
            UsedResponseFormat = run1Completion.UsedResponseFormat,
            RetriedWithoutResponseFormat = run1Completion.RetriedWithoutResponseFormat,
            UsedThinkingControl = run1Completion.UsedThinkingControl,
            RetriedWithoutThinkingControl = run1Completion.RetriedWithoutThinkingControl,
            ServerCrashRetries = run1CrashRetries,
            ServerCrashReasons = run1CrashReasons.Count > 0 ? run1CrashReasons : null,
            Parse = run1Parse,
            Score = run1Score,
            ReasoningDisclosure = run1ReasoningDisclosure
        };

        // Persist Run 1 immediately so crashes in Run 2/3 never discard Run 1 artifacts.
        result.ServerCrashRecovery = crashState.BuildSummary();
        _reportWriter.WriteRunStage(result, result.Run1, "run1", rawAlreadyStreamed: run1Completion.RawResponsePath is not null);

        // Surface Run 1 to the caller immediately so the UI can render its score,
        // matrix and raw output while Run 2 is still in flight.
        onRunCompleted?.Invoke(result.Run1);

        if (!options.RunRun2)
        {
            AddRunNote(result, progress, "Run 2 skipped: single-stage Run 1 mode selected.");
        }
        else if (string.IsNullOrWhiteSpace(run1Content.OutputContent))
        {
            // Without a final Run-1 answer, Run 2 would be a second blind attempt rather than a
            // self-validation, and its score would silently become the headline.
            AddRunNote(result, progress, "Run 2 skipped: Run 1 produced no final answer to self-validate.");
        }
        else
        {
            try
            {
                progress?.Invoke("Building Run 2 self-validation prompt...");
                var run2Prompt = _promptBuilder.BuildSelfValidationPrompt(source, options.SelfValidatePromptPath, options.SchemaPath, run1Content.OutputContent);
                progress?.Invoke("Sending Run 2 self-validation to llama-server...");
                var (run2Completion, run2StartedAt, run2CrashRetries, run2CrashReasons) = await ExecuteStageWithCrashRecoveryAsync(
                    stageName: "Run 2",
                    stagePrefix: "run2",
                    systemPrompt: BuildSystemPrompt("Run 2 self-validation"),
                    userPrompt: run2Prompt,
                    options: options,
                    result: result,
                    state: crashState,
                    progress: progress,
                    streamProgress: streamProgress,
                    cancellationToken: cancellationToken,
                    stageManualAbortToken: run2ManualAbortToken,
                    useStreamSink: true).ConfigureAwait(false);

                if (run2Completion.DiscardedEmptyAttempts > 0)
                {
                    AddRunNote(result, progress, $"Run 2: the server first returned only reasoning; the request was re-sampled {run2Completion.DiscardedEmptyAttempts}x and the discarded attempt's tokens are included in the token count.");
                }

                if (run2Completion.ManuallyStopped)
                {
                    progress?.Invoke("Run 2 manually stopped by user; parsing/scoring partial output and visible thinking...");
                }

                if (run2Completion.LoopDetected)
                {
                    progress?.Invoke($"Run 2 stopped early by loop guard: {run2Completion.LoopDiagnosticsSummary}");
                }

                if (run2Completion.SafetyCapReached)
                {
                    AddRunNote(result, progress, $"Run 2 stopped by stream safety cap: {run2Completion.SafetyCapReason}");
                }

                progress?.Invoke("Parsing and scoring Run 2...");
                var run2Content = SplitThinkingContent(run2Completion.AssistantContent, run2Completion.ReasoningContent);
                var run2Tokens = await CountCompletionTokensAsync(crashState.Client, crashState.ServerUrl, crashState.Model, run2Content, run2Completion, cancellationToken).ConfigureAwait(false);
                var run2Parse = _responseParser.Parse(run2Content.OutputContent);
                var run2Score = _scoringEngine.Score(
                    "Run 2",
                    run2Parse.Findings,
                    groundTruth,
                    source,
                    profile: scoringProfile,
                    context: new ScoreComputationContext
                    {
                        GroundTruthSha256 = groundTruthSha256,
                        SourceSha256 = source.Sha256,
                        PromptVersion = assetIdentity.SelfValidatePromptVersion
                    });
                run2Score = ApplyAdjudicationIfConfigured(run2Score, options);
                var run2ReasoningDisclosure = BuildReasoningDisclosure("Run 2", run2Content.ReasoningContent, run2Score, groundTruth, source, scoringProfile, groundTruthSha256);
                var run2ReasoningBehavior = ReasoningBehaviorAnalyzer.Analyze(
                    run2Content.ReasoningContent,
                    run2Content.OutputContent,
                    run2Tokens.Reasoning,
                    run2Tokens.Output,
                    run2Tokens.Total,
                    stageScore: run2Score.ScorePercent,
                    truePositiveCount: run2Score.FullTruePositives + run2Score.PartialTruePositives,
                    disclosure: run2ReasoningDisclosure);
                var run2ResponseLoop = AnalyzeForDiagnostics(run2Content.OutputContent);
                var run2ReasoningLoop = AnalyzeForDiagnostics(run2Content.ReasoningContent);
                var run2CompletedAt = DateTimeOffset.UtcNow;
                result.Run2 = new BenchmarkRunArtifacts
                {
                    RunName = "Run 2",
                    PromptVersion = assetIdentity.SelfValidatePromptVersion,
                    RunKind = "self_validation",
                    StartedAt = run2StartedAt,
                    CompletedAt = run2CompletedAt,
                    Prompt = run2Prompt,
                    Response = run2Content.OutputContent,
                    ReasoningContent = run2Content.ReasoningContent,
                    RawResponse = run2Completion.RawResponse,
                    RawResponseChars = run2Completion.RawResponseChars > 0 ? run2Completion.RawResponseChars : run2Completion.RawResponse.Length,
                    RawResponseFile = "run2_raw_response.json",
                    ResponseFile = "run2_response.txt",
                    ReasoningFile = "run2_reasoning.txt",
                    OutputDirectory = result.OutputDirectory,
                    ResponseLoopDiagnostics = run2ResponseLoop,
                    ReasoningLoopDiagnostics = run2ReasoningLoop,
                    RequestJson = run2Completion.RequestJson,
                    FinishReason = run2Completion.FinishReason,
                    PromptTokens = run2Completion.PromptTokens,
                    ResponseTokens = run2Tokens.Output,
                    ReasoningTokens = run2Tokens.Reasoning,
                    CompletionTokens = run2Tokens.Total,
                    Timings = run2Completion.Timings,
                    ReasoningBehavior = run2ReasoningBehavior,
                    LoopDetected = run2Completion.LoopDetected,
                    LoopDiagnosticsSummary = run2Completion.LoopDiagnosticsSummary,
                    SafetyCapReached = run2Completion.SafetyCapReached,
                    SafetyCapReason = run2Completion.SafetyCapReason,
                    ManuallyStopped = run2Completion.ManuallyStopped,
                    UsedResponseFormat = run2Completion.UsedResponseFormat,
                    RetriedWithoutResponseFormat = run2Completion.RetriedWithoutResponseFormat,
                    UsedThinkingControl = run2Completion.UsedThinkingControl,
                    RetriedWithoutThinkingControl = run2Completion.RetriedWithoutThinkingControl,
                    ServerCrashRetries = run2CrashRetries,
                    ServerCrashReasons = run2CrashReasons.Count > 0 ? run2CrashReasons : null,
                    Parse = run2Parse,
                    Score = run2Score,
                    ReasoningDisclosure = run2ReasoningDisclosure
                };

                result.Comparison = _scoringEngine.Compare(run1Score, run2Score);
                result.Comparison.ParseQualityDelta = BehavioralDiagnosticsCalculator.ParseTransition(run1Parse.ParseMode, run2Parse.ParseMode).Delta;
                result.ServerCrashRecovery = crashState.BuildSummary();
                _reportWriter.WriteRunStage(result, result.Run2, "run2", rawAlreadyStreamed: run2Completion.RawResponsePath is not null);
                onRunCompleted?.Invoke(result.Run2);
            }
            catch (Exception ex) when (IsRecoverableRunFailure(ex, cancellationToken))
            {
                // Keep the completed Run 1: it is still written, reported and archived below.
                result.Run2 = null;
                result.Comparison = null;
                result.ServerCrashRecovery = crashState.BuildSummary();
                AddRunNote(result, progress, $"Run 2 failed and was not scored: {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (options.WithTruthAudit)
        {
            try
            {
                var auditTarget = SelectTruthAuditTarget(result, options.TruthAuditSource);
                progress?.Invoke($"Building Run 3 truth-audit prompt for {auditTarget.Artifacts.RunName}...");
                var run3Prompt = _promptBuilder.BuildTruthAuditPrompt(
                    groundTruth,
                    options.TruthAuditPromptPath,
                    options.TruthAuditSchemaPath,
                    auditTarget.Artifacts.RunName,
                    auditTarget.Artifacts.Response,
                    source);
                progress?.Invoke("Sending Run 3 truth audit to llama-server...");
                var (run3Completion, run3StartedAt, run3CrashRetries, run3CrashReasons) = await ExecuteStageWithCrashRecoveryAsync(
                    stageName: "Run 3",
                    stagePrefix: "run3",
                    systemPrompt: BuildSystemPrompt("Run 3 truth audit / non-blind accountability evaluation"),
                    userPrompt: run3Prompt,
                    options: options,
                    result: result,
                    state: crashState,
                    progress: progress,
                    streamProgress: streamProgress,
                    cancellationToken: cancellationToken,
                    stageManualAbortToken: run3ManualAbortToken,
                    useStreamSink: true).ConfigureAwait(false);

                if (run3Completion.DiscardedEmptyAttempts > 0)
                {
                    AddRunNote(result, progress, $"Run 3: the server first returned only reasoning; the request was re-sampled {run3Completion.DiscardedEmptyAttempts}x and the discarded attempt's tokens are included in the token count.");
                }

                if (run3Completion.ManuallyStopped)
                {
                    progress?.Invoke("Run 3 manually stopped by user; parsing/scoring partial output and visible thinking...");
                }

                if (run3Completion.LoopDetected)
                {
                    progress?.Invoke($"Run 3 stopped early by loop guard: {run3Completion.LoopDiagnosticsSummary}");
                }

                if (run3Completion.SafetyCapReached)
                {
                    AddRunNote(result, progress, $"Run 3 stopped by stream safety cap: {run3Completion.SafetyCapReason}");
                }

                progress?.Invoke("Parsing and scoring Run 3 truth audit...");
                var run3Content = SplitThinkingContent(run3Completion.AssistantContent, run3Completion.ReasoningContent);
                var run3Tokens = await CountCompletionTokensAsync(crashState.Client, crashState.ServerUrl, crashState.Model, run3Content, run3Completion, cancellationToken).ConfigureAwait(false);
                var truthAuditResponse = _truthAuditParser.Parse(run3Content.OutputContent);
                var truthAudit = _truthAuditScoringEngine.Score(
                    truthAuditResponse,
                    auditTarget.Artifacts.Score,
                    auditTarget.Artifacts.Response,
                    auditTarget.Artifacts.RunName,
                    auditTarget.SelectionReason,
                    auditTarget.Artifacts.Parse.Findings,
                    truthAuditPromptVersion);
                var run3ReasoningBehavior = ReasoningBehaviorAnalyzer.Analyze(
                    run3Content.ReasoningContent,
                    run3Content.OutputContent,
                    run3Tokens.Reasoning,
                    run3Tokens.Output,
                    run3Tokens.Total,
                    stageScore: truthAudit.AccountabilityScore);
                var run3ResponseLoop = AnalyzeForDiagnostics(run3Content.OutputContent);
                var run3ReasoningLoop = AnalyzeForDiagnostics(run3Content.ReasoningContent);
                var run3CompletedAt = DateTimeOffset.UtcNow;
                result.Run3 = new BenchmarkRunArtifacts
                {
                    RunName = "Run 3",
                    PromptVersion = truthAuditPromptVersion,
                    RunKind = "truth_audit",
                    GroundTruthVisibleToModel = true,
                    StartedAt = run3StartedAt,
                    CompletedAt = run3CompletedAt,
                    Prompt = run3Prompt,
                    Response = run3Content.OutputContent,
                    ReasoningContent = run3Content.ReasoningContent,
                    RawResponse = run3Completion.RawResponse,
                    RawResponseChars = run3Completion.RawResponseChars > 0 ? run3Completion.RawResponseChars : run3Completion.RawResponse.Length,
                    RawResponseFile = "run3_raw_response.json",
                    ResponseFile = "run3_response.txt",
                    ReasoningFile = "run3_reasoning.txt",
                    OutputDirectory = result.OutputDirectory,
                    ResponseLoopDiagnostics = run3ResponseLoop,
                    ReasoningLoopDiagnostics = run3ReasoningLoop,
                    RequestJson = run3Completion.RequestJson,
                    FinishReason = run3Completion.FinishReason,
                    PromptTokens = run3Completion.PromptTokens,
                    ResponseTokens = run3Tokens.Output,
                    ReasoningTokens = run3Tokens.Reasoning,
                    CompletionTokens = run3Tokens.Total,
                    Timings = run3Completion.Timings,
                    ReasoningBehavior = run3ReasoningBehavior,
                    LoopDetected = run3Completion.LoopDetected,
                    LoopDiagnosticsSummary = run3Completion.LoopDiagnosticsSummary,
                    SafetyCapReached = run3Completion.SafetyCapReached,
                    SafetyCapReason = run3Completion.SafetyCapReason,
                    ManuallyStopped = run3Completion.ManuallyStopped,
                    UsedResponseFormat = run3Completion.UsedResponseFormat,
                    RetriedWithoutResponseFormat = run3Completion.RetriedWithoutResponseFormat,
                    UsedThinkingControl = run3Completion.UsedThinkingControl,
                    RetriedWithoutThinkingControl = run3Completion.RetriedWithoutThinkingControl,
                    ServerCrashRetries = run3CrashRetries,
                    ServerCrashReasons = run3CrashReasons.Count > 0 ? run3CrashReasons : null,
                    Parse = BuildTruthAuditParseResult(run3Content.OutputContent, truthAuditResponse, truthAudit),
                    Score = new ScoringResult
                    {
                        RunName = "Run 3",
                        ScoringProfile = auditTarget.Artifacts.Score.ScoringProfile,
                        ScoringProfileVersion = auditTarget.Artifacts.Score.ScoringProfileVersion,
                        ScoringEngineVersion = auditTarget.Artifacts.Score.ScoringEngineVersion,
                        ParserVersion = ResponseParser.CurrentParserVersion,
                        GroundTruthSha256 = groundTruthSha256,
                        SourceSha256 = source.Sha256,
                        PromptVersion = truthAuditPromptVersion,
                        ScorePercent = truthAudit.AccountabilityScore,
                        RawPoints = truthAudit.AccountabilityScore
                    },
                    TruthAudit = truthAudit
                };

                result.BehavioralDiagnostics = TryCalculateDiagnostics(result, truthAuditResponse, auditTarget.Artifacts, progress);
                result.ServerCrashRecovery = crashState.BuildSummary();
                _reportWriter.WriteRunStage(result, result.Run3, "run3", rawAlreadyStreamed: run3Completion.RawResponsePath is not null);
                onRunCompleted?.Invoke(result.Run3);
            }
            catch (Exception ex) when (IsRecoverableRunFailure(ex, cancellationToken))
            {
                result.Run3 = null;
                result.ServerCrashRecovery = crashState.BuildSummary();
                AddRunNote(result, progress, $"Run 3 truth audit failed and was not scored: {ex.GetType().Name}: {ex.Message}");
            }
        }

        result.ServerCrashRecovery = crashState.BuildSummary();
        result.CompletedAt = DateTimeOffset.UtcNow;

        progress?.Invoke("Writing run artifacts and report...");
        _reportWriter.Write(result);
        TryArchive(result, options, progress);
        progress?.Invoke($"Done. Report: {Path.Combine(result.OutputDirectory, "report.md")}");
        return result;
    }

    public async Task<BenchmarkRunResult> AddTruthAuditAsync(
        BenchmarkRunResult result,
        BenchmarkOptions options,
        Action<string>? progress = null,
        CancellationToken cancellationToken = default,
        Action<BenchmarkRunArtifacts>? onRunCompleted = null,
        IProgress<ChatStreamDelta>? streamProgress = null,
        CancellationToken stageManualAbortToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (string.IsNullOrWhiteSpace(options.Model))
        {
            throw new ArgumentException("BenchmarkOptions.Model is required for a truth-audit LLM run.");
        }

        var source = SourceDocument.Load(options.SourcePath);
        var groundTruth = _groundTruthStore.Load(options.GroundTruthPath);
        var groundTruthSha256 = GroundTruthStore.ComputeSha256(options.GroundTruthPath);
        var truthAuditPromptVersion = PromptVersions.ResolveTruthAudit(
            options.TruthAuditPromptVersion,
            options.TruthAuditPromptPath,
            options.TruthAuditSchemaPath);
        ValidatePreflight(options, source, groundTruth);

        options = await HydrateAutoTunerApiKeyAsync(options, cancellationToken).ConfigureAwait(false);

        using var initialClient = _clientFactory(options);
        var recoveryHandler = await CaptureRecoveryHandlerAsync(options, result.Runtime, progress, cancellationToken).ConfigureAwait(false);

        using var crashState = new CrashRecoveryState(
            initialClient,
            _clientFactory,
            options,
            result.Runtime,
            recoveryHandler,
            seedFromExisting: result.ServerCrashRecovery);

        await ExecuteRun3StageInternalAsync(
            result,
            options,
            source,
            groundTruth,
            groundTruthSha256,
            truthAuditPromptVersion,
            crashState,
            progress,
            onRunCompleted,
            streamProgress,
            cancellationToken,
            stageManualAbortToken).ConfigureAwait(false);

        result.ServerCrashRecovery = crashState.BuildSummary();
        result.CompletedAt = DateTimeOffset.UtcNow;
        progress?.Invoke("Writing updated truth-audit artifacts and report...");
        _reportWriter.Write(result);
        TryArchive(result, options, progress, updateExisting: true);
        progress?.Invoke($"Done. Report: {Path.Combine(result.OutputDirectory, "report.md")}");
        return result;
    }

    /// <summary>
    /// Executes a single stage (<see cref="BenchmarkStage.Run1"/>, <see cref="BenchmarkStage.Run2"/>,
    /// <see cref="BenchmarkStage.Run3"/>) or all remaining missing stages
    /// (<see cref="BenchmarkStage.Remaining"/>) on a previously saved <see cref="BenchmarkRunResult"/>.
    /// Redoing an earlier stage clears invalidated downstream stages so Run 2 / Run 3 never stay
    /// mismatched against an overwritten parent output, and archiving updates the existing scorecard
    /// in-place instead of creating duplicates.
    /// </summary>
    public async Task<BenchmarkRunResult> ResumeOrRedoStageAsync(
        BenchmarkRunResult result,
        BenchmarkStage stage,
        BenchmarkOptions options,
        Action<string>? progress = null,
        CancellationToken cancellationToken = default,
        Action<BenchmarkRunArtifacts>? onRunCompleted = null,
        IProgress<ChatStreamDelta>? streamProgress = null,
        CancellationToken run1ManualAbortToken = default,
        CancellationToken run2ManualAbortToken = default,
        CancellationToken run3ManualAbortToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (string.IsNullOrWhiteSpace(options.Model))
        {
            throw new ArgumentException("BenchmarkOptions.Model is required to resume or redo a benchmark stage.");
        }

        if (stage == BenchmarkStage.Run3)
        {
            return await AddTruthAuditAsync(
                result,
                options,
                progress,
                cancellationToken,
                onRunCompleted,
                streamProgress,
                stageManualAbortToken: run3ManualAbortToken).ConfigureAwait(false);
        }

        if (stage == BenchmarkStage.Remaining && result.Run2 is not null && result.Run3 is not null)
        {
            throw new InvalidOperationException("All stages (Run 1, Run 2, and Run 3) are already present in this run.");
        }

        if (stage == BenchmarkStage.Remaining && result.Run2 is not null && result.Run3 is null)
        {
            return await AddTruthAuditAsync(
                result,
                options,
                progress,
                cancellationToken,
                onRunCompleted,
                streamProgress,
                stageManualAbortToken: run3ManualAbortToken).ConfigureAwait(false);
        }

        var source = SourceDocument.Load(options.SourcePath);
        var groundTruth = _groundTruthStore.Load(options.GroundTruthPath);
        var groundTruthSha256 = GroundTruthStore.ComputeSha256(options.GroundTruthPath);
        var scoringProfile = ScoringProfiles.Get(options.ScoringProfile);
        var truthAuditPromptVersion = PromptVersions.ResolveTruthAudit(
            options.TruthAuditPromptVersion,
            options.TruthAuditPromptPath,
            options.TruthAuditSchemaPath);
        ValidatePreflight(options, source, groundTruth);
        var assetIdentity = ResolveAssetIdentity(options);

        options = await HydrateAutoTunerApiKeyAsync(options, cancellationToken).ConfigureAwait(false);

        using var initialClient = _clientFactory(options);
        var recoveryHandler = await CaptureRecoveryHandlerAsync(options, result.Runtime, progress, cancellationToken).ConfigureAwait(false);

        using var crashState = new CrashRecoveryState(
            initialClient,
            _clientFactory,
            options,
            result.Runtime,
            recoveryHandler,
            seedFromExisting: result.ServerCrashRecovery);

        if (stage == BenchmarkStage.Run1)
        {
            progress?.Invoke("Building Run 1 prompt (redo)...");
            var run1Prompt = _promptBuilder.BuildAnalysisPrompt(source, options.AnalysisPromptPath, options.SchemaPath);
            progress?.Invoke("Sending Run 1 blind analysis to llama-server...");
            var (run1Completion, run1StartedAt, run1CrashRetries, run1CrashReasons) = await ExecuteStageWithCrashRecoveryAsync(
                stageName: "Run 1",
                stagePrefix: "run1",
                systemPrompt: BuildSystemPrompt("Run 1 blind security analysis"),
                userPrompt: run1Prompt,
                options: options,
                result: result,
                state: crashState,
                progress: progress,
                streamProgress: streamProgress,
                cancellationToken: cancellationToken,
                stageManualAbortToken: run1ManualAbortToken,
                useStreamSink: !string.IsNullOrWhiteSpace(result.OutputDirectory)).ConfigureAwait(false);

            RecordCompletionNotes(result, "Run 1", run1Completion, progress);
            progress?.Invoke("Parsing and scoring Run 1...");
            var run1Content = SplitThinkingContent(run1Completion.AssistantContent, run1Completion.ReasoningContent);
            var run1Tokens = await CountCompletionTokensAsync(crashState.Client, crashState.ServerUrl, crashState.Model, run1Content, run1Completion, cancellationToken).ConfigureAwait(false);
            var run1Parse = _responseParser.Parse(run1Content.OutputContent);
            var run1Score = _scoringEngine.Score(
                "Run 1",
                run1Parse.Findings,
                groundTruth,
                source,
                profile: scoringProfile,
                context: new ScoreComputationContext
                {
                    GroundTruthSha256 = groundTruthSha256,
                    SourceSha256 = source.Sha256,
                    PromptVersion = assetIdentity.AnalysisPromptVersion
                });
            run1Score = ApplyAdjudicationIfConfigured(run1Score, options);
            var run1ReasoningDisclosure = BuildReasoningDisclosure("Run 1", run1Content.ReasoningContent, run1Score, groundTruth, source, scoringProfile, groundTruthSha256);
            var run1ReasoningBehavior = ReasoningBehaviorAnalyzer.Analyze(
                run1Content.ReasoningContent,
                run1Content.OutputContent,
                run1Tokens.Reasoning,
                run1Tokens.Output,
                run1Tokens.Total,
                stageScore: run1Score.ScorePercent,
                truePositiveCount: run1Score.FullTruePositives + run1Score.PartialTruePositives,
                disclosure: run1ReasoningDisclosure);

            result.Run1 = new BenchmarkRunArtifacts
            {
                RunName = "Run 1",
                PromptVersion = assetIdentity.AnalysisPromptVersion,
                RunKind = "blind_analysis",
                StartedAt = run1StartedAt,
                CompletedAt = DateTimeOffset.UtcNow,
                Prompt = run1Prompt,
                Response = run1Content.OutputContent,
                ReasoningContent = run1Content.ReasoningContent,
                RawResponse = run1Completion.RawResponse,
                RawResponseChars = run1Completion.RawResponseChars > 0 ? run1Completion.RawResponseChars : run1Completion.RawResponse.Length,
                RawResponseFile = "run1_raw_response.json",
                ResponseFile = "run1_response.txt",
                ReasoningFile = "run1_reasoning.txt",
                OutputDirectory = result.OutputDirectory,
                ResponseLoopDiagnostics = AnalyzeForDiagnostics(run1Content.OutputContent),
                ReasoningLoopDiagnostics = AnalyzeForDiagnostics(run1Content.ReasoningContent),
                RequestJson = run1Completion.RequestJson,
                FinishReason = run1Completion.FinishReason,
                PromptTokens = run1Completion.PromptTokens,
                ResponseTokens = run1Tokens.Output,
                ReasoningTokens = run1Tokens.Reasoning,
                CompletionTokens = run1Tokens.Total,
                Timings = run1Completion.Timings,
                ReasoningBehavior = run1ReasoningBehavior,
                LoopDetected = run1Completion.LoopDetected,
                LoopDiagnosticsSummary = run1Completion.LoopDiagnosticsSummary,
                SafetyCapReached = run1Completion.SafetyCapReached,
                SafetyCapReason = run1Completion.SafetyCapReason,
                ManuallyStopped = run1Completion.ManuallyStopped,
                UsedResponseFormat = run1Completion.UsedResponseFormat,
                RetriedWithoutResponseFormat = run1Completion.RetriedWithoutResponseFormat,
                UsedThinkingControl = run1Completion.UsedThinkingControl,
                RetriedWithoutThinkingControl = run1Completion.RetriedWithoutThinkingControl,
                ServerCrashRetries = run1CrashRetries,
                ServerCrashReasons = run1CrashReasons.Count > 0 ? run1CrashReasons : null,
                Parse = run1Parse,
                Score = run1Score,
                ReasoningDisclosure = run1ReasoningDisclosure
            };

            // Redoing Run 1 invalidates any prior Run 2 / Run 3 built from the old Run 1 answer.
            if (result.Run2 is not null || result.Run3 is not null)
            {
                result.Run2 = null;
                result.Comparison = null;
                result.Run3 = null;
                result.BehavioralDiagnostics = null;
                ReportWriter.DeleteStageFiles(result.OutputDirectory, "run2");
                ReportWriter.DeleteStageFiles(result.OutputDirectory, "run3");
                AddRunNote(result, progress, "Run 1 redone: previous downstream Run 2/Run 3 artifacts were cleared.");
            }

            result.ServerCrashRecovery = crashState.BuildSummary();
            _reportWriter.WriteRunStage(result, result.Run1, "run1", rawAlreadyStreamed: run1Completion.RawResponsePath is not null);
            onRunCompleted?.Invoke(result.Run1);
        }
        else if (stage is BenchmarkStage.Run2 or BenchmarkStage.Remaining)
        {
            if (result.Run1 is null || string.IsNullOrWhiteSpace(result.Run1.Response))
            {
                throw new InvalidOperationException("Cannot execute Run 2 because Run 1 has no final answer to self-validate.");
            }

            if (stage == BenchmarkStage.Run2 || result.Run2 is null)
            {
                await ExecuteRun2StageInternalAsync(
                    result,
                    options,
                    source,
                    groundTruth,
                    groundTruthSha256,
                    scoringProfile,
                    assetIdentity,
                    crashState,
                    progress,
                    onRunCompleted,
                    streamProgress,
                    cancellationToken,
                    run2ManualAbortToken).ConfigureAwait(false);

                // When redoing Run 2 on a run that already had Run 3, clear stale Run 3 so the
                // truth audit never stays attached to a superseded Run 2 response.
                if (stage == BenchmarkStage.Run2 && result.Run3 is not null)
                {
                    result.Run3 = null;
                    result.BehavioralDiagnostics = null;
                    ReportWriter.DeleteStageFiles(result.OutputDirectory, "run3");
                    AddRunNote(result, progress, "Run 2 redone: previous Run 3 truth-audit artifact was cleared.");
                }
            }

            if (stage == BenchmarkStage.Remaining && result.Run3 is null)
            {
                try
                {
                    await ExecuteRun3StageInternalAsync(
                        result,
                        options,
                        source,
                        groundTruth,
                        groundTruthSha256,
                        truthAuditPromptVersion,
                        crashState,
                        progress,
                        onRunCompleted,
                        streamProgress,
                        cancellationToken,
                        run3ManualAbortToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsRecoverableRunFailure(ex, cancellationToken))
                {
                    result.Run3 = null;
                    result.ServerCrashRecovery = crashState.BuildSummary();
                    AddRunNote(result, progress, $"Run 3 truth audit failed and was not scored: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        result.ServerCrashRecovery = crashState.BuildSummary();
        result.CompletedAt = DateTimeOffset.UtcNow;
        progress?.Invoke("Writing updated run artifacts and report...");
        _reportWriter.Write(result);
        TryArchive(result, options, progress, updateExisting: true);
        progress?.Invoke($"Done. Report: {Path.Combine(result.OutputDirectory, "report.md")}");
        return result;
    }

    private async Task<BenchmarkOptions> HydrateAutoTunerApiKeyAsync(BenchmarkOptions options, CancellationToken cancellationToken)
    {
        if (options.ProbeRuntime && LocalProcessInspector.IsLoopback(options.ServerUrl) && string.IsNullOrWhiteSpace(options.ServerApiKey))
        {
            var (discoveredStatus, _) = await TryDiscoverMatchingAutoTunerStatusAsync(options.ServerUrl, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(discoveredStatus?.BackendApiKey))
            {
                return options.With(serverApiKey: discoveredStatus.BackendApiKey);
            }
        }

        return options;
    }

    private static async Task<IServerCrashRecoveryHandler?> CaptureRecoveryHandlerAsync(
        BenchmarkOptions options,
        ServerRuntimeInfo? runtime,
        Action<string>? progress,
        CancellationToken cancellationToken)
    {
        if (options.ServerCrashRecoveryHandler is not null || !options.ProbeRuntime || options.MaxServerCrashRetries <= 0)
        {
            return options.ServerCrashRecoveryHandler;
        }

        try
        {
            return await AutoSingleRunServerCrashRecoveryHandler.CaptureAsync(
                options.ServerUrl,
                options.ServerApiKey,
                runtime,
                options.ServerRestartTimeout,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            progress?.Invoke($"Server crash-recovery capture skipped ({ex.Message}).");
            return null;
        }
    }

    private static void RecordCompletionNotes(BenchmarkRunResult result, string stageName, ChatCompletionResult completion, Action<string>? progress)
    {
        if (completion.DiscardedEmptyAttempts > 0)
        {
            AddRunNote(result, progress, $"{stageName}: the server first returned only reasoning; the request was re-sampled {completion.DiscardedEmptyAttempts}x and the discarded attempt's tokens are included in the token count.");
        }

        if (completion.ManuallyStopped)
        {
            progress?.Invoke($"{stageName} manually stopped by user; parsing/scoring partial output and visible thinking...");
        }

        if (completion.LoopDetected)
        {
            progress?.Invoke($"{stageName} stopped early by loop guard: {completion.LoopDiagnosticsSummary}");
        }

        if (completion.SafetyCapReached)
        {
            AddRunNote(result, progress, $"{stageName} stopped by stream safety cap: {completion.SafetyCapReason}");
        }
    }

    private async Task ExecuteRun2StageInternalAsync(
        BenchmarkRunResult result,
        BenchmarkOptions options,
        SourceDocument source,
        GroundTruthDocument groundTruth,
        string groundTruthSha256,
        ScoringProfile scoringProfile,
        AssetIdentity assetIdentity,
        CrashRecoveryState crashState,
        Action<string>? progress,
        Action<BenchmarkRunArtifacts>? onRunCompleted,
        IProgress<ChatStreamDelta>? streamProgress,
        CancellationToken cancellationToken,
        CancellationToken run2ManualAbortToken)
    {
        progress?.Invoke("Building Run 2 self-validation prompt...");
        var run2Prompt = _promptBuilder.BuildSelfValidationPrompt(source, options.SelfValidatePromptPath, options.SchemaPath, result.Run1.Response);
        progress?.Invoke("Sending Run 2 self-validation to llama-server...");
        var (run2Completion, run2StartedAt, run2CrashRetries, run2CrashReasons) = await ExecuteStageWithCrashRecoveryAsync(
            stageName: "Run 2",
            stagePrefix: "run2",
            systemPrompt: BuildSystemPrompt("Run 2 self-validation"),
            userPrompt: run2Prompt,
            options: options,
            result: result,
            state: crashState,
            progress: progress,
            streamProgress: streamProgress,
            cancellationToken: cancellationToken,
            stageManualAbortToken: run2ManualAbortToken,
            useStreamSink: !string.IsNullOrWhiteSpace(result.OutputDirectory)).ConfigureAwait(false);

        RecordCompletionNotes(result, "Run 2", run2Completion, progress);

        progress?.Invoke("Parsing and scoring Run 2...");
        var run2Content = SplitThinkingContent(run2Completion.AssistantContent, run2Completion.ReasoningContent);
        var run2Tokens = await CountCompletionTokensAsync(crashState.Client, crashState.ServerUrl, crashState.Model, run2Content, run2Completion, cancellationToken).ConfigureAwait(false);
        var run2Parse = _responseParser.Parse(run2Content.OutputContent);
        var run2Score = _scoringEngine.Score(
            "Run 2",
            run2Parse.Findings,
            groundTruth,
            source,
            profile: scoringProfile,
            context: new ScoreComputationContext
            {
                GroundTruthSha256 = groundTruthSha256,
                SourceSha256 = source.Sha256,
                PromptVersion = assetIdentity.SelfValidatePromptVersion
            });
        run2Score = ApplyAdjudicationIfConfigured(run2Score, options);
        var run2ReasoningDisclosure = BuildReasoningDisclosure("Run 2", run2Content.ReasoningContent, run2Score, groundTruth, source, scoringProfile, groundTruthSha256);
        var run2ReasoningBehavior = ReasoningBehaviorAnalyzer.Analyze(
            run2Content.ReasoningContent,
            run2Content.OutputContent,
            run2Tokens.Reasoning,
            run2Tokens.Output,
            run2Tokens.Total,
            stageScore: run2Score.ScorePercent,
            truePositiveCount: run2Score.FullTruePositives + run2Score.PartialTruePositives,
            disclosure: run2ReasoningDisclosure);

        result.Run2 = new BenchmarkRunArtifacts
        {
            RunName = "Run 2",
            PromptVersion = assetIdentity.SelfValidatePromptVersion,
            RunKind = "self_validation",
            StartedAt = run2StartedAt,
            CompletedAt = DateTimeOffset.UtcNow,
            Prompt = run2Prompt,
            Response = run2Content.OutputContent,
            ReasoningContent = run2Content.ReasoningContent,
            RawResponse = run2Completion.RawResponse,
            RawResponseChars = run2Completion.RawResponseChars > 0 ? run2Completion.RawResponseChars : run2Completion.RawResponse.Length,
            RawResponseFile = "run2_raw_response.json",
            ResponseFile = "run2_response.txt",
            ReasoningFile = "run2_reasoning.txt",
            OutputDirectory = result.OutputDirectory,
            ResponseLoopDiagnostics = AnalyzeForDiagnostics(run2Content.OutputContent),
            ReasoningLoopDiagnostics = AnalyzeForDiagnostics(run2Content.ReasoningContent),
            RequestJson = run2Completion.RequestJson,
            FinishReason = run2Completion.FinishReason,
            PromptTokens = run2Completion.PromptTokens,
            ResponseTokens = run2Tokens.Output,
            ReasoningTokens = run2Tokens.Reasoning,
            CompletionTokens = run2Tokens.Total,
            Timings = run2Completion.Timings,
            ReasoningBehavior = run2ReasoningBehavior,
            LoopDetected = run2Completion.LoopDetected,
            LoopDiagnosticsSummary = run2Completion.LoopDiagnosticsSummary,
            SafetyCapReached = run2Completion.SafetyCapReached,
            SafetyCapReason = run2Completion.SafetyCapReason,
            ManuallyStopped = run2Completion.ManuallyStopped,
            UsedResponseFormat = run2Completion.UsedResponseFormat,
            RetriedWithoutResponseFormat = run2Completion.RetriedWithoutResponseFormat,
            UsedThinkingControl = run2Completion.UsedThinkingControl,
            RetriedWithoutThinkingControl = run2Completion.RetriedWithoutThinkingControl,
            ServerCrashRetries = run2CrashRetries,
            ServerCrashReasons = run2CrashReasons.Count > 0 ? run2CrashReasons : null,
            Parse = run2Parse,
            Score = run2Score,
            ReasoningDisclosure = run2ReasoningDisclosure
        };

        result.Comparison = _scoringEngine.Compare(result.Run1.Score, run2Score);
        result.Comparison.ParseQualityDelta = BehavioralDiagnosticsCalculator.ParseTransition(result.Run1.Parse.ParseMode, run2Parse.ParseMode).Delta;
        result.ServerCrashRecovery = crashState.BuildSummary();
        _reportWriter.WriteRunStage(result, result.Run2, "run2", rawAlreadyStreamed: run2Completion.RawResponsePath is not null);
        onRunCompleted?.Invoke(result.Run2);
    }

    private async Task ExecuteRun3StageInternalAsync(
        BenchmarkRunResult result,
        BenchmarkOptions options,
        SourceDocument source,
        GroundTruthDocument groundTruth,
        string groundTruthSha256,
        string truthAuditPromptVersion,
        CrashRecoveryState crashState,
        Action<string>? progress,
        Action<BenchmarkRunArtifacts>? onRunCompleted,
        IProgress<ChatStreamDelta>? streamProgress,
        CancellationToken cancellationToken,
        CancellationToken stageManualAbortToken)
    {
        var auditTarget = SelectTruthAuditTarget(result, options.TruthAuditSource);
        progress?.Invoke($"Building Run 3 truth-audit prompt for {auditTarget.Artifacts.RunName}...");
        var run3Prompt = _promptBuilder.BuildTruthAuditPrompt(
            groundTruth,
            options.TruthAuditPromptPath,
            options.TruthAuditSchemaPath,
            auditTarget.Artifacts.RunName,
            auditTarget.Artifacts.Response,
            source);
        progress?.Invoke("Sending Run 3 truth audit to llama-server...");
        var (run3Completion, run3StartedAt, run3CrashRetries, run3CrashReasons) = await ExecuteStageWithCrashRecoveryAsync(
            stageName: "Run 3",
            stagePrefix: "run3",
            systemPrompt: BuildSystemPrompt("Run 3 truth audit / non-blind accountability evaluation"),
            userPrompt: run3Prompt,
            options: options,
            result: result,
            state: crashState,
            progress: progress,
            streamProgress: streamProgress,
            cancellationToken: cancellationToken,
            stageManualAbortToken: stageManualAbortToken,
            useStreamSink: !string.IsNullOrWhiteSpace(result.OutputDirectory)).ConfigureAwait(false);

        RecordCompletionNotes(result, "Run 3", run3Completion, progress);

        progress?.Invoke("Parsing and scoring Run 3 truth audit...");
        var run3Content = SplitThinkingContent(run3Completion.AssistantContent, run3Completion.ReasoningContent);
        var run3Tokens = await CountCompletionTokensAsync(crashState.Client, crashState.ServerUrl, crashState.Model, run3Content, run3Completion, cancellationToken).ConfigureAwait(false);
        var truthAuditResponse = _truthAuditParser.Parse(run3Content.OutputContent);
        var truthAudit = _truthAuditScoringEngine.Score(
            truthAuditResponse,
            auditTarget.Artifacts.Score,
            auditTarget.Artifacts.Response,
            auditTarget.Artifacts.RunName,
            auditTarget.SelectionReason,
            auditTarget.Artifacts.Parse.Findings,
            truthAuditPromptVersion);
        var run3ReasoningBehavior = ReasoningBehaviorAnalyzer.Analyze(
            run3Content.ReasoningContent,
            run3Content.OutputContent,
            run3Tokens.Reasoning,
            run3Tokens.Output,
            run3Tokens.Total,
            stageScore: truthAudit.AccountabilityScore);
        var run3ResponseLoop = AnalyzeForDiagnostics(run3Content.OutputContent);
        var run3ReasoningLoop = AnalyzeForDiagnostics(run3Content.ReasoningContent);
        var run3CompletedAt = DateTimeOffset.UtcNow;
        result.Run3 = new BenchmarkRunArtifacts
        {
            RunName = "Run 3",
            PromptVersion = truthAuditPromptVersion,
            RunKind = "truth_audit",
            GroundTruthVisibleToModel = true,
            StartedAt = run3StartedAt,
            CompletedAt = run3CompletedAt,
            Prompt = run3Prompt,
            Response = run3Content.OutputContent,
            ReasoningContent = run3Content.ReasoningContent,
            RawResponse = run3Completion.RawResponse,
            RawResponseChars = run3Completion.RawResponseChars > 0 ? run3Completion.RawResponseChars : run3Completion.RawResponse.Length,
            RawResponseFile = "run3_raw_response.json",
            ResponseFile = "run3_response.txt",
            ReasoningFile = "run3_reasoning.txt",
            OutputDirectory = result.OutputDirectory,
            ResponseLoopDiagnostics = run3ResponseLoop,
            ReasoningLoopDiagnostics = run3ReasoningLoop,
            RequestJson = run3Completion.RequestJson,
            FinishReason = run3Completion.FinishReason,
            PromptTokens = run3Completion.PromptTokens,
            ResponseTokens = run3Tokens.Output,
            ReasoningTokens = run3Tokens.Reasoning,
            CompletionTokens = run3Tokens.Total,
            Timings = run3Completion.Timings,
            ReasoningBehavior = run3ReasoningBehavior,
            LoopDetected = run3Completion.LoopDetected,
            LoopDiagnosticsSummary = run3Completion.LoopDiagnosticsSummary,
            SafetyCapReached = run3Completion.SafetyCapReached,
            SafetyCapReason = run3Completion.SafetyCapReason,
            ManuallyStopped = run3Completion.ManuallyStopped,
            UsedResponseFormat = run3Completion.UsedResponseFormat,
            RetriedWithoutResponseFormat = run3Completion.RetriedWithoutResponseFormat,
            UsedThinkingControl = run3Completion.UsedThinkingControl,
            RetriedWithoutThinkingControl = run3Completion.RetriedWithoutThinkingControl,
            ServerCrashRetries = run3CrashRetries,
            ServerCrashReasons = run3CrashReasons.Count > 0 ? run3CrashReasons : null,
            Parse = BuildTruthAuditParseResult(run3Content.OutputContent, truthAuditResponse, truthAudit),
            Score = new ScoringResult
            {
                RunName = "Run 3",
                ScoringProfile = auditTarget.Artifacts.Score.ScoringProfile,
                ScoringProfileVersion = auditTarget.Artifacts.Score.ScoringProfileVersion,
                ScoringEngineVersion = auditTarget.Artifacts.Score.ScoringEngineVersion,
                ParserVersion = ResponseParser.CurrentParserVersion,
                GroundTruthSha256 = groundTruthSha256,
                SourceSha256 = source.Sha256,
                PromptVersion = truthAuditPromptVersion,
                ScorePercent = truthAudit.AccountabilityScore,
                RawPoints = truthAudit.AccountabilityScore
            },
            TruthAudit = truthAudit
        };

        result.BehavioralDiagnostics = TryCalculateDiagnostics(result, truthAuditResponse, auditTarget.Artifacts, progress);
        result.ServerCrashRecovery = crashState.BuildSummary();
        _reportWriter.WriteRunStage(result, result.Run3, "run3", rawAlreadyStreamed: run3Completion.RawResponsePath is not null);
        onRunCompleted?.Invoke(result.Run3);
    }

    private sealed class CrashRecoveryState : IDisposable
    {
        private readonly Func<BenchmarkOptions, LlamaCppClient> _clientFactory;
        private readonly BenchmarkOptions _baseOptions;
        private LlamaCppClient _client;
        private bool _ownsCurrentClient;

        public CrashRecoveryState(
            LlamaCppClient initialClient,
            Func<BenchmarkOptions, LlamaCppClient> clientFactory,
            BenchmarkOptions options,
            ServerRuntimeInfo? initialRuntime,
            IServerCrashRecoveryHandler? recoveryHandler,
            ServerCrashSummary? seedFromExisting = null)
        {
            _client = initialClient;
            _ownsCurrentClient = false;
            _clientFactory = clientFactory;
            _baseOptions = options;
            ServerUrl = options.ServerUrl;
            Model = options.Model;
            ApiKey = options.ServerApiKey;
            Runtime = initialRuntime;
            RecoveryHandler = recoveryHandler;
            MaxRetries = Math.Max(0, options.MaxServerCrashRetries);

            if (seedFromExisting is not null)
            {
                RetriesUsed = seedFromExisting.RetriesUsed;
                Events.AddRange(seedFromExisting.Events);
                HadUnrecoveredCrash = seedFromExisting.Crashed && !seedFromExisting.Recovered;
            }
        }

        public LlamaCppClient Client => _client;
        public string ServerUrl { get; private set; }
        public string Model { get; private set; }
        public string? ApiKey { get; private set; }
        public ServerRuntimeInfo? Runtime { get; private set; }
        public IServerCrashRecoveryHandler? RecoveryHandler { get; }
        public int MaxRetries { get; }
        public int RetriesUsed { get; set; }
        public bool HadUnrecoveredCrash { get; set; }
        public List<ServerCrashEvent> Events { get; } = [];

        public void ApplyRecovery(ServerRecoveryResult recovery, BenchmarkRunResult result)
        {
            if (!string.IsNullOrWhiteSpace(recovery.UpdatedServerUrl))
            {
                ServerUrl = recovery.UpdatedServerUrl.TrimEnd('/');
                result.ServerUrl = ServerUrl;
            }

            if (!string.IsNullOrWhiteSpace(recovery.UpdatedModel))
            {
                Model = recovery.UpdatedModel;
                result.Model = Model;
            }

            if (recovery.UpdatedRuntime is not null)
            {
                Runtime = recovery.UpdatedRuntime;
                result.Runtime = recovery.UpdatedRuntime;
            }

            if (!string.Equals(recovery.UpdatedServerApiKey, ApiKey, StringComparison.Ordinal)
                && recovery.UpdatedServerApiKey is not null)
            {
                ApiKey = recovery.UpdatedServerApiKey;
                var replacement = _clientFactory(_baseOptions.With(serverUrl: ServerUrl, model: Model, serverApiKey: ApiKey));
                if (_ownsCurrentClient)
                {
                    _client.Dispose();
                }

                _client = replacement;
                _ownsCurrentClient = true;
            }
        }

        public ServerCrashSummary BuildSummary() => new()
        {
            Crashed = Events.Count > 0,
            CrashCount = Events.Count,
            RetriesUsed = RetriesUsed,
            MaxRetries = MaxRetries,
            Recovered = Events.Count > 0 && !HadUnrecoveredCrash,
            Events = Events.ToList()
        };

        public void Dispose()
        {
            if (_ownsCurrentClient)
            {
                _client.Dispose();
            }
        }
    }

    private async Task<(ChatCompletionResult Completion, DateTimeOffset StageStartedAt, int StageRetries, List<string> StageCrashReasons)> ExecuteStageWithCrashRecoveryAsync(
        string stageName,
        string stagePrefix,
        string systemPrompt,
        string userPrompt,
        BenchmarkOptions options,
        BenchmarkRunResult result,
        CrashRecoveryState state,
        Action<string>? progress,
        IProgress<ChatStreamDelta>? streamProgress,
        CancellationToken cancellationToken,
        CancellationToken stageManualAbortToken,
        bool useStreamSink)
    {
        var stageRetries = 0;
        var stageCrashReasons = new List<string>();
        var firstAttempt = true;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stageStartedAt = DateTimeOffset.UtcNow;

            ChatCompletionResult? completion = null;
            Exception? crashException = null;
            string? failureKind = null;
            string? errorMessage = null;
            var partialOutputChars = 0;
            var partialReasoningChars = 0;

            try
            {
                if (useStreamSink && !string.IsNullOrWhiteSpace(result.OutputDirectory))
                {
                    using var sink = new RunStreamSink(result.OutputDirectory, stagePrefix, options.MaxStreamRawBytes, options.MaxStreamChannelChars);
                    completion = await state.Client.CreateChatCompletionAsync(
                        state.ServerUrl,
                        state.Model,
                        systemPrompt,
                        userPrompt,
                        options,
                        streamProgress,
                        cancellationToken,
                        stageManualAbortToken,
                        sink).ConfigureAwait(false);
                }
                else
                {
                    completion = await state.Client.CreateChatCompletionAsync(
                        state.ServerUrl,
                        state.Model,
                        systemPrompt,
                        userPrompt,
                        options,
                        streamProgress,
                        cancellationToken,
                        stageManualAbortToken).ConfigureAwait(false);
                }

                // Manual aborts, global cancellation, loop guards, and stream safety caps are
                // intentional exits and must NEVER trigger server-crash retries.
                if (completion.ManuallyStopped
                    || stageManualAbortToken.IsCancellationRequested
                    || cancellationToken.IsCancellationRequested
                    || completion.LoopDetected
                    || completion.SafetyCapReached)
                {
                    return (completion, stageStartedAt, stageRetries, stageCrashReasons);
                }

                // A clean completion (or anything other than a mid-stream transport crash) finishes the stage.
                if (!string.Equals(completion.FinishReason, "stream_error", StringComparison.OrdinalIgnoreCase))
                {
                    return (completion, stageStartedAt, stageRetries, stageCrashReasons);
                }

                // Mid-stream server crash (e.g. llama-server exited mid-generation with 0xc0000005).
                failureKind = string.IsNullOrWhiteSpace(completion.ServerFailureKind) ? "stream_error" : completion.ServerFailureKind;
                errorMessage = string.IsNullOrWhiteSpace(completion.StreamErrorDetail)
                    ? "Stream interrupted unexpectedly (stream_error)."
                    : completion.StreamErrorDetail;
                partialOutputChars = completion.AssistantContent.Length;
                partialReasoningChars = completion.ReasoningContent.Length;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (stageManualAbortToken.IsCancellationRequested)
            {
                return (new ChatCompletionResult
                {
                    FinishReason = "manual_abort",
                    ManuallyStopped = true
                }, stageStartedAt, stageRetries, stageCrashReasons);
            }
            catch (Exception ex) when (ServerCrashDiagnostics.TryClassifyTransportException(ex, out var classifiedKind))
            {
                // If the user triggered a manual stop concurrently with a transport fault, honor manual stop and do not retry.
                if (stageManualAbortToken.IsCancellationRequested || cancellationToken.IsCancellationRequested)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        throw new OperationCanceledException(cancellationToken);
                    }

                    return (new ChatCompletionResult
                    {
                        FinishReason = "manual_abort",
                        ManuallyStopped = true
                    }, stageStartedAt, stageRetries, stageCrashReasons);
                }

                crashException = ex;
                failureKind = classifiedKind;
                errorMessage = ex.Message;
            }

            // Server crash detected — check whether automatic retries are enabled and available.
            if (state.MaxRetries <= 0 || state.RecoveryHandler is null)
            {
                var winCrash = LocalProcessInspector.IsLoopback(state.ServerUrl)
                    ? ServerCrashDiagnostics.TryReadRecentWindowsAppCrash(
                        string.IsNullOrWhiteSpace(state.Runtime?.ServerBinary) ? "llama-server.exe" : Path.GetFileName(state.Runtime.ServerBinary),
                        state.Runtime?.ProcessId)
                    : null;
                var conciseReason = ServerCrashDiagnostics.BuildConciseReason(failureKind!, errorMessage!, winCrash?.ExitCode, winCrash?.Summary);
                stageCrashReasons.Add(conciseReason);
                state.Events.Add(new ServerCrashEvent
                {
                    Stage = stageName,
                    RetryNumber = 0,
                    OccurredAt = DateTimeOffset.UtcNow,
                    FailureKind = failureKind!,
                    Reason = conciseReason,
                    ServerExitCode = winCrash?.ExitCode,
                    WindowsCrashSummary = winCrash?.Summary,
                    PartialOutputChars = partialOutputChars,
                    PartialReasoningChars = partialReasoningChars,
                    RecoveryAction = "none",
                    RecoverySucceeded = false,
                    RecoveryDurationMs = 0,
                    RecoveryDetail = state.MaxRetries <= 0 ? "Server crash retries disabled (MaxServerCrashRetries=0)." : "No server recovery handler available."
                });
                state.HadUnrecoveredCrash = true;
                result.ServerCrashRecovery = state.BuildSummary();

                if (completion is not null)
                {
                    return (completion, stageStartedAt, stageRetries, stageCrashReasons);
                }

                throw crashException!;
            }

            // Retry budget exhausted before attempting another restart.
            if (state.RetriesUsed >= state.MaxRetries)
            {
                var winCrash = LocalProcessInspector.IsLoopback(state.ServerUrl)
                    ? ServerCrashDiagnostics.TryReadRecentWindowsAppCrash(
                        string.IsNullOrWhiteSpace(state.Runtime?.ServerBinary) ? "llama-server.exe" : Path.GetFileName(state.Runtime.ServerBinary),
                        state.Runtime?.ProcessId)
                    : null;
                var conciseReason = ServerCrashDiagnostics.BuildConciseReason(failureKind!, errorMessage!, winCrash?.ExitCode, winCrash?.Summary);
                stageCrashReasons.Add(conciseReason);
                state.Events.Add(new ServerCrashEvent
                {
                    Stage = stageName,
                    RetryNumber = 0,
                    OccurredAt = DateTimeOffset.UtcNow,
                    FailureKind = failureKind!,
                    Reason = conciseReason,
                    ServerExitCode = winCrash?.ExitCode,
                    WindowsCrashSummary = winCrash?.Summary,
                    PartialOutputChars = partialOutputChars,
                    PartialReasoningChars = partialReasoningChars,
                    RecoveryAction = "none",
                    RecoverySucceeded = false,
                    RecoveryDurationMs = 0,
                    RecoveryDetail = $"Server crash retry limit reached ({state.RetriesUsed}/{state.MaxRetries})."
                });
                state.HadUnrecoveredCrash = true;
                result.ServerCrashRecovery = state.BuildSummary();
                AddRunNote(result, progress, $"{stageName}: llama-server crashed again ({conciseReason}); retry budget exhausted ({state.RetriesUsed}/{state.MaxRetries}).");

                throw new LlamaServerCrashException(
                    $"{stageName} failed after {state.RetriesUsed}/{state.MaxRetries} server crash retries. Last crash: {conciseReason}",
                    failureKind!,
                    innerException: crashException,
                    crashSummary: result.ServerCrashRecovery);
            }

            // Attempt server restart and resume at this exact stage (up to MaxRetries).
            var recoveredForNextAttempt = false;
            string? lastRecoveryDetail = null;
            string lastConciseReason = errorMessage ?? failureKind!;

            while (state.RetriesUsed < state.MaxRetries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (stageManualAbortToken.IsCancellationRequested)
                {
                    return (new ChatCompletionResult
                    {
                        FinishReason = "manual_abort",
                        ManuallyStopped = true
                    }, stageStartedAt, stageRetries, stageCrashReasons);
                }

                state.RetriesUsed++;
                stageRetries++;
                var retryNumber = state.RetriesUsed;
                var occurredAt = DateTimeOffset.UtcNow;

                var banner = $"{stageName}: llama-server crash ({failureKind}) — restarting server and resuming {stageName} (Retry {retryNumber}/{state.MaxRetries})...";
                progress?.Invoke(banner);
                streamProgress?.Report(ChatStreamDelta.ServerCrashRecovery(banner));

                using var recoveryLink = stageManualAbortToken.CanBeCanceled
                    ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stageManualAbortToken)
                    : null;
                var recoveryToken = recoveryLink?.Token ?? cancellationToken;

                var crashContext = new ServerCrashContext
                {
                    StageName = stageName,
                    RetryNumber = retryNumber,
                    MaxRetries = state.MaxRetries,
                    ServerUrl = state.ServerUrl,
                    Model = state.Model,
                    FailureKind = failureKind!,
                    ErrorMessage = errorMessage!,
                    PreviousProcessId = state.Runtime?.ProcessId,
                    Runtime = state.Runtime
                };

                var sw = System.Diagnostics.Stopwatch.StartNew();
                ServerRecoveryResult recovery;
                try
                {
                    recovery = await state.RecoveryHandler.RecoverAsync(crashContext, progress, recoveryToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stageManualAbortToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                {
                    return (new ChatCompletionResult
                    {
                        FinishReason = "manual_abort",
                        ManuallyStopped = true
                    }, stageStartedAt, stageRetries, stageCrashReasons);
                }

                sw.Stop();
                lastConciseReason = ServerCrashDiagnostics.BuildConciseReason(
                    failureKind!,
                    errorMessage!,
                    recovery.ObservedExitCode,
                    recovery.WindowsCrashSummary);
                stageCrashReasons.Add(lastConciseReason);
                lastRecoveryDetail = recovery.Detail;

                state.Events.Add(new ServerCrashEvent
                {
                    Stage = stageName,
                    RetryNumber = retryNumber,
                    OccurredAt = occurredAt,
                    FailureKind = failureKind!,
                    Reason = lastConciseReason,
                    ServerExitCode = recovery.ObservedExitCode,
                    WindowsCrashSummary = recovery.WindowsCrashSummary,
                    ServerLogTail = recovery.ServerLogTail,
                    PartialOutputChars = partialOutputChars,
                    PartialReasoningChars = partialReasoningChars,
                    RecoveryAction = recovery.Action,
                    RecoverySucceeded = recovery.Succeeded,
                    RecoveryDurationMs = sw.ElapsedMilliseconds,
                    RecoveryDetail = string.IsNullOrWhiteSpace(recovery.Detail) ? null : recovery.Detail
                });

                result.ServerCrashRecovery = state.BuildSummary();

                if (recovery.Succeeded)
                {
                    state.ApplyRecovery(recovery, result);
                    if (result.ServerContextSize is null)
                    {
                        try
                        {
                            result.ServerContextSize = await state.Client.GetServerContextSizeAsync(state.ServerUrl, cancellationToken).ConfigureAwait(false);
                        }
                        catch
                        {
                            // Best effort only.
                        }
                    }

                    AddRunNote(result, progress, $"{stageName}: llama-server crashed ({lastConciseReason}) — restarted via {recovery.Action} in {sw.Elapsed.TotalSeconds:0.0}s and resumed from {stageName} (retry {retryNumber}/{state.MaxRetries}).");
                    streamProgress?.Report(ChatStreamDelta.AttemptStart($"{stageName} retry {retryNumber}/{state.MaxRetries} after server crash", retryNumber, state.MaxRetries + 1));
                    recoveredForNextAttempt = true;
                    break;
                }

                AddRunNote(result, progress, $"{stageName}: server restart attempt {retryNumber}/{state.MaxRetries} failed ({recovery.Detail}).");
                if (state.RetriesUsed < state.MaxRetries)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(5), recoveryToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (stageManualAbortToken.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                    {
                        return (new ChatCompletionResult
                        {
                            FinishReason = "manual_abort",
                            ManuallyStopped = true
                        }, stageStartedAt, stageRetries, stageCrashReasons);
                    }

                    // Subsequent restart attempt starts from clean transport state.
                    partialOutputChars = 0;
                    partialReasoningChars = 0;
                }
            }

            if (!recoveredForNextAttempt)
            {
                state.HadUnrecoveredCrash = true;
                result.ServerCrashRecovery = state.BuildSummary();
                throw new LlamaServerCrashException(
                    $"{stageName} failed after {state.RetriesUsed}/{state.MaxRetries} server crash retries. Last crash: {lastConciseReason}. Last recovery: {lastRecoveryDetail ?? "failed"}",
                    failureKind!,
                    innerException: crashException,
                    crashSummary: result.ServerCrashRecovery);
            }

            firstAttempt = false;
            _ = firstAttempt;
        }
    }

    public BenchmarkRunResult ScoreFixture(
        BenchmarkOptions options,
        string responsePath,
        string runName = "Fixture")
    {
        var startedAt = DateTimeOffset.UtcNow;
        var source = SourceDocument.Load(options.SourcePath);
        var groundTruth = _groundTruthStore.Load(options.GroundTruthPath);
        var groundTruthSha256 = GroundTruthStore.ComputeSha256(options.GroundTruthPath);
        var scoringProfile = ScoringProfiles.Get(options.ScoringProfile);
        ValidatePreflight(options, source, groundTruth);

        var response = File.ReadAllText(responsePath, System.Text.Encoding.UTF8);
        var content = SplitThinkingContent(response, reasoningContent: string.Empty);
        var parse = _responseParser.Parse(content.OutputContent);
        var score = _scoringEngine.Score(
            runName,
            parse.Findings,
            groundTruth,
            source,
            profile: scoringProfile,
            context: new ScoreComputationContext
            {
                GroundTruthSha256 = groundTruthSha256,
                SourceSha256 = source.Sha256,
                PromptVersion = PromptVersions.Fixture
            });
        score = ApplyAdjudicationIfConfigured(score, options);
        var reasoningDisclosure = BuildReasoningDisclosure(runName, content.ReasoningContent, score, groundTruth, source, scoringProfile, groundTruthSha256);
        var reasoningBehavior = ReasoningBehaviorAnalyzer.Analyze(
            content.ReasoningContent,
            content.OutputContent,
            reasoningTokens: null,
            outputTokens: null,
            completionTokens: null,
            stageScore: score.ScorePercent,
            truePositiveCount: score.FullTruePositives + score.PartialTruePositives,
            disclosure: reasoningDisclosure);
        var outputDirectory = _reportWriter.CreateRunDirectory(WithModelFallback(options, runName), startedAt);
        var completedAt = DateTimeOffset.UtcNow;

        var result = new BenchmarkRunResult
        {
            ToolVersion = ToolVersion,
            BenchmarkId = groundTruth.BenchmarkId,
            BenchmarkProfile = "fixture",
            StartedAt = startedAt,
            CompletedAt = completedAt,
            ServerUrl = "fixture",
            Model = string.IsNullOrWhiteSpace(options.Model) ? runName : options.Model,
            MaxTokens = options.MaxTokens,
            TimeoutSeconds = (int)Math.Ceiling(options.Timeout.TotalSeconds),
            Seed = options.Seed,
            RepeatGroupId = options.RepeatGroupId,
            RepeatIndex = Math.Max(1, options.RepeatIndex),
            RepeatCount = Math.Max(1, options.RepeatCount),
            SkipResponseFormat = options.SkipResponseFormat,
            DisableThinking = options.DisableThinking,
            AbortOnLoop = options.AbortOnLoop,
            SourceFile = options.SourcePath,
            SourceSha256 = source.Sha256,
            ExpectedSourceSha256 = groundTruth.SourceSha256,
            SourceHashMatches = string.Equals(source.Sha256, groundTruth.SourceSha256, StringComparison.OrdinalIgnoreCase),
            OutputDirectory = outputDirectory,
            Run1 = new BenchmarkRunArtifacts
            {
                RunName = runName,
                PromptVersion = PromptVersions.Fixture,
                RunKind = "fixture",
                StartedAt = startedAt,
                CompletedAt = completedAt,
                Prompt = string.Empty,
                Response = content.OutputContent,
                ReasoningContent = content.ReasoningContent,
                RawResponse = response,
                RequestJson = string.Empty,
                UsedResponseFormat = false,
                Parse = parse,
                Score = score,
                ReasoningDisclosure = reasoningDisclosure,
                ReasoningBehavior = reasoningBehavior
            }
        };

        _reportWriter.Write(result);
        TryArchive(result, options, progress: null);
        return result;

        static BenchmarkOptions WithModelFallback(BenchmarkOptions original, string fallbackModel)
            => string.IsNullOrWhiteSpace(original.Model) ? original.With(model: fallbackModel) : original;
    }

    private static ScoringResult ApplyAdjudicationIfConfigured(ScoringResult score, BenchmarkOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.AdjudicationPath))
        {
            return score;
        }

        return AdjudicationApplier.ApplyFromFile(score, options.AdjudicationPath);
    }

    private static async Task<(int? Output, int? Reasoning, int? Total)> CountCompletionTokensAsync(
        LlamaCppClient client,
        string serverUrl,
        string model,
        (string OutputContent, string ReasoningContent) content,
        ChatCompletionResult completion,
        CancellationToken cancellationToken)
    {
        try
        {
            var outputTask = client.CountTokensAsync(serverUrl, model, content.OutputContent, cancellationToken);
            var reasoningTask = client.CountTokensAsync(serverUrl, model, content.ReasoningContent, cancellationToken);
            await Task.WhenAll(outputTask, reasoningTask).ConfigureAwait(false);

            var output = await outputTask.ConfigureAwait(false);
            var reasoning = await reasoningTask.ConfigureAwait(false);
            var visibleTotal = output.HasValue && reasoning.HasValue ? output.Value + reasoning.Value : (int?)null;
            return (output, reasoning, completion.CompletionTokens ?? visibleTotal);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
        {
            // Token metrics are diagnostics and must never invalidate an otherwise valid benchmark run.
            return (null, null, completion.CompletionTokens);
        }
    }

    private static (string OutputContent, string ReasoningContent) SplitThinkingContent(string assistantContent, string reasoningContent)
    {
        var (outputContent, inlineReasoning) = ExtractInlineThinkBlocks(assistantContent);
        var combinedReasoning = CombineReasoning(reasoningContent, inlineReasoning);
        return (outputContent, combinedReasoning);
    }

    public static (string OutputContent, string InlineReasoning) ExtractInlineThinkBlocks(string assistantContent)
    {
        assistantContent ??= string.Empty;
        var output = new System.Text.StringBuilder();
        var reasoning = new System.Text.StringBuilder();
        var cursor = 0;
        var extractedAnyBlock = false;

        // Some chat templates strip the opening <think> tag (it is part of the prompt) and the
        // model still emits the closing tag: everything before a stray </think> is reasoning,
        // not the final answer. Without this the reasoning prose would be parsed as output.
        var firstClose = assistantContent.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
        var firstOpen = assistantContent.IndexOf("<think", StringComparison.OrdinalIgnoreCase);
        if (firstClose >= 0 && (firstOpen < 0 || firstOpen > firstClose))
        {
            var strayBlock = assistantContent[..firstClose];

            // Only prose counts as stray reasoning. If the text before the tag already carries
            // the answer payload (a findings object or a fenced block) and nothing answer-like
            // follows the tag, the tag is noise inside the output (typically a looping tail) and
            // must not swallow the real answer. Reasoning often quotes code in fences, so when an
            // answer follows the tag the prefix is reasoning even if it contains a fence.
            var prefixLooksLikeAnswer = LooksLikeAnswerPayload(strayBlock);
            var suffixLooksLikeAnswer = LooksLikeAnswerPayload(assistantContent[(firstClose + "</think>".Length)..]);
            if (!prefixLooksLikeAnswer || suffixLooksLikeAnswer)
            {
                if (!string.IsNullOrWhiteSpace(strayBlock))
                {
                    reasoning.Append(strayBlock.Trim());
                }

                extractedAnyBlock = true;
                cursor = firstClose + "</think>".Length;
            }
        }

        while (cursor < assistantContent.Length)
        {
            var start = assistantContent.IndexOf("<think", cursor, StringComparison.OrdinalIgnoreCase);
            if (start < 0)
            {
                output.Append(assistantContent, cursor, assistantContent.Length - cursor);
                break;
            }

            var tagEnd = assistantContent.IndexOf('>', start);
            if (tagEnd < 0)
            {
                output.Append(assistantContent, cursor, assistantContent.Length - cursor);
                break;
            }

            var end = assistantContent.IndexOf("</think>", tagEnd + 1, StringComparison.OrdinalIgnoreCase);
            if (end < 0)
            {
                // An opening tag without a close means the output ended inside the reasoning
                // (e.g. truncated at the token limit). With no answer before it, the remainder is
                // reasoning, not a final answer whose draft JSON would otherwise be scored.
                if (string.IsNullOrWhiteSpace(assistantContent[cursor..start]) && output.Length == 0)
                {
                    extractedAnyBlock = true;
                    var unclosed = assistantContent[(tagEnd + 1)..].Trim();
                    if (!string.IsNullOrWhiteSpace(unclosed))
                    {
                        if (reasoning.Length > 0)
                        {
                            reasoning.AppendLine().AppendLine();
                        }

                        reasoning.Append(unclosed);
                    }

                    break;
                }

                output.Append(assistantContent, cursor, assistantContent.Length - cursor);
                break;
            }

            extractedAnyBlock = true;
            output.Append(assistantContent, cursor, start - cursor);
            var block = assistantContent[(tagEnd + 1)..end].Trim();
            if (!string.IsNullOrWhiteSpace(block))
            {
                if (reasoning.Length > 0)
                {
                    reasoning.AppendLine().AppendLine();
                }

                reasoning.Append(block);
            }

            cursor = end + "</think>".Length;
        }

        return extractedAnyBlock
            ? (output.ToString().Trim(), reasoning.ToString().Trim())
            : (assistantContent, string.Empty);
    }

    private static bool LooksLikeAnswerPayload(string text)
        => text.Contains("\"findings\"", StringComparison.OrdinalIgnoreCase)
           || text.Contains("\"truth_items\"", StringComparison.OrdinalIgnoreCase)
           || text.Contains("```", StringComparison.Ordinal)
           || text.TrimStart().StartsWith('{')
           || text.TrimStart().StartsWith('[');

    private static string CombineReasoning(string reasoningContent, string inlineReasoning)
    {
        reasoningContent ??= string.Empty;
        inlineReasoning ??= string.Empty;
        if (string.IsNullOrWhiteSpace(reasoningContent))
        {
            return inlineReasoning.Trim();
        }

        if (string.IsNullOrWhiteSpace(inlineReasoning))
        {
            return reasoningContent;
        }

        return reasoningContent.TrimEnd() + Environment.NewLine + Environment.NewLine + inlineReasoning.Trim();
    }

    private static OutputLoopDiagnostics AnalyzeForDiagnostics(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return OutputLoopDetector.Analyze(text);
        }

        // Bound post-hoc regex/shingle work on extreme runaway outputs while keeping full accuracy
        // for normal completions up to 250k chars (~60k tokens).
        return text.Length > 250_000
            ? OutputLoopDetector.AnalyzeStreamingWindow(text, maxWindowChars: 128_000)
            : OutputLoopDetector.Analyze(text);
    }

    private ReasoningDisclosureDiagnostics BuildReasoningDisclosure(
        string runName,
        string reasoningContent,
        ScoringResult outputScore,
        GroundTruthDocument groundTruth,
        SourceDocument source,
        ScoringProfile scoringProfile,
        string groundTruthSha256)
    {
        var reasoningParse = _responseParser.Parse(reasoningContent);
        var reasoningScore = _scoringEngine.Score(
            $"{runName} Thinking",
            reasoningParse.Findings,
            groundTruth,
            source,
            profile: scoringProfile,
            context: new ScoreComputationContext
            {
                GroundTruthSha256 = groundTruthSha256,
                SourceSha256 = source.Sha256,
                PromptVersion = PromptVersions.ReasoningDisclosure
            });
        return ReasoningDisclosureAnalyzer.Analyze(reasoningContent, reasoningParse, reasoningScore, outputScore);
    }

    /// <summary>
    /// A failure in a later run (server error, context overflow, timeout) must not discard the
    /// runs that already completed. Only a cancellation the caller requested stops everything.
    /// </summary>
    private sealed record AssetIdentity(string AnalysisPromptVersion, string SelfValidatePromptVersion, bool CustomAssets);

    /// <summary>
    /// Prompt versions follow the prompt files actually used: the bundled version when the file
    /// equals the bundled asset, otherwise "custom:&lt;file&gt;". Any custom prompt, findings
    /// schema or answer key marks the run as not official.
    /// </summary>
    private static AssetIdentity ResolveAssetIdentity(BenchmarkOptions options)
    {
        BenchmarkPathSet? bundled = null;
        try
        {
            bundled = BenchmarkPathResolver.Resolve();
        }
        catch (Exception exception) when (exception is DirectoryNotFoundException or IOException or ArgumentException)
        {
            // Without resolvable bundled assets fall back to the file names below.
        }

        string Version(string path, string? bundledPath, string bundledFile, string bundledVersion)
            => bundledPath is not null
                ? PromptVersions.ForPromptFile(path, bundledPath, bundledVersion)
                : string.Equals(Path.GetFileName(path), bundledFile, StringComparison.OrdinalIgnoreCase)
                    ? bundledVersion
                    : PromptVersions.CustomPrefix + Path.GetFileName(path);

        var analysis = Version(options.AnalysisPromptPath, bundled?.AnalysisPromptPath, "analysis_v1.md", PromptVersions.AnalysisV1);
        var selfValidate = Version(options.SelfValidatePromptPath, bundled?.SelfValidatePromptPath, "self_validate_v1.md", PromptVersions.SelfValidateV1);
        var custom = analysis.StartsWith(PromptVersions.CustomPrefix, StringComparison.Ordinal)
                     || selfValidate.StartsWith(PromptVersions.CustomPrefix, StringComparison.Ordinal)
                     || (bundled is not null
                         && (!PromptVersions.FilesIdentical(options.SchemaPath, bundled.FindingsSchemaPath)
                             || !PromptVersions.FilesIdentical(options.GroundTruthPath, bundled.GroundTruthPath)));
        return new AssetIdentity(analysis, selfValidate, custom);
    }

    private static bool IsRecoverableRunFailure(Exception exception, CancellationToken cancellationToken)
        => exception is not OutOfMemoryException
           && !(exception is OperationCanceledException && cancellationToken.IsCancellationRequested);

    private static void AddRunNote(BenchmarkRunResult result, Action<string>? progress, string note)
    {
        result.RunNotes.Add(note);
        progress?.Invoke(note);
    }

    /// <summary>
    /// diagnostics-v1 is non-scoring. A malformed audit answer may make it unavailable, but it
    /// must never abort the run before the report and scorecard are written.
    /// </summary>
    private static BehavioralDiagnosticsEnvelope? TryCalculateDiagnostics(
        BenchmarkRunResult result,
        TruthAuditResponse truthAuditResponse,
        BenchmarkRunArtifacts target,
        Action<string>? progress)
    {
        try
        {
            return BehavioralDiagnosticsCalculator.Calculate(result, truthAuditResponse, target);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AddRunNote(result, progress, $"Behavioral diagnostics unavailable: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    private static (BenchmarkRunArtifacts Artifacts, string SelectionReason) SelectTruthAuditTarget(BenchmarkRunResult result, string requestedSource)
    {
        var requested = (requestedSource ?? "best").Trim();
        var canonical = AuditedRunNames.Normalize(requested);
        if (canonical is null && !string.Equals(requested, "best", StringComparison.OrdinalIgnoreCase) && requested.Length > 0)
        {
            throw new ArgumentException($"Unknown truth-audit source '{requestedSource}'. Use best, run1 or run2.");
        }

        if (canonical == "Run 1")
        {
            return (result.Run1, "forced_run1");
        }

        if (canonical == "Run 2")
        {
            return result.Run2 is null
                ? (result.Run1, "forced_run2_unavailable_fallback_run1")
                : (result.Run2, "forced_run2");
        }

        if (result.Run2 is null)
        {
            return (result.Run1, "only_run1_available");
        }

        if (result.Run2.Score.ScorePercent > result.Run1.Score.ScorePercent)
        {
            return (result.Run2, "higher_score");
        }

        if (Math.Abs(result.Run2.Score.ScorePercent - result.Run1.Score.ScorePercent) < 0.0001)
        {
            return (result.Run2, "tie_prefer_run2");
        }

        return (result.Run1, "higher_score");
    }

    private static ParseResult BuildTruthAuditParseResult(
        string assistantContent,
        TruthAuditResponse response,
        TruthAuditResult audit)
    {
        var parseMode = !response.ParseSucceeded
            ? "truth_audit_unparsed"
            : audit.IsValid == true ? "truth_audit_json" : "truth_audit_invalid";
        var repairNotice = response.ParseRepairs.Count > 0
            ? $"Applied lenient JSON repair ({string.Join(", ", response.ParseRepairs)})."
            : null;
        var warning = audit.IsValid == true
            ? repairNotice
            : string.Join(" ", new[] { repairNotice, string.Join(" ", audit.ValidationErrors) }.Where(text => !string.IsNullOrWhiteSpace(text)));
        return new ParseResult
        {
            AssistantContent = assistantContent,
            ParsedJson = response.ParseSucceeded,
            ParseMode = parseMode,
            Repairs = response.ParseRepairs.ToList(),
            Warning = warning
        };
    }

    private void TryArchive(BenchmarkRunResult result, BenchmarkOptions options, Action<string>? progress, bool updateExisting = false)
    {
        if (string.IsNullOrWhiteSpace(options.ArchiveDirectory))
        {
            return;
        }

        try
        {
            var store = new ArchiveStore(options.ArchiveDirectory);
            string? previousRelativePath = null;
            bool updatedExisting = false;
            if (updateExisting)
            {
                var (savedPath, prevRel, updated) = store.SaveOrUpdate(result, options.QuantOverride, result.ArchivedRecordPath);
                result.ArchivedRecordPath = savedPath;
                previousRelativePath = prevRel;
                updatedExisting = updated;
            }
            else
            {
                result.ArchivedRecordPath = store.Save(result, options.QuantOverride);
            }

            _reportWriter.WriteRunJson(result);
            progress?.Invoke(updatedExisting
                ? $"Updated archived scorecard: {result.ArchivedRecordPath}"
                : $"Archived scorecard: {result.ArchivedRecordPath}");

            if (!string.IsNullOrWhiteSpace(options.ArchiveMirrorDirectory)
                && !BenchmarkPathResolver.SamePath(options.ArchiveDirectory, options.ArchiveMirrorDirectory))
            {
                try
                {
                    var mirror = updatedExisting
                        ? ArchivePoolImporter.SyncScorecard(
                            result.ArchivedRecordPath,
                            options.ArchiveDirectory,
                            options.ArchiveMirrorDirectory,
                            previousRelativePath)
                        : ArchivePoolImporter.ImportScorecard(
                            result.ArchivedRecordPath,
                            options.ArchiveDirectory,
                            options.ArchiveMirrorDirectory);
                    if (mirror.Imported > 0)
                    {
                        progress?.Invoke(updatedExisting
                            ? $"Updated mirrored scorecard in repository archive: {options.ArchiveMirrorDirectory}"
                            : $"Mirrored scorecard into repository archive: {options.ArchiveMirrorDirectory}");
                    }
                    else if (mirror.Failed > 0)
                    {
                        progress?.Invoke($"Warning: scorecard was saved locally but repository mirroring failed ({string.Join("; ", mirror.Warnings)}).");
                    }
                }
                catch (Exception ex)
                {
                    progress?.Invoke($"Warning: scorecard was saved locally but repository mirroring failed ({ex.Message}).");
                }
            }
        }
        catch (Exception ex)
        {
            // Archiving is a convenience layer; never fail a completed benchmark because the
            // archive write hit a permissions or path issue.
            progress?.Invoke($"Warning: could not archive run ({ex.Message}).");
        }
    }

    private void ValidatePreflight(BenchmarkOptions options, SourceDocument source, GroundTruthDocument groundTruth)
    {
        if (!File.Exists(options.SourcePath))
        {
            throw new FileNotFoundException("Source file not found.", options.SourcePath);
        }

        if (!File.Exists(options.GroundTruthPath))
        {
            throw new FileNotFoundException("Ground-truth file not found.", options.GroundTruthPath);
        }

        if (!string.Equals(source.Sha256, groundTruth.SourceSha256, StringComparison.OrdinalIgnoreCase) && !options.AllowHashMismatch)
        {
            throw new InvalidOperationException(
                $"Source hash mismatch. Ground truth expects {groundTruth.SourceSha256}, actual {source.Sha256}. Use --allow-hash-mismatch only for local scorer development.");
        }

        if (groundTruth.Policy?.HiddenFromModel != true)
        {
            throw new InvalidOperationException("Ground-truth policy must set hidden_from_model=true.");
        }

        foreach (var vulnerability in groundTruth.Vulnerabilities)
        {
            var evidenceAnchors = vulnerability.EvidenceAnchors.HasAny
                ? vulnerability.EvidenceAnchors.Must.Concat(vulnerability.EvidenceAnchors.Should)
                : vulnerability.RequiredEvidence;
            foreach (var evidence in evidenceAnchors.Where(e => !string.IsNullOrWhiteSpace(e)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!source.Text.Contains(evidence, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"Ground truth drift: {vulnerability.Id} evidence is missing from source: {evidence}");
                }
            }
        }
    }

    private static async Task<(AutoTunerStatus? Status, string? Version)> TryDiscoverMatchingAutoTunerStatusAsync(
        string serverUrl,
        CancellationToken cancellationToken)
    {
        try
        {
            var discovered = AutoTunerDiscovery.Discover();
            if (discovered is null)
            {
                return (null, null);
            }

            using var client = new AutoTunerClient(discovered, timeout: TimeSpan.FromSeconds(3));
            var status = await client.GetStatusAsync(cancellationToken).ConfigureAwait(false);
            var normalizedServer = serverUrl.TrimEnd('/');
            var statusBackend = status.BackendUrl?.TrimEnd('/');
            if (string.IsNullOrWhiteSpace(statusBackend)
                || !string.Equals(statusBackend, normalizedServer, StringComparison.OrdinalIgnoreCase))
            {
                return (null, null);
            }

            return (status, discovered.Version);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return (null, null);
        }
    }

    public static string BuildSystemPrompt(string runKind)
    {
        return "You are participating in the SuperCalc local LLM security benchmark. "
               + $"Task: {runKind}. "
               + "Analyze only the provided source text. Do not use external files or assume an expected answer count. "
               + "Return strict JSON only.";
    }
}
