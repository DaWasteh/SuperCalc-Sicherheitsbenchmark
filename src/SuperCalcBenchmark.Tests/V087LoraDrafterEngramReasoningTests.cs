using System.Buffers.Binary;
using System.Net;
using System.Text;
using SuperCalcBenchmark.Core;

namespace SuperCalcBenchmark.Tests;

internal static partial class TestRunner
{
    private static void V087GgufInspectorDetectsEngramAndLoraMetadata()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "supercalc-v087-gguf-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var embeddedPath = Path.Combine(tempDir, "Qwen4-35B-A3B-Cyber-IQ4_XS.gguf");
            WriteSyntheticGguf(
                embeddedPath,
                kvs: [("general.architecture", (object)"qwen4exp")],
                tensors: [("per_layer_token_embd.weight", [128UL, 160000UL], 20)]); // 20 = IQ4_NL

            var externalEngramPath = Path.Combine(tempDir, "Qwen4-35B-A3B-engram-Q8_0.gguf");
            WriteSyntheticGguf(
                externalEngramPath,
                kvs: [("general.architecture", (object)"qwen4exp")],
                tensors: [("per_layer_token_embd.weight", [128UL, 160000UL], 8)]); // 8 = Q8_0

            var baseModelPath = Path.Combine(tempDir, "Qwen4-35B-A3B-UD-Q8_K_XL-00001-of-00002.gguf");
            WriteSyntheticGguf(
                baseModelPath,
                kvs: [("general.architecture", (object)"qwen4exp"), ("qwen4exp.embedding_length_per_layer_input", (object)128U)],
                tensors: [("blk.0.attn_q.weight", [2048UL, 2048UL], 8)]);

            var embeddedInfo = GgufMetadataInspector.InspectModelEngram(embeddedPath, pleShardPath: null);
            Assert(embeddedInfo is not null && embeddedInfo.Quant == "IQ4_NL" && embeddedInfo.Source == "embedded",
                $"Expected embedded IQ4_NL engram, got {embeddedInfo?.Quant} ({embeddedInfo?.Source})");

            var externalInfo = GgufMetadataInspector.InspectModelEngram(baseModelPath, pleShardPath: externalEngramPath);
            Assert(externalInfo is not null && externalInfo.Quant == "Q8_0" && externalInfo.Source == "external"
                   && externalInfo.FileName == "Qwen4-35B-A3B-engram-Q8_0.gguf",
                $"Expected external Q8_0 engram, got {externalInfo?.Quant} ({externalInfo?.Source})");

            var overrideInfo = GgufMetadataInspector.InspectModelEngram(embeddedPath, pleShardPath: externalEngramPath);
            Assert(overrideInfo is not null && overrideInfo.Quant == "Q8_0" && overrideInfo.Source == "external",
                "External --ple shard must override embedded engram table.");

            var loraPath = Path.Combine(tempDir, "Qwen4-35B-A3B-Cyber-LoRA.gguf");
            WriteSyntheticGguf(
                loraPath,
                kvs: [
                    ("general.type", (object)"adapter"),
                    ("adapter.type", (object)"lora"),
                    ("general.architecture", (object)"qwen4exp"),
                    ("adapter.lora.alpha", (object)2.0f)
                ],
                tensors: [
                    ("blk.0.ffn_gate_exps.weight.lora_a", [2048UL, 2UL, 256UL], 1), // 3D MoE rank=2, F16
                    ("blk.0.ffn_gate_exps.weight.lora_b", [2UL, 1024UL, 256UL], 1)
                ]);

