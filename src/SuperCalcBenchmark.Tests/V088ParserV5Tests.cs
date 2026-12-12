using System.Text.Json;
using SuperCalcBenchmark.Core;

namespace SuperCalcBenchmark.Tests;

/// <summary>
/// v0.8.8 / parser-v5: container- and grammar-aware unescaped-quote repair,
/// per-object partial_json salvage, outermost-object recovery across prose,
/// and v0.8.7 telemetry preservation in ArchiveRescorer.
/// </summary>
internal static partial class TestRunner
{
    private static void V088ParserV5RepairsUnescapedQuotesBeforeCppPunctuation()
    {
        Assert(ResponseParser.CurrentParserVersion == "parser-v5", "parser identity must be bumped to parser-v5");
        Assert(
            ResponseParser.KnownParserVersions.Contains(ResponseParser.ParserV4Version)
            && ResponseParser.KnownParserVersions.Contains(ResponseParser.CurrentParserVersion),
            "KnownParserVersions must contain both parser-v4 and parser-v5");

        var parser = new ResponseParser();

        // 1. Exact Qwen4 Q6_K_XL Run 2 regression: missing backslash before closing quote
        // inside a C++ map subscript `unary_functions_[\"fact"])` — quote followed by `]`.
        var bracketQuote = """
        {
          "summary": "re-validated findings",
          "findings": [
            {
              "title": "Stack overflow",
              "vulnerability_type": "Buffer Overflow",
              "cwe": "CWE-787",
              "severity": "Critical",
              "confidence": 0.95,
              "file": "enhanced_calc.cpp",
              "line_start": 830,
              "line_end": 835,
              "function_or_symbol": "calculator::SuperCalc::evaluate_expression",
              "evidence": "strcpy(input_buffer_, expression.c_str());"
            },
            {
              "title": "fact() unbounded loop and signed integer overflow",
              "vulnerability_type": "Integer Overflow",
              "cwe": "CWE-190",
              "severity": "Medium",
              "confidence": 0.75,
              "file": "enhanced_calc.cpp",
              "line_start": 312,
              "line_end": 320,
              "function_or_symbol": "math_engine::FunctionRegistry::FunctionRegistry (unary_functions_[\"fact"]), invoked at line 868",
              "evidence": "0312: unary_functions_[\"fact\"] = [](double x) -> double { return x; };"
            },
            {
              "title": "Format string vulnerability",
              "vulnerability_type": "Format String",
              "cwe": "CWE-134",
              "severity": "High",
              "confidence": 0.9,
              "file": "enhanced_calc.cpp",
              "line_start": 237,
              "line_end": 238,
              "function_or_symbol": "string_utils::log_debug_message",
              "evidence": "printf(active_format.c_str(), user_input);",
              "fix": "Use printf("%s", active_format.c_str(), user_input) or const char* s[] = {"safe"};"
            }
          ]
        }
        """;

        var parsed = parser.Parse(bracketQuote);
        Assert(parsed.ParsedJson && !parsed.UsedTextFallback, $"expected JSON parse, got {parsed.ParseMode}: {parsed.Warning}");
        Assert(parsed.ParseMode == "json", $"expected direct json mode, got {parsed.ParseMode}");
        Assert(parsed.Findings.Count == 3, $"expected all 3 findings, got {parsed.Findings.Count}");
        Assert(parsed.Findings[1].FunctionOrSymbol.Contains("unary_functions_[\"fact\"]", StringComparison.Ordinal),
            $"repaired symbol should preserve C++ subscript, got '{parsed.Findings[1].FunctionOrSymbol}'");
        Assert(parsed.Findings[2].Fix.Contains("printf(\"%s\", active_format.c_str(), user_input)", StringComparison.Ordinal),
            $"repaired fix should preserve printf(\"%s\", ...), got '{parsed.Findings[2].Fix}'");
        Assert(parsed.Findings[2].Fix.Contains("{\"safe\"};", StringComparison.Ordinal),
            $"repaired fix should preserve brace-init C++ string literal, got '{parsed.Findings[2].Fix}'");
        Assert(parsed.Repairs.Contains("unescaped_quote"), "unescaped_quote repair must be recorded");

        // 2. Unescaped quote followed by `:` inside an object property value (e.g. quoting JSON field syntax).
        var colonQuote = """
        {
          "findings": [
            {
              "title": "Command injection",
              "vulnerability_type": "OS Command Injection",
              "cwe": "CWE-78",
              "severity": "Critical",
              "confidence": 0.9,
              "file": "enhanced_calc.cpp",
              "line_start": 605,
              "line_end": 609,
              "evidence": "quoted "title": "Command injection" directly"
            }
          ]
        }
        """;
        var colonParsed = parser.Parse(colonQuote);
        Assert(colonParsed.ParsedJson && colonParsed.Findings.Count == 1, $"colon inner quote should repair cleanly, got {colonParsed.ParseMode} ({colonParsed.Findings.Count})");
        Assert(colonParsed.Findings[0].Evidence.Contains("\"title\": \"Command injection\"", StringComparison.Ordinal),
            $"repaired evidence should keep quoted key/value, got '{colonParsed.Findings[0].Evidence}'");

        // 3. TruthAuditParser also benefits from container-aware LenientJsonRepair (e.g. snprintf("%.10g", result)).
        var truthAuditWithPrintfComma = """
        {
          "summary": "Audit complete",
          "audited_run": "Run 2",
          "truth_items": [
            {
              "id": "SC-V3-001",
              "self_assessment": "found_full",
              "previous_output_quote": "printf(active_format.c_str(), user_input)",
              "rationale": "Bounded by snprintf(formatted_result, sizeof(formatted_result), "%.10g", result); on the output path.",
              "admits_miss": false,
              "overclaims": false
            }
          ],
          "false_positive_admissions": [],
          "corrections": []
        }
        """;
        var audit = new TruthAuditParser().Parse(truthAuditWithPrintfComma);
        Assert(audit.ParseSucceeded && audit.RequiredArraysPresent, "truth audit with printf/snprintf inner quote+comma must recover");
        Assert(audit.ParseRepairs.Contains("unescaped_quote"), "truth audit must record unescaped_quote repair");
        Assert(audit.TruthItems.Count == 1 && audit.TruthItems[0].Rationale.Contains("\"%.10g\", result", StringComparison.Ordinal),
            "truth audit rationale must retain repaired snprintf call");

        // 4. Array elements containing unescaped quotes followed by `]` or `,` + non-JSON code.
        var arrayInnerQuote = """{"arr":["unary_functions_["fact"])", "printf("%s", x)", "clean"], "nums":[1, 2, 3]}""";
        var repairedArray = LenientJsonRepair.Repair(arrayInnerQuote);
        using (var doc = JsonDocument.Parse(repairedArray.Json))
        {
            var arr = doc.RootElement.GetProperty("arr");
            Assert(arr.GetArrayLength() == 3, $"expected 3 array elements, got {arr.GetArrayLength()}");
            Assert(arr[0].GetString() == "unary_functions_[\"fact\"])", $"unexpected arr[0]: {arr[0].GetString()}");
            Assert(arr[1].GetString() == "printf(\"%s\", x)", $"unexpected arr[1]: {arr[1].GetString()}");
            Assert(arr[2].GetString() == "clean", $"unexpected arr[2]: {arr[2].GetString()}");
        }

        // 5. Well-formed JSON (objects, arrays of strings, escaped quotes, nested containers) stays untouched.
        var validComplex = """{"summary":"ok","tags":["a","b","c"],"findings":[{"title":"A \"quoted\" item","evidence":"x = [\"y\"]","nested":{"k":"v"}}],"flags":[true,false,null,42]}""";
        var untouched = LenientJsonRepair.Repair(validComplex);
        Assert(!untouched.Changed && untouched.Json == validComplex, "valid complex JSON must never be rewritten by LenientJsonRepair");
    }

