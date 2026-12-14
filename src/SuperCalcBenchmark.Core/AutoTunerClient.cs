using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SuperCalcBenchmark.Core;

/// <summary>Where the AutoTuner endpoint and token came from.</summary>
public sealed class AutoTunerConnection
{
    public string BaseUrl { get; init; } = "http://127.0.0.1:1233";
    public string Token { get; init; } = string.Empty;
    public string Source { get; init; } = "manual";
    public string? Version { get; init; }
    public string? SidecarPath { get; init; }

    public bool HasToken => !string.IsNullOrWhiteSpace(Token);
}

/// <summary>
/// Locates the AutoTuner control API: explicit values win, then the environment
/// (<c>AUTOTUNER_API_URL</c>/<c>AUTOTUNER_API_KEY</c> or
/// <c>AUTOTUNER_CONTROL_API_PORT</c>/<c>AUTOTUNER_CONTROL_API_KEY</c>), then the sidecar file
/// the AutoTuner writes while its API is enabled (<c>&lt;home&gt;/.autotuner/control_api.json</c>,
/// or <c>AUTOTUNER_DATA_DIR/control_api.json</c>).
/// </summary>
public static class AutoTunerDiscovery
{
    public const string UrlEnvironmentVariable = "AUTOTUNER_API_URL";
    public const string KeyEnvironmentVariable = "AUTOTUNER_API_KEY";
    public const string ControlPortEnvironmentVariable = "AUTOTUNER_CONTROL_API_PORT";
    public const string ControlKeyEnvironmentVariable = "AUTOTUNER_CONTROL_API_KEY";
    public const string ControlEnabledEnvironmentVariable = "AUTOTUNER_CONTROL_API_ENABLED";
    public const string DataDirEnvironmentVariable = "AUTOTUNER_DATA_DIR";
    public const string SidecarFileName = "control_api.json";
    private const long MaxSidecarBytes = 64 * 1024;

    public static string DefaultSidecarPath
    {
        get
        {
            var dataDir = Environment.GetEnvironmentVariable(DataDirEnvironmentVariable);
            if (string.IsNullOrWhiteSpace(dataDir))
            {
                dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".autotuner");
            }

            return Path.Combine(dataDir, SidecarFileName);
        }
    }

    /// <summary>Trims trailing slashes and strips a trailing <c>/v1</c> OpenAI suffix so control endpoints resolve cleanly.</summary>
    public static string NormalizeBaseUrl(string url)
    {
        var trimmed = (url ?? string.Empty).Trim().TrimEnd('/');
        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^3].TrimEnd('/');
        }

        return trimmed;
    }

    public static AutoTunerConnection? Discover(string? manualUrl = null, string? manualToken = null, string? sidecarPath = null)
    {
        var hasManual = !string.IsNullOrWhiteSpace(manualUrl) || !string.IsNullOrWhiteSpace(manualToken);
        var envEnabled = ParseEnvBool(Environment.GetEnvironmentVariable(ControlEnabledEnvironmentVariable));
        if (!hasManual && envEnabled == false)
        {
            return null;
        }

        var envUrl = Environment.GetEnvironmentVariable(UrlEnvironmentVariable);
        var envPortRaw = Environment.GetEnvironmentVariable(ControlPortEnvironmentVariable);
        var envPortUrl = int.TryParse(envPortRaw?.Trim(), out var envPort) && envPort is >= 1024 and <= 65535
            ? $"http://127.0.0.1:{envPort}"
            : null;
        var envKey = FirstNonEmpty(
            Environment.GetEnvironmentVariable(KeyEnvironmentVariable),
            Environment.GetEnvironmentVariable(ControlKeyEnvironmentVariable));
        var sidecar = ReadSidecar(sidecarPath ?? DefaultSidecarPath);

        var url = FirstNonEmpty(manualUrl, envUrl, envPortUrl, sidecar?.BaseUrl);
        var token = FirstNonEmpty(manualToken, envKey, sidecar?.Token);
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var source = hasManual
            ? "manual"
            : !string.IsNullOrWhiteSpace(envUrl) || !string.IsNullOrWhiteSpace(envPortUrl) || !string.IsNullOrWhiteSpace(envKey)
                ? "environment"
                : "sidecar";

        return new AutoTunerConnection
        {
            BaseUrl = NormalizeBaseUrl(url),
            Token = token ?? string.Empty,
            Source = source,
            Version = sidecar?.Version,
            SidecarPath = sidecar?.Path
        };
    }

    private static bool? ParseEnvBool(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "1" or "true" or "yes" or "on" => true,
            "0" or "false" or "no" or "off" => false,
            _ => null
        };
    }

    public sealed class Sidecar
    {
        public string? BaseUrl { get; init; }
        public string? Token { get; init; }
        public string? Version { get; init; }
        public bool Enabled { get; init; }
        public string Path { get; init; } = string.Empty;
    }

    public static Sidecar? ReadSidecar(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return null;
            }

            if (new FileInfo(path).Length > MaxSidecarBytes)
            {
                return null;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (root.TryGetProperty("schema", out var schemaElement) && schemaElement.TryGetInt32(out var schema) && schema != 1)
            {
                return null;
            }

            var enabled = root.TryGetProperty("enabled", out var enabledElement) && enabledElement.ValueKind == JsonValueKind.True;
            var baseUrl = root.TryGetProperty("base_url", out var urlElement) && urlElement.ValueKind == JsonValueKind.String ? urlElement.GetString() : null;
            if (string.IsNullOrWhiteSpace(baseUrl) && root.TryGetProperty("port", out var portElement) && portElement.TryGetInt32(out var port))
            {
                baseUrl = $"http://127.0.0.1:{port}";
            }

            return new Sidecar
            {
                Enabled = enabled,
                BaseUrl = enabled && !string.IsNullOrWhiteSpace(baseUrl) ? NormalizeBaseUrl(baseUrl) : null,
                Token = enabled && root.TryGetProperty("token", out var tokenElement) && tokenElement.ValueKind == JsonValueKind.String ? tokenElement.GetString() : null,
                Version = root.TryGetProperty("version", out var versionElement) && versionElement.ValueKind == JsonValueKind.String ? versionElement.GetString() : null,
                Path = path
            };
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim();
}

public sealed class AutoTunerApiException : Exception
{
    public AutoTunerApiException(string message, int status, string code) : base(message)
    {
        Status = status;
        Code = code;
    }

    public int Status { get; }
    public string Code { get; }

