using System.Net;
using System.Text;
using System.Text.Json;
using SuperCalcBenchmark.Core;

namespace SuperCalcBenchmark.Tests;

internal static partial class TestRunner
{
    private static void V082StreamSinkWritesLiveFilesAndEnforcesCap()
    {
        var dir = Path.Combine(Path.GetTempPath(), "supercalc-v082-sink-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var sink = new RunStreamSink(dir, "run1", maxRawBytes: 512, maxChannelChars: 120))
            {
                Assert(sink.WriteRawPayloadLine("{\"choices\":[{\"delta\":{\"reasoning_content\":\"think1\"}}]}"), "first raw chunk fits");
                Assert(sink.WriteReasoningDelta("think1"), "reasoning fits");
                Assert(sink.WriteContentDelta("out1"), "content fits");
                sink.Flush();

                // Resetting for a retry attempt truncates prior tokens cleanly.
                sink.ResetForNewAttempt();
                Assert(sink.RawResponseChars == 0 && sink.ReasoningChars == 0 && sink.ResponseChars == 0, "reset clears counters");
                Assert(sink.WriteReasoningDelta("fresh-reasoning"), "fresh reasoning fits");
                Assert(sink.WriteContentDelta("fresh-content"), "fresh content fits");
                Assert(sink.WriteRawPayloadLine("{\"ok\":true}"), "fresh raw fits");
                sink.Flush();

                // Verify FileShare.ReadWrite lets readers inspect the live file while open.
                using var readerStream = new FileStream(sink.ReasoningPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(readerStream, Encoding.UTF8);
                Assert(reader.ReadToEnd() == "fresh-reasoning", "live reasoning file is readable while writer stays open");

                // Hitting MaxChannelChars trips the safety cap cleanly.
                Assert(!sink.WriteReasoningDelta(new string('x', 200)), "oversized write must trigger cap");
                Assert(sink.SafetyCapReached && sink.SafetyCapReason.Contains("safety cap", StringComparison.OrdinalIgnoreCase), "cap reason recorded");
            }

            Assert(File.ReadAllText(Path.Combine(dir, "run1_raw_response.json")).Trim() == "{\"ok\":true}", "raw file persisted on disk");
            Assert(File.ReadAllText(Path.Combine(dir, "run1_response.txt")) == "fresh-content", "response file persisted on disk");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private static void V082ReportWriterOmitsInlineRawFromRunJson()
    {
        var dir = Path.Combine(Path.GetTempPath(), "supercalc-v082-report-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var rawPayload = "{\"choices\":[{\"delta\":{\"reasoning_content\":\"step A\",\"content\":\"{\\\"findings\\\":[]}\"}}]}\n";
            var rawPath = Path.Combine(dir, "run1_raw_response.json");
            File.WriteAllText(rawPath, rawPayload, Encoding.UTF8);

            var run1 = new BenchmarkRunArtifacts
            {
                RunName = "Run 1",
                Prompt = "prompt-text",
                Response = "{\"findings\":[]}",
                ReasoningContent = "step A",
                RawResponse = string.Empty,
                RawResponseChars = rawPayload.Length,
                RawResponseFile = "run1_raw_response.json",
                ResponseFile = "run1_response.txt",
                ReasoningFile = "run1_reasoning.txt",
                OutputDirectory = dir,
                FinishReason = "stop",
                Score = new ScoringResult { RunName = "Run 1", ScoringProfile = ScoringProfiles.OfficialV4Name }
            };
            var result = new BenchmarkRunResult
            {
                BenchmarkId = "supercalc-v3",
                Model = "test-model-Q8_0",
                OutputDirectory = dir,
                ReasoningEffort = "default",
                ReasoningEffortSource = "model_default",
                Run1 = run1
            };

            var writer = new ReportWriter();
            writer.WriteRunStage(result, run1, "run1", rawAlreadyStreamed: true);
            writer.Write(result);

            Assert(File.ReadAllText(rawPath) == rawPayload, "pre-streamed raw file must not be overwritten with empty string");
            var runJson = File.ReadAllText(Path.Combine(dir, "run.json"));
            Assert(!runJson.Contains("\\\"delta\\\"", StringComparison.Ordinal), "run.json must not embed raw SSE chunks");
            Assert(runJson.Contains("\"rawResponseFile\": \"run1_raw_response.json\"", StringComparison.Ordinal), "run.json points to external raw file");
            Assert(runJson.Contains($"\"rawResponseChars\": {rawPayload.Length}", StringComparison.Ordinal), "run.json preserves rawResponseChars");

            // ArchiveRunScore preserves exact rawResponseChars even when inline RawResponse is empty.
            var archivedRun = ArchiveRunScore.FromArtifacts(run1);
            Assert(archivedRun.RawResponseChars == rawPayload.Length, $"expected {rawPayload.Length}, got {archivedRun.RawResponseChars}");

            // ReconstructRawChannels recovers both content and reasoning_content from SSE lines.
            var (recContent, recReasoning, skipped) = RunArtifactReader.ReconstructRawChannels(rawPath);
            Assert(!skipped && recContent == "{\"findings\":[]}" && recReasoning == "step A", $"reconstructed channels mismatch: content={recContent}, reasoning={recReasoning}");

            // stream_cap is treated as truncated/degenerate.
            var capped = new ArchiveRunScore { RunName = "Run 1", FinishReason = "stream_cap", ResponseChars = 100 };
            Assert(capped.IsTruncated && capped.IsDegenerate, "stream_cap must be truncated and degenerate");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private static void V082LoopGuardCatchesShortCyclesAndExtremeThinking()
    {
        // Short consecutive JSON bracket / phrase cycle in content.
        var shortCycle = string.Concat(Enumerable.Repeat("}, {\"a\": 1", 60));
        var shortDiag = OutputLoopDetector.AnalyzeStreamingWindow(shortCycle);
        Assert(shortDiag.HasSuspectedLoop, $"short consecutive cycle should be caught: {shortDiag.Summary}");

        // Short-line spam in content.
        var shortSpam = string.Concat(Enumerable.Repeat("check again\n", 50));
        var spamDiag = OutputLoopDetector.AnalyzeStreamingWindow(shortSpam);
        Assert(spamDiag.HasSuspectedLoop, $"short-line spam should be caught: {spamDiag.Summary}");

        // Extreme verbatim loop in reasoning_content IS caught.
        const string repeatedThought = "Wait, let me double check validate_password line 210 again because maybe the length check is off by one.\n";
        var extremeThinking = string.Concat(Enumerable.Repeat(repeatedThought, 30));
        var extremeDiag = OutputLoopDetector.AnalyzeExtremeReasoningLoop(extremeThinking);
        Assert(extremeDiag.HasSuspectedLoop, $"extreme reasoning loop must be caught: {extremeDiag.Summary}");

        // Bounded Qwen-style checklist revisited 4 times with unique reasoning is NOT caught.
        var checklist = new StringBuilder();
        for (var stage = 1; stage <= 4; stage++)
        {
            checklist.AppendLine($"Stage {stage} verification of module #{stage}:");
            for (var item = 1; item <= 8; item++)
            {
                checklist.AppendLine($"{item}. Verify finding candidate {item} in stage {stage} against enhanced_calc.cpp lines {item * 40}..{item * 40 + 12}.");
            }
            checklist.AppendLine($"Proceeding with distinct observations for pass {stage}: checked pointer lifetime, input sanitization, and lock ordering.");
            checklist.AppendLine();
        }
        var checklistDiag = OutputLoopDetector.AnalyzeExtremeReasoningLoop(checklist.ToString());
        Assert(!checklistDiag.HasSuspectedLoop, $"bounded checklist must not trigger extreme reasoning guard: {checklistDiag.Summary}");
    }

    private static void V082LlamaClientStreamsToDiskAndEffort()
    {
        var dir = Path.Combine(Path.GetTempPath(), "supercalc-v082-client-" + Guid.NewGuid().ToString("N"));
        try
        {
            // 1. Extreme verbatim reasoning loop IS aborted by default (AbortOnReasoningLoop=true) and streamed to disk.
            var loopHandler = new LoopingStreamHandler(StreamLoopChannel.Reasoning, appendFinalContent: true);
            using var sink = new RunStreamSink(dir, "run1");
            using var client = new LlamaCppClient(TimeSpan.FromSeconds(5), loopHandler);
            var loopResult = client.CreateChatCompletionAsync(
                "http://unit.test",
                "loop-model",
                "system",
                "user",
                new BenchmarkOptions { Model = "loop-model", AbortOnLoop = true, AbortOnReasoningLoop = true },
                streamSink: sink).GetAwaiter().GetResult();

            Assert(loopResult.LoopDetected, "default conservative reasoning guard must abort 120x verbatim back-to-back thinking loop");
            Assert(loopResult.FinishReason == "loop_detected", $"expected loop_detected, got {loopResult.FinishReason}");
            Assert(loopResult.LoopDiagnosticsSummary.Contains("reasoning_content", StringComparison.Ordinal), "diagnostics must name reasoning_content");
            Assert(string.IsNullOrEmpty(loopResult.RawResponse), "rawResponse string stays empty in RAM when RunStreamSink is active");
            Assert(loopResult.RawResponseChars > 0, "rawResponseChars counts streamed SSE chars");
            Assert(!loopHandler.RequestBody.Contains("reasoning_effort", StringComparison.Ordinal), "default effort must NOT send reasoning_effort");
            sink.Dispose();
            Assert(new FileInfo(Path.Combine(dir, "run1_raw_response.json")).Length > 0, "SSE raw stream written to disk");
            Assert(new FileInfo(Path.Combine(dir, "run1_reasoning.txt")).Length > 0, "partial reasoning trace written to disk");

            // 2. Explicit reasoning_effort="high" IS forwarded in the request JSON.
            var effortHandler = new SingleChunkStreamHandler("{\"findings\":[]}");
            using var effortClient = new LlamaCppClient(TimeSpan.FromSeconds(5), effortHandler);
            _ = effortClient.CreateChatCompletionAsync(
                "http://unit.test",
                "model",
                "sys",
                "usr",
                new BenchmarkOptions { Model = "model", ReasoningEffort = "high", SkipResponseFormat = true }).GetAwaiter().GetResult();
            Assert(effortHandler.RequestBody.Contains("\"reasoning_effort\": \"high\"", StringComparison.Ordinal), $"expected reasoning_effort=high in {effortHandler.RequestBody}");

            // 3. Hard channel safety cap stops oversized stream cleanly with finish_reason="stream_cap".
            var capHandler = new LoopingStreamHandler(StreamLoopChannel.Reasoning, appendFinalContent: false);
            using var capClient = new LlamaCppClient(TimeSpan.FromSeconds(5), capHandler);
            var capResult = capClient.CreateChatCompletionAsync(
                "http://unit.test",
                "cap-model",
                "sys",
                "usr",
                new BenchmarkOptions { Model = "cap-model", AbortOnLoop = true, AbortOnReasoningLoop = false, MaxStreamChannelChars = 800 }).GetAwaiter().GetResult();
            Assert(capResult.SafetyCapReached && capResult.FinishReason == "stream_cap", $"expected stream_cap, got {capResult.FinishReason} (cap={capResult.SafetyCapReached})");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private static void V082ModelIdentityCoversMetadataAndMethodSplit()
    {
        // Alias stripped by llama-server -a recovers true quant & methodology from modelPath.
        var qwen38 = ModelIdentity.Parse("Qwen3.8-27B", serverFtype: "Q6_K", modelPath: @"I:\models\Alibaba\Qwen3.8\Qwen3.8-27B-UD-Q6_K_XL.gguf");
        Assert(qwen38.Family == "qwen3-8-27b" && qwen38.Quant == "Q6_K_XL" && qwen38.QuantMethod == "UD", $"got {qwen38.GroupKey} [{qwen38.QuantMethod}]");

        // Hybrid BF16/NVFP4 GGUF header on Unsloth Dynamic Q8_K_XL upload.
        var inkling = ModelIdentity.Parse("Inkling-2-Mini", serverFtype: "BF16", modelPath: @"I:\models\Inkling-2-Mini-UD-Q8_K_XL.gguf");
        Assert(inkling.Family == "inkling-2-mini" && inkling.Quant == "Q8_K_XL" && inkling.QuantMethod == "UD", $"got {inkling.GroupKey} [{inkling.QuantMethod}]");

        // GSQ-RCO is methodology, NOT family or quant.
        var gsq = ModelIdentity.Parse("Inkling-2-Mini-GSQ-RCO", serverFtype: "IQ3_S - 3.4375 bpw", modelPath: @"I:\models\Inkling-2-Mini-GSQ-RCO-IQ3_S.gguf");
        Assert(gsq.Family == "inkling-2-mini" && gsq.Quant == "IQ3_S" && gsq.QuantMethod == "GSQ-RCO", $"got {gsq.GroupKey} [{gsq.QuantMethod}]");

        var qwen36Iq3 = ModelIdentity.Parse("Qwen3.6-35B-A3B", serverFtype: "IQ3_S - 3.4375 bpw", modelPath: @"I:\models\Qwen3.6-35B-A3B-UD-IQ3_XXS.gguf");
        Assert(qwen36Iq3.Quant == "IQ3_XXS" && qwen36Iq3.QuantMethod == "UD", $"got {qwen36Iq3.GroupKey} [{qwen36Iq3.QuantMethod}]");

        // Prism-ML custom quants (models_metadata.md file_types 41, 141, 143).
        var pq2 = ModelIdentity.Parse("Ternary-Bonsai-2-27B-PQ2_0.gguf");
        Assert(pq2.Family == "ternary-bonsai-2-27b" && pq2.Quant == "PQ2_0", $"got {pq2.GroupKey}");
        var ptq1 = ModelIdentity.Parse("Ternary-Bonsai-2-27B-PTQ1_0.gguf");
        Assert(ptq1.Family == "ternary-bonsai-2-27b" && ptq1.Quant == "PTQ1_0", $"got {ptq1.GroupKey}");
        Assert(ModelIdentity.NormalizeServerFtype("Q2_0") == "Q2_0", "Q2_0 ftype");
        Assert(ModelIdentity.NormalizeServerFtype("PQ2_0") == "PQ2_0", "PQ2_0 ftype");
        Assert(ModelIdentity.NormalizeServerFtype("PTQ1_0") == "PTQ1_0", "PTQ1_0 ftype");

        // ROCmFP4 compound variants (file_types 102, 106).
        var rocmA = ModelIdentity.Parse("Agnes-3.0-Flash-Preview-MTP-imatrix-Q4_0-ROCmFP4-COHERENT.gguf", serverFtype: "Q4_0");
        Assert(rocmA.Family == "agnes-3-0-flash-preview-mtp" && rocmA.Quant == "Q4_0-ROCmFP4-COHERENT" && rocmA.QuantMethod == "imatrix", $"got {rocmA.GroupKey} [{rocmA.QuantMethod}]");
        var rocmB = ModelIdentity.Parse("Agnes-3.0-Flash-Preview-MTP-imatrix-Q4_0-ROCmFP4-STRIX_LEAN.gguf");
        Assert(rocmB.Family == "agnes-3-0-flash-preview-mtp" && rocmB.Quant == "Q4_0-ROCmFP4-STRIX_LEAN", $"got {rocmB.GroupKey}");

        // Q*_K_P recipe & compound head quant & non-corruption of words containing "ud".
        Assert(ModelIdentity.Parse("hauhaucs-Q8_K_P.gguf").Quant == "Q8_K_P", "Q8_K_P recognized");
        var maple = ModelIdentity.Parse("maple-preview-TQ2_0-head-Q4_K.gguf");
        Assert(maple.Family == "maple-preview" && maple.Quant == "TQ2_0-head-Q4_K", $"got {maple.GroupKey}");
        var cloud = ModelIdentity.Parse("Cloud-Audit-8B-Q8_0.gguf");
        Assert(cloud.Family == "cloud-audit-8b" && cloud.Quant == "Q8_0" && cloud.QuantMethod is null, $"must not strip 'ud' from words: {cloud.Family}");

        // Bit-width estimation covers newer formats.
        Assert(ModelIdentity.EstimateQuantBits("BF16") == 16, "BF16 bits");
        Assert(ModelIdentity.EstimateQuantBits("F32") == 32, "F32 bits");
        Assert(ModelIdentity.EstimateQuantBits("MXFP4") == 4, "MXFP4 bits");
        Assert(ModelIdentity.EstimateQuantBits("PQ2_0") == 2, "PQ2_0 bits");
        Assert(ModelIdentity.EstimateQuantBits("PTQ1_0") == 1, "PTQ1_0 bits");
    }

    private static void V082RuntimeProbeParsesReasoningFlags()
    {
        var tokens = LocalProcessInspector.Tokenize(
            "llama-server.exe -m model.gguf -c 262144 -ctk q8_0 -ctv q4_0 --reasoning-format deepseek --reasoning-budget 4096 --reasoning-effort medium --reasoning-preserve");
        var parsed = ServerRuntimeProbe.ParseLlamaServerArguments(tokens);
        Assert(parsed.ContextSize == 262144, "ctx");
        Assert(parsed.KvTypeK == "q8_0" && parsed.KvTypeV == "q4_0", "kv types");
        Assert(parsed.ReasoningFormat == "deepseek", "reasoning format");
        Assert(parsed.ReasoningBudget == 4096, "reasoning budget");
        Assert(parsed.ReasoningEffort == "medium", "reasoning effort");
        Assert(parsed.ReasoningPreserve == true, "reasoning preserve");
        Assert(ServerRuntimeInfo.FormatKvCache("q8_0", "q8_0") == "q8_0", "symmetric kv");
        Assert(ServerRuntimeInfo.FormatKvCache("q8_0", "q4_0") == "q8_0/q4_0", "asymmetric kv");
        Assert(ServerRuntimeInfo.FormatContextSize(262144) == "256k", "256k context label");

        var composed = ServerRuntimeProbe.Compose(
            manual: null,
            autoTunerRuntime: new ServerRuntimeInfo { Engine = "llama.cpp", Backend = "vulkan", CommandLine = "llama-server.exe --reasoning-budget 0 -ctk q8_0 -ctv q8_0" },
            observed: new ServerRuntimeProbe.ObservedFacts(),
            process: null);
        Assert(composed.ReasoningBudget == 0 && composed.KvCacheDisplay == "q8_0", "parses AutoTuner commandLine when local process is null");

        var (effOff, srcOff) = ServerRuntimeProbe.ResolveEffectiveReasoningEffort(new BenchmarkOptions(), composed);
        Assert(effOff == "off" && srcOff == "server_budget", $"expected off/server_budget, got {effOff}/{srcOff}");

        var (effDef, srcDef) = ServerRuntimeProbe.ResolveEffectiveReasoningEffort(new BenchmarkOptions(), new ServerRuntimeInfo());
        Assert(effDef == "default" && srcDef == "model_default", $"expected default/model_default, got {effDef}/{srcDef}");
    }

    private static void V082ArchiveIdentityMigrationRestoresQuants()
    {
        var root = Path.Combine(Path.GetTempPath(), "supercalc-v082-mig-" + Guid.NewGuid().ToString("N"));
        try
        {
            var oldDir = Path.Combine(root, "supercalc-v3", "qwen3-8-27b__Q6_K");
            Directory.CreateDirectory(oldDir);
            var scorecard = new ArchiveRecord
            {
                SchemaVersion = ArchiveRecord.CurrentSchemaVersion,
                RecordId = "rec1",
                BenchmarkId = "supercalc-v3",
                RawModelId = "Qwen3.8-27B",
                ModelFamily = "qwen3-8-27b",
                Quant = "Q6_K",
                GroupKey = "qwen3-8-27b__Q6_K",
                ModelMetadata = new ArchiveModelMetadata { Family = "qwen3-8-27b", Quant = "Q6_K", GgufFile = "Qwen3.8-27B-UD-Q6_K_XL.gguf" },
                ServerMetadata = new ArchiveServerMetadata { KvTypeK = "q8_0", KvTypeV = "q8_0" },
                Runs = [new ArchiveRunScore { RunName = "Run 1", ScorePercent = 60, ScoreableVulnerabilityCount = 20, Missed = 20 }]
            };
            var oldPath = Path.Combine(oldDir, "20261205-204934_qwen3-8-27b.json");
            File.WriteAllText(oldPath, JsonSerializer.Serialize(scorecard), Encoding.UTF8);

            var store = new ArchiveStore(root);
            var dry = store.MigrateIdentities(new ArchiveIdentityMigrationOptions { Write = false });
            Assert(dry.FilesChanged == 1 && dry.FilesMoved == 1 && dry.FilesWritten == 0, "dry-run must not write");
            Assert(File.Exists(oldPath), "dry-run leaves file in place");

            var backupDir = Path.Combine(root, "_migration-backup", "test");
            var written = store.MigrateIdentities(new ArchiveIdentityMigrationOptions { Write = true, BackupDirectory = backupDir });
            Assert(written.FilesWritten == 1 && written.FilesMoved == 1 && !File.Exists(oldPath), "write moves record");
            var expectedPath = Path.Combine(root, "supercalc-v3", "qwen3-8-27b__Q6_K_XL", "20261205-204934_qwen3-8-27b.json");
            Assert(File.Exists(expectedPath), "moved to Q6_K_XL folder");
            Assert(File.Exists(Path.Combine(backupDir, "supercalc-v3", "qwen3-8-27b__Q6_K", "20261205-204934_qwen3-8-27b.json")), "backup created");

            var loaded = store.LoadAll().Single();
            Assert(loaded.Quant == "Q6_K_XL" && loaded.ModelMetadata.QuantMethod == "UD", $"got {loaded.Quant}/{loaded.ModelMetadata.QuantMethod}");
            Assert(loaded.ServerMetadata.ReasoningEffort == "default" && loaded.ServerMetadata.KvCacheQuant == "q8_0", "backfilled runtime metadata");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void V082ArchiveRescorerRecomputesScores()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "supercalc-v082-rescore-" + Guid.NewGuid().ToString("N"));
        try
        {
            var runDir = Path.Combine(tempRoot, "run1");
            var archiveDir = Path.Combine(tempRoot, "archive");
            Directory.CreateDirectory(runDir);
            Directory.CreateDirectory(archiveDir);

            var source = SourceDocument.Load(SourcePath);
            var perfectJson = File.ReadAllText(Path.Combine("tools", "response-fixtures", "perfect.json"), Encoding.UTF8);
            var startedAt = DateTimeOffset.UtcNow.AddMinutes(-2);
            var completedAt = DateTimeOffset.UtcNow;

            var storedRun = new BenchmarkRunResult
            {
                BenchmarkId = "supercalc-v3",
                BenchmarkProfile = "official",
                ToolVersion = "0.7.0",
                Model = "demo-Q8_0",
                Seed = 12345,
                StartedAt = startedAt,
                CompletedAt = completedAt,
                SourceFile = SourcePath,
                SourceSha256 = source.Sha256,
                ExpectedSourceSha256 = source.Sha256,
                SourceHashMatches = true,
                OutputDirectory = runDir,
                Run1 = new BenchmarkRunArtifacts
                {
                    RunName = "Run 1",
                    PromptVersion = PromptVersions.AnalysisV1,
                    Response = string.Empty, // force fallback to external run1_response.txt
                    ResponseFile = "run1_response.txt",
                    ReasoningFile = "run1_reasoning.txt",
                    FinishReason = "stop",
                    Score = new ScoringResult
                    {
                        RunName = "Run 1",
                        ScoringProfile = ScoringProfiles.OfficialV4Name,
                        ScoringProfileVersion = ScoringProfiles.OfficialV4Version,
                        ScoringEngineVersion = ScoringProfiles.OfficialV4EngineVersion,
                        ParserVersion = "parser-v1",
                        ScoreableVulnerabilityCount = 20,
                        Missed = 20,
                        ScorePercent = 0
                    }
                }
            };
            File.WriteAllText(Path.Combine(runDir, "run.json"), JsonSerializer.Serialize(storedRun, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }), Encoding.UTF8);
            File.WriteAllText(Path.Combine(runDir, "run1_response.txt"), perfectJson, Encoding.UTF8);
            File.WriteAllText(Path.Combine(runDir, "run1_reasoning.txt"), "thinking trace preserved on disk", Encoding.UTF8);

            var store = new ArchiveStore(archiveDir);
            var savedPath = store.Save(storedRun);

            var rescorer = new ArchiveRescorer(archiveDir);
            var dry = rescorer.Run(new ArchiveRescoreOptions
            {
                SourcePath = SourcePath,
                GroundTruthPath = GroundTruthPath,
                OnlyOutdatedParser = true,
                Write = false
            });
            Assert(dry.Eligible == 1 && dry.Changed == 1 && dry.ScoreChanged == 1 && dry.Written == 0, $"unexpected dry-run result: elig={dry.Eligible}, chg={dry.Changed}, sc={dry.ScoreChanged}");

            var backup = Path.Combine(archiveDir, "_migration-backup", "rescore-test");
            var applied = rescorer.Run(new ArchiveRescoreOptions
            {
                SourcePath = SourcePath,
                GroundTruthPath = GroundTruthPath,
                OnlyOutdatedParser = true,
                Write = true,
                BackupDirectory = backup
            });
            Assert(applied.Written == 1, "rescore should write updated scorecard");

            var updated = store.LoadAll().Single();
            Assert(updated.Runs[0].ScorePercent >= 99.0, $"expected rescored ~100, got {updated.Runs[0].ScorePercent}");
            Assert(updated.Runs[0].ParserVersion == ResponseParser.CurrentParserVersion, "parserVersion updated");
            Assert(updated.Runs[0].IsRescored, "isRescored flag set");
            Assert(updated.ScoreVersions.Any(v => v.Source == "rescored_from_artifacts"), "scoreVersions tracks provenance");
            Assert(File.Exists(savedPath), "scorecard updated in place");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static void V082DiagnosticsLogWritesReports()
    {
        var dir = Path.Combine(Path.GetTempPath(), "supercalc-v082-diag-" + Guid.NewGuid().ToString("N"));
        try
        {
            string sessionPath;
            string snapshotPath;
            string crashPath;
            using (var log = new AppDiagnosticsLog(dir, appVersion: "0.8.2"))
            {
                log.SetActiveContext("unit-test run 1");
                log.Info("hello diagnostics");
                log.VerboseEnabled = true;
                log.Debug("verbose detail");
                sessionPath = log.SessionLogPath;
                snapshotPath = log.WriteDebugSnapshot("extra=42");
                crashPath = log.WriteCrashReport("UnitTest", new InvalidOperationException("boom"));
            }

            Assert(File.ReadAllText(sessionPath).Contains("verbose detail", StringComparison.Ordinal), "session log wrote verbose line");
            var snapText = File.ReadAllText(snapshotPath);
            Assert(snapText.Contains("v0.8.2", StringComparison.Ordinal) && snapText.Contains("unit-test run 1", StringComparison.Ordinal) && snapText.Contains("extra=42", StringComparison.Ordinal), "snapshot captures version & context");
            var crashText = File.ReadAllText(crashPath);
            Assert(crashText.Contains("InvalidOperationException: boom", StringComparison.Ordinal), "crash log captures exception");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class SingleChunkStreamHandler(string content) : HttpMessageHandler
    {
        public string RequestBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestBody = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var payload = JsonSerializer.Serialize(new { choices = new[] { new { delta = new { content }, finish_reason = "stop" } } });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"data: {payload}\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream")
            };
        }
    }
}
