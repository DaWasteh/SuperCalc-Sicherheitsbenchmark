using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace SuperCalcBenchmark.Core;

public sealed class LoraAdapterMetadata
{
    [JsonPropertyName("id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Id { get; init; }

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("fileName")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FileName { get; init; }

    [JsonPropertyName("path")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Path { get; init; }

    [JsonPropertyName("scale")]
    public double Scale { get; init; }

    [JsonPropertyName("active")]
    public bool Active { get; init; }

    [JsonPropertyName("alpha")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Alpha { get; init; }

    [JsonPropertyName("rank")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Rank { get; init; }

    [JsonPropertyName("dtype")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Dtype { get; init; }

    [JsonPropertyName("architecture")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Architecture { get; init; }

    [JsonPropertyName("sizeBytes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SizeBytes { get; init; }

    [JsonIgnore]
    public string DisplayName => !string.IsNullOrWhiteSpace(Name)
        ? Name
        : (!string.IsNullOrWhiteSpace(FileName) ? System.IO.Path.GetFileNameWithoutExtension(FileName) : $"lora-{Id ?? 0}");

    [JsonIgnore]
    public string DisplayWithScale => $"{DisplayName}@{Scale.ToString("0.##", CultureInfo.InvariantCulture)}";
}

public sealed class StageTimingsTelemetry
{
    [JsonPropertyName("promptTokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PromptTokens { get; init; }

    [JsonPropertyName("promptMs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? PromptMs { get; init; }

    [JsonPropertyName("promptTokensPerSecond")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? PromptTokensPerSecond { get; init; }

    [JsonPropertyName("predictedTokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PredictedTokens { get; init; }

    [JsonPropertyName("predictedMs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? PredictedMs { get; init; }

    [JsonPropertyName("predictedTokensPerSecond")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? PredictedTokensPerSecond { get; init; }

    [JsonPropertyName("cacheTokens")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? CacheTokens { get; init; }

    [JsonPropertyName("draftTokensProposed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DraftTokensProposed { get; init; }

    [JsonPropertyName("draftTokensAccepted")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DraftTokensAccepted { get; init; }

    [JsonPropertyName("draftAcceptanceRate")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DraftAcceptanceRate { get; init; }
}

public static class DrafterClassifier
{
    public const string None = "none";
    public const string Ngram = "ngram";
    public const string InternalMtp = "internal_mtp";
    public const string ExternalDraft = "external_draft";
    public const string HybridMtpNgram = "hybrid_mtp_ngram";
    public const string HybridExternalNgram = "hybrid_external_ngram";

    public static string Classify(string? specType, string? draftModel)
    {
        var hasExternal = !string.IsNullOrWhiteSpace(draftModel);
        var spec = (specType ?? string.Empty).Trim().ToLowerInvariant();
        var hasMtp = spec.Contains("draft-mtp", StringComparison.Ordinal) || spec == "mtp";
        var hasNgram = spec.Contains("ngram", StringComparison.Ordinal);
        var hasSpecDraft = spec.Contains("draft", StringComparison.Ordinal) && !hasMtp;

        if (hasExternal || hasSpecDraft)
        {
            return hasNgram ? HybridExternalNgram : ExternalDraft;
        }

        if (hasMtp)
        {
            return hasNgram ? HybridMtpNgram : InternalMtp;
        }

        if (hasNgram)
        {
            return Ngram;
        }

        return None;
    }

    public static string DisplayModeLabel(string? mode) => (mode ?? None).ToLowerInvariant() switch
    {
        ExternalDraft => "External Draft",
        HybridExternalNgram => "External Draft + n-gram",
        InternalMtp => "Internal MTP",
        HybridMtpNgram => "Internal MTP + n-gram",
        Ngram => "n-gram",
        _ => "None"
    };

    public static string FormatSummary(string? mode, string? draftModel, string? specType, int? draftNMax)
    {
        var resolved = string.IsNullOrWhiteSpace(mode) ? Classify(specType, draftModel) : mode;
        var baseLabel = DisplayModeLabel(resolved);
        var parts = new List<string> { baseLabel };
        if (!string.IsNullOrWhiteSpace(draftModel))
        {
            parts.Add(Path.GetFileNameWithoutExtension(draftModel));
        }
        else if (!string.IsNullOrWhiteSpace(specType) && resolved is Ngram or HybridMtpNgram)
        {
            parts.Add(specType);
        }

        if (draftNMax is > 0)
        {
            parts.Add($"n={draftNMax}");
        }

        return string.Join(" · ", parts);
    }

    public static string? FormatActiveLoraSummary(IReadOnlyList<LoraAdapterMetadata>? adapters)
    {
        if (adapters is null || adapters.Count == 0)
        {
            return null;
        }

        var active = adapters.Where(a => a.Active && Math.Abs(a.Scale) > 1e-9).ToList();
        if (active.Count == 0)
        {
            return null;
        }

        return string.Join(" + ", active.Select(a => a.DisplayWithScale));
    }

    public static string? FormatEngramDisplay(string? quant, string? source)
    {
        if (string.IsNullOrWhiteSpace(quant) && string.IsNullOrWhiteSpace(source))
        {
            return null;
        }

        var q = string.IsNullOrWhiteSpace(quant) ? "?" : quant.Trim();
        return string.IsNullOrWhiteSpace(source) ? q : $"{q} ({source.Trim()})";
    }
}

/// <summary>
/// Canonical inference-runtime identity of the server a benchmark run talked to: which engine
/// (llama.cpp, vLLM, SGLang, Ollama, ...) and which compute backend (Vulkan, HIP/ROCm, CUDA,
/// SYCL, Metal, OpenCL, CPU) actually generated the answer, plus the launch parameters when
/// they could be observed. Recorded per scorecard so backend cohorts can be compared
/// separately or together; never used by the scorer.
/// </summary>
public sealed class ServerRuntimeInfo
{
    public const string UnknownValue = "unknown";

    /// <summary>llama.cpp | vllm | sglang | ollama | lmstudio | koboldcpp | autotuner-gateway | openai-compatible | unknown</summary>
    [JsonPropertyName("engine")]
    public string Engine { get; init; } = UnknownValue;

    /// <summary>Engine build/version string, e.g. llama.cpp <c>b10786-0f3a71be1</c> or vLLM <c>0.11.0</c>.</summary>
    [JsonPropertyName("engineVersion")]
    public string? EngineVersion { get; init; }

    /// <summary>Canonical lowercase backend: vulkan | hip | cuda | sycl | metal | opencl | cpu | unknown.</summary>
    [JsonPropertyName("backend")]
    public string Backend { get; init; } = UnknownValue;

    /// <summary>manual | autotuner | process_modules | process_path | server_props | unknown</summary>
    [JsonPropertyName("backendSource")]
    public string BackendSource { get; init; } = UnknownValue;

    /// <summary>Evidence behind the backend decision, e.g. the loaded module name.</summary>
    [JsonPropertyName("backendDetail")]
    public string? BackendDetail { get; init; }

    [JsonPropertyName("devices")]
    public List<string> Devices { get; init; } = [];

    [JsonPropertyName("serverBinary")]
    public string? ServerBinary { get; init; }

    /// <summary>Human label of the build, e.g. "b10786 Vulkan" (AutoTuner runtime label or derived).</summary>
    [JsonPropertyName("runtimeLabel")]
    public string? RuntimeLabel { get; init; }

    [JsonPropertyName("processId")]
    public int? ProcessId { get; init; }

    /// <summary>Observed launch command line with API keys redacted.</summary>
    [JsonPropertyName("commandLine")]
    public string? CommandLine { get; init; }

    [JsonPropertyName("modelPath")]
    public string? ModelPath { get; init; }

    [JsonPropertyName("modelAlias")]
    public string? ModelAlias { get; init; }

    [JsonPropertyName("modelFtype")]
    public string? ModelFtype { get; init; }

    [JsonPropertyName("contextSize")]
    public int? ContextSize { get; init; }

    [JsonPropertyName("gpuLayers")]
    public int? GpuLayers { get; init; }

    [JsonPropertyName("threads")]
    public int? Threads { get; init; }

    [JsonPropertyName("batchThreads")]
    public int? BatchThreads { get; init; }

    [JsonPropertyName("batchSize")]
    public int? BatchSize { get; init; }

    [JsonPropertyName("ubatchSize")]
    public int? UBatchSize { get; init; }

    [JsonPropertyName("parallel")]
    public int? Parallel { get; init; }

    [JsonPropertyName("kvTypeK")]
    public string? KvTypeK { get; init; }

    [JsonPropertyName("kvTypeV")]
    public string? KvTypeV { get; init; }

    [JsonPropertyName("flashAttention")]
    public string? FlashAttention { get; init; }

    [JsonPropertyName("specType")]
    public string? SpecType { get; init; }

    [JsonPropertyName("drafterMode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DrafterMode { get; init; }

    [JsonPropertyName("draftNMax")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DraftNMax { get; init; }

    [JsonPropertyName("draftNMin")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DraftNMin { get; init; }

    [JsonPropertyName("draftGpuLayers")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DraftGpuLayers { get; init; }

    [JsonPropertyName("draftPMin")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? DraftPMin { get; init; }

    [JsonPropertyName("draftDevice")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DraftDevice { get; init; }

    [JsonPropertyName("pleShard")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PleShard { get; init; }

    [JsonPropertyName("engramQuant")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EngramQuant { get; init; }

    [JsonPropertyName("engramSource")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EngramSource { get; init; }

    [JsonPropertyName("engramFile")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EngramFile { get; init; }

    [JsonPropertyName("loraAdapters")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<LoraAdapterMetadata>? LoraAdapters { get; init; }

    [JsonPropertyName("loraInitWithoutApply")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LoraInitWithoutApply { get; init; }

    [JsonIgnore]
    public bool HasActiveLora => LoraAdapters?.Any(a => a.Active && Math.Abs(a.Scale) > 1e-9) == true;

    [JsonIgnore]
    public string? ActiveLoraSummary => DrafterClassifier.FormatActiveLoraSummary(LoraAdapters);

    [JsonIgnore]
    public int PreloadedLoraCount => LoraAdapters?.Count ?? 0;

    [JsonIgnore]
    public string? EngramDisplayLabel => DrafterClassifier.FormatEngramDisplay(EngramQuant, EngramSource);

    [JsonIgnore]
    public string EffectiveDrafterMode => string.IsNullOrWhiteSpace(DrafterMode)
        ? DrafterClassifier.Classify(SpecType, DraftModel)
        : DrafterMode;

    /// <summary>Observed server-side reasoning effort/mode (e.g. "low", "medium", "high", "off", "default").</summary>
    [JsonPropertyName("reasoningEffort")]
    public string? ReasoningEffort { get; init; }

    [JsonPropertyName("reasoningBudget")]
    public int? ReasoningBudget { get; init; }

    [JsonPropertyName("reasoningFormat")]
    public string? ReasoningFormat { get; init; }

    [JsonPropertyName("reasoningPreserve")]
    public bool? ReasoningPreserve { get; init; }

    [JsonPropertyName("reasoningBudgetMessage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReasoningBudgetMessage { get; init; }

    [JsonPropertyName("expertUsedCount")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ExpertUsedCount { get; init; }

    [JsonPropertyName("indexerTopK")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? IndexerTopK { get; init; }

    [JsonPropertyName("yarnAttnFactor")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? YarnAttnFactor { get; init; }

    [JsonPropertyName("loadMode")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LoadMode { get; init; }

    [JsonPropertyName("nCpuMoe")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? NCpuMoe { get; init; }

    [JsonPropertyName("moeCacheMib")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MoeCacheMib { get; init; }

    [JsonPropertyName("moeCacheHostMib")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MoeCacheHostMib { get; init; }

    [JsonPropertyName("chatTemplateKwargs")]
    public string? ChatTemplateKwargs { get; init; }

    [JsonIgnore]
    public string? KvCacheDisplay => FormatKvCache(KvTypeK, KvTypeV);

    public static string? FormatKvCache(string? kvTypeK, string? kvTypeV)
    {
        var k = string.IsNullOrWhiteSpace(kvTypeK) ? null : kvTypeK.Trim().ToLowerInvariant();
        var v = string.IsNullOrWhiteSpace(kvTypeV) ? null : kvTypeV.Trim().ToLowerInvariant();
        if (k is null && v is null)
        {
            return null;
        }

        if (k is not null && v is not null)
        {
            return string.Equals(k, v, StringComparison.OrdinalIgnoreCase) ? k : $"{k}/{v}";
        }

        return k ?? v;
    }

    public static string FormatContextSize(int? contextSize)
    {
        if (contextSize is not > 0)
        {
            return "—";
        }

        var value = contextSize.Value;
        if (value % 1024 == 0)
        {
            return $"{value / 1024}k";
        }

        return value >= 1000 ? $"{value / 1000.0:0.#}k" : value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>Server-side default sampler settings (from /props); the benchmark never overrides them.</summary>
    [JsonPropertyName("samplerSettings")]
    public string? SamplerSettings { get; init; }

    [JsonPropertyName("draftModel")]
    public string? DraftModel { get; init; }

    [JsonPropertyName("mmproj")]
    public string? MmProj { get; init; }

    [JsonPropertyName("environment")]
    public Dictionary<string, string> Environment { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    [JsonPropertyName("autoTunerVersion")]
    public string? AutoTunerVersion { get; init; }

    [JsonPropertyName("autoTunerModelId")]
    public string? AutoTunerModelId { get; init; }

    [JsonPropertyName("autoTunerRuntimeId")]
    public string? AutoTunerRuntimeId { get; init; }

    [JsonPropertyName("autoTunerProfile")]
    public string? AutoTunerProfile { get; init; }

    [JsonPropertyName("autoTunerPerformanceTarget")]
    public string? AutoTunerPerformanceTarget { get; init; }

    [JsonPropertyName("probedAt")]
    public DateTimeOffset? ProbedAt { get; init; }

    /// <summary>Non-fatal probe notes (endpoints that failed, heuristics used).</summary>
    [JsonPropertyName("probeNotes")]
    public List<string> ProbeNotes { get; init; } = [];

    [JsonIgnore]
    public bool HasKnownBackend => !string.Equals(Backend, UnknownValue, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(Backend);

    /// <summary>Stable key for grouping scorecards by runtime: engine + backend + build.</summary>
    [JsonIgnore]
    public string RuntimeKey => RuntimeKeys.Build(Engine, Backend, EngineVersion);

    [JsonIgnore]
    public string DisplayLabel => RuntimeKeys.DisplayLabel(Engine, Backend, EngineVersion, RuntimeLabel);

    public string Summary()
    {
        var parts = new List<string> { DisplayLabel, $"backend source {BackendSource}" };
        if (Devices.Count > 0) parts.Add("devices " + string.Join(" | ", Devices));
        if (!string.IsNullOrWhiteSpace(ServerBinary)) parts.Add("binary " + ServerBinary);
        if (ContextSize.HasValue) parts.Add($"ctx {ContextSize}");
        if (GpuLayers.HasValue) parts.Add($"ngl {GpuLayers}");
        if (Threads.HasValue) parts.Add($"threads {Threads}");
        if (BatchSize.HasValue) parts.Add($"batch {BatchSize}/{UBatchSize?.ToString() ?? "?"}");
        if (!string.IsNullOrWhiteSpace(SpecType)) parts.Add("spec " + SpecType);
        if (!string.IsNullOrWhiteSpace(DraftModel)) parts.Add("draft " + Path.GetFileName(DraftModel));
        if (!string.IsNullOrWhiteSpace(EngramDisplayLabel)) parts.Add("engram " + EngramDisplayLabel);
        if (!string.IsNullOrWhiteSpace(ActiveLoraSummary)) parts.Add("lora " + ActiveLoraSummary);
        else if (PreloadedLoraCount > 0) parts.Add($"lora none ({PreloadedLoraCount} preloaded)");
        if (ExpertUsedCount is > 0) parts.Add($"experts {ExpertUsedCount}");
        if (IndexerTopK is > 0) parts.Add($"qsa {IndexerTopK}");
        if (YarnAttnFactor is > 0) parts.Add($"yarn {YarnAttnFactor.Value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}");
        var envHighlights = FormatSafeEnvironmentOverrides(includeDeviceSelectors: false);
        if (!string.IsNullOrWhiteSpace(envHighlights)) parts.Add("env " + envHighlights);
        return string.Join(" · ", parts);
    }

    /// <summary>
    /// Formats non-secret server environment overrides (such as <c>GGML_CUDA_DISABLE_GRAPHS=1</c>
    /// or <c>HIP_VISIBLE_DEVICES=0,1</c>) deterministically for logs and reports.
    /// </summary>
    public string? FormatSafeEnvironmentOverrides(bool includeDeviceSelectors = true)
    {
        if (Environment is null || Environment.Count == 0)
        {
            return null;
        }

        var parts = new List<string>();
        foreach (var (key, value) in Environment.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            var upper = key.ToUpperInvariant();
            if (upper.Contains("KEY", StringComparison.Ordinal)
                || upper.Contains("TOKEN", StringComparison.Ordinal)
                || upper.Contains("SECRET", StringComparison.Ordinal)
                || upper.Contains("PASS", StringComparison.Ordinal))
            {
                continue;
            }

            if (!includeDeviceSelectors && upper is "HIP_VISIBLE_DEVICES" or "CUDA_VISIBLE_DEVICES" or "GGML_VK_VISIBLE_DEVICES" or "ONEAPI_DEVICE_SELECTOR")
            {
                continue;
            }

            parts.Add($"{key}={value}");
        }

        return parts.Count == 0 ? null : string.Join(' ', parts);
    }
}

/// <summary>Manual runtime identity entered by the user (CLI --backend/--engine, GUI fields).</summary>
public sealed class RuntimeOverride
{
    public string? Engine { get; init; }
    public string? EngineVersion { get; init; }
    public string? Backend { get; init; }
    public string? RuntimeLabel { get; init; }

    public bool IsEmpty => string.IsNullOrWhiteSpace(Engine) && string.IsNullOrWhiteSpace(EngineVersion)
                           && string.IsNullOrWhiteSpace(Backend) && string.IsNullOrWhiteSpace(RuntimeLabel);
}

/// <summary>Canonical backend/engine vocabulary shared by the probe, the archive, and the comparison.</summary>
public static partial class RuntimeKeys
{
    public static readonly IReadOnlyList<string> KnownBackends = ["vulkan", "hip", "cuda", "sycl", "metal", "opencl", "cpu"];

    /// <summary>Maps free-form backend names (ROCm, Vulkan0, ggml-cuda, "HIP") to the canonical token.</summary>
    public static string NormalizeBackend(string? value)
    {
        var text = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (text.Length == 0)
        {
            return ServerRuntimeInfo.UnknownValue;
        }

        if (text.Contains("vulkan") || text == "vk" || text.StartsWith("vk", StringComparison.Ordinal) && text.Length <= 4)
        {
            return "vulkan";
        }

        if (text.Contains("hip") || text.Contains("rocm") || text.Contains("amdgpu"))
        {
            return "hip";
        }

        if (text.Contains("cuda") || text.Contains("nvidia") || text.Contains("cublas"))
        {
            return "cuda";
        }

        if (text.Contains("sycl") || text.Contains("oneapi") || text.Contains("level-zero") || text.Contains("levelzero"))
        {
            return "sycl";
        }

        if (text.Contains("metal"))
        {
            return "metal";
        }

        if (text.Contains("opencl") || text.Contains("clblast"))
        {
            return "opencl";
        }

        if (text == "cpu" || text.Contains("cpu") || text.Contains("blas") || text.Contains("avx"))
        {
            return "cpu";
        }

        return ServerRuntimeInfo.UnknownValue;
    }

    public static string NormalizeEngine(string? value)
    {
        var text = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (text.Length == 0)
        {
            return ServerRuntimeInfo.UnknownValue;
        }

        if (text.Contains("llama") || text == "llamacpp" || text.Contains("ggml"))
        {
            return "llama.cpp";
        }

        if (text.Contains("vllm"))
        {
            return "vllm";
        }

        if (text.Contains("sglang"))
        {
            return "sglang";
        }

        if (text.Contains("ollama"))
        {
            return "ollama";
        }

        if (text.Contains("lmstudio") || text.Contains("lm studio") || text.Contains("lm-studio"))
        {
            return "lmstudio";
        }

        if (text.Contains("kobold"))
        {
            return "koboldcpp";
        }

        if (text.Contains("autotuner"))
        {
            return "autotuner-gateway";
        }

        return text;
    }

    public static string DisplayBackend(string? backend)
        => string.Equals(backend?.Trim(), "mixed", StringComparison.OrdinalIgnoreCase)
            ? "gemischt"
            : NormalizeBackend(backend) switch
            {
                "vulkan" => "Vulkan",
                "hip" => "HIP/ROCm",
                "cuda" => "CUDA",
                "sycl" => "SYCL",
                "metal" => "Metal",
                "opencl" => "OpenCL",
                "cpu" => "CPU",
                _ => "unbekannt"
            };

    public static string Build(string? engine, string? backend, string? engineVersion)
    {
        var e = NormalizeEngine(engine);
        var b = NormalizeBackend(backend);
        var v = string.IsNullOrWhiteSpace(engineVersion) ? ServerRuntimeInfo.UnknownValue : engineVersion.Trim();
        return $"{e}/{b}/{v}";
    }

    public static string DisplayLabel(string? engine, string? backend, string? engineVersion, string? runtimeLabel = null)
    {
        if (!string.IsNullOrWhiteSpace(runtimeLabel))
        {
            return runtimeLabel.Trim();
        }

        var e = NormalizeEngine(engine);
        var b = DisplayBackend(backend);
        var v = string.IsNullOrWhiteSpace(engineVersion) ? string.Empty : " " + ShortBuild(engineVersion);
        return e == ServerRuntimeInfo.UnknownValue && b == "unbekannt" ? "Runtime unbekannt" : $"{e}{v} · {b}";
    }

    /// <summary>"b10786-0f3a71be1" → "b10786"; other version strings are returned unchanged.</summary>
    public static string ShortBuild(string engineVersion)
    {
        var match = BuildNumberRegex().Match(engineVersion ?? string.Empty);
        return match.Success ? match.Value : (engineVersion ?? string.Empty).Trim();
    }

    /// <summary>Guesses the backend from a llama-server binary path such as <c>...\b10786_vulkan_llama.cpp\...</c>.</summary>
    public static string BackendFromPath(string? path)
    {
        var text = (path ?? string.Empty).Replace('\\', '/').ToLowerInvariant();
        if (text.Length == 0)
        {
            return ServerRuntimeInfo.UnknownValue;
        }

        // Look at directory segments only; the file name (llama-server.exe) carries no backend.
        var segments = text.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments.Reverse())
        {
            if (segment.Contains("vulkan") || Regex.IsMatch(segment, @"(^|[_\-.])vk([_\-.]|$)"))
            {
                return "vulkan";
            }

            if (Regex.IsMatch(segment, @"(^|[_\-.])(hip|rocm)([_\-.]|$)") || segment.Contains("hipblas"))
            {
                return "hip";
            }

            if (segment.Contains("cuda") || Regex.IsMatch(segment, @"(^|[_\-.])cu\d{2,3}([_\-.]|$)"))
            {
                return "cuda";
            }

            if (segment.Contains("sycl") || segment.Contains("oneapi"))
            {
                return "sycl";
            }

            if (segment.Contains("metal"))
            {
                return "metal";
            }

            if (segment.Contains("opencl"))
            {
                return "opencl";
            }

            if (Regex.IsMatch(segment, @"(^|[_\-.])(cpu|avx2|avx512|openblas)([_\-.]|$)"))
            {
                return "cpu";
            }
        }

        return ServerRuntimeInfo.UnknownValue;
    }

    /// <summary>
    /// Classifies a loaded module (DLL / shared object) name. GPU backends outrank the CPU
    /// backend because every llama.cpp process also loads ggml-cpu.
    /// </summary>
    public static string BackendFromModuleName(string? moduleName)
    {
        var name = Path.GetFileName((moduleName ?? string.Empty).Replace('\\', '/')).ToLowerInvariant();
        if (name.Length == 0)
        {
            return ServerRuntimeInfo.UnknownValue;
        }

        if (name.StartsWith("ggml-vulkan", StringComparison.Ordinal) || name.StartsWith("vulkan-1", StringComparison.Ordinal) || name.StartsWith("libvulkan", StringComparison.Ordinal))
        {
            return "vulkan";
        }

        if (name.StartsWith("ggml-hip", StringComparison.Ordinal) || name.StartsWith("amdhip64", StringComparison.Ordinal) || name.StartsWith("libamdhip64", StringComparison.Ordinal)
            || name.StartsWith("rocblas", StringComparison.Ordinal) || name.StartsWith("hipblas", StringComparison.Ordinal) || name.StartsWith("librocblas", StringComparison.Ordinal))
        {
            return "hip";
        }

        if (name.StartsWith("ggml-cuda", StringComparison.Ordinal) || name.StartsWith("nvcuda", StringComparison.Ordinal) || name.StartsWith("libcuda", StringComparison.Ordinal)
            || name.StartsWith("cudart", StringComparison.Ordinal) || name.StartsWith("libcudart", StringComparison.Ordinal) || name.StartsWith("cublas", StringComparison.Ordinal))
        {
            return "cuda";
        }

        if (name.StartsWith("ggml-sycl", StringComparison.Ordinal) || name.StartsWith("sycl", StringComparison.Ordinal) || name.StartsWith("libsycl", StringComparison.Ordinal)
            || name.StartsWith("ze_loader", StringComparison.Ordinal) || name.StartsWith("libze_loader", StringComparison.Ordinal))
        {
            return "sycl";
        }

        if (name.StartsWith("ggml-metal", StringComparison.Ordinal))
        {
            return "metal";
        }

        if (name.StartsWith("ggml-opencl", StringComparison.Ordinal) || name == "opencl.dll" || name.StartsWith("libopencl", StringComparison.Ordinal))
        {
            return "opencl";
        }

        if (name.StartsWith("ggml-cpu", StringComparison.Ordinal) || name.StartsWith("ggml-blas", StringComparison.Ordinal))
        {
            return "cpu";
        }

        return ServerRuntimeInfo.UnknownValue;
    }

    public static int BackendPriority(string backend) => NormalizeBackend(backend) switch
    {
        "cuda" => 6,
        "hip" => 5,
        "vulkan" => 4,
        "sycl" => 3,
        "metal" => 3,
        "opencl" => 2,
        "cpu" => 1,
        _ => 0
    };

    [GeneratedRegex(@"\bb\d{3,6}\b", RegexOptions.IgnoreCase)]
    private static partial Regex BuildNumberRegex();
}
