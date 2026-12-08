using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SuperCalcBenchmark.Core;

namespace SuperCalcBenchmark.Tests;

internal static partial class TestRunner
{
    private static void V084Run2MidStreamCrashResumesAtRun2WithoutScoreImpact()
    {
        var paths = BenchmarkPathResolver.Resolve();
        var tempRoot = Path.Combine(Path.GetTempPath(), "supercalc-v084-run2-resume-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (groundTruth, _) = LoadGroundTruthAndSource();
            var findingsJson = JsonSerializer.Serialize(new { findings = new[] { SyntheticFinding(groundTruth.Vulnerabilities[0]) } }, JsonOptions);
            var auditJson = JsonSerializer.Serialize(new
            {
                audited_run = "Run 2",
                truth_items = groundTruth.Vulnerabilities.Select((v, idx) => new
                {
                    id = v.Id,
                    self_assessment = idx == 0 ? "found_fully" : "missed",
                    previous_output_quote = idx == 0 ? v.Title : "",
                    explanation = idx == 0 ? "reported in Run 2" : "not reported"
                }).ToArray(),
                false_positive_admissions = Array.Empty<object>()
            }, JsonOptions);

            // Clean baseline (no crashes) to prove identical scoring.
            var baselineDir = Path.Combine(tempRoot, "baseline");
            var baselineHandler = new StageScriptedSseHandler(new Dictionary<int, Func<HttpResponseMessage>>
            {
                [1] = () => MakeSseResponse(findingsJson),
                [2] = () => MakeSseResponse(findingsJson),
                [3] = () => MakeSseResponse(auditJson)
            });
            var baselineRunner = new BenchmarkRunner(clientFactory: opts => new LlamaCppClient(opts.Timeout, baselineHandler));
            var baselineResult = baselineRunner.RunAsync(FakeServerOptions(paths, baselineDir).With(withTruthAudit: true)).GetAwaiter().GetResult();

            Assert(baselineResult.ServerCrashRecovery is not null, "clean run must still populate ServerCrashRecovery");
            Assert(!baselineResult.ServerCrashRecovery!.Crashed && baselineResult.ServerCrashRecovery.RetriesUsed == 0 && baselineResult.ServerCrashRecovery.CrashCount == 0,
                "clean run must record crashed=false and retriesUsed=0");

            // Now crash Run 2 mid-stream (partial SSE then IOException), recover via handler, and resume at Run 2.
            var crashDir = Path.Combine(tempRoot, "crashed");
            var stageCalls = new List<string>();
            var crashHandler = new StageScriptedSseHandler(
                new Dictionary<int, Func<HttpResponseMessage>>
                {
                    [1] = () => MakeSseResponse(findingsJson),                        // Run 1 clean
                    [2] = () => MakeCrashingMidStreamSseResponse("{\"findings\":[{\"title\":\"partial"), // Run 2 crashes mid-stream!
                    [3] = () => MakeSseResponse(findingsJson),                        // Run 2 retry 1 succeeds!
                    [4] = () => MakeSseResponse(auditJson)                            // Run 3 clean
                },
                onPrompt: prompt => stageCalls.Add(ClassifyStagePrompt(prompt)));

            var recovery = new RecordingRecoveryHandler(
                succeed: true,
                windowsCrashSummary: "llama-server.exe in amdhip64_7.dll (0xc0000005 @ 0x000000000011897f)",
                exitCode: unchecked((int)0xc0000005));

            var crashOptions = FakeServerOptions(paths, crashDir)
                .With(withTruthAudit: true, maxServerCrashRetries: 3, serverCrashRecoveryHandler: recovery);

            var crashRunner = new BenchmarkRunner(clientFactory: opts => new LlamaCppClient(opts.Timeout, crashHandler));
            var crashResult = crashRunner.RunAsync(crashOptions).GetAwaiter().GetResult();

            // Verify stage sequence: Run 1 was NEVER re-run; only Run 2 retried, then Run 3 ran cleanly.
            Assert(stageCalls.Count == 4, $"expected 4 LLM calls (Run1, Run2 crash, Run2 retry, Run3), got {stageCalls.Count}: {string.Join(", ", stageCalls)}");
            Assert(stageCalls[0] == "Run 1" && stageCalls[1] == "Run 2" && stageCalls[2] == "Run 2" && stageCalls[3] == "Run 3",
                $"unexpected stage order: {string.Join(" -> ", stageCalls)}");
            Assert(recovery.Calls.Count == 1 && recovery.Calls[0].StageName == "Run 2" && recovery.Calls[0].RetryNumber == 1,
                $"expected 1 recovery call for Run 2 retry 1, got {recovery.Calls.Count}");

            // Zero score impact!
            Assert(Math.Abs(crashResult.Run1.Score.ScorePercent - baselineResult.Run1.Score.ScorePercent) < 1e-6, "Run 1 score must be identical");
            Assert(crashResult.Run2 is not null && baselineResult.Run2 is not null, "Run 2 must complete cleanly");
            Assert(Math.Abs(crashResult.Run2!.Score.ScorePercent - baselineResult.Run2!.Score.ScorePercent) < 1e-6, "Run 2 score must be identical to non-crashed run");
            Assert(crashResult.Run2.FinishReason == "stop", $"expected Run 2 finish_reason=stop after recovery, got {crashResult.Run2.FinishReason}");
            Assert(crashResult.Run2.ServerCrashRetries == 1, $"expected Run 2 ServerCrashRetries=1, got {crashResult.Run2.ServerCrashRetries}");
            Assert(crashResult.Run1.ServerCrashRetries == 0, "Run 1 had 0 crash retries");
            Assert(crashResult.Run3 is not null && crashResult.Run3.ServerCrashRetries == 0, "Run 3 completed with 0 crash retries");

            // Crash telemetry stored on BenchmarkRunResult, run.json, report.md, ArchiveRecord, and Comparison HTML!
            var summary = crashResult.ServerCrashRecovery;
            Assert(summary is not null && summary.Crashed && summary.Recovered && summary.CrashCount == 1 && summary.RetriesUsed == 1 && summary.MaxRetries == 3,
                $"unexpected crash summary: crashed={summary?.Crashed} recovered={summary?.Recovered} count={summary?.CrashCount} retries={summary?.RetriesUsed}");
            Assert(summary!.Events.Count == 1 && summary.Events[0].Stage == "Run 2" && summary.Events[0].WindowsCrashSummary!.Contains("amdhip64_7.dll", StringComparison.Ordinal),
                "crash event must record stage and OS crash detail");

            var reportMd = File.ReadAllText(Path.Combine(crashResult.OutputDirectory, "report.md"));
            Assert(reportMd.Contains("## Server Crash Recovery (non-scoring)", StringComparison.Ordinal)
                   && reportMd.Contains("amdhip64_7.dll", StringComparison.Ordinal),
                "report.md must document crash recovery details");

            var record = new ArchiveStore(crashOptions.ArchiveDirectory!).LoadAll().Single();
            Assert(record.PrimaryRun?.RunName == "Run 2" && record.PrimaryRun.OfficialComparable,
                "recovered Run 2 must remain headline and OfficialComparable=true");
            Assert(record.ServerCrashRecovery is { Crashed: true, RetriesUsed: 1, Recovered: true },
                "archive scorecard must preserve ServerCrashRecovery metadata");
            Assert(record.Runs.Single(r => r.RunName == "Run 2").ServerCrashRetries == 1,
                "archived Run 2 must preserve ServerCrashRetries=1");

            // Verify ComparisonReport & HTML expose crash diagnostics without changing score.
            var comparison = ComparisonReport.Build(new ArchiveStore(crashOptions.ArchiveDirectory!).LoadGroups(), groundTruth.BenchmarkId, scoringProfile: ScoringProfiles.DefaultName);
            var detail = comparison.Series.Single().Details.Single();
            Assert(detail.ServerCrashed && detail.ServerCrashCount == 1 && detail.ServerCrashRetriesUsed == 1 && detail.ServerCrashRecovered,
                $"ComparisonRunDetail must carry crash recovery metadata (crashed={detail.ServerCrashed} retries={detail.ServerCrashRetriesUsed})");
            Assert(detail.OfficialComparable && Math.Abs(detail.ScorePercent - baselineResult.Run2!.Score.ScorePercent) < 1e-6,
                "ComparisonRunDetail score & OfficialComparable must be unaffected by recovered server crash");
            var htmlOut = Path.Combine(tempRoot, "html");
            new ComparisonHtmlWriter().Write(comparison, htmlOut);
            var html = File.ReadAllText(Path.Combine(htmlOut, "comparison.html"));
            Assert(html.Contains("\"serverCrashed\"", StringComparison.Ordinal)
                   && html.Contains("\"serverCrashRetriesUsed\"", StringComparison.Ordinal)
                   && html.Contains("amdhip64_7.dll", StringComparison.Ordinal),
                "comparison HTML columnar payload must expose crash recovery metadata and reason");
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    private static void V084SharedThreeRetryBudgetAcrossAllThreeStages()
    {
        var paths = BenchmarkPathResolver.Resolve();
        var tempRoot = Path.Combine(Path.GetTempPath(), "supercalc-v084-3retries-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (groundTruth, _) = LoadGroundTruthAndSource();
            var findingsJson = JsonSerializer.Serialize(new { findings = new[] { SyntheticFinding(groundTruth.Vulnerabilities[0]) } }, JsonOptions);
            var auditJson = JsonSerializer.Serialize(new
            {
                audited_run = "Run 2",
                truth_items = groundTruth.Vulnerabilities.Select((v, idx) => new
                {
                    id = v.Id,
                    self_assessment = idx == 0 ? "found_fully" : "missed",
                    previous_output_quote = idx == 0 ? v.Title : "",
                    explanation = "ok"
                }).ToArray(),
                false_positive_admissions = Array.Empty<object>()
            }, JsonOptions);

            // Run 1 crashes with connection_refused (retry 1/3) -> succeeds
            // Run 2 crashes mid-stream (retry 2/3) -> succeeds
            // Run 3 crashes with HTTP 503 (retry 3/3) -> succeeds
            var handler = new StageScriptedSseHandler(new Dictionary<int, Func<HttpResponseMessage>>
            {
                [1] = () => throw new HttpRequestException("Connection refused", new SocketException((int)SocketError.ConnectionRefused)),
                [2] = () => MakeSseResponse(findingsJson),
                [3] = () => MakeCrashingMidStreamSseResponse("partial-run2"),
                [4] = () => MakeSseResponse(findingsJson),
                [5] = () => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("loading model") },
                [6] = () => MakeSseResponse(auditJson)
            });

            var recovery = new RecordingRecoveryHandler(succeed: true);
            var options = FakeServerOptions(paths, tempRoot).With(withTruthAudit: true, maxServerCrashRetries: 3, serverCrashRecoveryHandler: recovery);
            var runner = new BenchmarkRunner(clientFactory: opts => new LlamaCppClient(opts.Timeout, handler));
            var result = runner.RunAsync(options).GetAwaiter().GetResult();

            Assert(recovery.Calls.Count == 3, $"expected 3 recovery calls, got {recovery.Calls.Count}");
            Assert(recovery.Calls[0].StageName == "Run 1" && recovery.Calls[0].RetryNumber == 1, "retry 1 on Run 1");
            Assert(recovery.Calls[1].StageName == "Run 2" && recovery.Calls[1].RetryNumber == 2, "retry 2 on Run 2");
            Assert(recovery.Calls[2].StageName == "Run 3" && recovery.Calls[2].RetryNumber == 3, "retry 3 on Run 3");
            Assert(result.Run1.ServerCrashRetries == 1 && result.Run2?.ServerCrashRetries == 1 && result.Run3?.ServerCrashRetries == 1,
                "each stage must record 1 retry");
            Assert(result.ServerCrashRecovery is { Crashed: true, CrashCount: 3, RetriesUsed: 3, MaxRetries: 3, Recovered: true },
                "all 3 stages must recover cleanly within the 3-retry budget");
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    private static void V084ExhaustedRetriesOnRun2PreserveRun1AndRecordFailure()
    {
        var paths = BenchmarkPathResolver.Resolve();
        var tempRoot = Path.Combine(Path.GetTempPath(), "supercalc-v084-exhausted-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (groundTruth, _) = LoadGroundTruthAndSource();
            var findingsJson = JsonSerializer.Serialize(new { findings = new[] { SyntheticFinding(groundTruth.Vulnerabilities[0]) } }, JsonOptions);

            // Run 1 succeeds; Run 2 crashes 4 times (initial + 3 retries = budget exhausted).
            var handler = new StageScriptedSseHandler(new Dictionary<int, Func<HttpResponseMessage>>
            {
                [1] = () => MakeSseResponse(findingsJson),
                [2] = () => MakeCrashingMidStreamSseResponse("partial-1"),
                [3] = () => MakeCrashingMidStreamSseResponse("partial-2"),
                [4] = () => MakeCrashingMidStreamSseResponse("partial-3"),
                [5] = () => MakeCrashingMidStreamSseResponse("partial-4")
            });

            var recovery = new RecordingRecoveryHandler(succeed: true);
            var options = FakeServerOptions(paths, tempRoot).With(withTruthAudit: false, maxServerCrashRetries: 3, serverCrashRecoveryHandler: recovery);
            var runner = new BenchmarkRunner(clientFactory: opts => new LlamaCppClient(opts.Timeout, handler));
            var result = runner.RunAsync(options).GetAwaiter().GetResult();

            Assert(recovery.Calls.Count == 3, $"must stop after exactly 3 retries, got {recovery.Calls.Count}");
            Assert(result.Run1.Score.FullTruePositives == 1, "completed Run 1 must be preserved");
            Assert(result.Run2 is null, "failed Run 2 after exhausted retries must stay null");
            Assert(result.ServerCrashRecovery is { Crashed: true, RetriesUsed: 3, MaxRetries: 3, Recovered: false, CrashCount: 4 },
                $"expected 4 crash events with 3 retries used and recovered=false, got count={result.ServerCrashRecovery?.CrashCount} retries={result.ServerCrashRecovery?.RetriesUsed} recovered={result.ServerCrashRecovery?.Recovered}");
            var record = new ArchiveStore(options.ArchiveDirectory!).LoadAll().Single();
            Assert(record.PrimaryRun?.RunName == "Run 1" && record.PrimaryRun.OfficialComparable,
                "completed Run 1 must remain official comparable headline");
            Assert(record.ServerCrashRecovery is { Crashed: true, Recovered: false, RetriesUsed: 3 },
                "archive must preserve unrecovered crash telemetry");
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    private static void V084ManualAbortAndLoopGuardNeverTriggerCrashRetries()
    {
        var paths = BenchmarkPathResolver.Resolve();
        var tempRoot = Path.Combine(Path.GetTempPath(), "supercalc-v084-manual-abort-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (groundTruth, _) = LoadGroundTruthAndSource();
            var findingsJson = JsonSerializer.Serialize(new { findings = new[] { SyntheticFinding(groundTruth.Vulnerabilities[0]) } }, JsonOptions);

            // 1. Manual per-run abort on Run 2 must NEVER invoke recovery handler.
            using var run2Abort = new CancellationTokenSource();
            var handler = new StageScriptedSseHandler(new Dictionary<int, Func<HttpResponseMessage>>
            {
                [1] = () => MakeSseResponse(findingsJson),
                [2] = () =>
                {
                    run2Abort.Cancel();
                    return MakeSlowSseResponse(run2Abort.Token);
                }
            });

            var recovery = new RecordingRecoveryHandler(succeed: true);
            var options = FakeServerOptions(paths, tempRoot).With(withTruthAudit: false, maxServerCrashRetries: 3, serverCrashRecoveryHandler: recovery);
            var runner = new BenchmarkRunner(clientFactory: opts => new LlamaCppClient(opts.Timeout, handler));
            var result = runner.RunAsync(options, run2ManualAbortToken: run2Abort.Token).GetAwaiter().GetResult();

            Assert(recovery.Calls.Count == 0, $"manual Run 2 abort must NEVER trigger server crash retries, got {recovery.Calls.Count}");
            Assert(result.Run2 is not null && result.Run2.ManuallyStopped, "Run 2 must be recorded as manually stopped");
            Assert(result.ServerCrashRecovery is { Crashed: false, RetriesUsed: 0 }, "manual abort must not be logged as a server crash");

            // 2. Global cancellation must also NEVER trigger recovery handler.
            using var globalCts = new CancellationTokenSource();
            var cancelHandler = new StageScriptedSseHandler(new Dictionary<int, Func<HttpResponseMessage>>
            {
                [1] = () =>
                {
                    globalCts.Cancel();
                    throw new OperationCanceledException(globalCts.Token);
                }
            });
            var cancelRecovery = new RecordingRecoveryHandler(succeed: true);
            var cancelOptions = FakeServerOptions(paths, Path.Combine(tempRoot, "global-cancel"))
                .With(withTruthAudit: false, maxServerCrashRetries: 3, serverCrashRecoveryHandler: cancelRecovery);
            var cancelRunner = new BenchmarkRunner(clientFactory: opts => new LlamaCppClient(opts.Timeout, cancelHandler));
            var threwCanceled = false;
            try
            {
                cancelRunner.RunAsync(cancelOptions, cancellationToken: globalCts.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                threwCanceled = true;
            }

            Assert(threwCanceled, "global cancellation must propagate OperationCanceledException");
            Assert(cancelRecovery.Calls.Count == 0, "global cancellation must NEVER trigger server crash retries");
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    private static void V084CampaignModeRecoversAndTracksCrashRetries()
    {
        var paths = BenchmarkPathResolver.Resolve();
        var tempRoot = Path.Combine(Path.GetTempPath(), "supercalc-v084-campaign-" + Guid.NewGuid().ToString("N"));
        try
        {
            var (groundTruth, _) = LoadGroundTruthAndSource();
            var findingsJson = JsonSerializer.Serialize(new { findings = new[] { SyntheticFinding(groundTruth.Vulnerabilities[0]) } }, JsonOptions);

            var chatHandler = new StageScriptedSseHandler(new Dictionary<int, Func<HttpResponseMessage>>
            {
                [1] = () => MakeSseResponse(findingsJson),                      // Repeat 1 Run 1
                [2] = () => MakeCrashingMidStreamSseResponse("partial-run2"),   // Repeat 1 Run 2 crash!
                [3] = () => MakeSseResponse(findingsJson),                      // Repeat 1 Run 2 recovered!
                [4] = () => MakeSseResponse(findingsJson),                      // Repeat 2 Run 1
                [5] = () => MakeSseResponse(findingsJson)                       // Repeat 2 Run 2
            });

            var recovery = new RecordingRecoveryHandler(
                succeed: true,
                windowsCrashSummary: "llama-server.exe in amdhip64_7.dll (0xc0000005 @ 0x000000000011897f)");

            var baseOptions = FakeServerOptions(paths, tempRoot)
                .With(withTruthAudit: false, maxServerCrashRetries: 3, serverCrashRecoveryHandler: recovery);

            var plan = new CampaignPlan
            {
                CampaignId = "test-v084-crash-campaign",
                BaseOptions = baseOptions,
                AutoTuner = null,
                StopServerAtEnd = false,
                Items = [new CampaignItem { ModelId = "qwen4-test", ModelName = "Qwen4-35B-A3B", Repeats = 2 }]
            };

            var campaignRunner = new CampaignRunner(new BenchmarkRunner(clientFactory: opts => new LlamaCppClient(opts.Timeout, chatHandler)));
            var summary = campaignRunner.RunAsync(plan).GetAwaiter().GetResult();

            Assert(summary.Items.Count == 1, "expected 1 campaign item");
            var item = summary.Items[0];
            Assert(item.State == "Completed" && item.RepeatsCompleted == 2, $"expected 2/2 repeats completed, got {item.State} {item.RepeatsCompleted}/2");
            Assert(item.ServerCrashCount == 1 && item.ServerCrashRetriesUsed == 1,
                $"expected 1 crash & 1 retry in campaign summary, got crashes={item.ServerCrashCount} retries={item.ServerCrashRetriesUsed}");
            Assert(item.LastServerCrashReason is not null && item.LastServerCrashReason.Contains("amdhip64_7.dll", StringComparison.Ordinal),
                $"expected amdhip64_7.dll in campaign last crash reason, got: {item.LastServerCrashReason}");
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    private static void V084DiagnosticsHelpersParseWindowsCrashAndCommandLines()
    {
        // Real Windows Event ID 1000 XML structure (locale-independent EventData indices).
        const string sampleXml = """
            <Event xmlns="http://schemas.microsoft.com/win/2004/08/events/event">
              <System><EventID>1000</EventID></System>
              <EventData>
                <Data>llama-server.exe</Data>
                <Data>0.0.0.0</Data>
                <Data>6b16a66d</Data>
                <Data>amdhip64_7.dll</Data>
                <Data>10.0.3679.0</Data>
                <Data>6a594213</Data>
                <Data>c0000005</Data>
                <Data>000000000011897f</Data>
                <Data>0x1cf30</Data>
                <Data>0x1dd868a824271eb</Data>
                <Data>L:\LAB\ai-local\b13044_hip_llama.cpp\build\bin\llama-server.exe</Data>
                <Data>L:\LAB\ai-local\b13044_hip_llama.cpp\build\bin\amdhip64_7.dll</Data>
              </EventData>
            </Event>
            """;

        var parsed = ServerCrashDiagnostics.ParseWindowsAppCrashXml(sampleXml, "llama-server.exe", expectedPid: 0x1cf30);
        Assert(parsed is not null, "Windows crash XML must parse");
        Assert(parsed!.ApplicationName == "llama-server.exe", "app name");
        Assert(parsed.FaultingModule == "amdhip64_7.dll", "faulting module");
        Assert(parsed.ExceptionCode == "0xc0000005", "exception code");
        Assert(parsed.FaultOffset == "0x000000000011897f", "fault offset");
        Assert(parsed.ProcessId == 0x1cf30, "hex PID");
        Assert(parsed.ExitCode == unchecked((int)0xc0000005), "exit code");
        Assert(parsed.Summary == "llama-server.exe in amdhip64_7.dll (0xc0000005 @ 0x000000000011897f)", $"unexpected summary: {parsed.Summary}");

        // Argument tail extraction preserves quoting verbatim.
        var quotedArgs = ServerCrashDiagnostics.ExtractArgumentsAfterExecutable(
            "\"C:\\Program Files\\llama\\llama-server.exe\" -m \"I:\\My Models\\qwen4.gguf\" --port 1234");
        Assert(quotedArgs == "-m \"I:\\My Models\\qwen4.gguf\" --port 1234", $"quoted args mismatch: {quotedArgs}");

        var unquotedArgs = ServerCrashDiagnostics.ExtractArgumentsAfterExecutable(
            "L:\\LAB\\ai-local\\b13075_hip_llama.cpp\\build\\bin\\llama-server.exe -m I:\\models\\qwen4.gguf -c 65536",
            "L:\\LAB\\ai-local\\b13075_hip_llama.cpp\\build\\bin\\llama-server.exe");
        Assert(unquotedArgs == "-m I:\\models\\qwen4.gguf -c 65536", $"unquoted args mismatch: {unquotedArgs}");

        // Retryable status filter: 502/503/504 and generic 500 retry; 400 and context-size-exceeded 500 do NOT.
        Assert(ServerCrashDiagnostics.IsRetryableServerStatus(HttpStatusCode.BadGateway, ""), "502 retryable");
        Assert(ServerCrashDiagnostics.IsRetryableServerStatus(HttpStatusCode.ServiceUnavailable, "loading"), "503 retryable");
        Assert(ServerCrashDiagnostics.IsRetryableServerStatus(HttpStatusCode.InternalServerError, ""), "empty 500 retryable");
        Assert(!ServerCrashDiagnostics.IsRetryableServerStatus(HttpStatusCode.InternalServerError, "{\"error\":\"context size exceeded\"}"), "context overflow 500 must NOT retry");
        Assert(!ServerCrashDiagnostics.IsRetryableServerStatus(HttpStatusCode.BadRequest, "bad request"), "400 must NOT retry");
    }

    private static string ClassifyStagePrompt(string requestJson)
    {
        if (requestJson.Contains("Run 3 truth audit", StringComparison.OrdinalIgnoreCase)) return "Run 3";
        if (requestJson.Contains("Run 2 self-validation", StringComparison.OrdinalIgnoreCase)) return "Run 2";
        return "Run 1";
    }

    private static HttpResponseMessage MakeSseResponse(string assistantContent)
    {
        var chunk = JsonSerializer.Serialize(new
        {
            choices = new[] { new { index = 0, delta = new { content = assistantContent }, finish_reason = "stop" } },
            usage = new { prompt_tokens = 20, completion_tokens = 15, total_tokens = 35 }
        });
        var sse = $"data: {chunk}\n\ndata: [DONE]\n\n";
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
        };
    }

    private static HttpResponseMessage MakeCrashingMidStreamSseResponse(string partialContent)
    {
        var chunk = JsonSerializer.Serialize(new
        {
            choices = new[] { new { index = 0, delta = new { content = partialContent } } }
        });
        var prefix = Encoding.UTF8.GetBytes($"data: {chunk}\n\n");
        var stream = new CrashingStream(prefix, new IOException("The response ended prematurely (simulated llama-server crash)."));
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(stream)
        };
        response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
        return response;
    }

    private static HttpResponseMessage MakeSlowSseResponse(CancellationToken token)
    {
        var chunk = JsonSerializer.Serialize(new
        {
            choices = new[] { new { index = 0, delta = new { content = "{\"findings\":[]}" } } }
        });
        var prefix = Encoding.UTF8.GetBytes($"data: {chunk}\n\n");
        var stream = new BlockingUntilCanceledStream(prefix, token);
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(stream)
        };
        response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
        return response;
    }

    private sealed class StageScriptedSseHandler(
        Dictionary<int, Func<HttpResponseMessage>> responsesByCall,
        Action<string>? onPrompt = null) : HttpMessageHandler
    {
        private int _calls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (!path.EndsWith("/v1/chat/completions", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            onPrompt?.Invoke(body);
            var callNumber = Interlocked.Increment(ref _calls);
            if (responsesByCall.TryGetValue(callNumber, out var factory))
            {
                return factory();
            }

            return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent($"unexpected call {callNumber}") };
        }
    }

    private sealed class RecordingRecoveryHandler(
        bool succeed,
        string? windowsCrashSummary = null,
        int? exitCode = null) : IServerCrashRecoveryHandler
    {
        public List<ServerCrashContext> Calls { get; } = [];

        public Task<ServerRecoveryResult> RecoverAsync(ServerCrashContext context, Action<string>? progress, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls.Add(context);
            return Task.FromResult(new ServerRecoveryResult
            {
                Succeeded = succeed,
                Action = "custom",
                Detail = succeed ? $"Simulated restart #{Calls.Count}" : "Simulated restart failure",
                ObservedExitCode = exitCode,
                WindowsCrashSummary = windowsCrashSummary
            });
        }
    }

    private sealed class CrashingStream(byte[] initialBytes, Exception crashException) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_offset < initialBytes.Length)
            {
                var take = Math.Min(count, initialBytes.Length - _offset);
                Buffer.BlockCopy(initialBytes, _offset, buffer, offset, take);
                _offset += take;
                return take;
            }

            throw crashException;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < initialBytes.Length)
            {
                var take = Math.Min(buffer.Length, initialBytes.Length - _offset);
                initialBytes.AsSpan(_offset, take).CopyTo(buffer.Span);
                _offset += take;
                return ValueTask.FromResult(take);
            }

            return ValueTask.FromException<int>(crashException);
        }
    }

    private sealed class BlockingUntilCanceledStream(byte[] initialBytes, CancellationToken abortToken) : Stream
    {
        private int _offset;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset < initialBytes.Length)
            {
                var take = Math.Min(buffer.Length, initialBytes.Length - _offset);
                initialBytes.AsSpan(_offset, take).CopyTo(buffer.Span);
                _offset += take;
                return take;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, abortToken);
            await Task.Delay(Timeout.InfiniteTimeSpan, linked.Token).ConfigureAwait(false);
            return 0;
        }
    }
}
