using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SuperCalcBenchmark.Core;

public sealed class RunArtifactReadResult
{
    public BenchmarkRunResult? Run { get; init; }
    public string? FinalResponse { get; init; }
    public string? ResponseSource { get; init; }
    public string? ResolvedRunDirectory { get; init; }
    public string? RunJsonSha256 { get; init; }
    public string? FinalResponseSha256 { get; init; }
    public string? Error { get; init; }
    public bool CorruptRawChunksSkipped { get; init; }
    public bool IdentityMatches => Error is null;
}

public sealed class RunArtifactReader
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    public RunArtifactReadResult Read(ArchiveRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        try
        {
            var resolvedFromLocator = BenchmarkPathResolver.TryResolveDataLocator(
                                          record.RunLocator,
                                          BenchmarkPathResolver.ResolveDataRoot(),
                                          out var locatorDirectory)
                                      && File.Exists(Path.Combine(locatorDirectory, "run.json"));
            var directory = resolvedFromLocator ? locatorDirectory : record.RunDirectory;
            if (string.IsNullOrWhiteSpace(directory))
            {
                return new() { Error = "run directory or run.json is missing" };
            }

            var runPath = Path.Combine(directory, "run.json");
            if (!File.Exists(runPath))
            {
                return new() { Error = "run directory or run.json is missing", ResolvedRunDirectory = directory };
            }

            var bytes = File.ReadAllBytes(runPath);
            var jsonBytes = StripUtf8Bom(bytes);
            var run = JsonSerializer.Deserialize<BenchmarkRunResult>(jsonBytes, Options);
            if (run is null)
            {
                return new() { Error = "run.json is empty", ResolvedRunDirectory = directory };
            }

            var mismatch = Verify(record, run, resolvedFromLocator);
            if (mismatch is not null)
            {
                return new() { Error = mismatch, ResolvedRunDirectory = directory, RunJsonSha256 = Hash(bytes) };
            }

            var (response, source, skipped) = ReadResponse(run, directory);
            return new()
            {
                Run = run,
                FinalResponse = response,
                ResponseSource = source,
                ResolvedRunDirectory = directory,
                CorruptRawChunksSkipped = skipped,
                RunJsonSha256 = Hash(bytes),
                FinalResponseSha256 = response is null ? null : Hash(Encoding.UTF8.GetBytes(response))
            };
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new() { Error = $"corrupt/unreadable artifact: {ex.Message}" };
        }
    }

    private static string? Verify(ArchiveRecord a, BenchmarkRunResult r, bool resolvedFromLocator)
    {
        if (!string.Equals(a.BenchmarkId, r.BenchmarkId, StringComparison.OrdinalIgnoreCase)) return "identity mismatch: benchmark";
        if (!string.IsNullOrWhiteSpace(a.SourceSha256) && !string.Equals(a.SourceSha256, r.SourceSha256, StringComparison.OrdinalIgnoreCase)) return "identity mismatch: source hash";
        if (a.StartedAt != default && r.StartedAt != default && Math.Abs((a.StartedAt - r.StartedAt).TotalSeconds) > 1) return "identity mismatch: start time";
        if (!string.IsNullOrWhiteSpace(a.RawModelId) && !string.Equals(a.RawModelId, r.Model, StringComparison.OrdinalIgnoreCase)) return "identity mismatch: model";
        if (!string.IsNullOrWhiteSpace(a.RepeatGroupId) && !string.Equals(a.RepeatGroupId, r.RepeatGroupId, StringComparison.Ordinal)) return "identity mismatch: repeat group";
        if (a.RepeatIndex > 0 && r.RepeatIndex > 0 && a.RepeatIndex != r.RepeatIndex) return "identity mismatch: repeat index";
        if (a.Seed.HasValue && a.Seed.Value != r.Seed) return "identity mismatch: seed";
        if (a.CompletedAt != default && r.CompletedAt != default && Math.Abs((a.CompletedAt - r.CompletedAt).TotalSeconds) > 1) return "identity mismatch: completion time";
        if (!resolvedFromLocator
            && !string.IsNullOrWhiteSpace(r.OutputDirectory)
            && !SameDirectory(a.RunDirectory, r.OutputDirectory)) return "identity mismatch: output directory";
        return null;
    }

    private static (string?, string?, bool) ReadResponse(BenchmarkRunResult run, string directory)
    {
        if (!string.IsNullOrWhiteSpace(run.Run3?.Response)) return (run.Run3.Response, "run.json", false);
        var text = Path.Combine(directory, "run3_response.txt");
        if (File.Exists(text)) { var value = File.ReadAllText(text); if (!string.IsNullOrWhiteSpace(value)) return (value, "run3_response.txt", false); }
        var raw = Path.Combine(directory, "run3_raw_response.json");
        if (!File.Exists(raw)) return (null, null, false);
        var reconstructed = ReconstructRaw(raw, out var skipped);
        return (reconstructed, "run3_raw_response.json", skipped);
    }

    public static (string Response, string Reasoning, string Source, bool CorruptChunksSkipped) ReadRunChannels(
        BenchmarkRunArtifacts? artifacts,
        string directory,
        string prefix)
    {
        var response = artifacts?.Response;
        var reasoning = artifacts?.ReasoningContent;
        var source = "run.json";
        var skipped = false;

        if (string.IsNullOrEmpty(response))
        {
            var responseFile = string.IsNullOrWhiteSpace(artifacts?.ResponseFile) ? $"{prefix}_response.txt" : artifacts.ResponseFile;
            var responsePath = Path.Combine(directory, responseFile);
            if (File.Exists(responsePath))
            {
                response = File.ReadAllText(responsePath, Encoding.UTF8);
                source = responseFile;
            }
        }

        if (string.IsNullOrEmpty(reasoning))
        {
            var reasoningFile = string.IsNullOrWhiteSpace(artifacts?.ReasoningFile) ? $"{prefix}_reasoning.txt" : artifacts.ReasoningFile;
            var reasoningPath = Path.Combine(directory, reasoningFile);
            if (File.Exists(reasoningPath))
            {
                reasoning = File.ReadAllText(reasoningPath, Encoding.UTF8);
            }
        }

        if (string.IsNullOrEmpty(response) && string.IsNullOrEmpty(reasoning))
        {
            var rawFile = string.IsNullOrWhiteSpace(artifacts?.RawResponseFile) ? $"{prefix}_raw_response.json" : artifacts.RawResponseFile;
            var rawPath = Path.Combine(directory, rawFile);
            if (File.Exists(rawPath))
            {
                var (rawContent, rawReasoning, rawSkipped) = ReconstructRawChannels(rawPath);
                skipped = rawSkipped;
                if (!string.IsNullOrEmpty(rawContent) || !string.IsNullOrEmpty(rawReasoning))
                {
                    var (splitOut, inlineThink) = BenchmarkRunner.ExtractInlineThinkBlocks(rawContent ?? string.Empty);
                    response = splitOut;
                    reasoning = string.IsNullOrWhiteSpace(rawReasoning)
                        ? inlineThink
                        : (string.IsNullOrWhiteSpace(inlineThink) ? rawReasoning : rawReasoning.TrimEnd() + Environment.NewLine + Environment.NewLine + inlineThink.Trim());
                    source = rawFile;
                }
            }
        }

        return (response ?? string.Empty, reasoning ?? string.Empty, source, skipped);
    }

    public static string? ReconstructRaw(string path) => ReconstructRaw(path, out _);
    public static string? ReconstructRaw(string path, out bool corruptChunksSkipped)
    {
        var (content, _, skipped) = ReconstructRawChannels(path);
        corruptChunksSkipped = skipped;
        return content;
    }

    public static (string? Content, string? Reasoning, bool CorruptChunksSkipped) ReconstructRawChannels(string path)
    {
        var corruptChunksSkipped = false;
        var output = new StringBuilder();
        var reasoning = new StringBuilder();
        foreach (var original in File.ReadLines(path))
        {
            var line = original.Trim(); if (line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) line = line[5..].Trim();
            if (line.Length == 0 || line == "[DONE]") continue;
            try
            {
                using var doc = JsonDocument.Parse(line); var root = doc.RootElement;
                if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0) continue;
                var choice = choices[0];
                if (choice.TryGetProperty("delta", out var delta))
                {
                    if (delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String) output.Append(content.GetString());
                    if (delta.TryGetProperty("reasoning_content", out var rc) && rc.ValueKind == JsonValueKind.String) reasoning.Append(rc.GetString());
                }
                else if (choice.TryGetProperty("message", out var message))
                {
                    if (message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String) output.Append(content.GetString());
                    if (message.TryGetProperty("reasoning_content", out var rc) && rc.ValueKind == JsonValueKind.String) reasoning.Append(rc.GetString());
                }
            }
            catch (JsonException) { corruptChunksSkipped = true; }
        }
        return (output.Length == 0 ? null : output.ToString(), reasoning.Length == 0 ? null : reasoning.ToString(), corruptChunksSkipped);
    }

    public static ReadOnlySpan<byte> StripUtf8Bom(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf ? bytes.AsSpan(3) : bytes;

    private static bool SameDirectory(string a, string b)
    {
        try { return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal); }
        catch (Exception) when (a is not null && b is not null) { return false; }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