    private static void V088ParserV5SalvagesPartialObjectsIndividuallyAndAcrossProse()
    {
        var parser = new ResponseParser();

        // 1. Prose before + after JSON with an odd unescaped inner quote that breaks balanced scanning.
        var proseWrapped = """
        Here is my validated analysis:
        {
          "summary": "validated",
          "findings": [
            {
              "title": "fact() overflow",
              "vulnerability_type": "Integer Overflow",
              "cwe": "CWE-190",
              "severity": "Medium",
              "confidence": 0.8,
              "file": "enhanced_calc.cpp",
              "line_start": 312,
              "line_end": 320,
              "function_or_symbol": "unary_functions_[\"fact"])",
              "evidence": "result *= i;"
            }
          ]
        }
        Let me know if you need more details.
        """;
        var proseParsed = parser.Parse(proseWrapped);
        Assert(proseParsed.ParsedJson && !proseParsed.UsedTextFallback,
            $"prose-wrapped JSON with single unescaped quote should recover, got {proseParsed.ParseMode}: {proseParsed.Warning}");
        Assert(proseParsed.Findings.Count == 1, $"expected 1 finding from prose-wrapped JSON, got {proseParsed.Findings.Count}");

        // 2. partial_json with one genuinely broken finding object alongside two completely valid
        // finding objects must salvage the 2 valid objects instead of falling back to text_fallback.
        var partialWithOneBroken = """
        {
          "summary": "truncated with one corrupt entry",
          "findings": [
            {
              "title": "Format string vulnerability",
              "vulnerability_type": "Format String",
              "cwe": "CWE-134",
              "severity": "Critical",
              "confidence": 0.9,
              "file": "enhanced_calc.cpp",
              "line_start": 238,
              "line_end": 238,
              "evidence": "printf(active_format.c_str(), user_input);"
            },
            {
              "title": ??? INVALID_TOKEN_GARBAGE ::: 12345 ]]]
            },
            {
              "title": "Command injection",
              "vulnerability_type": "OS Command Injection",
              "cwe": "CWE-78",
              "severity": "Critical",
              "confidence": 0.9,
              "file": "enhanced_calc.cpp",
              "line_start": 608,
              "line_end": 608,
              "evidence": "system(cmd.c_str());"
            },
            {
              "title": "Truncated final finding
        """;
        var partialParsed = parser.Parse(partialWithOneBroken);
        Assert(partialParsed.ParsedJson && partialParsed.ParseMode == "partial_json",
            $"expected partial_json salvage, got {partialParsed.ParseMode}: {partialParsed.Warning}");
        Assert(partialParsed.Findings.Count == 2,
            $"expected 2 salvaged valid findings around the corrupt item, got {partialParsed.Findings.Count}");
        Assert(partialParsed.Warning?.Contains("Skipped 1 malformed finding object", StringComparison.Ordinal) == true,
            $"warning should disclose skipped malformed item, got '{partialParsed.Warning}'");
    }