    /// <summary>Transient states worth retrying: the tuner is busy or still detecting hardware.</summary>
    public bool IsRetryable => Code is "autotuner_busy" or "model_busy" or "hardware_pending" || Status == 503 && Code != "shutting_down";
}

public sealed class AutoTunerHealth
{
    [JsonPropertyName("status")] public string Status { get; init; } = string.Empty;
    [JsonPropertyName("service")] public string Service { get; init; } = string.Empty;
    [JsonPropertyName("version")] public string Version { get; init; } = string.Empty;
}

public sealed class AutoTunerModel
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
    [JsonPropertyName("context_window")] public int ContextWindow { get; init; }
    [JsonPropertyName("max_tokens")] public int MaxTokens { get; init; }
    [JsonPropertyName("reasoning")] public bool Reasoning { get; init; }
    [JsonPropertyName("runnable")] public bool Runnable { get; init; } = true;
    [JsonPropertyName("unavailable_reason")] public string UnavailableReason { get; init; } = string.Empty;
    [JsonPropertyName("default_runtime_id")] public string? DefaultRuntimeId { get; init; }
    [JsonPropertyName("quant")] public string? Quant { get; init; }
    [JsonPropertyName("params_b")] public double? ParamsB { get; init; }
    [JsonPropertyName("size_bytes")] public long? SizeBytes { get; init; }
    [JsonPropertyName("family")] public string? Family { get; init; }
    [JsonPropertyName("architecture")] public string? Architecture { get; init; }
    [JsonPropertyName("input")] public List<string>? Input { get; init; }
    [JsonPropertyName("is_moe")] public bool IsMoe { get; init; }
    [JsonPropertyName("expert_count")] public int? ExpertCount { get; init; }
    [JsonPropertyName("expert_used_count_default")] public int? ExpertUsedCountDefault { get; init; }
    [JsonPropertyName("expert_used_count_overridable")] public bool ExpertUsedCountOverridable { get; init; }
    [JsonPropertyName("indexer_top_k_default")] public int? IndexerTopKDefault { get; init; }
    [JsonPropertyName("indexer_kpool")] public int? IndexerKpool { get; init; }
    [JsonPropertyName("available_loras")] public List<AutoTunerLoraAdapter>? AvailableLoras { get; init; }
    [JsonPropertyName("lora_count")] public int? LoraCount { get; init; }

    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? Id : Name;
}

public sealed class AutoTunerRuntime
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("label")] public string Label { get; init; } = string.Empty;
    [JsonPropertyName("server_binary")] public string? ServerBinary { get; init; }
    [JsonPropertyName("backend")] public string Backend { get; init; } = ServerRuntimeInfo.UnknownValue;
    [JsonPropertyName("build")] public string? Build { get; init; }
    [JsonPropertyName("build_number")] public int? BuildNumber { get; init; }
    [JsonPropertyName("build_info")] public string? BuildInfo { get; init; }
    [JsonPropertyName("is_default")] public bool IsDefault { get; init; }
    [JsonPropertyName("available")] public bool Available { get; init; } = true;
    [JsonPropertyName("unavailable_reason")] public string UnavailableReason { get; init; } = string.Empty;

    [JsonIgnore]
    public string DisplayLabel => string.IsNullOrWhiteSpace(Label) ? Id : Label;
}

public sealed class AutoTunerLoraAdapter
{
    [JsonPropertyName("id")] public int? Id { get; init; }
    [JsonPropertyName("path")] public string? Path { get; init; }
    [JsonPropertyName("filename")] public string? FileName { get; init; }
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("scale")] public double? Scale { get; init; }
    [JsonPropertyName("active")] public bool? Active { get; init; }
    [JsonPropertyName("enabled")] public bool? Enabled { get; init; }
    [JsonPropertyName("alpha")] public double? Alpha { get; init; }
    [JsonPropertyName("rank")] public int? Rank { get; init; }
    [JsonPropertyName("dtype")] public string? Dtype { get; init; }
    [JsonPropertyName("architecture")] public string? Architecture { get; init; }
    [JsonPropertyName("base_model")] public string? BaseModel { get; init; }
    [JsonPropertyName("tensor_count")] public int? TensorCount { get; init; }
    [JsonPropertyName("size_bytes")] public long? SizeBytes { get; init; }
}

public sealed class AutoTunerLoraSnapshot
{
    [JsonPropertyName("model_id")] public string? ModelId { get; init; }
    [JsonPropertyName("backend_url")] public string? BackendUrl { get; init; }
    [JsonPropertyName("adapters")] public List<AutoTunerLoraAdapter> Adapters { get; init; } = [];
    [JsonPropertyName("count")] public int Count { get; init; }
    [JsonPropertyName("active_count")] public int ActiveCount { get; init; }
}

public sealed class AutoTunerStatusModel
{
    [JsonPropertyName("id")] public string? Id { get; init; }
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("path")] public string? Path { get; init; }
    [JsonPropertyName("quant")] public string? Quant { get; init; }
    [JsonPropertyName("ftype")] public string? Ftype { get; init; }
    [JsonPropertyName("params_b")] public double? ParamsB { get; init; }
    [JsonPropertyName("size_bytes")] public long? SizeBytes { get; init; }
    [JsonPropertyName("architecture")] public string? Architecture { get; init; }
    [JsonPropertyName("draft_model_path")] public string? DraftModelPath { get; init; }
    [JsonPropertyName("mmproj_path")] public string? MmProjPath { get; init; }
    [JsonPropertyName("ple_shard_path")] public string? PleShardPath { get; init; }
    [JsonPropertyName("engram_quant")] public string? EngramQuant { get; init; }
    [JsonPropertyName("engram_source")] public string? EngramSource { get; init; }
    [JsonPropertyName("engram_file")] public string? EngramFile { get; init; }
    [JsonPropertyName("lora_adapters")] public List<AutoTunerLoraAdapter>? LoraAdapters { get; init; }
    [JsonPropertyName("profile")] public string? Profile { get; init; }
    [JsonPropertyName("profile_file")] public string? ProfileFile { get; init; }
}

public sealed class AutoTunerMemoryPool
{
    [JsonPropertyName("total_used_gb")] public double? TotalUsedGb { get; init; }
    [JsonPropertyName("free_capacity_gb")] public double? FreeCapacityGb { get; init; }
    [JsonPropertyName("hardware_total_gb")] public double? HardwareTotalGb { get; init; }
    [JsonPropertyName("headroom_gb")] public double? HeadroomGb { get; init; }
    [JsonPropertyName("overflow")] public bool? Overflow { get; init; }
}

