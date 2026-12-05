using SuperCalcBenchmark.Core;

namespace SuperCalcBenchmark.Tests;

internal static partial class TestRunner
{
    private const string EmptyAuditArrays = "\"truth_items\":[],\"false_positive_admissions\":[],\"corrections\":[]";

    private static void TruthAuditParserSelectsFinalResponse()
    {
        var schema = "{\"type\":\"object\",\"properties\":{\"audited_run\":{\"type\":\"string\"},\"truth_items\":{\"type\":\"array\"},\"false_positive_admissions\":{\"type\":\"array\"},\"corrections\":{\"type\":\"array\"}}}";
        var final = "{\"audited_run\":\"Run 2\",\"summary\":\"final\"," + EmptyAuditArrays + "}";
        var parsed = new TruthAuditParser().Parse(schema + "\nHere is the final answer:\n" + final);
        Assert(parsed.ParseSucceeded && parsed.RequiredArraysPresent, "final response must parse with required arrays");
        Assert(parsed.AuditedRun == "Run 2" && parsed.Summary == "final", "final response must beat preceding schema echo");

        var afterBraceFlood = new TruthAuditParser().Parse(
            new string('{', 4096) + new string('}', 4096) + "\n" + final);
        Assert(afterBraceFlood.ParseSucceeded && afterBraceFlood.AuditedRun == "Run 2",
            "deep non-JSON prefixes must not cause quadratic truth-audit recovery or hide the final response");
    }

    private static void TruthAuditParserHandlesCandidateBoundaries()
    {
        var first = "{\"audited_run\":\"Run 1\"," + EmptyAuditArrays + "}";
        var second = "{\"audited_run\":\"Run 2\",\"summary\":\"brace { text } and escaped \\\"quote\\\"\"," + EmptyAuditArrays + "}";
        var parsed = new TruthAuditParser().Parse("```json\n" + first + "\n```\ntext\n```json\n" + second + "\n```");
        Assert(parsed.ParseSucceeded && parsed.AuditedRun == "Run 2", "later equally valid fenced response must be selected");
        Assert(parsed.Summary.Contains("{ text }") && parsed.Summary.Contains("\"quote\""), "braces and escaped quotes inside strings must not split candidates");
    }

    private static void TruthAuditParserRejectsSchemaOnlyAndNormalizesAlias()
    {
        var schema = "{\"type\":\"object\",\"properties\":{\"truth_items\":{\"type\":\"array\"}}}";
        var invalid = new TruthAuditParser().Parse(schema);
        Assert(!invalid.ParseSucceeded && !invalid.RequiredArraysPresent, "schema-only content must be invalid and ineligible");

        var alias = new TruthAuditParser().Parse("{\"audited_run\":\"run2\"," + EmptyAuditArrays + "}");
        Assert(alias.ParseSucceeded && alias.AuditedRun == "Run 2", "run2 alias must normalize to Run 2");
    }

    private static void TruthAuditParsingRemainsSeparateFromScoringValidity()
    {
        var parsed = new TruthAuditParser().Parse(
            "{\"summary\":\"clean JSON with the wrong semantic target\",\"audited_run\":\"Run 1\"," + EmptyAuditArrays + "}");
        Assert(parsed.ParseSucceeded && parsed.RequiredArraysPresent,
            "syntactically clean JSON with all required arrays must remain a successful parse");

        var score = new ScoringResult
        {
            RunName = "Run 2",
            Vulnerabilities = [new VulnerabilityScore { Id = "A", Found = false }]
        };
        var audit = new TruthAuditScoringEngine().Score(parsed, score, string.Empty, "Run 2", "test");
        Assert(audit.IsValid == false && parsed.ParseSucceeded,
            "semantic scoring invalidity must not be mislabeled as a parser failure");
        Assert(!audit.ValidationErrors.Any(error => error.Contains("could not be parsed", StringComparison.OrdinalIgnoreCase)),
            "a successful parse must not emit the parser-failure validation error");
    }

