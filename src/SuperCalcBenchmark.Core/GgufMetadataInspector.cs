using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;

namespace SuperCalcBenchmark.Core;

public sealed class EngramTableInfo
{
    public string? Quant { get; init; }
    /// <summary>external | embedded</summary>
    public string? Source { get; init; }
    public string? FileName { get; init; }
    public string? FilePath { get; init; }
    public bool HasPleMetadata { get; init; }
}

public sealed class LoraGgufMetadata
{
    public string? Name { get; init; }
    public string? Architecture { get; init; }
    public string? BaseModel { get; init; }
    public double? Alpha { get; init; }
    public int? Rank { get; init; }
    public string? Dtype { get; init; }
    public int TensorCount { get; init; }
    public long? SizeBytes { get; init; }
}

/// <summary>
/// Fast, read-only pure-C# GGUF v2/v3 header and tensor-info reader.
/// Never reads tensor weight payloads; inspects only KV metadata and tensor headers
/// to detect engram/PLE table quantization (e.g. Q8_0 external vs IQ4_NL embedded)
/// and LoRA adapter rank/alpha/dtype.
/// </summary>
public static class GgufMetadataInspector
{
    private const uint GgufMagic = 0x46554747; // "GGUF" little-endian
    private static readonly Regex SplitPartRegex = new(@"^(.*)-(\d{5})-of-(\d{5})\.gguf$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly IReadOnlyDictionary<int, string> GgmlTypeNames = new Dictionary<int, string>
    {
        [0] = "F32",
        [1] = "F16",
        [2] = "Q4_0",
        [3] = "Q4_1",
        [6] = "Q5_0",
        [7] = "Q5_1",
        [8] = "Q8_0",
        [9] = "Q8_1",
        [10] = "Q2_K",
        [11] = "Q3_K",
        [12] = "Q4_K",
        [13] = "Q5_K",
        [14] = "Q6_K",
        [15] = "Q8_K",
        [16] = "IQ2_XXS",
        [17] = "IQ2_XS",
        [18] = "IQ3_XXS",
        [19] = "IQ1_S",
        [20] = "IQ4_NL",
        [21] = "IQ3_S",
        [22] = "IQ2_S",
        [23] = "IQ4_XS",
        [24] = "I8",
        [25] = "I16",
        [26] = "I32",
        [27] = "I64",
        [28] = "F64",
        [29] = "IQ1_M",
        [30] = "BF16",
        [34] = "TQ1_0",
        [35] = "TQ2_0",
        [39] = "MXFP4",
        [43] = "F8_E4M3"
    };

    private static readonly HashSet<string> ReadLazyTensorNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "per_layer_token_embd.weight",
        "token_embd_per_layer.weight"
    };

    private sealed class GgufScanSummary
    {
        public Dictionary<string, object?> Kv { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int? PleTensorType { get; set; }
        public bool HasPleTensor { get; set; }
        public int LoraTensorCount { get; set; }
        public int? LoraRank { get; set; }
        public int? LoraTensorType { get; set; }
    }

    public static string? FormatGgmlType(int? typeId) =>
        typeId.HasValue && GgmlTypeNames.TryGetValue(typeId.Value, out var name) ? name : null;

    public static string? GuessQuantFromFileName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        var low = Path.GetFileName(fileName).ToLowerInvariant();
        foreach (var (token, label) in new[]
        {
            ("bf16", "BF16"), ("f16", "F16"), ("fp16", "F16"), ("f32", "F32"), ("fp32", "F32"),
            ("q8_0", "Q8_0"), ("q6_k", "Q6_K"), ("q5_k", "Q5_K"), ("q4_k", "Q4_K"),
            ("iq4_nl", "IQ4_NL"), ("iq4_xs", "IQ4_XS"), ("iq3_s", "IQ3_S"), ("iq3_xxs", "IQ3_XXS"),
            ("q4_0", "Q4_0"), ("q8_k", "Q8_K"), ("mxfp4", "MXFP4")
        })
        {
            if (Regex.IsMatch(low, $@"(?<![a-z0-9]){token}(?![a-z0-9])"))
            {
                return label;
            }
        }

        return null;
    }