public sealed class AutoTunerMemoryBreakdown
{
    [JsonPropertyName("unified_memory")] public bool UnifiedMemory { get; init; }
    [JsonPropertyName("vram")] public AutoTunerMemoryPool? Vram { get; init; }
    [JsonPropertyName("ram")] public AutoTunerMemoryPool? Ram { get; init; }
    [JsonPropertyName("unified_total_used_gb")] public double? UnifiedTotalUsedGb { get; init; }
    [JsonPropertyName("unified_capacity_gb")] public double? UnifiedCapacityGb { get; init; }
    [JsonPropertyName("disk_backed_moe_gb")] public double? DiskBackedMoeGb { get; init; }

    public string FormatSummary()
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string Fmt(double? value) => value.HasValue ? value.Value.ToString("0.0", inv) : "?";
        var parts = new List<string>();
        if (UnifiedMemory && UnifiedTotalUsedGb.HasValue)
        {
            var overflow = Vram?.Overflow == true || Ram?.Overflow == true ? " [OVERFLOW]" : string.Empty;
            parts.Add($"Unified {Fmt(UnifiedTotalUsedGb)}/{Fmt(UnifiedCapacityGb)} GB{overflow}");
        }
        else
        {
            if (Vram?.TotalUsedGb is double vramUsed)
            {
                var cap = Vram.FreeCapacityGb ?? Vram.HardwareTotalGb;
                parts.Add($"VRAM {Fmt(vramUsed)}/{Fmt(cap)} GB{(Vram.Overflow == true ? " [OVERFLOW]" : string.Empty)}");
            }

            if (Ram?.TotalUsedGb is > 0)
            {
                var cap = Ram.FreeCapacityGb ?? Ram.HardwareTotalGb;
                parts.Add($"RAM {Fmt(Ram.TotalUsedGb)}/{Fmt(cap)} GB{(Ram.Overflow == true ? " [OVERFLOW]" : string.Empty)}");
            }
        }

        if (DiskBackedMoeGb is > 0)
        {
            parts.Add($"SSD-MoE {Fmt(DiskBackedMoeGb)} GB");
        }

        return string.Join(" · ", parts);
    }
}

public sealed class AutoTunerLaunch
{
    [JsonPropertyName("ctx_size")] public int? CtxSize { get; init; }
    [JsonPropertyName("gpu_layers")] public int? GpuLayers { get; init; }
    [JsonPropertyName("threads")] public int? Threads { get; init; }
    [JsonPropertyName("batch_threads")] public int? BatchThreads { get; init; }
    [JsonPropertyName("batch")] public int? Batch { get; init; }
    [JsonPropertyName("ubatch")] public int? UBatch { get; init; }
    [JsonPropertyName("kv_type_k")] public string? KvTypeK { get; init; }
    [JsonPropertyName("kv_type_v")] public string? KvTypeV { get; init; }
    [JsonPropertyName("flash_attention")] public string? FlashAttention { get; init; }
    [JsonPropertyName("spec_type")] public string? SpecType { get; init; }
    [JsonPropertyName("draft_n_max")] public int? DraftNMax { get; init; }
    [JsonPropertyName("draft_n_min")] public int? DraftNMin { get; init; }
    [JsonPropertyName("draft_ngl")] public int? DraftGpuLayers { get; init; }
    [JsonPropertyName("draft_p_min")] public double? DraftPMin { get; init; }
    [JsonPropertyName("ple_shard")] public string? PleShard { get; init; }
    [JsonPropertyName("lora_adapters")] public List<AutoTunerLoraAdapter>? LoraAdapters { get; init; }
    [JsonPropertyName("lora_init_without_apply")] public bool? LoraInitWithoutApply { get; init; }
    [JsonPropertyName("main_gpu")] public int? MainGpu { get; init; }
    [JsonPropertyName("tensor_split")] public string? TensorSplit { get; init; }
    [JsonPropertyName("parallel")] public int? Parallel { get; init; }
    [JsonPropertyName("thinking")] public bool? Thinking { get; init; }
    [JsonPropertyName("reasoning_effort")] public string? ReasoningEffort { get; init; }
    [JsonPropertyName("reasoning_budget")] public int? ReasoningBudget { get; init; }
    [JsonPropertyName("reasoning_budget_message")] public string? ReasoningBudgetMessage { get; init; }
    [JsonPropertyName("reasoning_format")] public string? ReasoningFormat { get; init; }
    [JsonPropertyName("reasoning_preserve")] public bool? ReasoningPreserve { get; init; }
    [JsonPropertyName("profile")] public string? Profile { get; init; }
    [JsonPropertyName("performance_target")] public string? PerformanceTarget { get; init; }
    [JsonPropertyName("mode")] public string? Mode { get; init; }
    [JsonPropertyName("load_mode")] public string? LoadMode { get; init; }
    [JsonPropertyName("n_cpu_moe")] public int? NCpuMoe { get; init; }
    [JsonPropertyName("port")] public int? Port { get; init; }
    [JsonPropertyName("expert_used_count")] public int? ExpertUsedCount { get; init; }
    [JsonPropertyName("expert_used_count_default")] public int? ExpertUsedCountDefault { get; init; }
    [JsonPropertyName("indexer_top_k")] public int? IndexerTopK { get; init; }
    [JsonPropertyName("indexer_top_k_default")] public int? IndexerTopKDefault { get; init; }
    [JsonPropertyName("indexer_kpool")] public int? IndexerKpool { get; init; }
    [JsonPropertyName("yarn_attn_factor")] public double? YarnAttnFactor { get; init; }
    [JsonPropertyName("moe_cache_mib")] public int? MoeCacheMib { get; init; }
    [JsonPropertyName("moe_cache_host_mib")] public int? MoeCacheHostMib { get; init; }
    [JsonPropertyName("moe_cache_cpu_share")] public double? MoeCacheCpuShare { get; init; }
    [JsonPropertyName("swa_full")] public bool? SwaFull { get; init; }
    [JsonPropertyName("backend_sampling")] public bool? BackendSampling { get; init; }
    [JsonPropertyName("kv_unified")] public string? KvUnified { get; init; }
    [JsonPropertyName("chat_agent")] public string? ChatAgent { get; init; }
    [JsonPropertyName("no_warmup")] public bool? NoWarmup { get; init; }
    [JsonPropertyName("sleep_idle_seconds")] public int? SleepIdleSeconds { get; init; }
    [JsonPropertyName("rope_scaling")] public bool? RopeScaling { get; init; }
    [JsonPropertyName("rope_scale_factor")] public double? RopeScaleFactor { get; init; }
    [JsonPropertyName("sampling")] public Dictionary<string, JsonElement>? Sampling { get; init; }
}