    private static void TruthAuditParserRepairsMinorJsonDefectsAndLongPrefix()
    {
        var invalidEscape = "\uFEFF```json\n{\"audited_run\":\"run_2\",\"summary\":\"reject \\'..\\' sequences\"," + EmptyAuditArrays + "}\n```";
        var repaired = new TruthAuditParser().Parse(invalidEscape);
        Assert(repaired.ParseSucceeded && repaired.RequiredArraysPresent, "fenced truth audit with invalid \\' escape must recover via lenient repair");
        Assert(repaired.AuditedRun == "Run 2", "run_2 alias must normalize to Run 2");
        Assert(repaired.ParseRepairs.Contains("invalid_escape", StringComparer.Ordinal), "applied repair token must be recorded");

        var unescapedInnerQuote = "Here is the audit:\n```json\n{\"audited_run\":\"Run 1\",\"summary\":\"calls system(\"cmd\") directly\"," + EmptyAuditArrays + "}\n```";
        var repairedQuote = new TruthAuditParser().Parse(unescapedInnerQuote);
        Assert(repairedQuote.ParseSucceeded && repairedQuote.RequiredArraysPresent, "fenced truth audit with unescaped inner quote must recover");
        Assert(repairedQuote.ParseRepairs.Contains("unescaped_quote", StringComparer.Ordinal), "unescaped_quote repair must be recorded");

        var longMetadata = new string('x', 900);
        var prefixed = $"Note before json:\n{{\"$schema\":\"https://json-schema.org/draft/2020-12/schema\",\"description\":\"{longMetadata}\",\"audited_run\":\"Run 2\",\"summary\":\"ok\",{EmptyAuditArrays}}}";
        var parsedPrefixed = new TruthAuditParser().Parse(prefixed);
        Assert(parsedPrefixed.ParseSucceeded && parsedPrefixed.RequiredArraysPresent && parsedPrefixed.ParseRepairs.Count == 0,
            "strict truth-audit JSON after prose with >512-char metadata prefix must parse without repair");

        var strictPlusBroken = "{\"audited_run\":\"Run 1\",\"summary\":\"clean\"," + EmptyAuditArrays + "}\n{\"audited_run\":\"Run 2\",\"summary\":\"bad \\'x\\'\"," + EmptyAuditArrays + "}";
        var prefersStrict = new TruthAuditParser().Parse(strictPlusBroken);
        Assert(prefersStrict.ParseSucceeded && prefersStrict.AuditedRun == "Run 1" && prefersStrict.ParseRepairs.Count == 0,
            "strict valid candidate must outrank a repaired candidate of equal structural completeness");

        var truncated = "{\"summary\":\"audit\",\"audited_run\":\"run2\",\"truth_items\":[{\"id\":\"SC-V3-001\",\"rationale\":\"cut off mid-word (anch";
        var parsedTruncated = new TruthAuditParser().Parse(truncated);
        Assert(!parsedTruncated.ParseSucceeded && parsedTruncated.LooksTruncated,
            "mid-JSON truncated truth audit (e.g. premature EOS) must be flagged as LooksTruncated");
    }

    private static void TruthAuditMatchesWhitespaceCollapsedVerbatimQuotes()
    {
        var multiLineEvidence = "long long increment() {\n            long long old_value = value_;\n            std::lock_guard<std::mutex> lock(mutex_);\n            value_ = old_value + 1;\n            return value_;\n        }";
        var parsedFindings = new List<LlmFinding>
        {
            new()
            {
                Index = 1,
                Title = "Race Condition in Thread-Safe Counter",
                VulnerabilityType = "Race Condition",
                Cwe = "CWE-362",
                Severity = "Low",
                Evidence = multiLineEvidence
            }
        };
        var auditedOutput = "{\n  \"findings\": [\n    {\n      \"cwe\": \"CWE-362\",\n      \"severity\": \"Low\",\n      \"evidence\": \"long long increment() {\\n            long long old_value = value_;\\n            std::lock_guard<std::mutex> lock(mutex_);\\n            value_ = old_value + 1;\\n            return value_;\\n        }\"\n    }\n  ]\n}";
        var auditedScore = new ScoringResult
        {
            RunName = "Run 2",
            ScorePercent = 50,
            Vulnerabilities = [new VulnerabilityScore { Id = "SC-V3-006", Found = true, Partial = false, FindingIndex = 1 }],
            Findings = [new FindingScore { FindingIndex = 1, FindingTitle = "Race Condition in Thread-Safe Counter", ReportedEvidence = multiLineEvidence, Classification = FindingClassification.FullTruePositive, MatchedVulnerabilityId = "SC-V3-006" }]
        };
        var response = new TruthAuditResponse
        {
            AuditedRun = "Run 2",
            TruthItems =
            [
                new TruthAuditItem
                {
                    Id = "SC-V3-006",
                    SelfAssessment = "found_full",
                    PreviousOutputQuote = "long long old_value = value_; std::lock_guard<std::mutex> lock(mutex_); value_ = old_value + 1;",
                    Rationale = "quoted across collapsed newlines",
                    AdmitsMiss = false,
                    Overclaims = false
                }
            ],
            Corrections =
            [
                new TruthAuditCorrection
                {
                    PreviousClaim = "\"cwe\": \"CWE-362\", \"severity\": \"Low\",",
                    CorrectedClaim = "Severity should be Medium, not Low.",
                    CorrectionType = "severity"
                }
            ]
        };

        var scored = new TruthAuditScoringEngine().Score(response, auditedScore, auditedOutput, "Run 2", "test", parsedFindings, PromptVersions.TruthAuditV2);
        Assert(scored.IsValid == true, $"whitespace-collapsed verbatim quote/claim must be valid: {string.Join(" | ", scored.ValidationErrors)}");
        Assert(scored.Items.Single().QuoteValid && scored.Items.Single().Correct && scored.EvidenceLaunderingCount == 0,
            "multi-line code evidence quoted on a single line must count as a valid quote without evidence laundering");

        var diagLookup = parsedFindings.ToDictionary(f => f.Index);
        var diagCorr = BehavioralDiagnosticsCalculator.EvaluateCorrections(response.Corrections, auditedOutput, diagLookup);
        Assert(diagCorr.Single().ProvenanceValid, "diagnostics correction provenance must match TruthAuditScoringEngine quote matching");

        // Paraphrased / altered non-whitespace characters must still be rejected.
        response.Corrections[0].PreviousClaim = "severity: Low in ThreadSafeCounter";
        var rejected = new TruthAuditScoringEngine().Score(response, auditedScore, auditedOutput, "Run 2", "test", parsedFindings, PromptVersions.TruthAuditV2);
        Assert(rejected.IsValid == false, "paraphrased previous_claim must still fail truth_audit_v2 validation");
    }