    public static EngramTableInfo? InspectModelEngram(string? modelPath, string? pleShardPath)
    {
        // 1. Explicit external --ple / --shard file always takes precedence over embedded tables
        //    (llama.cpp overrides per_layer_token_embd.weight with the --ple shard).
        if (!string.IsNullOrWhiteSpace(pleShardPath))
        {
            var trimmedPle = pleShardPath.Trim().Trim('"');
            var pleScan = File.Exists(trimmedPle) ? TryScanGguf(trimmedPle) : null;
            var quant = FormatGgmlType(pleScan?.PleTensorType) ?? GuessQuantFromFileName(trimmedPle);
            return new EngramTableInfo
            {
                Quant = quant,
                Source = "external",
                FileName = Path.GetFileName(trimmedPle),
                FilePath = trimmedPle,
                HasPleMetadata = true
            };
        }

        if (string.IsNullOrWhiteSpace(modelPath))
        {
            return null;
        }

        var trimmedModel = modelPath.Trim().Trim('"');
        if (!File.Exists(trimmedModel))
        {
            return null;
        }

        var primary = TryScanGguf(trimmedModel);
        if (primary is null)
        {
            return null;
        }

        var hasPleMeta = primary.Kv.Keys.Any(k =>
            k.Contains(".ple.", StringComparison.OrdinalIgnoreCase)
            || k.Contains(".engram.", StringComparison.OrdinalIgnoreCase)
            || k.EndsWith(".embedding_length_per_layer_input", StringComparison.OrdinalIgnoreCase));

        if (primary.HasPleTensor)
        {
            return new EngramTableInfo
            {
                Quant = FormatGgmlType(primary.PleTensorType) ?? GuessQuantFromFileName(trimmedModel),
                Source = "embedded",
                FileName = Path.GetFileName(trimmedModel),
                FilePath = trimmedModel,
                HasPleMetadata = true
            };
        }

        // 2. Check sibling split shards (e.g. -00002-of-00002.gguf) when model declares PLE.
        if (hasPleMeta)
        {
            var match = SplitPartRegex.Match(Path.GetFileName(trimmedModel));
            var dir = Path.GetDirectoryName(trimmedModel);
            if (match.Success && !string.IsNullOrWhiteSpace(dir) && int.TryParse(match.Groups[3].Value, out var totalParts) && totalParts > 1)
            {
                var stem = match.Groups[1].Value;
                for (var part = 2; part <= Math.Min(totalParts, 16); part++)
                {
                    var sibling = Path.Combine(dir, $"{stem}-{part:D5}-of-{totalParts:D5}.gguf");
                    if (!File.Exists(sibling))
                    {
                        continue;
                    }

                    var sibScan = TryScanGguf(sibling);
                    if (sibScan?.HasPleTensor == true)
                    {
                        return new EngramTableInfo
                        {
                            Quant = FormatGgmlType(sibScan.PleTensorType) ?? GuessQuantFromFileName(sibling),
                            Source = "embedded",
                            FileName = Path.GetFileName(sibling),
                            FilePath = sibling,
                            HasPleMetadata = true
                        };
                    }
                }
            }
        }

        return null;
    }

    public static LoraGgufMetadata? InspectLoraAdapter(string? loraPath)
    {
        if (string.IsNullOrWhiteSpace(loraPath))
        {
            return null;
        }

        var trimmed = loraPath.Trim().Trim('"');
        if (!File.Exists(trimmed))
        {
            return null;
        }

        var scan = TryScanGguf(trimmed);
        if (scan is null)
        {
            return null;
        }

        long? sizeBytes = null;
        try
        {
            sizeBytes = new FileInfo(trimmed).Length;
        }
        catch (IOException)
        {
            // Ignore unreadable file size
        }

        double? alpha = null;
        if (scan.Kv.TryGetValue("adapter.lora.alpha", out var rawAlpha) && rawAlpha is not null)
        {
            try
            {
                alpha = Convert.ToDouble(rawAlpha, System.Globalization.CultureInfo.InvariantCulture);
            }
            catch
            {
                alpha = null;
            }
        }

        return new LoraGgufMetadata
        {
            Name = scan.Kv.TryGetValue("general.name", out var n) ? n as string : null,
            Architecture = scan.Kv.TryGetValue("general.architecture", out var a) ? a as string : null,
            BaseModel = scan.Kv.TryGetValue("general.base_model.0.name", out var b) ? b as string : null,
            Alpha = alpha,
            Rank = scan.LoraRank,
            Dtype = FormatGgmlType(scan.LoraTensorType),
            TensorCount = scan.LoraTensorCount,
            SizeBytes = sizeBytes
        };
    }