public sealed class AutoTunerDevice
{
    [JsonPropertyName("index")] public int? Index { get; init; }
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("vendor")] public string? Vendor { get; init; }
    [JsonPropertyName("backend")] public string? Backend { get; init; }
    [JsonPropertyName("device")] public string? Device { get; init; }
    [JsonPropertyName("vram_mb")] public long? VramMb { get; init; }
    [JsonPropertyName("free_vram_mb")] public long? FreeVramMb { get; init; }
}

public sealed class AutoTunerSettingsSnapshot
{
    [JsonPropertyName("model_id")] public string ModelId { get; init; } = string.Empty;
    [JsonPropertyName("model_name")] public string? ModelName { get; init; }
    [JsonPropertyName("architecture")] public string? Architecture { get; init; }
    [JsonPropertyName("profile")] public string? Profile { get; init; }
    [JsonPropertyName("runtime_id")] public string? RuntimeId { get; init; }
    [JsonPropertyName("performance_target")] public string? PerformanceTarget { get; init; }
    [JsonPropertyName("profile_slot")] public string? ProfileSlot { get; init; }
    [JsonPropertyName("mode")] public string? Mode { get; init; }
    [JsonPropertyName("pins")] public Dictionary<string, JsonElement>? Pins { get; init; }
    [JsonPropertyName("values")] public Dictionary<string, JsonElement>? Values { get; init; }
    [JsonPropertyName("launch_options")] public Dictionary<string, JsonElement>? LaunchOptions { get; init; }
    [JsonPropertyName("memory")] public AutoTunerMemoryBreakdown? Memory { get; init; }
    [JsonPropertyName("capabilities")] public Dictionary<string, JsonElement>? Capabilities { get; init; }
    [JsonPropertyName("command_preview")] public List<string>? CommandPreview { get; init; }
    [JsonPropertyName("restarted")] public bool? Restarted { get; init; }
    [JsonPropertyName("status")] public AutoTunerStatus? Status { get; init; }
}

public sealed class AutoTunerStatus
{
    [JsonPropertyName("status")] public string Status { get; init; } = "idle";
    [JsonPropertyName("active_model")] public string? ActiveModel { get; init; }
    [JsonPropertyName("loading_model")] public string? LoadingModel { get; init; }
    [JsonPropertyName("active_since")] public double? ActiveSince { get; init; }
    [JsonPropertyName("inflight_requests")] public int InflightRequests { get; init; }
    [JsonPropertyName("endpoint")] public string? Endpoint { get; init; }
    [JsonPropertyName("ready")] public bool? Ready { get; init; }
    [JsonPropertyName("managed_by")] public string? ManagedBy { get; init; }
    [JsonPropertyName("backend_url")] public string? BackendUrl { get; init; }
    [JsonPropertyName("alias")] public string? Alias { get; init; }
    [JsonPropertyName("backend_api_key")] public string? BackendApiKey { get; init; }
    [JsonPropertyName("pid")] public int? Pid { get; init; }
    [JsonPropertyName("active_runtime")] public string? ActiveRuntime { get; init; }
    [JsonPropertyName("default_runtime_id")] public string? DefaultRuntimeId { get; init; }
    [JsonPropertyName("log_path")] public string? LogPath { get; init; }
    [JsonPropertyName("runtime")] public AutoTunerRuntime? Runtime { get; init; }
    [JsonPropertyName("model")] public AutoTunerStatusModel? Model { get; init; }
    [JsonPropertyName("launch")] public AutoTunerLaunch? Launch { get; init; }
    [JsonPropertyName("memory")] public AutoTunerMemoryBreakdown? Memory { get; init; }
    [JsonPropertyName("devices")] public List<AutoTunerDevice>? Devices { get; init; } = [];
    [JsonPropertyName("env")] public Dictionary<string, string>? Environment { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonPropertyName("command_line")] public List<string>? CommandLine { get; init; } = [];

    [JsonIgnore]
    public bool IsReady => Ready ?? string.Equals(Status, "ready", StringComparison.OrdinalIgnoreCase);