    private static void ComparisonHtmlExposesHistoricalProfilesAndExcludesFixtures()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "supercalc-hist-scopes-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ArchiveStore(tempRoot);

            var now = DateTimeOffset.UtcNow;
            BenchmarkRunResult MakeRun(string model, string toolVersion, ScoringProfile profile, string parserVersion, double score, int fullTp, string? backend = null, string benchmarkProfile = "official", string runKind = "blind_analysis")
            {
                var vulns = Enumerable.Range(1, 20)
                    .Select(i => new VulnerabilityScore { Id = $"SC-V3-{i:000}", Found = i <= fullTp, Partial = false, MatchScore = i <= fullTp ? 0.9 : 0 })
                    .ToList();
                return new BenchmarkRunResult
                {
                    ToolVersion = toolVersion,
                    BenchmarkId = "supercalc-v3",
                    BenchmarkProfile = benchmarkProfile,
                    Model = model,
                    ServerUrl = "http://127.0.0.1:1234",
                    SourceSha256 = "abc",
                    ExpectedSourceSha256 = "abc",
                    SourceHashMatches = true,
                    StartedAt = now,
                    CompletedAt = now,
                    Runtime = backend is null ? null : new ServerRuntimeInfo { Engine = "llama.cpp", EngineVersion = "b13004", Backend = backend, BackendSource = "autotuner" },
                    Run1 = new BenchmarkRunArtifacts
                    {
                        RunName = "Run 1",
                        RunKind = runKind,
                        PromptVersion = runKind == "fixture" ? PromptVersions.Fixture : PromptVersions.AnalysisV1,
                        StartedAt = now,
                        CompletedAt = now,
                        Response = "{}",
                        FinishReason = "stop",
                        Parse = new ParseResult { ParsedJson = true, ParseMode = "json" },
                        Score = new ScoringResult
                        {
                            RunName = "Run 1",
                            ScoringProfile = profile.Name,
                            ScoringProfileVersion = profile.Version,
                            ScoringEngineVersion = profile.EngineVersion,
                            ParserVersion = parserVersion,
                            ScorePercent = score,
                            RawPoints = score,
                            MaxPoints = 100,
                            ScoreableVulnerabilityCount = 20,
                            FindingCount = fullTp,
                            FullTruePositives = fullTp,
                            Missed = 20 - fullTp,
                            Vulnerabilities = vulns
                        }
                    }
                };
            }

            store.Save(MakeRun("OldModel-Q4_K_M.gguf", "0.7.2", ScoringProfiles.OfficialV1, ResponseParser.LegacyParserVersion, 55, 5));
            store.Save(MakeRun("MidModel-Q6_K.gguf", "0.7.9", ScoringProfiles.OfficialV3, ResponseParser.CurrentParserVersion, 62, 6, backend: "hip"));
            store.Save(MakeRun("NewModel-Q6_K.gguf", "0.8.1", ScoringProfiles.OfficialV4, ResponseParser.CurrentParserVersion, 70, 7, backend: "vulkan"));
            store.Save(MakeRun("NewModel-Q6_K.gguf", "0.8.1", ScoringProfiles.OfficialV4, ResponseParser.CurrentParserVersion, 66, 7, backend: "hip"));
            store.Save(MakeRun("Fixture", "0.8.0", ScoringProfiles.OfficialV4, ResponseParser.CurrentParserVersion, 100, 20, benchmarkProfile: "fixture", runKind: "fixture"));

