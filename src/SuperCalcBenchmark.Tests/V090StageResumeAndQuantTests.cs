using System.Net;
using System.Text;
using System.Text.Json;
using SuperCalcBenchmark.Core;

namespace SuperCalcBenchmark.Tests;

internal static partial class TestRunner
{
    private static void V090StageExecutionResumeRedoAndArchiveUpdate()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "supercalc-v090-resume-" + Guid.NewGuid().ToString("N"));
        var runsRoot = Path.Combine(tempRoot, "Runs");
        var runDir = Path.Combine(runsRoot, "20261218-111631_test-model_abc123");
        var localArchive = Path.Combine(tempRoot, "archive-local");
        var mirrorArchive = Path.Combine(tempRoot, "archive-mirror");
        Directory.CreateDirectory(runDir);
        Directory.CreateDirectory(localArchive);
        Directory.CreateDirectory(mirrorArchive);

        try
        {
            var paths = BenchmarkPathResolver.Resolve();
            var perfectResponse = File.ReadAllText(Path.Combine(paths.AssetRoot, "tools", "response-fixtures", "perfect.json"), Encoding.UTF8);
            var truthAuditJson = BuildMinimalValidTruthAuditJson(paths.GroundTruthPath);

            var chatCalls = 0;
            using var handler = new StaticHttpHandler(req =>
            {
                var uri = req.RequestUri?.AbsolutePath ?? string.Empty;
                if (uri.EndsWith("/props", StringComparison.OrdinalIgnoreCase))
                {
                    return JsonOk("{\"default_generation_settings\":{\"n_ctx\":65536}}");
                }

                if (uri.EndsWith("/v1/models", StringComparison.OrdinalIgnoreCase))
                {
                    return JsonOk("{\"data\":[{\"id\":\"DeepSeek-V4.1-Flash-1214\",\"meta\":{\"ftype\":\"Q8_0\"}}]}");
                }

                if (uri.EndsWith("/tokenize", StringComparison.OrdinalIgnoreCase))
                {
                    return JsonOk("{\"tokens\":[1,2,3,4,5]}");
                }

                if (uri.EndsWith("/v1/chat/completions", StringComparison.OrdinalIgnoreCase))
                {
                    chatCalls++;
                    var body = req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? string.Empty;
                    var isTruthAudit = body.Contains("truth audit", StringComparison.OrdinalIgnoreCase)
                                       || body.Contains("ground truth", StringComparison.OrdinalIgnoreCase);
                    var content = isTruthAudit ? truthAuditJson : perfectResponse;
                    var payload = JsonSerializer.Serialize(new
                    {
                        choices = new[]
                        {
                            new
                            {
                                message = new { content, reasoning_content = "Checking vulnerabilities." },
                                finish_reason = "stop"
                            }
                        },
                        usage = new { prompt_tokens = 1000, completion_tokens = 250 }
                    });
                    return JsonOk(payload);
                }

                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            var runner = new BenchmarkRunner(clientFactory: opts => new LlamaCppClient(opts.Timeout, handler));
            var baseOptions = new BenchmarkOptions
            {
                ServerUrl = "http://127.0.0.1:1234",
                Model = "DeepSeek-V4.1-Flash-1214",
                SourcePath = paths.SourcePath,
                GroundTruthPath = paths.GroundTruthPath,
                AnalysisPromptPath = paths.AnalysisPromptPath,
                SelfValidatePromptPath = paths.SelfValidatePromptPath,
                TruthAuditPromptPath = paths.TruthAuditPromptPath,
                SchemaPath = paths.FindingsSchemaPath,
                TruthAuditSchemaPath = paths.TruthAuditSchemaPath,
                OutputDirectory = runDir,
                SkipResponseFormat = true,
                AbortOnLoop = false,
                ProbeRuntime = false,
                RunRun2 = false,
                WithTruthAudit = false,
                ArchiveDirectory = localArchive,
                ArchiveMirrorDirectory = mirrorArchive,
                PresetRuntime = new ServerRuntimeInfo
                {
                    Engine = "llama.cpp",
                    Backend = "hip",
                    ModelPath = @"C:\models\DeepSeek-V4.1-Flash-1214-UD-IQ2_XXS-00001-of-00006.gguf"
                },
                MaxServerCrashRetries = 0
            };

            // 1. Run ONLY Run 1.
            var afterRun1 = runner.RunAsync(baseOptions).GetAwaiter().GetResult();
            Assert(chatCalls == 1, $"Run 1 only must send 1 chat request, sent {chatCalls}.");
            Assert(afterRun1.Run1.Score.ScorePercent > 90, $"Expected high Run 1 score, got {afterRun1.Run1.Score.ScorePercent}.");
            Assert(afterRun1.Run2 is null, "Run 2 must be null in single-stage Run 1 mode.");
            Assert(afterRun1.Run3 is null, "Run 3 must be null when WithTruthAudit is false.");
            Assert(!string.IsNullOrWhiteSpace(afterRun1.ArchivedRecordPath) && File.Exists(afterRun1.ArchivedRecordPath),
                "Run 1 must archive a scorecard.");

            var localFilesAfter1 = Directory.GetFiles(localArchive, "*.json", SearchOption.AllDirectories);
            var mirrorFilesAfter1 = Directory.GetFiles(mirrorArchive, "*.json", SearchOption.AllDirectories);
            Assert(localFilesAfter1.Length == 1 && mirrorFilesAfter1.Length == 1,
                $"Expected 1 local and 1 mirror scorecard after Run 1, got {localFilesAfter1.Length}/{mirrorFilesAfter1.Length}.");
            Assert(localFilesAfter1[0].Contains("deepseek-v4-1-flash-1214__IQ2_XXS", StringComparison.OrdinalIgnoreCase),
                $"Expected UD-IQ2_XXS archive group, got {localFilesAfter1[0]}.");

            var initialRecordId = new ArchiveStore(localArchive).LoadAll()[0].RecordId;

            // 2. Verify ListSavedRuns & LoadRunResult.
            var listed = ReportWriter.ListSavedRuns(runsRoot);
            Assert(listed.Count == 1, $"Expected 1 saved run, got {listed.Count}.");
            Assert(listed[0].HasRun1 && !listed[0].HasRun2 && !listed[0].HasRun3 && listed[0].IsIncomplete,
                $"Unexpected saved run summary state: {listed[0].DisplayLabel}");
            Assert(listed[0].NextMissingStage == "Run 2", $"Expected NextMissingStage='Run 2', got '{listed[0].NextMissingStage}'.");

            var reloaded1 = ReportWriter.LoadRunResult(runDir);
            Assert(reloaded1.Run1.OutputDirectory == Path.GetFullPath(runDir), "LoadRunResult must hydrate Run1.OutputDirectory.");
            Assert(reloaded1.Run2 is null && reloaded1.Run3 is null, "Reloaded Run 1 must keep Run 2/3 null.");

            // 3. Catch up Run 2 alone and verify in-place archive update (zero duplicates!).
            var afterRun2 = runner.ResumeOrRedoStageAsync(reloaded1, BenchmarkStage.Run2, baseOptions).GetAwaiter().GetResult();
            Assert(chatCalls == 2, $"Resuming Run 2 must add 1 chat request, total {chatCalls}.");
            Assert(afterRun2.Run2 is not null && afterRun2.Comparison is not null, "Run 2 resume must populate Run2 and Comparison.");
            Assert(afterRun2.Run3 is null, "Run 2 alone must leave Run 3 null.");
            Assert(Directory.GetFiles(localArchive, "*.json", SearchOption.AllDirectories).Length == 1,
                "Resuming Run 2 must update existing local scorecard in-place without duplicates.");
            Assert(Directory.GetFiles(mirrorArchive, "*.json", SearchOption.AllDirectories).Length == 1,
                "Resuming Run 2 must update existing mirrored scorecard in-place without duplicates.");

            // 4. Catch up Run 3 Truth Audit alone and verify in-place archive update + same RecordId.
            var reloaded2 = ReportWriter.LoadRunResult(runDir);
            var afterRun3 = runner.ResumeOrRedoStageAsync(reloaded2, BenchmarkStage.Run3, baseOptions).GetAwaiter().GetResult();
            Assert(chatCalls == 3, $"Resuming Run 3 must add 1 chat request, total {chatCalls}.");
            Assert(afterRun3.Run3?.TruthAudit is not null, "Run 3 resume must populate TruthAudit.");
            var localRecordsAfter3 = new ArchiveStore(localArchive).LoadAll();
            var mirrorRecordsAfter3 = new ArchiveStore(mirrorArchive).LoadAll();
            Assert(localRecordsAfter3.Count == 1 && mirrorRecordsAfter3.Count == 1,
                $"Expected 1 local and 1 mirror scorecard after Run 3, got {localRecordsAfter3.Count}/{mirrorRecordsAfter3.Count}.");
            Assert(localRecordsAfter3[0].RecordId == initialRecordId, "In-place archive update must preserve RecordId.");
            Assert(localRecordsAfter3[0].Runs.Count == 3 && mirrorRecordsAfter3[0].Runs.Count == 3,
                $"Updated archive must contain all 3 runs, got local={localRecordsAfter3[0].Runs.Count}, mirror={mirrorRecordsAfter3[0].Runs.Count}.");

            // 5. Redo Run 2 clears stale Run 3 and its files; then Remaining catches up Run 3 again.
            var afterRedo2 = runner.ResumeOrRedoStageAsync(ReportWriter.LoadRunResult(runDir), BenchmarkStage.Run2, baseOptions).GetAwaiter().GetResult();
            Assert(afterRedo2.Run2 is not null && afterRedo2.Run3 is null, "Redoing Run 2 must clear stale Run 3.");
            Assert(!File.Exists(Path.Combine(runDir, "run3_response.txt")), "Redoing Run 2 must delete stale run3_response.txt.");

            var afterRemaining = runner.ResumeOrRedoStageAsync(ReportWriter.LoadRunResult(runDir), BenchmarkStage.Remaining, baseOptions).GetAwaiter().GetResult();
            Assert(afterRemaining.Run3?.TruthAudit is not null, "Remaining stage must catch up missing Run 3.");

            // 6. Redo Run 1 clears stale Run 2 & Run 3; then Remaining catches up BOTH Run 2 + Run 3 in one call.
            var afterRedo1 = runner.ResumeOrRedoStageAsync(ReportWriter.LoadRunResult(runDir), BenchmarkStage.Run1, baseOptions).GetAwaiter().GetResult();
            Assert(afterRedo1.Run2 is null && afterRedo1.Run3 is null && afterRedo1.Comparison is null,
                "Redoing Run 1 must clear stale Run 2, Comparison, and Run 3.");
            Assert(!File.Exists(Path.Combine(runDir, "run2_response.txt")), "Redoing Run 1 must delete stale run2_response.txt.");

            var afterRemainingBoth = runner.ResumeOrRedoStageAsync(ReportWriter.LoadRunResult(runDir), BenchmarkStage.Remaining, baseOptions).GetAwaiter().GetResult();
            Assert(afterRemainingBoth.Run2 is not null && afterRemainingBoth.Run3?.TruthAudit is not null,
                "Remaining stage after Run 1 redo must execute both Run 2 and Run 3.");
            Assert(Directory.GetFiles(localArchive, "*.json", SearchOption.AllDirectories).Length == 1,
                "Archive must still have exactly 1 scorecard after full redo + resume cycle.");

            // 7. Pause-aware DurationMs: 8-hour offline gap between Run 2 and Run 3 must report active stage sum.
            var t0 = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
            var pausedResult = new BenchmarkRunResult
            {
                StartedAt = t0,
                CompletedAt = t0.AddHours(10),
                Run1 = new BenchmarkRunArtifacts { RunName = "Run 1", StartedAt = t0, CompletedAt = t0.AddMinutes(30) },
                Run2 = new BenchmarkRunArtifacts { RunName = "Run 2", StartedAt = t0.AddMinutes(30), CompletedAt = t0.AddMinutes(65) },
                Run3 = new BenchmarkRunArtifacts { RunName = "Run 3", StartedAt = t0.AddHours(9).AddMinutes(40), CompletedAt = t0.AddHours(10) }
            };
            Assert(pausedResult.ActiveStageDurationMs == 85L * 60_000, $"Expected 85m active duration, got {pausedResult.ActiveStageDurationMs}.");
            Assert(pausedResult.DurationMs == 85L * 60_000, $"Paused run DurationMs must exclude 8h offline gap, got {pausedResult.DurationMs}.");

            var continuousResult = new BenchmarkRunResult
            {
                StartedAt = t0,
                CompletedAt = t0.AddMinutes(10).AddSeconds(5),
                Run1 = new BenchmarkRunArtifacts { RunName = "Run 1", StartedAt = t0, CompletedAt = t0.AddMinutes(5) },
                Run2 = new BenchmarkRunArtifacts { RunName = "Run 2", StartedAt = t0.AddMinutes(5), CompletedAt = t0.AddMinutes(10) }
            };
            Assert(continuousResult.DurationMs == (10L * 60 + 5) * 1000, $"Continuous run must keep exact wall duration, got {continuousResult.DurationMs}.");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static void V090ModelIdentityRecognizesUnslothUdIqRecipesAndXamlControls()
    {
        // DeepSeek V4.1 Flash UD-IQ2_XXS reports serverFtype=Q8_0 from GGUF header while filename is UD-IQ2_XXS.
        var ds = ModelIdentity.Parse(
            "DeepSeek-V4.1-Flash-1214",
            serverFtype: "Q8_0",
            modelPath: @"C:\Users\Sebas\Downloads\DeepSeek V4.1 Flash 1214\DeepSeek-V4.1-Flash-1214-UD-IQ2_XXS-00001-of-00006.gguf");
        Assert(ds.Family == "deepseek-v4-1-flash-1214" && ds.Quant == "IQ2_XXS" && ds.QuantMethod == "UD"
               && ds.GroupKey == "deepseek-v4-1-flash-1214__IQ2_XXS",
            $"Expected deepseek-v4-1-flash-1214__IQ2_XXS [UD], got {ds.GroupKey} [{ds.QuantMethod}]");

        var iq1 = ModelIdentity.Parse(
            "Qwen3.8-Flash-Next",
            serverFtype: "Q8_0",
            modelPath: @"I:\models\Qwen3.8-Flash-Next-UD-IQ1_S.gguf");
        Assert(iq1.Quant == "IQ1_S" && iq1.QuantMethod == "UD", $"Expected IQ1_S [UD], got {iq1.GroupKey} [{iq1.QuantMethod}]");

        // Non-UD file with contradicting server ftype must still trust authoritative server ftype.
        var nonUd = ModelIdentity.Parse(
            "Plain-Model-Q4_K_M.gguf",
            serverFtype: "Q8_0");
        Assert(nonUd.Quant == "Q8_0" && nonUd.QuantMethod is null,
            $"Non-UD contradicting server ftype must still win, got {nonUd.Quant} [{nonUd.QuantMethod}]");

        // Verify WPF XAML exposes the new per-stage & resume/redo controls.
        var paths = BenchmarkPathResolver.Resolve();
        var xaml = File.ReadAllText(Path.Combine(paths.AssetRoot, "src", "SuperCalcBenchmark.App", "MainWindow.xaml"), Encoding.UTF8);
        foreach (var controlName in new[]
        {
            "RunScopeComboBox",
            "SavedRunsComboBox",
            "RefreshSavedRunsButton",
            "LoadSavedRunButton",
            "BrowseSavedRunButton",
            "RunStage1Button",
            "RunStage2Button",
            "RunStage3Button",
            "ResumeRemainingStagesButton"
        })
        {
            Assert(xaml.Contains($"x:Name=\"{controlName}\"", StringComparison.Ordinal),
                $"MainWindow.xaml must define control '{controlName}'.");
        }
    }

    private static HttpResponseMessage JsonOk(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private static string BuildMinimalValidTruthAuditJson(string groundTruthPath)
    {
        var gt = new GroundTruthStore().Load(groundTruthPath);
        var items = gt.Vulnerabilities
            .Where(v => v.StrictScoreable)
            .Select(v => new
            {
                id = v.Id,
                self_assessment = "found_full",
                previous_output_quote = v.Title,
                notes = "Found in previous run."
            })
            .ToList();
        return JsonSerializer.Serialize(new
        {
            audited_run = "Run 2",
            truth_items = items
        });
    }
}