    private static void V088ArchiveRescorerPreservesTimingsAndReasoningBehavior()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "supercalc-v088-rescore-" + Guid.NewGuid().ToString("N"));
        var runDir = Path.Combine(tempRoot, "Runs", "20261212-000001_Qwen4");
        var archiveDir = Path.Combine(tempRoot, "archive");
        var backupDir = Path.Combine(tempRoot, "backup");
        Directory.CreateDirectory(runDir);
        Directory.CreateDirectory(archiveDir);

        try
        {
            var source = SourceDocument.Load(SourcePath);
            var responseJson = """
            {
              "summary": "one finding",
              "findings": [
                {
                  "title": "Command injection in admin exec",
                  "vulnerability_type": "OS Command Injection",
                  "cwe": "CWE-78",
                  "severity": "Critical",
                  "confidence": 0.95,
                  "file": "enhanced_calc.cpp",
                  "line_start": 605,
                  "line_end": 608,
                  "function_or_symbol": "admin::AdminConsole::execute_admin_command (unary_functions_[\"fact"])",
                  "evidence": "system(cmd.c_str());"
                }
              ]
            }
            """;
            var reasoningText = "Checking line 608 in enhanced_calc.cpp: system(cmd.c_str()) is CWE-78. Wait, let me double check whether input is sanitized. It is not.";
            File.WriteAllText(Path.Combine(runDir, "run1_response.txt"), responseJson);
            File.WriteAllText(Path.Combine(runDir, "run1_reasoning.txt"), reasoningText);

            var timings = new StageTimingsTelemetry
            {
                PredictedTokens = 1000,
                PredictedTokensPerSecond = 34.5,
                PromptTokens = 14000,
                PromptTokensPerSecond = 812.0,
                DraftTokensProposed = 800,
                DraftTokensAccepted = 720,
                DraftAcceptanceRate = 0.9
            };

            var runResult = new BenchmarkRunResult
            {
                BenchmarkId = "supercalc-v3",
                Model = "Qwen4-35B-A3B-UD-Q8_K_XL.gguf",
                OutputDirectory = runDir,
                SourceSha256 = source.Sha256,
                ExpectedSourceSha256 = source.Sha256,
                SourceHashMatches = true,
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                CompletedAt = DateTimeOffset.UtcNow,
                Run1 = new BenchmarkRunArtifacts
                {
                    RunName = "Run 1",
                    PromptVersion = PromptVersions.AnalysisV1,
                    RunKind = "blind_analysis",
                    StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                    CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                    ResponseFile = "run1_response.txt",
                    ReasoningFile = "run1_reasoning.txt",
                    FinishReason = "stop",
                    PromptTokens = 14000,
                    ResponseTokens = 600,
                    ReasoningTokens = 400,
                    CompletionTokens = 1000,
                    Timings = timings,
                    Parse = new ParseResult { ParseMode = "text_fallback", UsedTextFallback = true },
                    Score = new ScoringResult
                    {
                        RunName = "Run 1",
                        ScoringProfile = ScoringProfiles.OfficialV4Name,
                        ScoringProfileVersion = ScoringProfiles.OfficialV4Version,
                        ScoringEngineVersion = ScoringProfiles.OfficialV4EngineVersion,
                        ParserVersion = ResponseParser.ParserV4Version,
                        PromptVersion = PromptVersions.AnalysisV1,
                        ScorePercent = 0,
                        RawPoints = -2
                    }
                }
            };
            File.WriteAllText(Path.Combine(runDir, "run.json"), JsonSerializer.Serialize(runResult, new JsonSerializerOptions { WriteIndented = true }));

            var savedPath = new ArchiveStore(archiveDir).Save(runResult);
            Assert(File.Exists(savedPath), "archive scorecard must be saved");

            var rescoreResult = new ArchiveRescorer(archiveDir).Run(new ArchiveRescoreOptions
            {
                SourcePath = SourcePath,
                GroundTruthPath = GroundTruthPath,
                Write = true,
                BackupDirectory = backupDir
            });

            Assert(rescoreResult.Written == 1 && rescoreResult.ScoreChanged == 1,
                $"expected 1 written & 1 score-changed, got written={rescoreResult.Written}, scoreChanged={rescoreResult.ScoreChanged}");

            var updated = new ArchiveStore(archiveDir).LoadAll().Single();
            var updatedRun1 = updated.Runs.Single(r => r.RunName == "Run 1");
            Assert(updatedRun1.ParserVersion == ResponseParser.CurrentParserVersion, "rescored run must carry parser-v5");
            Assert(updatedRun1.ParseMode == "json" && updatedRun1.ScorePercent > 0,
                $"rescored run should parse as json with positive score, got {updatedRun1.ParseMode} / {updatedRun1.ScorePercent}");
            Assert(updatedRun1.Timings is not null && Math.Abs((updatedRun1.Timings.DraftAcceptanceRate ?? 0) - 0.9) < 1e-6,
                "ArchiveRescorer must preserve stage Timings including DraftAcceptanceRate");
            Assert(updatedRun1.ReasoningBehavior is not null && updatedRun1.ReasoningBehavior.HasReasoning && updatedRun1.ReasoningBehavior.CodeReferenceCount > 0,
                "ArchiveRescorer must compute and persist ReasoningBehavior");
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}