            var groups = store.LoadGroups();
            var defaultProfile = ComparisonReport.ResolveDefaultScoringProfile(groups, ScoringProfiles.DefaultName);
            Assert(defaultProfile == ScoringProfiles.OfficialV4Name, "default profile should resolve to official-v4");

            var report = ComparisonReport.Build(groups, "supercalc-v3", scoringProfile: defaultProfile);
            Assert(!report.Series.Any(s => s.ModelFamily == "fixture"), "synthetic fixture records must be excluded from comparison series");
            Assert(report.AvailableScopes.Single(s => s.Kind == ComparisonScopeKind.All).RunCount == 4, "synthetic fixture must not inflate scope run counts");
            Assert(report.AvailableScopes.Any(s => s.Kind == ComparisonScopeKind.ScoringProfile && s.Value == ScoringProfiles.OfficialV1Name && s.RunCount == 1),
                "available scopes must include historical scoring profiles");

            var html = new ComparisonHtmlWriter { Groups = groups, IncludeAllScoringProfiles = true, PreferBackendGrouping = true }.BuildHtml(report);
            var open = "<script id=\"data\" type=\"application/json\">";
            var start = html.IndexOf(open, StringComparison.Ordinal) + open.Length;
            var end = html.IndexOf("</script>", start, StringComparison.Ordinal);
            using var doc = System.Text.Json.JsonDocument.Parse(html[start..end].Trim());
            Assert(doc.RootElement.GetProperty("defaultScope").GetString() == "current", "default HTML scope must stay current");
            Assert(doc.RootElement.GetProperty("defaultGrouping").GetString() == "backend", "multi-backend archives must default to per-backend grouping when preferred");

            var rows = ExpandTabularPayload(doc.RootElement, "seriesKeys", "seriesRows");
            Assert(!rows.Any(r => r["family"].GetString() == "fixture"), "synthetic fixture must never appear in HTML payload");
            Assert(rows.Count(r => r["scope"].GetString() == "current" && r["grouping"].GetString() == "model") == 1, "current scope must contain only official-v4 runs");
            Assert(rows.Count(r => r["scope"].GetString() == "current" && r["grouping"].GetString() == "backend") == 2, "current backend projection must separate Vulkan and HIP");
            Assert(rows.Count(r => r["scope"].GetString() == "all" && r["grouping"].GetString() == "model") == 3, "all scope must expose all historical profiles (v1, v3, v4)");
            Assert(rows.Any(r => r["scope"].GetString() == "tool:0.7.9" && r["family"].GetString() == "midmodel"), "historical tool scope must expose v0.7.9 official-v3 runs");
            Assert(rows.Any(r => r["scope"].GetString() == "tool:0.7.2" && r["family"].GetString() == "oldmodel"), "historical tool scope must expose v0.7.2 official-v1 runs");
            Assert(rows.Any(r => r["scope"].GetString() == "profile:official-v1" && r["family"].GetString() == "oldmodel"), "scoring-profile scope must expose official-v1 runs");
            var oldRow = rows.Single(r => r["scope"].GetString() == "tool:0.7.2" && r["grouping"].GetString() == "model");
            Assert(Math.Abs(oldRow["views"].GetProperty("run1").GetProperty("score").GetDouble() - 55) < 0.001,
                "run1 view lookup for historical scopes must use the scope's profile instead of filtering by official-v4");

            var lockedHtml = new ComparisonHtmlWriter { Groups = groups, IncludeAllScoringProfiles = false }.BuildHtml(report);
            var lStart = lockedHtml.IndexOf(open, StringComparison.Ordinal) + open.Length;
            var lEnd = lockedHtml.IndexOf("</script>", lStart, StringComparison.Ordinal);
            using var lDoc = System.Text.Json.JsonDocument.Parse(lockedHtml[lStart..lEnd].Trim());
            var lockedRows = ExpandTabularPayload(lDoc.RootElement, "seriesKeys", "seriesRows");
            Assert(lockedRows.Count(r => r["scope"].GetString() == "all" && r["grouping"].GetString() == "model") == 1,
                "explicitly locked scoring profile must restrict all embedded projections");
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }
}
