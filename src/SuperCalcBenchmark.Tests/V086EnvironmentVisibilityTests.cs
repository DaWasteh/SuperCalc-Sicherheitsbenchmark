using SuperCalcBenchmark.Core;

namespace SuperCalcBenchmark.Tests;

internal static partial class TestRunner
{
    private static void V086RuntimeEnvironmentOverridesSurfaceSafelyInSummaryAndReport()
    {
        var runtime = new ServerRuntimeInfo
        {
            Engine = "llama.cpp",
            EngineVersion = "b13122",
            Backend = "HIP/ROCm",
            ContextSize = 131072,
            GpuLayers = 999,
            Parallel = 1,
            Environment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["HIP_VISIBLE_DEVICES"] = "0,1",
                ["GGML_VK_VISIBLE_DEVICES"] = "1",
                ["GGML_CUDA_DISABLE_GRAPHS"] = "1",
                ["LLAMA_API_KEY"] = "secret-should-never-appear",
                ["AUTH_TOKEN"] = "secret-token",
            }
        };

        var highlightsOnly = runtime.FormatSafeEnvironmentOverrides(includeDeviceSelectors: false);
        Assert(highlightsOnly == "GGML_CUDA_DISABLE_GRAPHS=1",
            $"Expected only non-selector override, got: {highlightsOnly}");

        var allSafe = runtime.FormatSafeEnvironmentOverrides(includeDeviceSelectors: true);
        Assert(allSafe == "GGML_CUDA_DISABLE_GRAPHS=1, GGML_VK_VISIBLE_DEVICES=1, HIP_VISIBLE_DEVICES=0,1"
               || allSafe == "GGML_CUDA_DISABLE_GRAPHS=1 GGML_VK_VISIBLE_DEVICES=1 HIP_VISIBLE_DEVICES=0,1",
            $"Unexpected full safe env formatting: {allSafe}");
        Assert(!allSafe!.Contains("secret-should-never-appear", StringComparison.Ordinal)
               && !allSafe.Contains("secret-token", StringComparison.Ordinal),
            "Safe env formatting must never leak secret env vars.");

        var summary = runtime.Summary();
        Assert(summary.Contains("env GGML_CUDA_DISABLE_GRAPHS=1", StringComparison.Ordinal),
            $"Summary should surface GGML_CUDA_DISABLE_GRAPHS=1, got: {summary}");
        Assert(!summary.Contains("HIP_VISIBLE_DEVICES", StringComparison.Ordinal),
            "Summary should omit routine device selector env vars.");
        Assert(!summary.Contains("secret-should-never-appear", StringComparison.Ordinal)
               && !summary.Contains("secret-token", StringComparison.Ordinal),
            "Summary must never leak secret env vars.");

        var tempDir = Path.Combine(Path.GetTempPath(), "supercalc-v086-env-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            var run1 = new BenchmarkRunArtifacts
            {
                RunName = "Run 1",
                Prompt = "prompt",
                Response = "{\"findings\":[]}",
                OutputDirectory = tempDir,
                FinishReason = "stop",
                Score = new ScoringResult { RunName = "Run 1", ScoringProfile = ScoringProfiles.OfficialV4Name }
            };
            var result = new BenchmarkRunResult
            {
                BenchmarkId = "supercalc-v3",
                Model = "Qwen4-35B-A3B-Cyber-IQ4_XS",
                OutputDirectory = tempDir,
                Runtime = runtime,
                Run1 = run1
            };

            new ReportWriter().Write(result);
            var reportMd = File.ReadAllText(Path.Combine(tempDir, "report.md"));
            Assert(reportMd.Contains("- Server environment overrides: `", StringComparison.Ordinal)
                   && reportMd.Contains("GGML_CUDA_DISABLE_GRAPHS=1", StringComparison.Ordinal),
                "report.md should include safe server environment overrides line.");
            Assert(!reportMd.Contains("secret-should-never-appear", StringComparison.Ordinal),
                "report.md must never leak secret env vars.");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