    /// <summary>Converts the AutoTuner view of the active server into the archive runtime identity.</summary>
    public ServerRuntimeInfo ToRuntimeInfo(string? autoTunerVersion)
    {
        var runtime = Runtime;
        var backend = RuntimeKeys.NormalizeBackend(runtime?.Backend);
        if (backend == ServerRuntimeInfo.UnknownValue && !string.IsNullOrWhiteSpace(runtime?.ServerBinary))
        {
            backend = RuntimeKeys.BackendFromPath(runtime.ServerBinary);
        }

        if (backend == ServerRuntimeInfo.UnknownValue && !string.IsNullOrWhiteSpace(runtime?.Label))
        {
            backend = RuntimeKeys.NormalizeBackend(runtime.Label);
        }

        var devices = Devices ?? [];
        var commandLine = CommandLine ?? [];
        var environment = Environment is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(Environment, StringComparer.OrdinalIgnoreCase);

        // AutoTuner v5.7.3+ always populates reasoning_effort ("auto"), reasoning_format ("auto"),
        // and reasoning_budget (-1 = unlimited) in status.launch. Normalize those sentinels so they
        // never shadow launch.thinking == false or direct CLI / /props observations.
        var normalizedEffort = NormalizeAutoSentinel(Launch?.ReasoningEffort);
        var reasoningEffort = normalizedEffort ?? (Launch?.Thinking == false ? "off" : null);
        var reasoningFormat = NormalizeAutoSentinel(Launch?.ReasoningFormat);
        int? reasoningBudget = Launch?.ReasoningBudget is >= 0 ? Launch.ReasoningBudget : null;

        var rawLoras = Model?.LoraAdapters ?? Launch?.LoraAdapters;
        List<LoraAdapterMetadata>? mappedLoras = null;
        if (rawLoras is { Count: > 0 })
        {
            mappedLoras = rawLoras.Select((a, idx) =>
            {
                var scale = a.Scale ?? 0.0;
                var fileName = !string.IsNullOrWhiteSpace(a.FileName)
                    ? a.FileName
                    : (!string.IsNullOrWhiteSpace(a.Path) ? System.IO.Path.GetFileName(a.Path) : null);
                var name = !string.IsNullOrWhiteSpace(a.Name)
                    ? a.Name
                    : (!string.IsNullOrWhiteSpace(fileName) ? System.IO.Path.GetFileNameWithoutExtension(fileName) : $"adapter-{a.Id ?? idx}");
                return new LoraAdapterMetadata
                {
                    Id = a.Id ?? idx,
                    Name = name,
                    FileName = fileName,
                    Path = a.Path,
                    Scale = Math.Round(scale, 4),
                    Active = a.Active ?? (Math.Abs(scale) > 1e-9),
                    Alpha = a.Alpha,
                    Rank = a.Rank,
                    Dtype = a.Dtype,
                    Architecture = a.Architecture,
                    SizeBytes = a.SizeBytes
                };
            }).ToList();
        }

        var pleShard = !string.IsNullOrWhiteSpace(Model?.PleShardPath) ? Model.PleShardPath : Launch?.PleShard;
        var parsedCmd = commandLine.Count == 0 ? null : ServerRuntimeProbe.ParseLlamaServerArguments(commandLine);

        return new ServerRuntimeInfo
        {
            Engine = "llama.cpp",
            EngineVersion = string.IsNullOrWhiteSpace(runtime?.BuildInfo) ? runtime?.Build : runtime.BuildInfo,
            Backend = backend,
            BackendSource = backend == ServerRuntimeInfo.UnknownValue ? ServerRuntimeInfo.UnknownValue : "autotuner",
            BackendDetail = runtime?.Label,
            Devices = devices.Where(d => !string.IsNullOrWhiteSpace(d.Name)).Select(d => d.VramMb is > 0 ? $"{d.Name} ({d.VramMb} MB)" : d.Name!).ToList(),
            ServerBinary = runtime?.ServerBinary,
            RuntimeLabel = runtime?.Label,
            ProcessId = Pid,
            CommandLine = commandLine.Count == 0 ? null : LocalProcessInspector.Redact(string.Join(' ', commandLine.Select(a => a.Contains(' ') || a.Contains('"') || a.Contains('\t') ? "\"" + a.Replace("\"", "\\\"") + "\"" : a))),
            ChatTemplateKwargs = parsedCmd?.ChatTemplateKwargs,
            ModelPath = Model?.Path,
            ModelAlias = Alias,
            ModelFtype = !string.IsNullOrWhiteSpace(Model?.Ftype) ? Model.Ftype : Model?.Quant,
            ContextSize = Launch?.CtxSize,
            GpuLayers = Launch?.GpuLayers,
            Threads = Launch?.Threads,
            BatchThreads = Launch?.BatchThreads,
            BatchSize = Launch?.Batch,
            UBatchSize = Launch?.UBatch,
            Parallel = Launch?.Parallel,
            KvTypeK = Launch?.KvTypeK,
            KvTypeV = Launch?.KvTypeV,
            FlashAttention = Launch?.FlashAttention,
            SpecType = Launch?.SpecType,
            DrafterMode = DrafterClassifier.Classify(Launch?.SpecType, Model?.DraftModelPath),
            DraftNMax = Launch?.DraftNMax is > 0 ? Launch.DraftNMax : null,
            DraftNMin = Launch?.DraftNMin is > 0 ? Launch.DraftNMin : null,
            DraftGpuLayers = Launch?.DraftGpuLayers,
            DraftPMin = Launch?.DraftPMin,
            PleShard = pleShard,
            EngramQuant = Model?.EngramQuant,
            EngramSource = Model?.EngramSource,
            EngramFile = Model?.EngramFile,
            LoraAdapters = mappedLoras,
            LoraInitWithoutApply = Launch?.LoraInitWithoutApply,
            ReasoningEffort = reasoningEffort,
            ReasoningBudget = reasoningBudget,
            ReasoningFormat = reasoningFormat,
            ReasoningPreserve = Launch?.ReasoningPreserve,
            ReasoningBudgetMessage = string.IsNullOrWhiteSpace(Launch?.ReasoningBudgetMessage) ? null : Launch.ReasoningBudgetMessage.Trim(),
            ExpertUsedCount = Launch?.ExpertUsedCount is > 0 ? Launch.ExpertUsedCount : null,
            IndexerTopK = Launch?.IndexerTopK is > 0 ? Launch.IndexerTopK : null,
            YarnAttnFactor = Launch?.YarnAttnFactor is > 0 ? Launch.YarnAttnFactor : null,
            LoadMode = NormalizeAutoSentinel(Launch?.LoadMode),
            NCpuMoe = Launch?.NCpuMoe is > 0 ? Launch.NCpuMoe : null,
            MoeCacheMib = Launch?.MoeCacheMib is > 0 ? Launch.MoeCacheMib : null,
            MoeCacheHostMib = Launch?.MoeCacheHostMib is > 0 ? Launch.MoeCacheHostMib : null,
            SamplerSettings = FormatSamplingDict(Launch?.Sampling),
            DraftModel = Model?.DraftModelPath,
            MmProj = Model?.MmProjPath,
            Environment = environment,
            AutoTunerVersion = autoTunerVersion,
            AutoTunerModelId = ActiveModel ?? Model?.Id,
            AutoTunerRuntimeId = runtime?.Id ?? ActiveRuntime,
            AutoTunerProfile = Launch?.Profile ?? Model?.Profile,
            AutoTunerPerformanceTarget = Launch?.PerformanceTarget,
            ProbedAt = DateTimeOffset.UtcNow,
            ProbeNotes = string.IsNullOrWhiteSpace(LogPath) ? [] : [$"autotuner server log: {LogPath}"]
        };
    }

    private static string? NormalizeAutoSentinel(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim().ToLowerInvariant();
        if (trimmed.Length == 0 || trimmed is "auto" or "default")
        {
            return null;
        }

        return trimmed;
    }

    private static string? FormatSamplingDict(Dictionary<string, JsonElement>? sampling)
    {
        if (sampling is null || sampling.Count == 0)
        {
            return null;
        }

        var parts = new List<string>();
        foreach (var (key, value) in sampling)
        {
            if (value.ValueKind is JsonValueKind.Number or JsonValueKind.String or JsonValueKind.True or JsonValueKind.False)
            {
                parts.Add($"{key}={(value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText())}");
            }
        }

        return parts.Count == 0 ? null : string.Join(' ', parts);
    }
}