    private static GgufScanSummary? TryScanGguf(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536);
            using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);
            if (fs.Length < 24)
            {
                return null;
            }

            var magic = br.ReadUInt32();
            if (magic != GgufMagic)
            {
                return null;
            }

            var version = br.ReadUInt32();
            if (version < 2 || version > 3)
            {
                return null;
            }

            var tensorCount = br.ReadUInt64();
            var kvCount = br.ReadUInt64();
            if (kvCount > 100_000 || tensorCount > 1_000_000)
            {
                return null;
            }

            var summary = new GgufScanSummary();
            for (ulong i = 0; i < kvCount; i++)
            {
                var key = ReadGgufString(br);
                var valType = br.ReadUInt32();
                var val = ReadGgufValue(br, fs, valType, keepValue: ShouldKeepKey(key));
                if (ShouldKeepKey(key))
                {
                    summary.Kv[key] = val;
                }
            }

            for (ulong i = 0; i < tensorCount; i++)
            {
                var tname = ReadGgufString(br);
                var ndims = br.ReadUInt32();
                if (ndims > 8)
                {
                    break;
                }

                ulong dim0 = 0;
                ulong dim1 = 0;
                for (uint d = 0; d < ndims; d++)
                {
                    var dim = br.ReadUInt64();
                    if (d == 0) dim0 = dim;
                    else if (d == 1) dim1 = dim;
                }

                var ggmlType = (int)br.ReadUInt32();
                _ = br.ReadUInt64(); // offset

                if (ReadLazyTensorNames.Contains(tname))
                {
                    summary.HasPleTensor = true;
                    summary.PleTensorType = ggmlType;
                }

                if (tname.EndsWith(".lora_a", StringComparison.OrdinalIgnoreCase)
                    || tname.EndsWith(".lora_b", StringComparison.OrdinalIgnoreCase))
                {
                    summary.LoraTensorCount++;
                    summary.LoraTensorType ??= ggmlType;
                    if (summary.LoraRank is null
                        && tname.EndsWith(".lora_a", StringComparison.OrdinalIgnoreCase)
                        && ndims >= 2
                        && dim1 > 0 && dim1 <= int.MaxValue)
                    {
                        summary.LoraRank = (int)dim1;
                    }
                    else if (summary.LoraRank is null && ndims == 1 && dim0 > 0 && dim0 <= int.MaxValue)
                    {
                        summary.LoraRank = (int)dim0;
                    }
                }
            }

            return summary;
        }
        catch
        {
            return null;
        }
    }

    private static bool ShouldKeepKey(string key) =>
        key.StartsWith("general.", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("adapter.", StringComparison.OrdinalIgnoreCase)
        || key.Contains(".ple.", StringComparison.OrdinalIgnoreCase)
        || key.Contains(".engram.", StringComparison.OrdinalIgnoreCase)
        || key.EndsWith(".embedding_length_per_layer_input", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("split.", StringComparison.OrdinalIgnoreCase);

    private static string ReadGgufString(BinaryReader br)
    {
        var len = br.ReadUInt64();
        if (len == 0) return string.Empty;
        if (len > 4 * 1024 * 1024)
        {
            throw new InvalidDataException("GGUF string length exceeds safe bound.");
        }

        var bytes = br.ReadBytes((int)len);
        return Encoding.UTF8.GetString(bytes);
    }

    private static object? ReadGgufValue(BinaryReader br, FileStream fs, uint vtype, bool keepValue)
    {
        switch (vtype)
        {
            case 0: return br.ReadByte();
            case 1: return br.ReadSByte();
            case 2: return br.ReadUInt16();
            case 3: return br.ReadInt16();
            case 4: return br.ReadUInt32();
            case 5: return br.ReadInt32();
            case 6: return br.ReadSingle();
            case 7: return br.ReadByte() != 0;
            case 8:
                if (!keepValue)
                {
                    var slen = br.ReadUInt64();
                    fs.Seek((long)slen, SeekOrigin.Current);
                    return null;
                }
                return ReadGgufString(br);
            case 9: // array
                var elemType = br.ReadUInt32();
                var elemLen = br.ReadUInt64();
                var fixedSize = FixedScalarSize(elemType);
                if (fixedSize > 0 && (!keepValue || elemLen > 64))
                {
                    fs.Seek((long)(elemLen * (ulong)fixedSize), SeekOrigin.Current);
                    return null;
                }

                List<object?>? list = keepValue && elemLen <= 64 ? new List<object?>((int)elemLen) : null;
                for (ulong i = 0; i < elemLen; i++)
                {
                    var item = ReadGgufValue(br, fs, elemType, list is not null);
                    list?.Add(item);
                }
                return list;
            case 10: return br.ReadUInt64();
            case 11: return br.ReadInt64();
            case 12: return br.ReadDouble();
            default:
                throw new InvalidDataException($"Unknown GGUF value type {vtype}.");
        }
    }

    private static int FixedScalarSize(uint vtype) => vtype switch
    {
        0 or 1 or 7 => 1,
        2 or 3 => 2,
        4 or 5 or 6 => 4,
        10 or 11 or 12 => 8,
        _ => 0
    };
}
