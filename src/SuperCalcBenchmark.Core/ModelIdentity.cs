using System.Text.RegularExpressions;

namespace SuperCalcBenchmark.Core;

/// <summary>
/// Splits a raw llama.cpp model id (which is usually a GGUF file name or a llama-server
/// alias) plus an optional GGUF file path into a stable model family, an explicit pure
/// quantization label (without methodology prefixes like <c>UD</c>, <c>GSQ-RCO</c>, or
/// <c>i1</c>), and an optional quantization methodology (<see cref="ModelIdentityInfo.QuantMethod"/>).
///
/// llama.cpp / GGUF quant tokens we recognise:
///   Q1_0, Q2_0, Q2_K, Q3_K_S/M/L/XL, Q4_0, Q4_1, Q4_K_S/M/L/XL, Q5_K_M/XL, Q6_K/L/XL, Q8_0, Q8_K_XL/P, ...
///   IQ1_S/M, IQ2_XXS/XS/S/M, IQ3_XXS/XS/S/M, IQ4_NL, IQ4_XS, ...
///   TQ1_0, TQ2_0, PQ1_0, PQ2_0, PTQ1_0, PTQ2_0 (ternary / Prism-ML)
///   MXFP4, NVFP4, NVFP4-Q4_K_M, Q4_0-ROCmFP4-COHERENT, Q4_0-ROCmFP4-STRIX_LEAN
///   TQ2_0-head-Q4_K (explicit head-quant compound recipes)
///   F16, FP16, BF16, F32, FP32
/// </summary>
public static partial class ModelIdentity
{
    public const string UnknownQuant = "unknown-quant";

    /// <summary>
    /// Resolves family + pure quant + methodology for a model id. Quant precedence (highest first):
    ///   1. <paramref name="quantOverride"/> — explicit manual input (UI field / --quant);
    ///      the archive must stay manually editable, so a hand-entered value always wins.
    ///   2. Name-based quant extracted from <paramref name="rawModelId"/> or <paramref name="modelPath"/>
    ///      (when llama-server runs with <c>-a &lt;alias&gt;</c> stripping the GGUF suffix), ONLY when
    ///      it refines <paramref name="serverFtype"/> (same bit-width base, compound recipe like
    ///      <c>Q4_0-ROCmFP4-COHERENT</c>/<c>NVFP4-Q4_K_M</c>, or dynamic <c>UD-*_K_XL</c> on a hybrid
    ///      BF16/F16 GGUF header) or when <paramref name="serverFtype"/> is absent/unmapped.
    ///   3. <paramref name="serverFtype"/> — authoritative file type reported by llama-server
    ///      via GET /v1/models data[].meta.ftype (beats contradicting plain name guesses).
    ///   4. <see cref="UnknownQuant"/>.
    /// </summary>
    public static ModelIdentityInfo Parse(
        string? rawModelId,
        string? quantOverride = null,
        string? serverFtype = null,
        string? modelPath = null)
    {
        var raw = (rawModelId ?? string.Empty).Trim();
        var stem = StripPathAndExtension(raw);
        var pathStem = StripPathAndExtension((modelPath ?? string.Empty).Trim());

        var rawQuant = DetectQuant(stem);
        var pathQuant = string.IsNullOrWhiteSpace(pathStem) ? null : DetectQuant(pathStem);
        var nameDetectedQuant = ChooseMoreSpecificNameQuant(rawQuant, pathQuant);

        var quantMethod = DetectQuantMethod(stem) ?? DetectQuantMethod(pathStem);

        // MXFP4 exists only as the MoE file type; the archive uses one label for every spelling
        // ("mxfp4_moe", "moe-mxfp4", server "MXFP4 MoE") so uploads of one model share a group.
        var normalizedServer = NormalizeServerFtype(serverFtype);
        var serverQuant = normalizedServer is not null && normalizedServer.StartsWith("MXFP4", StringComparison.OrdinalIgnoreCase)
            ? "MXFP4"
            : normalizedServer;

        var nameRefinesServer = serverQuant is not null
                                && nameDetectedQuant is not null
                                && !string.Equals(serverQuant, nameDetectedQuant, StringComparison.OrdinalIgnoreCase)
                                && IsRefinement(nameDetectedQuant, serverQuant, quantMethod);

        var authoritativeQuant = nameRefinesServer ? nameDetectedQuant : serverQuant ?? nameDetectedQuant;
        var quant = !string.IsNullOrWhiteSpace(quantOverride)
            ? quantOverride.Trim()
            : authoritativeQuant ?? UnknownQuant;

        // Derive the family from rawModelId when non-empty (preserving the concise alias if
        // present), stripping both quant tokens and methodology markers (UD, GSQ-RCO, i1, imatrix).
        var familySource = !string.IsNullOrWhiteSpace(stem) ? stem : pathStem;
        var family = DeriveFamily(familySource, authoritativeQuant);

        return new ModelIdentityInfo
        {
            RawModelId = raw,
            Family = family,
            Quant = quant,
            QuantMethod = quantMethod,
            QuantWasDetected = authoritativeQuant is not null,
            QuantSource = string.IsNullOrWhiteSpace(quantOverride)
                ? (serverQuant is not null && !nameRefinesServer
                    ? QuantSource.Server
                    : (nameDetectedQuant is not null ? QuantSource.Name : QuantSource.None))
                : QuantSource.Manual
        };
    }