/// <summary>
/// Thin client for the AutoTuner control API (docs/control-api.md in the AutoTuner repo).
/// Unknown JSON fields are ignored so the benchmark keeps working with older/newer tuners.
/// </summary>
public sealed class AutoTunerClient : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
        Converters = { new LenientStringConverter(), new LenientNullableIntConverter(), new LenientNullableLongConverter(), new LenientNullableDoubleConverter() }
    };

    /// <summary>Accepts numbers/booleans where the contract says string, so a tuner field type change never breaks a campaign.</summary>
    private sealed class LenientStringConverter : JsonConverter<string?>
    {
        public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString(),
            JsonTokenType.Number => reader.TryGetInt64(out var l) ? l.ToString(System.Globalization.CultureInfo.InvariantCulture) : reader.GetDouble().ToString(System.Globalization.CultureInfo.InvariantCulture),
            JsonTokenType.True => "true",
            JsonTokenType.False => "false",
            JsonTokenType.Null => null,
            _ => ParseRawJsonString(ref reader)
        };

        private static string ParseRawJsonString(ref Utf8JsonReader reader)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            return doc.RootElement.ToString();
        }

        public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
        {
            if (value is null) writer.WriteNullValue(); else writer.WriteStringValue(value);
        }
    }

    private sealed class LenientNullableIntConverter : JsonConverter<int?>
    {
        public override int? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
        {
            JsonTokenType.Number => reader.TryGetInt32(out var i) ? i : (int?)Math.Round(reader.GetDouble()),
            JsonTokenType.String => int.TryParse(reader.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : null,
            JsonTokenType.True => 1,
            JsonTokenType.False => 0,
            _ => SkipAndReturnNull(ref reader)
        };

        public override void Write(Utf8JsonWriter writer, int? value, JsonSerializerOptions options)
        {
            if (value is null) writer.WriteNullValue(); else writer.WriteNumberValue(value.Value);
        }
    }

    private sealed class LenientNullableLongConverter : JsonConverter<long?>
    {
        public override long? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
        {
            JsonTokenType.Number => reader.TryGetInt64(out var l) ? l : (long?)Math.Round(reader.GetDouble()),
            JsonTokenType.String => long.TryParse(reader.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : null,
            _ => SkipAndReturnNull(ref reader)
        };

        public override void Write(Utf8JsonWriter writer, long? value, JsonSerializerOptions options)
        {
            if (value is null) writer.WriteNullValue(); else writer.WriteNumberValue(value.Value);
        }
    }

    private sealed class LenientNullableDoubleConverter : JsonConverter<double?>
    {
        public override double? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
        {
            JsonTokenType.Number => reader.GetDouble(),
            JsonTokenType.String => double.TryParse(reader.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : null,
            _ => SkipAndReturnNull(ref reader)
        };

        public override void Write(Utf8JsonWriter writer, double? value, JsonSerializerOptions options)
        {
            if (value is null) writer.WriteNullValue(); else writer.WriteNumberValue(value.Value);
        }
    }

    private static int? SkipAndReturnNull(ref Utf8JsonReader reader)
    {
        if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
        {
            reader.Skip();
        }

        return null;
    }

    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    public AutoTunerClient(AutoTunerConnection connection, HttpMessageHandler? handler = null, TimeSpan? timeout = null)
    {
        Connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        _ownsClient = handler is null;
        _http.Timeout = timeout ?? TimeSpan.FromMinutes(20);
        if (connection.HasToken)
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", connection.Token);
        }
    }

    public AutoTunerConnection Connection { get; }

    public string? Version { get; private set; }

    public async Task<AutoTunerHealth> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        var health = await GetAsync<AutoTunerHealth>("/health", cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(health.Version))
        {
            Version = health.Version;
        }

        return health;
    }

    public async Task<IReadOnlyList<AutoTunerModel>> GetModelsAsync(CancellationToken cancellationToken = default)
    {
        using var document = await GetDocumentAsync("/api/v1/models", cancellationToken).ConfigureAwait(false);
        var root = document.RootElement;
        var models = new List<AutoTunerModel>();
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("models", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in array.EnumerateArray())
            {
                var model = item.Deserialize<AutoTunerModel>(JsonOptions);
                if (model is not null && !string.IsNullOrWhiteSpace(model.Id))
                {
                    models.Add(model);
                }
            }
        }

        return models;
    }

    /// <summary>Returns an empty list (not an error) when the tuner predates /api/v1/runtimes.</summary>
    public async Task<IReadOnlyList<AutoTunerRuntime>> GetRuntimesAsync(CancellationToken cancellationToken = default)
    {
        JsonDocument document;
        try
        {
            document = await GetDocumentAsync("/api/v1/runtimes", cancellationToken).ConfigureAwait(false);
        }
        catch (AutoTunerApiException ex) when (ex.Status == 404)
        {
            return [];
        }

        using (document)
        {
            var root = document.RootElement;
            var runtimes = new List<AutoTunerRuntime>();
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("runtimes", out var array) && array.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in array.EnumerateArray())
                {
                    var runtime = item.Deserialize<AutoTunerRuntime>(JsonOptions);
                    if (runtime is not null && !string.IsNullOrWhiteSpace(runtime.Id))
                    {
                        runtimes.Add(runtime);
                    }
                }
            }

            return runtimes;
        }
    }

    public Task<AutoTunerStatus> GetStatusAsync(CancellationToken cancellationToken = default)
        => GetAsync<AutoTunerStatus>("/api/v1/status", cancellationToken);

    /// <summary>Reads a model's AutoTuner v5.7.3+ settings, memory estimate, capabilities, and command preview.</summary>
    public Task<AutoTunerSettingsSnapshot> GetSettingsAsync(
        string? modelId = null,
        string? runtimeId = null,
        string? performanceTarget = null,
        string? profileSlot = null,
        CancellationToken cancellationToken = default)
    {
        var path = string.IsNullOrWhiteSpace(modelId)
            ? "/api/v1/settings"
            : $"/api/v1/models/{Uri.EscapeDataString(modelId.Trim())}/settings";
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(runtimeId)) query.Add("runtime_id=" + Uri.EscapeDataString(runtimeId.Trim()));
        if (!string.IsNullOrWhiteSpace(performanceTarget)) query.Add("performance_target=" + Uri.EscapeDataString(performanceTarget.Trim()));
        if (!string.IsNullOrWhiteSpace(profileSlot)) query.Add("profile_slot=" + Uri.EscapeDataString(profileSlot.Trim()));
        if (query.Count > 0)
        {
            path += "?" + string.Join('&', query);
        }

        return GetAsync<AutoTunerSettingsSnapshot>(path, cancellationToken);
    }

    /// <summary>Updates any subset of Expert/launch settings via AutoTuner v5.7.3+ PATCH settings endpoint.</summary>
    public Task<AutoTunerSettingsSnapshot> UpdateSettingsAsync(
        string? modelId,
        IDictionary<string, object?> patch,
        bool restart = false,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(patch);
        var path = string.IsNullOrWhiteSpace(modelId)
            ? "/api/v1/settings"
            : $"/api/v1/models/{Uri.EscapeDataString(modelId.Trim())}/settings";
        var payload = new Dictionary<string, object?>(patch, StringComparer.Ordinal);
        if (restart)
        {
            payload["restart"] = true;
            if (timeout is not null)
            {
                payload["timeout_s"] = Math.Ceiling(timeout.Value.TotalSeconds);
            }
        }

        return ExecuteWithRetryAsync(
            ct => SendJsonAsync<AutoTunerSettingsSnapshot>(HttpMethod.Patch, path, payload, ct),
            maxWait: restart ? (timeout ?? TimeSpan.FromMinutes(15)) + TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(45),
            cancellationToken);
    }

    /// <summary>Resets a model's active Custom slot back to Auto via AutoTuner v5.7.3+.</summary>
    public Task<AutoTunerSettingsSnapshot> ResetSettingsAsync(
        string? modelId = null,
        bool restart = false,
        string? performanceTarget = null,
        string? profileSlot = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var path = string.IsNullOrWhiteSpace(modelId)
            ? "/api/v1/settings/reset"
            : $"/api/v1/models/{Uri.EscapeDataString(modelId.Trim())}/settings/reset";
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (restart)
        {
            payload["restart"] = true;
            if (timeout is not null)
            {
                payload["timeout_s"] = Math.Ceiling(timeout.Value.TotalSeconds);
            }
        }

        if (!string.IsNullOrWhiteSpace(performanceTarget)) payload["performance_target"] = performanceTarget.Trim();
        if (!string.IsNullOrWhiteSpace(profileSlot)) payload["profile_slot"] = profileSlot.Trim();
        return ExecuteWithRetryAsync(
            ct => PostAsync<AutoTunerSettingsSnapshot>(path, payload, ct),
            maxWait: restart ? (timeout ?? TimeSpan.FromMinutes(15)) + TimeSpan.FromMinutes(2) : TimeSpan.FromSeconds(45),
            cancellationToken);
    }

    /// <summary>Reads the preloaded LoRA adapter list and active scales on the active model (AutoTuner v5.7.9+).</summary>
    public Task<AutoTunerLoraSnapshot> GetLoraAdaptersAsync(CancellationToken cancellationToken = default)
        => GetAsync<AutoTunerLoraSnapshot>("/api/v1/lora-adapters", cancellationToken);

    /// <summary>Hot-swaps active LoRA scales without restarting the running llama-server (AutoTuner v5.7.9+).</summary>
    public Task<AutoTunerLoraSnapshot> SetLoraAdaptersAsync(
        IEnumerable<AutoTunerLoraAdapter>? adapters = null,
        bool merge = false,
        bool disableAll = false,
        CancellationToken cancellationToken = default)
    {
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (disableAll)
        {
            payload["disable_all"] = true;
        }
        else
        {
            var items = new List<Dictionary<string, object?>>();
            if (adapters is not null)
            {
                foreach (var adapter in adapters)
                {
                    var item = new Dictionary<string, object?>(StringComparer.Ordinal);
                    if (adapter.Id is int id) item["id"] = id;
                    if (!string.IsNullOrWhiteSpace(adapter.Path)) item["path"] = adapter.Path;
                    else if (!string.IsNullOrWhiteSpace(adapter.FileName)) item["filename"] = adapter.FileName;
                    else if (!string.IsNullOrWhiteSpace(adapter.Name)) item["name"] = adapter.Name;
                    if (adapter.Enabled == false) item["enabled"] = false;
                    else item["scale"] = adapter.Scale ?? 1.0;
                    items.Add(item);
                }
            }

            payload["adapters"] = items;
            payload["merge"] = merge;
        }

        return PostAsync<AutoTunerLoraSnapshot>("/api/v1/lora-adapters", payload, cancellationToken);
    }

    /// <summary>
    /// Activates a model (optionally on a specific llama-server build and with an optional
    /// AutoTuner v5.7.3+ settings patch or forced restart) and waits until the tuner reports it
    /// ready. Transient busy states are retried with backoff until <paramref name="deadline"/>.
    /// </summary>
    public async Task<AutoTunerStatus> SwitchAsync(
        string modelId,
        string? runtimeId = null,
        TimeSpan? timeout = null,
        TimeSpan? deadline = null,
        Action<string>? progress = null,
        CancellationToken cancellationToken = default,
        IDictionary<string, object?>? settings = null,
        bool forceRestart = false)
    {
        if (string.IsNullOrWhiteSpace(modelId))
        {
            throw new ArgumentException("A model id is required.", nameof(modelId));
        }

        var switchTimeout = timeout ?? TimeSpan.FromMinutes(15);
        var stopAt = DateTimeOffset.UtcNow + (deadline ?? switchTimeout + TimeSpan.FromMinutes(10));
        var delay = TimeSpan.FromSeconds(5);
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["model_id"] = modelId,
            ["timeout_s"] = Math.Ceiling(switchTimeout.TotalSeconds)
        };
        if (!string.IsNullOrWhiteSpace(runtimeId))
        {
            payload["runtime_id"] = runtimeId;
        }

        if (settings is not null && settings.Count > 0)
        {
            payload["settings"] = settings;
        }

        if (forceRestart)
        {
            payload["force_restart"] = true;
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var status = await PostAsync<AutoTunerStatus>("/api/v1/switch", payload, cancellationToken).ConfigureAwait(false);
                if (!status.IsReady || string.IsNullOrWhiteSpace(status.BackendUrl))
                {
                    progress?.Invoke($"AutoTuner returned status '{status.Status}' without a ready backend; polling status...");
                    status = await WaitUntilReadyAsync(modelId, stopAt, progress, cancellationToken).ConfigureAwait(false);
                }

                return status;
            }
            catch (AutoTunerApiException ex) when (ex.IsRetryable && DateTimeOffset.UtcNow + delay < stopAt)
            {
                progress?.Invoke($"AutoTuner busy ({ex.Code}: {ex.Message}); retrying in {delay.TotalSeconds:0}s...");
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                delay = TimeSpan.FromSeconds(Math.Min(60, delay.TotalSeconds * 1.5));
            }
        }
    }

    private async Task<AutoTunerStatus> WaitUntilReadyAsync(
        string expectedModelId,
        DateTimeOffset stopAt,
        Action<string>? progress,
        CancellationToken cancellationToken)
    {
        while (DateTimeOffset.UtcNow < stopAt)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = await GetStatusAsync(cancellationToken).ConfigureAwait(false);
            if (status.IsReady && !string.IsNullOrWhiteSpace(status.BackendUrl))
            {
                if (string.IsNullOrWhiteSpace(status.ActiveModel)
                    || string.Equals(status.ActiveModel, expectedModelId, StringComparison.OrdinalIgnoreCase))
                {
                    return status;
                }

                throw new AutoTunerApiException(
                    $"AutoTuner activated '{status.ActiveModel}' instead of requested '{expectedModelId}'.",
                    409,
                    "switch_mismatch");
            }

            if (string.Equals(status.Status, "idle", StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(status.LoadingModel))
            {
                throw new AutoTunerApiException(
                    "AutoTuner returned to idle while loading the requested model.",
                    502,
                    "launch_failed");
            }

            progress?.Invoke($"AutoTuner status: {status.Status} (loading {status.LoadingModel ?? "-"})");
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }

        throw new AutoTunerApiException("AutoTuner did not report the model ready before the deadline.", 504, "switch_timeout");
    }

    public async Task StopAsync(bool force = false, CancellationToken cancellationToken = default)
    {
        try
        {
            var payload = force
                ? new Dictionary<string, object?>(StringComparer.Ordinal) { ["force"] = true }
                : new Dictionary<string, object?>(StringComparer.Ordinal);
            await ExecuteWithRetryAsync(
                ct => PostAsync<JsonElement>("/api/v1/stop", payload, ct),
                TimeSpan.FromSeconds(30),
                cancellationToken).ConfigureAwait(false);
        }
        catch (AutoTunerApiException ex) when (ex.Code is "no_active_model" or "stop_unavailable" or "manual_server_protected")
        {
            // Nothing API-managed to stop (or protected manual GUI launch) is not an error for a campaign.
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => StopAsync(force: false, cancellationToken);

    private static async Task<T> ExecuteWithRetryAsync<T>(
        Func<CancellationToken, Task<T>> action,
        TimeSpan maxWait,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + maxWait;
        var delay = TimeSpan.FromSeconds(2);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await action(cancellationToken).ConfigureAwait(false);
            }
            catch (AutoTunerApiException ex) when (ex.IsRetryable && DateTimeOffset.UtcNow + delay < deadline)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                delay = TimeSpan.FromSeconds(Math.Min(15, delay.TotalSeconds * 1.5));
            }
        }
    }

    /// <summary>Optional log tail; null when the tuner does not implement /api/v1/logs.</summary>
    public async Task<string?> TryGetLogsAsync(int lines = 200, CancellationToken cancellationToken = default)
    {
        try
        {
            using var document = await GetDocumentAsync($"/api/v1/logs?lines={lines}", cancellationToken).ConfigureAwait(false);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("lines", out var array) && array.ValueKind == JsonValueKind.Array)
                {
                    return string.Join(Environment.NewLine, array.EnumerateArray().Select(e => e.ToString()));
                }

                if (root.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                {
                    return text.GetString();
                }
            }

            return root.ToString();
        }
        catch (Exception ex) when (ex is AutoTunerApiException or HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    private async Task<T> GetAsync<T>(string endpoint, CancellationToken cancellationToken)
    {
        using var document = await GetDocumentAsync(endpoint, cancellationToken).ConfigureAwait(false);
        return document.RootElement.Deserialize<T>(JsonOptions) ?? throw new AutoTunerApiException($"Empty response from {endpoint}.", 500, "empty_response");
    }

    private async Task<JsonDocument> GetDocumentAsync(string endpoint, CancellationToken cancellationToken)
    {
        using var response = await _http.GetAsync(BuildUri(endpoint), cancellationToken).ConfigureAwait(false);
        return await ReadDocumentAsync(response, endpoint, cancellationToken).ConfigureAwait(false);
    }

    private Task<T> PostAsync<T>(string endpoint, Dictionary<string, object?> payload, CancellationToken cancellationToken)
        => SendJsonAsync<T>(HttpMethod.Post, endpoint, payload, cancellationToken);

    private async Task<T> SendJsonAsync<T>(HttpMethod method, string endpoint, Dictionary<string, object?> payload, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, BuildUri(endpoint))
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json")
        };
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        using var document = await ReadDocumentAsync(response, endpoint, cancellationToken).ConfigureAwait(false);
        return document.RootElement.Deserialize<T>(JsonOptions) ?? throw new AutoTunerApiException($"Empty response from {endpoint}.", 500, "empty_response");
    }

    private static async Task<JsonDocument> ReadDocumentAsync(HttpResponseMessage response, string endpoint, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw ParseError(response.StatusCode, body, endpoint);
        }

        try
        {
            return JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body);
        }
        catch (JsonException ex)
        {
            throw new AutoTunerApiException($"Invalid JSON from {endpoint}: {ex.Message}", (int)response.StatusCode, "invalid_json");
        }
    }

    private static AutoTunerApiException ParseError(HttpStatusCode status, string body, string endpoint)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object)
            {
                var message = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                var code = error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                return new AutoTunerApiException(message ?? $"{endpoint} failed with HTTP {(int)status}.", (int)status, code ?? "api_error");
            }
        }
        catch (JsonException)
        {
            // Fall through to the generic error.
        }

        var code2 = status == HttpStatusCode.Unauthorized ? "unauthorised" : status == HttpStatusCode.NotFound ? "not_found" : "http_error";
        var snippet = body.Length > 300 ? body[..300] + "..." : body;
        return new AutoTunerApiException($"{endpoint} failed with HTTP {(int)status}: {snippet}", (int)status, code2);
    }

    private Uri BuildUri(string endpoint)
        => new(new Uri(AutoTunerDiscovery.NormalizeBaseUrl(Connection.BaseUrl) + "/"), endpoint.TrimStart('/'));

    public void Dispose()
    {
        if (_ownsClient)
        {
            _http.Dispose();
        }
    }
}