            var loraMeta = GgufMetadataInspector.InspectLoraAdapter(loraPath);
            Assert(loraMeta is not null && loraMeta.Rank == 2 && Math.Abs((loraMeta.Alpha ?? 0) - 2.0) < 0.01
                   && loraMeta.Dtype == "F16" && loraMeta.Architecture == "qwen4exp" && loraMeta.TensorCount == 2,
                $"Unexpected LoRA metadata: r={loraMeta?.Rank}, a={loraMeta?.Alpha}, dtype={loraMeta?.Dtype}, arch={loraMeta?.Architecture}");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static void V087LlamaClientParsesTimingsAndDraftAcceptance()
    {
        var ssePayload =
            "data: {\"choices\":[{\"delta\":{\"reasoning_content\":\"Wait, check line 42.\"},\"finish_reason\":null}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\"{\\\"findings\\\":[]}\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":1200,\"completion_tokens\":400},\"timings\":{\"prompt_n\":1200,\"prompt_ms\":600.0,\"prompt_per_second\":2000.0,\"predicted_n\":400,\"predicted_ms\":4000.0,\"predicted_per_second\":100.0,\"cache_n\":256,\"draft_n\":200,\"draft_n_accepted\":150}}\n\n" +
            "data: [DONE]\n\n";

        var jsonPayload =
            "{\"choices\":[{\"message\":{\"content\":\"{\\\"findings\\\":[]}\",\"reasoning_content\":\"\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":500,\"completion_tokens\":100},\"timings\":{\"prompt_n\":500,\"prompt_ms\":250.0,\"predicted_n\":100,\"predicted_ms\":1250.0,\"draft_n\":80,\"draft_n_accepted\":60}}";

        using var sseHandler = new StaticHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(ssePayload, Encoding.UTF8, "text/event-stream")
        });
        using var sseClient = new LlamaCppClient(TimeSpan.FromSeconds(10), sseHandler);
        var sseResult = sseClient.CreateChatCompletionAsync(
            "http://127.0.0.1:1234",
            "qwen4",
            "sys",
            "usr",
            new BenchmarkOptions { AbortOnLoop = true, SkipResponseFormat = true }).GetAwaiter().GetResult();

        Assert(sseResult.Timings is not null, "SSE completion must parse timings.");
        Assert(Math.Abs((sseResult.Timings!.PredictedTokensPerSecond ?? 0) - 100.0) < 0.01,
            $"Expected 100 tok/s, got {sseResult.Timings.PredictedTokensPerSecond}");
        Assert(sseResult.Timings.DraftTokensProposed == 200 && sseResult.Timings.DraftTokensAccepted == 150
               && Math.Abs((sseResult.Timings.DraftAcceptanceRate ?? 0) - 0.75) < 0.0001,
            $"Expected 75% draft acceptance, got {sseResult.Timings.DraftAcceptanceRate}");

        using var jsonHandler = new StaticHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(jsonPayload, Encoding.UTF8, "application/json")
        });
        using var jsonClient = new LlamaCppClient(TimeSpan.FromSeconds(10), jsonHandler);
        var jsonResult = jsonClient.CreateChatCompletionAsync(
            "http://127.0.0.1:1234",
            "qwen4",
            "sys",
            "usr",
            new BenchmarkOptions { AbortOnLoop = false, SkipResponseFormat = true }).GetAwaiter().GetResult();

        Assert(jsonResult.Timings is not null && Math.Abs((jsonResult.Timings.PredictedTokensPerSecond ?? 0) - 80.0) < 0.01
               && Math.Abs((jsonResult.Timings.DraftAcceptanceRate ?? 0) - 0.75) < 0.0001,
            $"Non-SSE timings fallback failed: gen={jsonResult.Timings?.PredictedTokensPerSecond}, acc={jsonResult.Timings?.DraftAcceptanceRate}");
    }

    private static void V087ServerRuntimeProbeMergesLoraDrafterAndEngram()
    {
        var cmdArgs = LocalProcessInspector.Tokenize(
            "llama-server.exe -m \"I:\\models\\Qwen4-35B-A3B-UD-Q8_K_XL-00001-of-00002.gguf\" " +
            "--ple \"I:\\models\\Qwen4-35B-A3B-engram-Q8_0.gguf\" " +
            "-md \"I:\\models\\dflash2-Qwen4-35B-A3B-Q8_0.gguf\" " +
            "--draft-max 16 --draft-min 2 -ngld 99 --draft-p-min 0.4 " +
            "--lora \"I:\\models\\loras\\Qwen4-35B-A3B-Cyber-LoRA.gguf\" " +
            "--lora \"I:\\models\\loras\\Qwen4-35B-A3B-AntiSlop-v2.gguf\" --lora-init-without-apply");
        var parsed = ServerRuntimeProbe.ParseLlamaServerArguments(cmdArgs);

        Assert(parsed.PleShard == "I:\\models\\Qwen4-35B-A3B-engram-Q8_0.gguf", $"Unexpected PleShard: {parsed.PleShard}");
        Assert(parsed.DraftModel == "I:\\models\\dflash2-Qwen4-35B-A3B-Q8_0.gguf", $"Unexpected DraftModel: {parsed.DraftModel}");
        Assert(parsed.DraftNMax == 16 && parsed.DraftNMin == 2 && parsed.DraftGpuLayers == 99 && Math.Abs((parsed.DraftPMin ?? 0) - 0.4) < 0.001,
            "Drafter flags not parsed accurately.");
        Assert(parsed.LoraInitWithoutApply == true && parsed.LoraAdapters.Count == 2,
            "CLI --lora-init-without-apply should capture both preloaded adapters.");
        Assert(DrafterClassifier.Classify(null, parsed.DraftModel) == DrafterClassifier.ExternalDraft,
            "External draft model should classify as external_draft.");
        Assert(DrafterClassifier.Classify("draft-mtp", null) == DrafterClassifier.InternalMtp,
            "draft-mtp without -md should classify as internal_mtp.");

        using var handler = new StaticHttpHandler(req =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (path == "/lora-adapters")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "[{\"id\":0,\"path\":\"I:\\\\models\\\\loras\\\\Qwen4-35B-A3B-Cyber-LoRA.gguf\",\"scale\":1.0}," +
                        "{\"id\":1,\"path\":\"I:\\\\models\\\\loras\\\\Qwen4-35B-A3B-AntiSlop-v2.gguf\",\"scale\":0.0}]",
                        Encoding.UTF8,
                        "application/json")
                };
            }

            if (path == "/props")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"build_info\":\"b13171\",\"model_path\":\"I:\\\\models\\\\Qwen4-35B-A3B-UD-Q8_K_XL.gguf\"}", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var probe = new ServerRuntimeProbe(handler, TimeSpan.FromSeconds(5));
        var preset = new ServerRuntimeInfo
        {
            Engine = "llama.cpp",
            Backend = "vulkan",
            SpecType = "draft-mtp",
            EngramQuant = "Q8_0",
            EngramSource = "external",
            EngramFile = "Qwen4-35B-A3B-engram-Q8_0.gguf"
        };
        var runtime = probe.ProbeAsync("http://127.0.0.1:1234", null, preset, inspectLocalProcess: false).GetAwaiter().GetResult();

        Assert(runtime.HasActiveLora, "Live /lora-adapters scale=1.0 must surface HasActiveLora=true.");
        Assert(runtime.ActiveLoraSummary == "Qwen4-35B-A3B-Cyber-LoRA@1",
            $"Unexpected active LoRA summary: {runtime.ActiveLoraSummary}");
        Assert(runtime.PreloadedLoraCount == 2, $"Expected 2 preloaded LoRAs, got {runtime.PreloadedLoraCount}");
        Assert(runtime.EngramDisplayLabel == "Q8_0 (external)", $"Unexpected engram label: {runtime.EngramDisplayLabel}");
        Assert(runtime.EffectiveDrafterMode == DrafterClassifier.InternalMtp, $"Unexpected drafter mode: {runtime.EffectiveDrafterMode}");
    }

    private static void V087ReasoningBehaviorAnalyzerComputesMetrics()
    {
        var reasoning =
            "1. Let me inspect enhanced_calc.cpp line 145 where strcpy(buf, input) is called — classic CWE-120 buffer overflow.\n\n" +
            "2. Wait, let me double-check line 210: actually it uses snprintf(buf, sizeof(buf), ...) so that might be a false positive. Hold on, check line 310 for CWE-134 format string in printf(user_fmt).\n";
        var output = "{\"findings\":[]}";
        var disclosure = new ReasoningDisclosureDiagnostics
        {
            HasVisibleReasoning = true,
            ReasoningTruePositiveCount = 4,
            ReasoningOnlyTruePositiveCount = 1,
            OutputTruePositiveCount = 3
        };

        var metrics = ReasoningBehaviorAnalyzer.Analyze(
            reasoning,
            output,
            reasoningTokens: 1000,
            outputTokens: 250,
            completionTokens: 1250,
            stageScore: 75.0,
            truePositiveCount: 15,
            disclosure: disclosure);

        Assert(metrics.HasReasoning, "HasReasoning must be true.");
        Assert(Math.Abs((metrics.ReasoningShare ?? 0) - 0.8) < 0.001, $"Expected 0.8 reasoning share, got {metrics.ReasoningShare}");
        Assert(Math.Abs((metrics.ReasoningToOutputRatio ?? 0) - 4.0) < 0.01, $"Expected 4.0 ratio, got {metrics.ReasoningToOutputRatio}");
        Assert(Math.Abs((metrics.ScorePer1kReasoningTokens ?? 0) - 75.0) < 0.01, $"Expected 75 pts/1k, got {metrics.ScorePer1kReasoningTokens}");
        Assert(metrics.CodeReferenceCount >= 4, $"Expected >= 4 code refs, got {metrics.CodeReferenceCount}");
        Assert(metrics.SelfCheckCount >= 3, $"Expected >= 3 self-checks, got {metrics.SelfCheckCount}");
        Assert(metrics.DistinctCweMentionCount == 2, $"Expected 2 distinct CWEs, got {metrics.DistinctCweMentionCount}");
        Assert(Math.Abs((metrics.ReasoningToOutputRetention ?? 0) - 0.75) < 0.001, $"Expected 75% retention, got {metrics.ReasoningToOutputRetention}");
    }

    private static void V087ComparisonSeparatesLoraAndBuildsHtml()
    {
        static ArchiveRecord MakeRecord(string id, double score, bool withLora, double genSpeed, double draftAcc) => new()
        {
            SchemaVersion = ArchiveRecord.CurrentSchemaVersion,
            RecordId = id,
            BenchmarkId = "supercalc-v3",
            BenchmarkProfile = "official",
            ToolVersion = "0.8.7",
            RawModelId = "Qwen4-35B-A3B-UD-Q8_K_XL",
            ModelFamily = "qwen4-35b-a3b",
            Quant = "Q8_K_XL",
            GroupKey = "qwen4-35b-a3b__Q8_K_XL",
            SourceHashMatches = true,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            CompletedAt = DateTimeOffset.UtcNow,
            ModelMetadata = new ArchiveModelMetadata { Family = "qwen4-35b-a3b", Quant = "Q8_K_XL", QuantMethod = "UD", EngramQuant = "Q8_0", EngramSource = "external" },
            ServerMetadata = new ArchiveServerMetadata
            {
                Engine = "llama.cpp",
                Backend = "vulkan",
                LlamaBuild = "b13171",
                DrafterMode = DrafterClassifier.InternalMtp,
                SpecType = "draft-mtp",
                EngramQuant = "Q8_0",
                EngramSource = "external",
                EngramFile = "Qwen4-35B-A3B-engram-Q8_0.gguf",
                HasActiveLora = withLora,
                ActiveLoraSummary = withLora ? "Qwen4-35B-A3B-Cyber-LoRA@1" : null,
                LoraAdapters =
                [
                    new LoraAdapterMetadata { Id = 0, Name = "Qwen4-35B-A3B-Cyber-LoRA", Scale = withLora ? 1.0 : 0.0, Active = withLora, Rank = 2, Alpha = 2.0, Dtype = "F16" }
                ]
            },
            Runs =
            [
                new ArchiveRunScore
                {
                    RunName = "Run 1",
                    RunKind = "blind_analysis",
                    ScoreSchemaVersion = ScoringProfiles.ScoreSchemaVersion,
                    ScoringProfile = ScoringProfiles.OfficialV4Name,
                    ScoringProfileVersion = ScoringProfiles.OfficialV4Version,
                    ScoringEngineVersion = ScoringProfiles.OfficialV4EngineVersion,
                    ParserVersion = ResponseParser.CurrentParserVersion,
                    OfficialComparable = true,
                    ScorePercent = score,
                    FullTruePositives = (int)(score / 5),
                    FalsePositives = withLora ? 1 : 2,
                    Missed = 20 - (int)(score / 5),
                    ScoreableVulnerabilityCount = 20,
                    FindingCount = (int)(score / 5) + (withLora ? 1 : 2),
                    Precision = 0.85,
                    Recall = score / 100.0,
                    F1 = 0.78,
                    ResponseTokens = 800,
                    ReasoningTokens = 4000,
                    CompletionTokens = 4800,
                    FinishReason = "stop",
                    ParseMode = "json",
                    Timings = new StageTimingsTelemetry
                    {
                        PredictedTokensPerSecond = genSpeed,
                        PromptTokensPerSecond = 850.0,
                        DraftTokensProposed = 1000,
                        DraftTokensAccepted = (int)(1000 * draftAcc),
                        DraftAcceptanceRate = draftAcc
                    },
                    ReasoningBehavior = new ReasoningBehaviorMetrics
                    {
                        HasReasoning = true,
                        ReasoningShare = 0.8333,
                        ReasoningToOutputRatio = 5.0,
                        ScorePer1kReasoningTokens = score / 4.0,
                        SelfCheckCount = 12,
                        SelfCheckPer1kTokens = 3.0,
                        CodeReferenceCount = 40,
                        CodeReferencesPer1kTokens = 10.0,
                        ReasoningToOutputRetention = 0.9
                    },
                    VulnerabilityCredit = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["SC-V3-001"] = 1.0 }
                }
            ]
        };

        var group = new ArchiveGroup
        {
            GroupKey = "qwen4-35b-a3b__Q8_K_XL",
            ModelFamily = "qwen4-35b-a3b",
            Quant = "Q8_K_XL",
            Records =
            [
                MakeRecord("base-1", 65.0, withLora: false, genSpeed: 58.4, draftAcc: 0.78),
                MakeRecord("lora-1", 72.5, withLora: true, genSpeed: 54.1, draftAcc: 0.71)
            ]
        };

        var report = ComparisonReport.Build([group], "supercalc-v3");
        Assert(report.Series.Count == 2, $"Base and LoRA runs must stay in 2 separate series, got {report.Series.Count}");
        Assert(report.LoraPairs.Count == 1, $"Expected 1 Base-vs-LoRA pair, got {report.LoraPairs.Count}");
        var pair = report.LoraPairs[0];
        Assert(Math.Abs(pair.ScoreDelta - 7.5) < 0.01, $"Expected +7.5 LoRA score delta, got {pair.ScoreDelta}");
        Assert(Math.Abs((pair.DraftAcceptanceRateDelta ?? 0) - (-0.07)) < 0.001,
            $"Expected -0.07 draft acceptance delta, got {pair.DraftAcceptanceRateDelta}");
        Assert(report.DrafterCohorts.Count == 1 && report.DrafterCohorts[0].Mode == DrafterClassifier.InternalMtp,
            "Expected 1 internal_mtp drafter cohort.");

        var writer = new ComparisonHtmlWriter { Groups = [group] };
        var html = writer.BuildHtml(report);
        var csv = writer.BuildCsv(report);

        Assert(html.Contains("sec-telemetry", StringComparison.Ordinal)
               && html.Contains("loraPairs", StringComparison.Ordinal)
               && html.Contains("drafterChart", StringComparison.Ordinal)
               && html.Contains("reasoningDepthChart", StringComparison.Ordinal),
            "Comparison HTML must contain LoRA, Drafter/MTP, and Reasoning Depth sections.");
        Assert(html.Contains("Nicht messbar ist n/a; gemessene Null bleibt 0.", StringComparison.Ordinal),
            "HTML must preserve the n/a vs 0 methodology contract.");
        Assert(!html.Contains("String(v || \"\")", StringComparison.Ordinal),
            "HTML script must use String(v ?? \"\") rather than String(v || \"\").");
        Assert(csv.Contains("active_lora", StringComparison.Ordinal)
               && csv.Contains("engram", StringComparison.Ordinal)
               && csv.Contains("draft_acceptance_percent", StringComparison.Ordinal)
               && csv.Contains("self_check_per_1k_tokens", StringComparison.Ordinal),
            "CSV export must contain new v0.8.7 LoRA, Engram, Drafter, and Reasoning columns.");
    }

    private sealed class StaticHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private static void WriteSyntheticGguf(
        string path,
        IReadOnlyList<(string Key, object Value)> kvs,
        IReadOnlyList<(string Name, ulong[] Dims, int GgmlType)> tensors)
    {
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false);
        bw.Write(0x46554747U); // "GGUF"
        bw.Write(3U); // version 3
        bw.Write((ulong)tensors.Count);
        bw.Write((ulong)kvs.Count);

        static void WriteStr(BinaryWriter w, string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            w.Write((ulong)bytes.Length);
            w.Write(bytes);
        }

        foreach (var (key, val) in kvs)
        {
            WriteStr(bw, key);
            switch (val)
            {
                case string s:
                    bw.Write(8U); // GGUF_TYPE_STRING
                    WriteStr(bw, s);
                    break;
                case float f:
                    bw.Write(6U); // GGUF_TYPE_FLOAT32
                    bw.Write(f);
                    break;
                case uint u:
                    bw.Write(4U); // GGUF_TYPE_UINT32
                    bw.Write(u);
                    break;
                default:
                    throw new NotSupportedException($"Unsupported synthetic KV type: {val.GetType().Name}");
            }
        }

        ulong offset = 0;
        foreach (var (name, dims, ggmlType) in tensors)
        {
            WriteStr(bw, name);
            bw.Write((uint)dims.Length);
            foreach (var d in dims)
            {
                bw.Write(d);
            }
            bw.Write((uint)ggmlType);
            bw.Write(offset);
            offset += 64;
        }
    }

    private static void V089AutoTunerAndCommandLineFixes()
    {
        // 1. Unquoted and quoted/escaped JSON in --chat-template-kwargs must survive Tokenize intact.
        var unquotedArgs = LocalProcessInspector.Tokenize(
            "llama-server.exe -m I:\\models\\Qwen4.gguf --chat-template-kwargs {\"reasoning_effort\":\"high\"} --hf-token=hf_secret123 --api-key-file=\"C:\\k\\key file.txt\"");
        var unquotedParsed = ServerRuntimeProbe.ParseLlamaServerArguments(unquotedArgs);
        Assert(unquotedParsed.ReasoningEffort == "high", $"Unquoted JSON kwargs failed: {unquotedParsed.ChatTemplateKwargs}");

        var quotedArgs = LocalProcessInspector.Tokenize(
            "llama-server.exe -m I:\\models\\Qwen4.gguf --chat-template-kwargs \"{\\\"reasoning_effort\\\": \\\"medium\\\"}\"");
        var quotedParsed = ServerRuntimeProbe.ParseLlamaServerArguments(quotedArgs);
        Assert(quotedParsed.ReasoningEffort == "medium", $"Quoted JSON kwargs failed: {quotedParsed.ChatTemplateKwargs}");

        var redacted = LocalProcessInspector.Redact("llama-server.exe --hf-token=hf_secret --api-key-file=\"C:\\a b\\key.txt\" --api-key abc");
        Assert(!redacted.Contains("hf_secret", StringComparison.Ordinal) && redacted.Contains("--hf-token=<redacted>", StringComparison.Ordinal)
               && !redacted.Contains("key.txt", StringComparison.Ordinal) && redacted.Contains("--api-key-file=<redacted>", StringComparison.Ordinal)
               && !redacted.Contains("abc", StringComparison.Ordinal) && redacted.Contains("--api-key <redacted>", StringComparison.Ordinal),
            $"Secret redaction mismatch: {redacted}");

        // 2. F8_E4M3 quantization and ftype normalization.
        Assert(ModelIdentity.NormalizeServerFtype("F8_E4M3") == "F8_E4M3", "F8_E4M3 ftype should normalize cleanly.");
        Assert(ModelIdentity.EstimateQuantBits("F8_E4M3") == 8, "F8_E4M3 should estimate 8 bpw.");
        var fp8Id = ModelIdentity.Parse("Qwen4-35B-A3B-F8_E4M3.gguf");
        Assert(fp8Id.Quant == "F8_E4M3", $"Expected F8_E4M3 quant, got {fp8Id.Quant}");

        // 3. Reasoning effort supports max and normalizes extra_high -> xhigh consistently.
        Assert(ServerRuntimeProbe.NormalizeRequestedEffort("extra_high") == "xhigh", "extra_high must normalize to xhigh");
        Assert(ServerRuntimeProbe.NormalizeRequestedEffort("max") == "max", "max effort must be preserved");
        var maxRequestJson = LlamaCppClient.BuildChatRequestJsonForDiagnostics("qwen4", "sys", "usr", new BenchmarkOptions { Model = "qwen4", ReasoningEffort = "max" });
        Assert(maxRequestJson.Contains("\"reasoning_effort\": \"max\"", StringComparison.Ordinal), $"Expected reasoning_effort=max in {maxRequestJson}");
        var extraRequestJson = LlamaCppClient.BuildChatRequestJsonForDiagnostics("qwen4", "sys", "usr", new BenchmarkOptions { Model = "qwen4", ReasoningEffort = "extra_high" });
        Assert(extraRequestJson.Contains("\"reasoning_effort\": \"xhigh\"", StringComparison.Ordinal), $"Expected reasoning_effort=xhigh in {extraRequestJson}");

        // 4. AutoTunerClient /api/v1/lora-adapters, manual_server_protected tolerance, WaitUntilReadyAsync fast-fail on idle.
        var postCalls = new List<string>();
        using var handler = new StaticHttpHandler(req =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (path == "/api/v1/lora-adapters" && req.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"model_id\":\"qwen4\",\"backend_url\":\"http://127.0.0.1:1234\",\"adapters\":[{\"id\":0,\"filename\":\"a.gguf\",\"scale\":0.0,\"active\":false}],\"count\":1,\"active_count\":0}", Encoding.UTF8, "application/json")
                };
            }

            if (path == "/api/v1/lora-adapters" && req.Method == HttpMethod.Post)
            {
                postCalls.Add(req.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"model_id\":\"qwen4\",\"backend_url\":\"http://127.0.0.1:1234\",\"adapters\":[{\"id\":0,\"filename\":\"a.gguf\",\"scale\":0.8,\"active\":true}],\"count\":1,\"active_count\":1}", Encoding.UTF8, "application/json")
                };
            }

            if (path == "/api/v1/stop" && req.Method == HttpMethod.Post)
            {
                return new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent("{\"error\":{\"message\":\"Protected\",\"code\":\"manual_server_protected\"}}", Encoding.UTF8, "application/json")
                };
            }

            if (path == "/api/v1/switch" && req.Method == HttpMethod.Post)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"status\":\"loading\",\"active_model\":null,\"loading_model\":\"qwen4\",\"backend_url\":\"http://127.0.0.1:1234\"}", Encoding.UTF8, "application/json")
                };
            }

            if (path == "/api/v1/status")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"status\":\"idle\",\"active_model\":null,\"loading_model\":null}", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var conn = new AutoTunerConnection { BaseUrl = "http://127.0.0.1:1233", Token = "test-token-0123456789", Source = "manual" };
        using var client = new AutoTunerClient(conn, handler, TimeSpan.FromSeconds(10));
        var loras = client.GetLoraAdaptersAsync().GetAwaiter().GetResult();
        Assert(loras.Count == 1 && loras.ActiveCount == 0, "GetLoraAdaptersAsync failed.");
        var updatedLoras = client.SetLoraAdaptersAsync([new AutoTunerLoraAdapter { Id = 0, Scale = 0.8 }], merge: false).GetAwaiter().GetResult();
        Assert(updatedLoras.ActiveCount == 1 && postCalls.Count == 1 && postCalls[0].Contains("\"merge\":false", StringComparison.Ordinal), "SetLoraAdaptersAsync failed.");
        client.StopAsync().GetAwaiter().GetResult(); // manual_server_protected should not throw

        var threwIdle = false;
        try
        {
            client.SwitchAsync("qwen4", timeout: TimeSpan.FromSeconds(5), deadline: TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        }
        catch (AutoTunerApiException ex) when (ex.Code == "launch_failed")
        {
            threwIdle = true;
        }
        Assert(threwIdle, "WaitUntilReadyAsync must fail fast when status returns to idle.");
    }
}