    private static string? ChooseMoreSpecificNameQuant(string? rawQuant, string? pathQuant)
    {
        if (string.IsNullOrWhiteSpace(rawQuant))
        {
            return pathQuant;
        }

        if (string.IsNullOrWhiteSpace(pathQuant))
        {
            return rawQuant;
        }

        if (string.Equals(rawQuant, pathQuant, StringComparison.OrdinalIgnoreCase))
        {
            return pathQuant;
        }

        // Prefer the path quant when it refines the alias quant (e.g. alias "Q6_K" vs file "Q6_K_XL").
        return pathQuant.Length > rawQuant.Length && QuantBase(pathQuant) == QuantBase(rawQuant)
            ? pathQuant
            : rawQuant;
    }

    private static bool IsRefinement(string nameQuant, string serverQuant, string? quantMethod)
    {
        var serverBase = QuantBase(serverQuant);
        var nameBase = QuantBase(nameQuant);
        if (serverBase is not null && string.Equals(serverBase, nameBase, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Unsloth Dynamic (UD) mixed-quant uploads on hybrid BF16/NVFP4/MoE+Engram architectures
        // (e.g. Inkling-2-Mini-UD-Q8_K_XL.gguf or DeepSeek-V4.1-Flash-1214-UD-IQ2_XXS.gguf) often
        // carry file_type=BF16 or Q8_0 in their GGUF header because attention/shared/engram
        // tensors stay at higher precision despite being an explicit UD-* mixed-quant recipe.
        if (string.Equals(quantMethod, "UD", StringComparison.OrdinalIgnoreCase)
            && IsUnslothMixedRecipe(nameQuant)
            && serverBase is "BF16" or "F16" or "Q8" or "Q6" or "Q5" or "Q4")
        {
            return true;
        }

        // Compound custom-format names (e.g. Q4_0-ROCmFP4-COHERENT, NVFP4-Q4_K_M, TQ2_0-head-Q4_K)
        // refine their base tensor type reported by llama-server.
        if (nameQuant.Contains("ROCMFP4", StringComparison.OrdinalIgnoreCase)
            && serverBase is "Q4" or "MXFP4" or "NVFP4" or "ROCMFP4")
        {
            return true;
        }

        if (nameQuant.StartsWith("NVFP4-", StringComparison.OrdinalIgnoreCase)
            && (serverBase is "NVFP4" || (nameBase is not null && string.Equals(serverBase, nameBase, StringComparison.OrdinalIgnoreCase))))
        {
            return true;
        }

        return false;
    }

    private static bool IsUnslothMixedRecipe(string quant)
        => quant.EndsWith("_XL", StringComparison.OrdinalIgnoreCase)
           || quant.EndsWith("_XXL", StringComparison.OrdinalIgnoreCase)
           || quant.EndsWith("_L", StringComparison.OrdinalIgnoreCase)
           || quant.EndsWith("_P", StringComparison.OrdinalIgnoreCase)
           || quant.EndsWith("_XXS", StringComparison.OrdinalIgnoreCase)
           || quant.EndsWith("_XS", StringComparison.OrdinalIgnoreCase)
           || quant.StartsWith("IQ", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Normalizes a quantization token that may still carry a legacy methodology prefix
    /// (e.g. <c>UD_Q6_K_XL</c> → <c>Q6_K_XL</c> with method <c>UD</c>, <c>i1_Q6_K</c> → <c>Q6_K</c>).
    /// </summary>
    public static (string Quant, string? Method) SplitMethodologyFromQuant(string? quant)
    {
        var trimmed = (quant ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return (UnknownQuant, null);
        }

        if (trimmed.StartsWith("UD_", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("UD-", StringComparison.OrdinalIgnoreCase))
        {
            return (trimmed[3..].Trim(), "UD");
        }

        if (trimmed.StartsWith("GSQ_RCO_", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("GSQ-RCO-", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("GSQ-RCO_", StringComparison.OrdinalIgnoreCase))
        {
            return (trimmed[8..].Trim(), "GSQ-RCO");
        }

        if (trimmed.StartsWith("i1_", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("i1-", StringComparison.OrdinalIgnoreCase))
        {
            return (trimmed[3..].Trim(), "i1");
        }

        return (trimmed, null);
    }

    /// <summary>
    /// Normalizes the file-type string exposed by llama-server (llama_ftype_name, llama.cpp
    /// PR #25134) into the canonical quant token used by the archive, e.g.
    ///   "Q8_0"                          -> "Q8_0"
    ///   "Q4_K - Medium"                 -> "Q4_K_M"
    ///   "(guessed) Q8_0"                -> "Q8_0"
    ///   "IQ3_S mix - 3.66 bpw"          -> "IQ3_M"   (LLAMA_FTYPE_MOSTLY_IQ3_M)
    ///   "IQ3_XXS - 3.0625 bpw"          -> "IQ3_XXS"
    ///   "TQ2_0 - 2.06 bpw ternary"      -> "TQ2_0"
    ///   "MXFP4 MoE"                     -> "MXFP4_MoE"
    ///   "all F32"                       -> "F32"
    ///   "unknown, may not work"         -> null
    /// Returns null for null/blank/unrecognizable input so callers fall back to name detection.
    /// </summary>
    public static string? NormalizeServerFtype(string? serverFtype)
    {
        if (string.IsNullOrWhiteSpace(serverFtype))
        {
            return null;
        }

        var value = serverFtype.Trim();

        // PR #25134 prepends "(guessed) " when the ftype was inferred rather than read from
        // the GGUF header. The underlying token is still valid, just strip the marker.
        const string GuessedPrefix = "(guessed) ";
        if (value.StartsWith(GuessedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            value = value[GuessedPrefix.Length..].Trim();
        }

        if (ServerFtypeMap.TryGetValue(value, out var canonical))
        {
            return canonical;
        }

        // Case-insensitive match for forks / custom builds emitting e.g. "PQ2_0 - ...", "PTQ1_0", "Q2_0 - ...".
        var dash = value.IndexOf(" - ", StringComparison.Ordinal);
        var head = (dash > 0 ? value[..dash] : value).Trim();
        if (ServerFtypeMap.TryGetValue(head, out canonical))
        {
            return canonical;
        }

        if (head.Length <= 32
            && !head.Contains("unknown", StringComparison.OrdinalIgnoreCase)
            && !head.Contains(' ', StringComparison.Ordinal))
        {
            var matched = QuantRegex().Match(head);
            if (matched.Success && matched.Length == head.Length)
            {
                return NormalizeQuantToken(matched.Value);
            }
        }

        // Unknown / unmapped ftype ("unknown, may not work" or a future quant we have not
        // taught the map). Do not fabricate a label — let the name-based detector try next.
        return null;
    }

    // Verbatim mirror of llama_ftype_name()'s switch in src/llama-model-loader.cpp (PR #25134),
    // extended with newer llama.cpp & Prism-ML / ROCmFP4 tokens (file_types 41, 102, 106, 141, 143).
    private static readonly Dictionary<string, string> ServerFtypeMap = new(StringComparer.Ordinal)
    {
        ["all F32"] = "F32",
        ["F16"] = "F16",
        ["BF16"] = "BF16",
        ["F8_E4M3"] = "F8_E4M3",
        ["FP8"] = "F8_E4M3",
        ["Q1_0"] = "Q1_0",
        ["Q1_0_G128"] = "Q1_0_G128",
        ["Q2_0"] = "Q2_0",
        ["Q3_0"] = "Q3_0",
        ["Q4_0"] = "Q4_0",
        ["Q4_1"] = "Q4_1",
        ["Q5_0"] = "Q5_0",
        ["Q5_1"] = "Q5_1",
        ["Q8_0"] = "Q8_0",
        ["MXFP4 MoE"] = "MXFP4_MoE",
        ["NVFP4"] = "NVFP4",
        ["PQ1_0"] = "PQ1_0",
        ["PQ2_0"] = "PQ2_0",
        ["PTQ1_0"] = "PTQ1_0",
        ["PTQ2_0"] = "PTQ2_0",
        ["ROCmFP4"] = "ROCmFP4",
        ["Q2_K - Medium"] = "Q2_K",
        ["Q2_K - Small"] = "Q2_K_S",
        ["Q3_K - Small"] = "Q3_K_S",
        ["Q3_K - Medium"] = "Q3_K_M",
        ["Q3_K - Large"] = "Q3_K_L",
        ["Q4_K - Small"] = "Q4_K_S",
        ["Q4_K - Medium"] = "Q4_K_M",
        ["Q5_K - Small"] = "Q5_K_S",
        ["Q5_K - Medium"] = "Q5_K_M",
        ["Q6_K"] = "Q6_K",
        ["TQ1_0 - 1.69 bpw ternary"] = "TQ1_0",
        ["TQ2_0 - 2.06 bpw ternary"] = "TQ2_0",
        ["IQ2_XXS - 2.0625 bpw"] = "IQ2_XXS",
        ["IQ2_XS - 2.3125 bpw"] = "IQ2_XS",
        ["IQ2_S - 2.5 bpw"] = "IQ2_S",
        ["IQ2_M - 2.7 bpw"] = "IQ2_M",
        ["IQ3_XS - 3.3 bpw"] = "IQ3_XS",
        ["IQ3_XXS - 3.0625 bpw"] = "IQ3_XXS",
        ["IQ1_S - 1.5625 bpw"] = "IQ1_S",
        ["IQ1_M - 1.75 bpw"] = "IQ1_M",
        ["IQ4_NL - 4.5 bpw"] = "IQ4_NL",
        ["IQ4_XS - 4.25 bpw"] = "IQ4_XS",
        ["IQ3_S - 3.4375 bpw"] = "IQ3_S",
        // LLAMA_FTYPE_MOSTLY_IQ3_M is reported as "IQ3_S mix" — the only ftype whose label is
        // not a clean token prefix, so it needs an explicit entry rather than suffix stripping.
        ["IQ3_S mix - 3.66 bpw"] = "IQ3_M"
    };

    /// <summary>Estimates nominal bit width for a canonical quant label.</summary>
    public static double? EstimateQuantBits(string? quant)
    {
        if (string.IsNullOrWhiteSpace(quant))
        {
            return null;
        }

        var upper = quant.ToUpperInvariant();
        if (upper.Contains("PTQ1", StringComparison.Ordinal) || upper.Contains("PQ1", StringComparison.Ordinal) || upper.Contains("TQ1", StringComparison.Ordinal) || upper.Contains("IQ1", StringComparison.Ordinal) || upper.Contains("Q1_", StringComparison.Ordinal) || upper == "Q1") return 1;
        if (upper.Contains("PTQ2", StringComparison.Ordinal) || upper.Contains("PQ2", StringComparison.Ordinal) || upper.Contains("TQ2", StringComparison.Ordinal) || upper.Contains("IQ2", StringComparison.Ordinal) || upper.Contains("Q2_", StringComparison.Ordinal) || upper == "Q2") return 2;
        if (upper.Contains("IQ3", StringComparison.Ordinal) || upper.Contains("Q3_", StringComparison.Ordinal) || upper == "Q3") return 3;
        if (upper.Contains("ROCMFP4", StringComparison.Ordinal) || upper.Contains("MXFP4", StringComparison.Ordinal) || upper.Contains("NVFP4", StringComparison.Ordinal) || upper.Contains("IQ4", StringComparison.Ordinal) || upper.Contains("Q4_", StringComparison.Ordinal) || upper == "Q4") return 4;
        if (upper.Contains("IQ5", StringComparison.Ordinal) || upper.Contains("Q5_", StringComparison.Ordinal) || upper == "Q5") return 5;
        if (upper.Contains("IQ6", StringComparison.Ordinal) || upper.Contains("Q6_", StringComparison.Ordinal) || upper == "Q6") return 6;
        if (upper.Contains("Q8", StringComparison.Ordinal) || upper.Contains("FP8", StringComparison.Ordinal) || upper.Contains("F8_E4M3", StringComparison.Ordinal)) return 8;
        if (upper.Contains("BF16", StringComparison.Ordinal) || upper.Contains("F16", StringComparison.Ordinal) || upper.Contains("FP16", StringComparison.Ordinal)) return 16;
        if (upper.Contains("F32", StringComparison.Ordinal) || upper.Contains("FP32", StringComparison.Ordinal)) return 32;
        return null;
    }

    /// <summary>
    /// Stable folder/group key combining family and quant, e.g. "qwen3-coder-30b__Q4_K_M".
    /// Safe to use as a directory name on every platform.
    /// </summary>
    public static string GroupKey(string family, string quant)
    {
        var familyPart = TextUtil.SafeFileNamePart(family);
        var quantPart = TextUtil.SafeFileNamePart(quant);
        return $"{familyPart}__{quantPart}";
    }

    private static string StripPathAndExtension(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        // Model ids frequently arrive as a full GGUF path or file name. Take the leaf and
        // drop a trailing .gguf so the quant/family tokens are clean.
        var leaf = raw.Replace('\\', '/');
        var slash = leaf.LastIndexOf('/');
        if (slash >= 0 && slash < leaf.Length - 1)
        {
            leaf = leaf[(slash + 1)..];
        }

        if (leaf.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
        {
            leaf = leaf[..^5];
        }

        // Multi-part GGUF shards like model-00001-of-00003 -> strip the shard suffix.
        leaf = ShardSuffixRegex().Replace(leaf, string.Empty);

        return leaf.Trim();
    }

    /// <summary>Bit-width base of a quant token ("Q6", "IQ4", "BF16", "PQ2"), used to tell a refinement from a contradiction.</summary>
    private static string? QuantBase(string quant)
    {
        var match = QuantBaseRegex().Match(quant);
        return match.Success ? match.Groups[1].Value.ToUpperInvariant() : null;
    }

    /// <summary>
    /// Extracts the quantization methodology token (e.g. <c>UD</c>, <c>GSQ-RCO</c>, <c>i1</c>,
    /// <c>imatrix</c>) without polluting <see cref="ModelIdentityInfo.Quant"/> or <see cref="ModelIdentityInfo.Family"/>.
    /// </summary>
    public static string? DetectQuantMethod(string? stemOrName)
    {
        if (string.IsNullOrWhiteSpace(stemOrName))
        {
            return null;
        }

        var stem = StripPathAndExtension(stemOrName);
        if (GsqRcoMethodRegex().IsMatch(stem))
        {
            return "GSQ-RCO";
        }

        if (UdMethodRegex().IsMatch(stem))
        {
            return "UD";
        }

        if (I1MethodRegex().IsMatch(stem))
        {
            return "i1";
        }

        if (ImatrixMethodRegex().IsMatch(stem))
        {
            return "imatrix";
        }

        return null;
    }

    private static string? DetectQuant(string stem)
    {
        if (string.IsNullOrWhiteSpace(stem))
        {
            return null;
        }

        var match = QuantRegex().Match(stem);
        if (!match.Success)
        {
            return null;
        }

        return NormalizeQuantToken(match.Value);
    }

    private static string NormalizeQuantToken(string rawMatch)
    {
        var value = rawMatch.Trim();
        var upper = value.ToUpperInvariant();
        if (upper.Contains("MXFP4", StringComparison.Ordinal))
        {
            return "MXFP4";
        }

        // Strip methodology prefix if it was captured alongside the quant token.
        if (upper.StartsWith("UD-", StringComparison.Ordinal) || upper.StartsWith("UD_", StringComparison.Ordinal))
        {
            value = value[3..];
            upper = value.ToUpperInvariant();
        }
        else if (upper.StartsWith("GSQ-RCO-", StringComparison.Ordinal) || upper.StartsWith("GSQ_RCO_", StringComparison.Ordinal))
        {
            value = value[8..];
            upper = value.ToUpperInvariant();
        }
        else if (upper.StartsWith("I1-", StringComparison.Ordinal) || upper.StartsWith("I1_", StringComparison.Ordinal))
        {
            value = value[3..];
            upper = value.ToUpperInvariant();
        }

        // Preserve canonical casing for ROCmFP4 variants (e.g. Q4_0-ROCmFP4-COHERENT).
        if (upper.Contains("ROCMFP4", StringComparison.Ordinal))
        {
            return Regex.Replace(upper, "ROCMFP4", "ROCmFP4", RegexOptions.CultureInvariant);
        }

        // Preserve canonical lowercase "-head-" separator in compound head quants (TQ2_0-head-Q4_K).
        if (upper.Contains("-HEAD-", StringComparison.Ordinal) || upper.Contains("_HEAD_", StringComparison.Ordinal))
        {
            return Regex.Replace(upper, "[-_]HEAD[-_]", "-head-", RegexOptions.CultureInvariant);
        }

        return upper switch
        {
            "FP16" => "F16",
            "FP32" => "F32",
            _ => upper
        };
    }

    private static string DeriveFamily(string stem, string? detectedQuant)
    {
        if (string.IsNullOrWhiteSpace(stem))
        {
            return "unknown-model";
        }

        var family = stem;

        // Remove any detected quant token (and an adjacent separator) from the family name.
        if (!string.IsNullOrWhiteSpace(detectedQuant))
        {
            family = QuantStripRegex().Replace(family, string.Empty);
        }

        // Always strip packaging & quantization methodology tokens (UD, GSQ-RCO, i1, imatrix, ...)
        // so methodologies never split a single model into multiple unrelated families.
        family = NoiseRegex().Replace(family, string.Empty);

        // Collapse leftover separators.
        family = SeparatorRegex().Replace(family, "-").Trim('-', '.', '_', ' ');

        return string.IsNullOrWhiteSpace(family) ? "unknown-model" : family.ToLowerInvariant();
    }

    // Compound tokens first (Q4_0-ROCmFP4-COHERENT, NVFP4-Q4_K_M, TQ2_0-head-Q4_K),
    // then ROCmFP4 standalone, Prism-ML ternary/PQ/PTQ, IQ, K-quants with _XXL/_XL/_L/_M/_S/_P,
    // legacy Qn_n (incl. Q1_0, Q1_0_G128, Q2_0, Q4_0_4_4), MXFP4, NVFP4, floats.
    // Methodology prefixes (UD-, GSQ-RCO-, i1-) are stripped cleanly into QuantMethod.
    private const string SingleQuantAtom =
        @"PTQ[12]_0|PQ[12]_0|TQ[12]_0|IQ[1-4]_(?:XXS|XS|S|M|NL)|Q[1-8]_K(?:_(?:XXL|XL|L|M|S|P))?|Q1_0_G\d+|Q[1-8]_[01](?:_[48]_[48])?";

    private const string QuantPattern =
        @"Q[1-8]_[01][-_]ROCmFP4(?:[-_](?:COHERENT|STRIX[-_]LEAN|[A-Z][A-Z0-9_]{1,18}))?"
        + @"|ROCmFP4(?:[-_](?:COHERENT|STRIX[-_]LEAN|[A-Z][A-Z0-9_]{1,18}))?"
        + @"|NVFP4[-_]Q[1-8]_K(?:_(?:XXL|XL|L|M|S|P))?"
        + @"|(?:TQ[12]_0|PQ[12]_0|PTQ[12]_0)[-_]head[-_](?:" + SingleQuantAtom + @")"
        + @"|(?:(?:UD|GSQ[-_]RCO|i1)[-_])?(?:" + SingleQuantAtom + @")"
        + @"|(?:MOE[-_])?MXFP4(?:[-_]MOE)?"
        + @"|NVFP4|F8_E4M3|BF16|FP16|FP32|F16|F32";

    [GeneratedRegex(@"(?<![A-Za-z0-9])(" + QuantPattern + @")(?![A-Za-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex QuantRegex();

    [GeneratedRegex(@"[-_.]?(" + QuantPattern + @")(?![A-Za-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex QuantStripRegex();

    [GeneratedRegex(@"(?:UD[-_]|GSQ[-_]RCO[-_]|i1[-_]|NVFP4[-_])?(PTQ\d|PQ\d|TQ\d|I?Q\d|F8_E4M3|BF16|F16|F32|MXFP4|NVFP4|ROCMFP4)", RegexOptions.IgnoreCase)]
    private static partial Regex QuantBaseRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])gsq[-_]rco(?![A-Za-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex GsqRcoMethodRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])ud(?![A-Za-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex UdMethodRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])i1(?![A-Za-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex I1MethodRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:imatrix|imat)(?![A-Za-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex ImatrixMethodRegex();

    [GeneratedRegex(@"-\d{5}-of-\d{5}$", RegexOptions.IgnoreCase)]
    private static partial Regex ShardSuffixRegex();

    [GeneratedRegex(
        @"(?<![A-Za-z0-9])[-_.]?(gguf|ggml|imatrix|imat|gsq[-_]rco|ud|i1|gptq|awq|exl2|safetensors)(?![A-Za-z0-9])",
        RegexOptions.IgnoreCase)]
    private static partial Regex NoiseRegex();

    [GeneratedRegex(@"[-_.\s]+")]
    private static partial Regex SeparatorRegex();
}

public enum QuantSource
{
    None,
    Name,
    Server,
    Manual
}

public sealed class ModelIdentityInfo
{
    public string RawModelId { get; init; } = string.Empty;
    public string Family { get; init; } = "unknown-model";
    public string Quant { get; init; } = ModelIdentity.UnknownQuant;

    /// <summary>
    /// Quantization methodology extracted separately from <see cref="Quant"/> and
    /// <see cref="Family"/> (e.g. <c>UD</c>, <c>GSQ-RCO</c>, <c>i1</c>, <c>imatrix</c>).
    /// </summary>
    public string? QuantMethod { get; init; }

    public bool QuantWasDetected { get; init; }

    /// <summary>Which precedence layer supplied <see cref="Quant"/> (manual / server / name / none).</summary>
    public QuantSource QuantSource { get; init; } = QuantSource.None;

    public string GroupKey => ModelIdentity.GroupKey(Family, Quant);

    /// <summary>Human-friendly label such as "qwen3-coder-30b (Q4_K_M)".</summary>
    public string DisplayLabel => $"{Family} ({Quant})";
}
