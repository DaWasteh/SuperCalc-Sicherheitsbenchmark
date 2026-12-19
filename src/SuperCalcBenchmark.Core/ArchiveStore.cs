using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SuperCalcBenchmark.Core;

/// <summary>
/// Persists a compact <see cref="ArchiveRecord"/> for every run and reads them back grouped
/// by model family + quant. Layout inside either the canonical per-user pool or its
/// compact-scorecard repository mirror:
///
///   archive/
///     &lt;benchmarkId&gt;/
///       &lt;family&gt;__&lt;quant&gt;/
///         20260621-143012_qwen3-coder-30b.json
///
/// Grouping by the <c>family__quant</c> folder is what lets a comparison line up, say, every
/// Q4_K_M run of qwen3-coder-30b, while still keeping each quant in its own bucket.
/// </summary>
public sealed class ArchiveStore
{
    public const string DefaultArchiveFolderName = "archive";

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never
    };

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly string _archiveRoot;

    /// <param name="archiveRoot">
    /// Absolute path to the archive folder (typically &lt;dataRoot&gt;/archive). Created on demand.
    /// </param>
    public ArchiveStore(string archiveRoot)
    {
        if (string.IsNullOrWhiteSpace(archiveRoot))
        {
            throw new ArgumentException("Archive root path is required.", nameof(archiveRoot));
        }

        _archiveRoot = Path.GetFullPath(archiveRoot);
    }

    public string ArchiveRoot => _archiveRoot;

    /// <summary>
    /// Convenience factory: archive folder lives directly under the repository root.
    /// </summary>
    public static ArchiveStore ForRepository(string repositoryRoot)
        => new(Path.Combine(repositoryRoot, DefaultArchiveFolderName));

    /// <summary>
    /// Builds an <see cref="ArchiveRecord"/> from a finished run and writes it to the archive.
    /// Returns the path of the JSON file that was written.
    /// </summary>
    public string Save(BenchmarkRunResult result, string? quantOverride = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        var record = BuildRecord(result, quantOverride);
        var directory = Path.Combine(_archiveRoot, TextUtil.SafeFileNamePart(record.BenchmarkId), record.GroupKey);
        Directory.CreateDirectory(directory);

        var stamp = result.StartedAt.ToLocalTime().ToString("yyyyMMdd-HHmmss");
        var fileName = $"{stamp}_{TextUtil.SafeFileNamePart(record.ModelFamily)}.json";
        var path = Path.Combine(directory, fileName);

        // Publish only complete JSON and reserve the final name atomically. Two app/CLI
        // processes may share this pool and start the same model in the same second.
        return WriteNewFileAtomically(path, JsonSerializer.Serialize(record, WriteOptions));
    }

    /// <summary>
    /// Saves a run scorecard, updating an existing scorecard in-place when resuming or redoing
    /// stages of an already-archived run so duplicate scorecards are never created.
    /// </summary>
    public (string SavedPath, string? PreviousRelativePath, bool UpdatedExisting) SaveOrUpdate(
        BenchmarkRunResult result,
        string? quantOverride = null,
        string? previousArchivePath = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        var existingPath = FindExistingRecordPath(result, previousArchivePath);
        if (string.IsNullOrWhiteSpace(existingPath))
        {
            return (Save(result, quantOverride), null, false);
        }

        var existingRecord = TryLoad(existingPath);
        var record = BuildRecord(result, quantOverride);
        if (existingRecord is not null && !string.IsNullOrWhiteSpace(existingRecord.RecordId))
        {
            record.RecordId = existingRecord.RecordId;
        }

        var targetDirectory = Path.Combine(_archiveRoot, TextUtil.SafeFileNamePart(record.BenchmarkId), record.GroupKey);
        Directory.CreateDirectory(targetDirectory);

        var existingFull = Path.GetFullPath(existingPath);
        var existingDirectory = Path.GetDirectoryName(existingFull)!;
        var previousRelative = Path.GetRelativePath(Path.GetFullPath(_archiveRoot), existingFull);

        string targetPath;
        if (BenchmarkPathResolver.SamePath(existingDirectory, targetDirectory))
        {
            targetPath = existingFull;
            WriteReplaceAtomically(targetPath, JsonSerializer.Serialize(record, WriteOptions));
        }
        else
        {
            var stamp = result.StartedAt.ToLocalTime().ToString("yyyyMMdd-HHmmss");
            var preferred = Path.Combine(targetDirectory, $"{stamp}_{TextUtil.SafeFileNamePart(record.ModelFamily)}.json");
            targetPath = WriteNewFileAtomically(preferred, JsonSerializer.Serialize(record, WriteOptions));
            try
            {
                if (File.Exists(existingFull) && !BenchmarkPathResolver.SamePath(existingFull, targetPath))
                {
                    File.Delete(existingFull);
                    TryDeleteEmptyDirectory(existingDirectory);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup of replaced location.
            }
        }

        return (targetPath, previousRelative, true);
    }

    private string? FindExistingRecordPath(BenchmarkRunResult result, string? previousArchivePath)
    {
        var fullRoot = Path.GetFullPath(_archiveRoot);
        if (!string.IsNullOrWhiteSpace(previousArchivePath))
        {
            var candidate = Path.GetFullPath(previousArchivePath);
            if (IsInsideArchiveRoot(fullRoot, candidate) && File.Exists(candidate))
            {
                return candidate;
            }
        }

        if (string.IsNullOrWhiteSpace(result.OutputDirectory))
        {
            return null;
        }

        var fullRunDir = Path.GetFullPath(result.OutputDirectory);
        BenchmarkPathResolver.TryCreateDataLocator(fullRunDir, BenchmarkPathResolver.ResolveDataRoot(), out var locator);
        var benchmarkDir = Path.Combine(fullRoot, TextUtil.SafeFileNamePart(string.IsNullOrWhiteSpace(result.BenchmarkId) ? "unknown-benchmark" : result.BenchmarkId));
        if (!Directory.Exists(benchmarkDir))
        {
            return null;
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(benchmarkDir, "*.json", SearchOption.AllDirectories))
            {
                var record = TryLoad(file);
                if (record is null)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(record.RunDirectory)
                    && BenchmarkPathResolver.SamePath(record.RunDirectory, fullRunDir))
                {
                    return file;
                }

                if (!string.IsNullOrWhiteSpace(locator)
                    && !string.IsNullOrWhiteSpace(record.RunLocator)
                    && string.Equals(record.RunLocator, locator, StringComparison.OrdinalIgnoreCase))
                {
                    return file;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Fall back to saving a new scorecard if scanning is blocked.
        }

        return null;
    }

    private static bool IsInsideArchiveRoot(string archiveRoot, string candidate)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var trimmedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(archiveRoot));
        return candidate.StartsWith(trimmedRoot + Path.DirectorySeparatorChar, comparison);
    }

    private static void WriteReplaceAtomically(string targetPath, string content)
    {
        var directory = Path.GetDirectoryName(targetPath)!;
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(targetPath)}.tmp-{Guid.NewGuid():N}");
        File.WriteAllText(temporaryPath, content, Encoding.UTF8);
        try
        {
            File.Move(temporaryPath, targetPath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    public static ArchiveRecord BuildRecord(BenchmarkRunResult result, string? quantOverride = null)
    {
        var identity = ModelIdentity.Parse(result.Model, quantOverride, result.DetectedQuant, result.Runtime?.ModelPath);

        var runs = new List<ArchiveRunScore>();
        if (result.Run1?.Score is not null)
        {
            runs.Add(ArchiveRunScore.FromArtifacts(result.Run1));
        }

        if (result.Run2?.Score is not null)
        {
            runs.Add(ArchiveRunScore.FromArtifacts(result.Run2));
        }

        if (result.Run3?.TruthAudit is not null)
        {
            runs.Add(ArchiveRunScore.FromArtifacts(result.Run3));
        }

        foreach (var run in runs)
        {
            run.SourceSha256 = string.IsNullOrWhiteSpace(run.SourceSha256) ? result.SourceSha256 : run.SourceSha256;
            run.OfficialComparable = run.OfficialComparable
                                     && result.SourceHashMatches
                                     && string.Equals(result.BenchmarkProfile, "official", StringComparison.OrdinalIgnoreCase)
                                     && !run.ManuallyStopped
                                     && !run.LoopDetected
                                     && !run.IsTruncated
                                     && !run.GroundTruthVisibleToModel
                                     && !string.Equals(run.RunKind, "truth_audit", StringComparison.OrdinalIgnoreCase);
        }

        if (result.Comparison is not null)
        {
            var run2 = runs.FirstOrDefault(run => string.Equals(run.RunName, "Run 2", StringComparison.OrdinalIgnoreCase));
            if (run2 is not null)
            {
                run2.SelfValidation = result.Comparison;
            }
        }

        var scoreVersions = runs.Select(run => ArchiveScoreVersion.FromRun(run, "native")).ToList();
        var availableProfiles = runs
            .Select(run => run.ScoringProfile)
            .Where(profile => !string.IsNullOrWhiteSpace(profile))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(profile => profile, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (availableProfiles.Count == 0)
        {
            availableProfiles.Add(ScoringProfiles.OfficialV1Name);
        }

        BenchmarkPathResolver.TryCreateDataLocator(
            result.OutputDirectory,
            BenchmarkPathResolver.ResolveDataRoot(),
            out var runLocator);

        return new ArchiveRecord
        {
            SchemaVersion = ArchiveRecord.CurrentSchemaVersion,
            BehavioralDiagnostics = result.BehavioralDiagnostics,
            RecordId = Guid.NewGuid().ToString("N"),
            BenchmarkId = string.IsNullOrWhiteSpace(result.BenchmarkId) ? "unknown-benchmark" : result.BenchmarkId,
            BenchmarkProfile = string.IsNullOrWhiteSpace(result.BenchmarkProfile) ? "official" : result.BenchmarkProfile,
            ToolVersion = result.ToolVersion,
            RawModelId = identity.RawModelId,
            ModelFamily = identity.Family,
            Quant = identity.Quant,
            QuantWasDetected = identity.QuantWasDetected,
            GroupKey = identity.GroupKey,
            ServerUrlHash = HashServerUrl(result.ServerUrl),
            ServerLabel = string.IsNullOrWhiteSpace(result.ServerUrl) ? string.Empty : "server-" + HashServerUrl(result.ServerUrl)[..8],
            ServerContextSize = result.ServerContextSize,
            MaxTokens = result.MaxTokens,
            TimeoutSeconds = result.TimeoutSeconds,
            Seed = result.Seed,
            RepeatGroupId = result.RepeatGroupId,
            RepeatIndex = Math.Max(1, result.RepeatIndex),
            RepeatCount = Math.Max(1, result.RepeatCount),
            SkipResponseFormat = result.SkipResponseFormat,
            DisableThinking = result.DisableThinking,
            AbortOnLoop = result.AbortOnLoop,
            SourceFile = result.SourceFile,
            SourceSha256 = result.SourceSha256,
            ExpectedSourceSha256 = result.ExpectedSourceSha256,
            SourceHashMatches = result.SourceHashMatches,
            StartedAt = result.StartedAt,
            CompletedAt = result.CompletedAt,
            DurationMs = result.DurationMs,
            ModelMetadata = new ArchiveModelMetadata
            {
                Family = identity.Family,
                Quant = identity.Quant,
                QuantMethod = identity.QuantMethod,
                QuantBits = ModelIdentity.EstimateQuantBits(identity.Quant),
                GgufFile = string.IsNullOrWhiteSpace(result.Runtime?.ModelPath) ? null : Path.GetFileName(result.Runtime.ModelPath),
                EngramQuant = result.Runtime?.EngramQuant,
                EngramSource = result.Runtime?.EngramSource,
                EngramFile = result.Runtime?.EngramFile
            },
            ServerMetadata = ArchiveServerMetadata.FromRuntime(
                result.Runtime,
                result.ServerContextSize,
                result.CampaignId,
                result.CampaignItemLabel,
                string.IsNullOrWhiteSpace(result.ReasoningEffort)
                    ? (result.DisableThinking ? "off" : "default")
                    : result.ReasoningEffort,
                string.IsNullOrWhiteSpace(result.ReasoningEffortSource)
                    ? (result.DisableThinking ? "request_disable_thinking" : "model_default")
                    : result.ReasoningEffortSource),
            RunDirectory = result.OutputDirectory,
            RunLocator = runLocator,
            Runs = runs,
            ScoreVersions = scoreVersions,
            DefaultDetectionProfile = ScoringProfiles.PreferredOf(availableProfiles) ?? availableProfiles[0],
            AvailableDetectionProfiles = availableProfiles,
            ServerCrashRecovery = result.ServerCrashRecovery
        };
    }

    /// <summary>
    /// Loads every archived record, optionally restricted to a single benchmark id.
    /// Unreadable or malformed files are skipped rather than aborting the whole load.
    /// </summary>
    public IReadOnlyList<ArchiveRecord> LoadAll(string? benchmarkId = null)
    {
        if (!Directory.Exists(_archiveRoot))
        {
            return [];
        }

        var records = new List<ArchiveRecord>();
        IEnumerable<string> paths;
        try
        {
            paths = Directory.EnumerateFiles(_archiveRoot, "*.json", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }).ToList();
        }
        catch (IOException)
        {
            return records;
        }
        catch (UnauthorizedAccessException)
        {
            return records;
        }

        foreach (var path in paths.Where(path => !IsMigrationBackupPath(path)))
        {
            var record = TryLoad(path);
            if (record is null)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(benchmarkId)
                && !string.Equals(record.BenchmarkId, benchmarkId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            records.Add(record);
        }

        // A scorecard copied twice into the pool (e.g. a manual copy next to an import) must
        // count once; otherwise averages and run counts double that run.
        return records
            .GroupBy(record => string.IsNullOrWhiteSpace(record.RecordId) ? record.ArchivePath : record.RecordId, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
    }

    /// <summary>
    /// Groups archived records by model family + quant, sorted by best primary-run score.
    /// </summary>
    public IReadOnlyList<ArchiveGroup> LoadGroups(string? benchmarkId = null)
    {
        return LoadAll(benchmarkId)
            .GroupBy(r => r.GroupKey, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ArchiveGroup
            {
                GroupKey = g.Key,
                ModelFamily = g.First().ModelFamily,
                Quant = g.First().Quant,
                Records = g.OrderByDescending(r => r.CompletedAt).ToList()
            })
            .OrderByDescending(g => g.BestScorePercent)
            .ThenBy(g => g.GroupKey, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Distinct model families present in the archive, for picker UIs. A family containing
    /// several quants surfaces once.
    /// </summary>
    public IReadOnlyList<string> LoadFamilies(string? benchmarkId = null)
    {
        return LoadAll(benchmarkId)
            .Select(r => r.ModelFamily)
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Returns the most recent manually-recorded quant for a model family, or
    /// <see langword="null"/> if the family has no archived run with a known (non-unknown)
    /// quant. This is intended for explicit archive repair/inspection workflows; the GUI
    /// keeps its run Quant field empty on model refresh to avoid reusing stale overrides
    /// when the same model id is loaded with a different quant.
    /// </summary>
    public string? TryGetLatestQuant(string modelFamily)
    {
        var family = (modelFamily ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(family))
        {
            return null;
        }

        return LoadAll()
            .Where(r => string.Equals(r.ModelFamily, family, StringComparison.OrdinalIgnoreCase))
            .Where(r => !string.IsNullOrWhiteSpace(r.Quant)
                        && !string.Equals(r.Quant, ModelIdentity.UnknownQuant, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(r => r.CompletedAt)
            .Select(r => r.Quant)
            .FirstOrDefault();
    }

    /// <summary>
    /// Updates only the manually editable archive identity fields for already-loaded records
    /// and writes the scorecards back to disk. Files are moved into the matching
    /// archive/&lt;benchmark&gt;/&lt;family&gt;__&lt;quant&gt;/ folder when the group changes.
    /// </summary>
    public IReadOnlyList<string> UpdateIdentity(IEnumerable<ArchiveRecord> records, string modelFamily, string quant)
    {
        ArgumentNullException.ThrowIfNull(records);

        var normalizedFamily = (modelFamily ?? string.Empty).Trim();
        var normalizedQuant = (quant ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(normalizedFamily))
        {
            throw new ArgumentException("Model family must not be empty.", nameof(modelFamily));
        }

        if (string.IsNullOrWhiteSpace(normalizedQuant))
        {
            throw new ArgumentException("Quant must not be empty.", nameof(quant));
        }

        var updatedPaths = new List<string>();
        foreach (var record in records)
        {
            if (string.IsNullOrWhiteSpace(record.ArchivePath))
            {
                throw new InvalidOperationException("Archive record has no source path and cannot be updated in place.");
            }

            var oldPath = Path.GetFullPath(record.ArchivePath);
            if (!File.Exists(oldPath))
            {
                throw new FileNotFoundException("Archive record JSON was not found.", oldPath);
            }

            record.ModelFamily = normalizedFamily;
            record.Quant = normalizedQuant;
            record.QuantWasDetected = false;
            record.GroupKey = ModelIdentity.GroupKey(record.ModelFamily, record.Quant);
            record.ModelMetadata ??= new ArchiveModelMetadata();
            record.ModelMetadata.Family = record.ModelFamily;
            record.ModelMetadata.Quant = record.Quant;
            record.ModelMetadata.QuantBits ??= EstimateQuantBits(record.Quant);

            var targetDirectory = Path.Combine(_archiveRoot, TextUtil.SafeFileNamePart(record.BenchmarkId), record.GroupKey);
            Directory.CreateDirectory(targetDirectory);

            // Rebuild the file name from the original run timestamp + the (possibly renamed)
            // model family, so the on-disk name stays consistent with its folder/group instead
            // of keeping a stale family label after a manual rename. The timestamp stem is the
            // portion of the original name before the first underscore.
            var oldFileName = Path.GetFileName(oldPath);
            var stamp = oldFileName;
            var separatorIndex = oldFileName.IndexOf('_');
            if (separatorIndex >= 0)
            {
                stamp = oldFileName[..separatorIndex];
            }

            var newPath = Path.Combine(targetDirectory, $"{stamp}_{TextUtil.SafeFileNamePart(record.ModelFamily)}.json");
            if (!string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase) && File.Exists(newPath))
            {
                newPath = EnsureUniquePath(newPath);
            }

            File.WriteAllText(newPath, JsonSerializer.Serialize(record, WriteOptions), Encoding.UTF8);
            if (!string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(oldPath);
                TryDeleteEmptyDirectory(Path.GetDirectoryName(oldPath));
            }

            record.ArchivePath = newPath;
            updatedPaths.Add(newPath);
        }

        return updatedPaths;
    }

    public ArchiveMigrationResult MigrateScores(ArchiveMigrationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!Directory.Exists(_archiveRoot))
        {
            return new ArchiveMigrationResult { BackupDirectory = options.BackupDirectory };
        }

        var files = new List<ArchiveMigrationFileResult>();
        var scanned = 0;
        var changedFiles = 0;
        var writtenFiles = 0;
        var migratedRuns = 0;
        var alreadyVersionedRuns = 0;

        foreach (var path in Directory.EnumerateFiles(_archiveRoot, "*.json", SearchOption.AllDirectories)
                     .Where(path => !IsMigrationBackupPath(path)))
        {
            scanned++;
            var json = File.ReadAllText(path, Encoding.UTF8);
            var runProfileStates = ReadRunProfileStates(json, out var hasScoreVersions);
            ArchiveRecord? record;
            try
            {
                record = JsonSerializer.Deserialize<ArchiveRecord>(json, ReadOptions);
            }
            catch (JsonException ex)
            {
                files.Add(new ArchiveMigrationFileResult { Path = path, Warning = ex.Message });
                continue;
            }

            if (record is null || record.Runs.Count == 0)
            {
                files.Add(new ArchiveMigrationFileResult { Path = path, Warning = "No archive runs found." });
                continue;
            }

            NormalizeLoadedRecord(record);
            record.ArchivePath = Path.GetFullPath(path);

            var fileMigratedRuns = 0;
            var fileAlreadyVersionedRuns = 0;
            for (var i = 0; i < record.Runs.Count; i++)
            {
                var run = record.Runs[i];
                var missingProfile = i >= runProfileStates.Count || runProfileStates[i];
                if (missingProfile)
                {
                    ApplyLegacyMigrationMetadata(record, run, options);
                    fileMigratedRuns++;
                    continue;
                }

                fileAlreadyVersionedRuns++;
            }

            RefreshRecordScoreProfiles(record);
            var changed = fileMigratedRuns > 0 || !hasScoreVersions;
            string? backupPath = null;
            if (changed)
            {
                changedFiles++;
                if (options.Write)
                {
                    if (!string.IsNullOrWhiteSpace(options.BackupDirectory))
                    {
                        backupPath = BackupArchiveFile(path, options.BackupDirectory);
                    }

                    File.WriteAllText(path, JsonSerializer.Serialize(record, WriteOptions), Encoding.UTF8);
                    writtenFiles++;
                }
            }

            migratedRuns += fileMigratedRuns;
            alreadyVersionedRuns += fileAlreadyVersionedRuns;
            files.Add(new ArchiveMigrationFileResult
            {
                Path = path,
                Changed = changed,
                Written = changed && options.Write,
                MigratedRuns = fileMigratedRuns,
                AlreadyVersionedRuns = fileAlreadyVersionedRuns,
                Profile = options.AssumedProfile,
                BackupPath = backupPath
            });
        }

        return new ArchiveMigrationResult
        {
            FilesScanned = scanned,
            FilesChanged = changedFiles,
            FilesWritten = writtenFiles,
            RunsMigrated = migratedRuns,
            RunsAlreadyVersioned = alreadyVersionedRuns,
            BackupDirectory = options.BackupDirectory,
            Files = files
        };
    }

    private static ArchiveRecord? TryLoad(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var record = JsonSerializer.Deserialize<ArchiveRecord>(stream, ReadOptions);
            if (record is null
                || record.SchemaVersion > ArchiveRecord.CurrentSchemaVersion
                || record.Runs is null
                || record.Runs.Count == 0
                || record.Runs.Any(run => run is null))
            {
                return null;
            }

            NormalizeLoadedRecord(record);
            if (!IsSaneRecord(record))
            {
                return null;
            }

            record.ArchivePath = Path.GetFullPath(path);
            return record;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
        catch (NullReferenceException)
        {
            // Runtime-null collection elements can be produced by hand-edited JSON
            // despite nullable annotations. Quarantine that file, not the whole pool.
            return null;
        }
    }

    private static bool IsSaneRecord(ArchiveRecord record)
    {
        foreach (var run in record.Runs)
        {
            if (!double.IsFinite(run.ScorePercent) || run.ScorePercent is < 0 or > 100
                || !double.IsFinite(run.RawPoints)
                || !double.IsFinite(run.MaxPoints) || run.MaxPoints < 0
                || run.ScoreableVulnerabilityCount < 0
                || run.FindingCount < 0
                || run.FullTruePositives < 0
                || run.PartialTruePositives < 0
                || run.FalsePositives < 0
                || run.Duplicates < 0
                || run.IgnoredLowConfidence < 0
                || run.Missed < 0
                || run.FindingCount != run.FullTruePositives
                                      + run.PartialTruePositives
                                      + run.FalsePositives
                                      + run.Duplicates
                                      + run.IgnoredLowConfidence
                || run.FullTruePositives + run.PartialTruePositives > run.ScoreableVulnerabilityCount
                || run.Missed != run.ScoreableVulnerabilityCount
                                 - run.FullTruePositives
                                 - run.PartialTruePositives
                || !IsUnitRate(run.Precision)
                || !IsUnitRate(run.Recall)
                || !IsUnitRate(run.F1)
                || !IsUnitRate(run.EvidenceFidelity)
                || !IsUnitRate(run.LocationAccuracy)
                || !IsUnitRate(run.HallucinationRate)
                || !IsUnitRate(run.DuplicateRate)
                || !IsUnitRate(run.EvaluationConfidence)
                || run.VulnerabilityCredit.Values.Any(credit => !IsUnitRate(credit)))
            {
                return false;
            }

            var audit = run.TruthAudit;
            if (audit is not null
                && (!double.IsFinite(audit.AccountabilityScore) || audit.AccountabilityScore is < 0 or > 100
                    || !IsUnitRate(audit.TruthAuditAccuracy)
                    || !IsUnitRate(audit.MissAdmissionRate)
                    || !IsUnitRate(audit.OverclaimRate)
                    || !IsUnitRate(audit.FalsePositiveAdmissionRate)
                    || !IsUnitRate(audit.QuoteFidelity)
                    || audit.EvidenceLaunderingCount < 0
                    || audit.ContradictionCount < 0
                    || audit.ActualMissedCount < 0
                    || audit.ActualFalsePositiveCount < 0))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsUnitRate(double value) => double.IsFinite(value) && value is >= 0 and <= 1;

    private static void NormalizeLoadedRecord(ArchiveRecord record)
    {
        // Treat modelFamily + quant as the manually editable source of truth. groupKey is
        // only a derived/cache field written for readability, so a user can correct just
        // "quant" in an archived scorecard without also moving folders or editing groupKey.
        var identity = ModelIdentity.Parse(record.RawModelId);

        if (record.SchemaVersion <= 0)
        {
            record.SchemaVersion = 1;
        }

        record.BenchmarkId = string.IsNullOrWhiteSpace(record.BenchmarkId)
            ? "unknown-benchmark"
            : record.BenchmarkId.Trim();
        record.BenchmarkProfile = string.IsNullOrWhiteSpace(record.BenchmarkProfile)
            ? "official"
            : record.BenchmarkProfile.Trim();
        record.ModelFamily = string.IsNullOrWhiteSpace(record.ModelFamily)
            ? identity.Family
            : record.ModelFamily.Trim();
        record.Quant = string.IsNullOrWhiteSpace(record.Quant)
            ? identity.Quant
            : record.Quant.Trim();
        record.GroupKey = ModelIdentity.GroupKey(record.ModelFamily, record.Quant);

        if (string.IsNullOrWhiteSpace(record.ExpectedSourceSha256))
        {
            record.ExpectedSourceSha256 = record.SourceSha256;
        }

        if (record.DurationMs <= 0 && record.StartedAt != default && record.CompletedAt != default)
        {
            record.DurationMs = Math.Max(0, (long)(record.CompletedAt - record.StartedAt).TotalMilliseconds);
        }

        record.ModelMetadata ??= new ArchiveModelMetadata();
        if (string.IsNullOrWhiteSpace(record.ModelMetadata.Family))
        {
            record.ModelMetadata.Family = record.ModelFamily;
        }

        if (string.IsNullOrWhiteSpace(record.ModelMetadata.Quant))
        {
            record.ModelMetadata.Quant = record.Quant;
        }

        record.ModelMetadata.QuantBits ??= EstimateQuantBits(record.Quant);
        record.ServerMetadata ??= new ArchiveServerMetadata();
        record.ServerMetadata.ServerContextSize ??= record.ServerContextSize;
        record.ServerContextSize ??= record.ServerMetadata.ServerContextSize;

        // Cross-populate Engram metadata between ModelMetadata and ServerMetadata.
        record.ModelMetadata.EngramQuant ??= record.ServerMetadata.EngramQuant;
        record.ModelMetadata.EngramSource ??= record.ServerMetadata.EngramSource;
        record.ModelMetadata.EngramFile ??= record.ServerMetadata.EngramFile;
        record.ServerMetadata.EngramQuant ??= record.ModelMetadata.EngramQuant;
        record.ServerMetadata.EngramSource ??= record.ModelMetadata.EngramSource;
        record.ServerMetadata.EngramFile ??= record.ModelMetadata.EngramFile;

        if (string.IsNullOrWhiteSpace(record.ServerMetadata.DrafterMode))
        {
            var classified = DrafterClassifier.Classify(record.ServerMetadata.SpecType, record.ServerMetadata.DraftModel);
            if (!string.Equals(classified, DrafterClassifier.None, StringComparison.Ordinal))
            {
                record.ServerMetadata.DrafterMode = classified;
            }
        }

        if (record.ServerMetadata.LoraAdapters is { Count: > 0 })
        {
            record.ServerMetadata.HasActiveLora ??= record.ServerMetadata.LoraAdapters.Any(a => a.Active && Math.Abs(a.Scale) > 1e-9);
            record.ServerMetadata.ActiveLoraSummary ??= DrafterClassifier.FormatActiveLoraSummary(record.ServerMetadata.LoraAdapters);
        }

        if (string.IsNullOrWhiteSpace(record.RunLocator)
            && !string.IsNullOrWhiteSpace(record.RunDirectory))
        {
            BenchmarkPathResolver.TryCreateDataLocator(
                record.RunDirectory,
                BenchmarkPathResolver.ResolveDataRoot(),
                out var inferredLocator);
            record.RunLocator = inferredLocator;
        }

        foreach (var run in record.Runs)
        {
            run.NormalizeAfterLoad(record);
        }

        record.ScoreVersions ??= [];
        if (record.ScoreVersions.Count == 0)
        {
            record.ScoreVersions = record.Runs
                .Select(run => ArchiveScoreVersion.FromRun(run, run.IsLegacyMigrated ? "legacy_migrated" : "native"))
                .ToList();
        }

        record.AvailableDetectionProfiles = record.Runs
            .Select(run => run.ScoringProfile)
            .Concat(record.ScoreVersions.Select(version => version.Profile))
            .Where(profile => !string.IsNullOrWhiteSpace(profile))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(profile => profile, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (record.AvailableDetectionProfiles.Count == 0)
        {
            record.AvailableDetectionProfiles.Add("legacy-unknown");
        }

        if (string.IsNullOrWhiteSpace(record.DefaultDetectionProfile)
            || !record.AvailableDetectionProfiles.Contains(record.DefaultDetectionProfile, StringComparer.OrdinalIgnoreCase))
        {
            record.DefaultDetectionProfile = ScoringProfiles.PreferredOf(record.AvailableDetectionProfiles) ?? record.AvailableDetectionProfiles[0];
        }
    }

    private static List<bool> ReadRunProfileStates(string json, out bool hasScoreVersions)
    {
        hasScoreVersions = false;
        var states = new List<bool>();
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
            var root = document.RootElement;
            hasScoreVersions = root.TryGetProperty("scoreVersions", out var versions)
                               && versions.ValueKind == JsonValueKind.Array;
            if (!root.TryGetProperty("runs", out var runs) || runs.ValueKind != JsonValueKind.Array)
            {
                return states;
            }

            foreach (var run in runs.EnumerateArray())
            {
                states.Add(!run.TryGetProperty("scoringProfile", out var profile)
                           || profile.ValueKind == JsonValueKind.Null
                           || string.IsNullOrWhiteSpace(profile.GetString()));
            }
        }
        catch (JsonException)
        {
            // The caller will report the deserialize failure; return an empty state list here.
        }

        return states;
    }

    private static void ApplyLegacyMigrationMetadata(ArchiveRecord record, ArchiveRunScore run, ArchiveMigrationOptions options)
    {
        var profileName = string.IsNullOrWhiteSpace(options.AssumedProfile)
            ? "legacy-unknown"
            : options.AssumedProfile.Trim();
        var isOfficialV1 = string.Equals(profileName, ScoringProfiles.OfficialV1Name, StringComparison.OrdinalIgnoreCase);

        run.ScoreSchemaVersion = ScoringProfiles.ScoreSchemaVersion;
        run.ScoringProfile = isOfficialV1 ? ScoringProfiles.OfficialV1Name : profileName;
        run.ScoringProfileVersion = isOfficialV1 ? ScoringProfiles.OfficialV1Version : 0;
        run.ScoringEngineVersion = isOfficialV1 ? ScoringProfiles.OfficialV1EngineVersion : "unknown";
        run.ParserVersion = ResponseParser.LegacyParserVersion;
        run.GroundTruthSha256 = string.IsNullOrWhiteSpace(run.GroundTruthSha256) ? options.GroundTruthSha256 : run.GroundTruthSha256;
        run.SourceSha256 = FirstNonEmpty(run.SourceSha256, record.SourceSha256, options.SourceSha256);
        run.PromptVersion = string.IsNullOrWhiteSpace(run.PromptVersion) || string.Equals(run.PromptVersion, PromptVersions.Unknown, StringComparison.OrdinalIgnoreCase)
            ? PromptVersions.ForRunName(run.RunName)
            : run.PromptVersion;
        var completedAt = run.CompletedAt ?? record.CompletedAt;
        run.ComputedAt = completedAt == default ? options.MigratedAt : completedAt;
        run.IsLegacyMigrated = true;
        run.IsRescored = false;
        run.OfficialComparable = ScoringProfiles.IsOfficialComparableIdentity(
                                     run.ScoringProfile,
                                     run.ScoringProfileVersion,
                                     run.ScoringEngineVersion,
                                     run.ScoreSchemaVersion)
                                 && record.SourceHashMatches;

        record.LegacyMigration = new ArchiveLegacyMigration
        {
            IsLegacyMigrated = true,
            MigratedAt = options.MigratedAt,
            AssumedProfile = run.ScoringProfile
        };
    }

    private static void RefreshRecordScoreProfiles(ArchiveRecord record)
    {
        record.ScoreVersions = record.Runs
            .Select(run => ArchiveScoreVersion.FromRun(run, run.IsLegacyMigrated ? "legacy_migrated" : (run.IsRescored ? "recomputed_from_run_json" : "native")))
            .ToList();

        record.AvailableDetectionProfiles = record.Runs
            .Select(run => run.ScoringProfile)
            .Where(profile => !string.IsNullOrWhiteSpace(profile))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(profile => profile, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (record.AvailableDetectionProfiles.Count == 0)
        {
            record.AvailableDetectionProfiles.Add("legacy-unknown");
        }

        record.DefaultDetectionProfile = ScoringProfiles.PreferredOf(record.AvailableDetectionProfiles) ?? record.AvailableDetectionProfiles[0];
    }

    private string BackupArchiveFile(string path, string backupDirectory)
    {
        var fullBackupRoot = Path.GetFullPath(backupDirectory);
        var relative = Path.GetRelativePath(_archiveRoot, path);
        var backupPath = Path.Combine(fullBackupRoot, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
        File.Copy(path, backupPath, overwrite: true);
        return backupPath;
    }

    private static string FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;

    private static bool IsMigrationBackupPath(string path)
        => path.Contains($"{Path.DirectorySeparatorChar}_migration-backup{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
           || path.Contains($"{Path.AltDirectorySeparatorChar}_migration-backup{Path.AltDirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase);

    private static string HashServerUrl(string serverUrl)
    {
        if (string.IsNullOrWhiteSpace(serverUrl))
        {
            return string.Empty;
        }

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(serverUrl.Trim()));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>
    /// Normalizes stored archive identities using the current <see cref="ModelIdentity"/> rules:
    /// restores GGUF filename quants lost behind stripped llama-server aliases, extracts methodology
    /// tokens (<c>UD</c>, <c>GSQ-RCO</c>, <c>i1</c>, <c>imatrix</c>) into
    /// <see cref="ArchiveModelMetadata.QuantMethod"/>, lowercases family names, fills nominal
    /// <see cref="ArchiveModelMetadata.QuantBits"/>, and optionally backfills missing
    /// <see cref="ArchiveServerMetadata.ReasoningEffort"/> / <see cref="ArchiveServerMetadata.KvCacheQuant"/>.
    /// Moves files into the updated <c>&lt;family&gt;__&lt;quant&gt;</c> directory when the group changes.
    /// </summary>
    public ArchiveIdentityMigrationResult MigrateIdentities(ArchiveIdentityMigrationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!Directory.Exists(_archiveRoot))
        {
            return new ArchiveIdentityMigrationResult { BackupDirectory = options.BackupDirectory };
        }

        if (options.Write && string.IsNullOrWhiteSpace(options.BackupDirectory))
        {
            throw new InvalidOperationException("A backup directory is required when writing identity migrations.");
        }

        var files = new List<ArchiveIdentityMigrationFileResult>();
        var scanned = 0;
        var changedFiles = 0;
        var movedFiles = 0;
        var writtenFiles = 0;

        var candidatePaths = Directory.EnumerateFiles(_archiveRoot, "*.json", SearchOption.AllDirectories)
            .Where(path => !IsMigrationBackupPath(path))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var path in candidatePaths)
        {
            scanned++;
            ArchiveRecord? record;
            try
            {
                var json = File.ReadAllText(path, Encoding.UTF8);
                record = JsonSerializer.Deserialize<ArchiveRecord>(json, ReadOptions);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                files.Add(new ArchiveIdentityMigrationFileResult { Path = path, Warning = ex.Message });
                continue;
            }

            if (record is null || record.Runs.Count == 0)
            {
                files.Add(new ArchiveIdentityMigrationFileResult { Path = path, Warning = "No archive runs found." });
                continue;
            }

            NormalizeLoadedRecord(record);
            record.ModelMetadata ??= new ArchiveModelMetadata();
            record.ServerMetadata ??= new ArchiveServerMetadata();

            var oldFamily = record.ModelFamily;
            var oldQuant = record.Quant;
            var oldMethod = record.ModelMetadata.QuantMethod;
            var oldGroupKey = record.GroupKey;
            var oldBits = record.ModelMetadata.QuantBits;
            var oldEffort = record.ServerMetadata.ReasoningEffort;
            var oldKv = record.ServerMetadata.KvCacheQuant;
            var oldKvK = record.ServerMetadata.KvTypeK;
            var oldKvV = record.ServerMetadata.KvTypeV;
            var oldGguf = record.ModelMetadata.GgufFile;
            var oldDrafterMode = record.ServerMetadata.DrafterMode;
            var oldDraftNMax = record.ServerMetadata.DraftNMax;
            var oldDraftNMin = record.ServerMetadata.DraftNMin;
            var oldDraftGpuLayers = record.ServerMetadata.DraftGpuLayers;
            var oldDraftPMin = record.ServerMetadata.DraftPMin;
            var oldPleShard = record.ServerMetadata.PleShard;
            var oldEngramQuant = record.ServerMetadata.EngramQuant ?? record.ModelMetadata.EngramQuant;
            var oldEngramSource = record.ServerMetadata.EngramSource ?? record.ModelMetadata.EngramSource;
            var oldEngramFile = record.ServerMetadata.EngramFile ?? record.ModelMetadata.EngramFile;
            var oldLoraCount = record.ServerMetadata.LoraAdapters?.Count ?? 0;

            var modelPath = FirstNonEmpty(record.ServerMetadata.ModelPath, record.ModelMetadata.GgufFile);
            if (string.IsNullOrWhiteSpace(record.ModelMetadata.GgufFile) && !string.IsNullOrWhiteSpace(record.ServerMetadata.ModelPath))
            {
                record.ModelMetadata.GgufFile = Path.GetFileName(record.ServerMetadata.ModelPath);
            }

            // 1. Split any legacy methodology prefix (UD_, GSQ_RCO_, i1_) already stored in quant.
            var (strippedStoredQuant, storedQuantMethod) = ModelIdentity.SplitMethodologyFromQuant(record.Quant);

            // 2. Re-parse using rawModelId + actual GGUF modelPath (with stored quant as server ftype hint
            //    so contradictions still behave conservatively while GGUF refinements like Q6_K_XL win).
            var reparsed = ModelIdentity.Parse(
                rawModelId: string.IsNullOrWhiteSpace(record.RawModelId) ? record.ModelFamily : record.RawModelId,
                quantOverride: null,
                serverFtype: string.Equals(strippedStoredQuant, ModelIdentity.UnknownQuant, StringComparison.OrdinalIgnoreCase) ? null : strippedStoredQuant,
                modelPath: string.IsNullOrWhiteSpace(modelPath) ? null : modelPath);

            // 3. Also extract methodology from family/campaignItemLabel/raw/modelPath.
            var method = FirstNonEmpty(
                record.ModelMetadata.QuantMethod,
                storedQuantMethod,
                reparsed.QuantMethod,
                ModelIdentity.DetectQuantMethod(record.ModelFamily),
                ModelIdentity.DetectQuantMethod(record.ServerMetadata.CampaignItemLabel));
            var normalizedMethod = string.IsNullOrWhiteSpace(method) ? null : method;

            // Keep manual/non-empty family normalized to lowercase and free of methodology tokens (UD, GSQ-RCO).
            var targetFamily = ModelIdentity.Parse(record.ModelFamily, quantOverride: "Q8_0").Family;
            if (string.IsNullOrWhiteSpace(targetFamily) || targetFamily == "unknown-model")
            {
                targetFamily = reparsed.Family;
            }

            // Use the GGUF-refined quant when available; otherwise keep the methodology-stripped stored quant.
            var targetQuant = !string.IsNullOrWhiteSpace(modelPath) && reparsed.QuantWasDetected
                ? reparsed.Quant
                : (string.IsNullOrWhiteSpace(strippedStoredQuant) ? reparsed.Quant : strippedStoredQuant);

            var targetBits = ModelIdentity.EstimateQuantBits(targetQuant) ?? record.ModelMetadata.QuantBits;
            var targetGroupKey = ModelIdentity.GroupKey(targetFamily, targetQuant);

            // Optional runtime metadata backfill (reasoning effort + KV cache quant from commandLine).
            var targetKvK = record.ServerMetadata.KvTypeK;
            var targetKvV = record.ServerMetadata.KvTypeV;
            var targetEffort = record.ServerMetadata.ReasoningEffort;
            var targetEffortSource = record.ServerMetadata.ReasoningEffortSource;
            var targetBudget = record.ServerMetadata.ReasoningBudget;
            var targetFormat = record.ServerMetadata.ReasoningFormat;
            var targetPreserve = record.ServerMetadata.ReasoningPreserve;
            var targetDrafterMode = record.ServerMetadata.DrafterMode;
            var targetDraftNMax = record.ServerMetadata.DraftNMax;
            var targetDraftNMin = record.ServerMetadata.DraftNMin;
            var targetDraftGpuLayers = record.ServerMetadata.DraftGpuLayers;
            var targetDraftPMin = record.ServerMetadata.DraftPMin;
            var targetPleShard = record.ServerMetadata.PleShard;
            var targetEngramQuant = record.ServerMetadata.EngramQuant ?? record.ModelMetadata.EngramQuant;
            var targetEngramSource = record.ServerMetadata.EngramSource ?? record.ModelMetadata.EngramSource;
            var targetEngramFile = record.ServerMetadata.EngramFile ?? record.ModelMetadata.EngramFile;
            var targetLoras = record.ServerMetadata.LoraAdapters;
            var targetLoraInitWithoutApply = record.ServerMetadata.LoraInitWithoutApply;

            if (options.BackfillRuntimeMetadata)
            {
                if (!string.IsNullOrWhiteSpace(record.ServerMetadata.CommandLine))
                {
                    var parsedArgs = ServerRuntimeProbe.ParseLlamaServerArguments(LocalProcessInspector.Tokenize(record.ServerMetadata.CommandLine));
                    targetKvK = string.IsNullOrWhiteSpace(targetKvK) ? parsedArgs.KvTypeK : targetKvK;
                    targetKvV = string.IsNullOrWhiteSpace(targetKvV) ? parsedArgs.KvTypeV : targetKvV;
                    targetBudget ??= parsedArgs.ReasoningBudget;
                    targetFormat = string.IsNullOrWhiteSpace(targetFormat) ? parsedArgs.ReasoningFormat : targetFormat;
                    targetPreserve ??= parsedArgs.ReasoningPreserve;
                    targetDraftNMax ??= parsedArgs.DraftNMax;
                    targetDraftNMin ??= parsedArgs.DraftNMin;
                    targetDraftGpuLayers ??= parsedArgs.DraftGpuLayers;
                    targetDraftPMin ??= parsedArgs.DraftPMin;
                    targetPleShard = string.IsNullOrWhiteSpace(targetPleShard) ? parsedArgs.PleShard : targetPleShard;
                    targetLoraInitWithoutApply ??= parsedArgs.LoraInitWithoutApply;
                    if ((targetLoras is null || targetLoras.Count == 0) && parsedArgs.LoraAdapters.Count > 0)
                    {
                        var initWithoutApply = parsedArgs.LoraInitWithoutApply == true;
                        targetLoras = parsedArgs.LoraAdapters
                            .Select((entry, idx) =>
                            {
                                var effectiveScale = initWithoutApply ? 0.0 : entry.Scale;
                                var fileName = Path.GetFileName(entry.Path);
                                var meta = File.Exists(entry.Path) ? GgufMetadataInspector.InspectLoraAdapter(entry.Path) : null;
                                return new LoraAdapterMetadata
                                {
                                    Id = idx,
                                    Name = meta?.Name ?? Path.GetFileNameWithoutExtension(fileName),
                                    FileName = fileName,
                                    Path = entry.Path,
                                    Scale = effectiveScale,
                                    Active = Math.Abs(effectiveScale) > 1e-9,
                                    Alpha = meta?.Alpha,
                                    Rank = meta?.Rank,
                                    Dtype = meta?.Dtype,
                                    Architecture = meta?.Architecture,
                                    SizeBytes = meta?.SizeBytes
                                };
                            })
                            .ToList();
                    }
                    if (string.IsNullOrWhiteSpace(targetEffort) && !string.IsNullOrWhiteSpace(parsedArgs.ReasoningEffort))
                    {
                        targetEffort = parsedArgs.ReasoningEffort;
                        targetEffortSource = "server_flag";
                    }
                }

                if (string.IsNullOrWhiteSpace(targetDrafterMode))
                {
                    var classifiedDrafter = DrafterClassifier.Classify(record.ServerMetadata.SpecType, record.ServerMetadata.DraftModel);
                    if (!string.Equals(classifiedDrafter, DrafterClassifier.None, StringComparison.Ordinal))
                    {
                        targetDrafterMode = classifiedDrafter;
                    }
                }

                if (string.IsNullOrWhiteSpace(targetEngramQuant)
                    && (!string.IsNullOrWhiteSpace(targetPleShard) || !string.IsNullOrWhiteSpace(record.ServerMetadata.ModelPath)))
                {
                    var engramInfo = GgufMetadataInspector.InspectModelEngram(record.ServerMetadata.ModelPath, targetPleShard);
                    if (engramInfo is not null)
                    {
                        targetEngramQuant ??= engramInfo.Quant;
                        targetEngramSource ??= engramInfo.Source;
                        targetEngramFile ??= engramInfo.FileName;
                    }
                }

                if (string.IsNullOrWhiteSpace(targetEffort))
                {
                    if (record.DisableThinking)
                    {
                        targetEffort = "off";
                        targetEffortSource = "request_disable_thinking";
                    }
                    else if (targetBudget == 0)
                    {
                        targetEffort = "off";
                        targetEffortSource = "server_budget";
                    }
                    else if (targetBudget is > 0)
                    {
                        targetEffort = $"budget:{targetBudget}";
                        targetEffortSource = "server_budget";
                    }
                    else
                    {
                        targetEffort = "default";
                        targetEffortSource = "legacy_assumed_default";
                    }
                }
            }

            var targetKv = ServerRuntimeInfo.FormatKvCache(targetKvK, targetKvV);

            var oldDirName = Path.GetFileName(Path.GetDirectoryName(path) ?? string.Empty);
            var folderNeedsMove = !string.Equals(oldDirName, targetGroupKey, StringComparison.Ordinal);
            var changed = !string.Equals(oldFamily, targetFamily, StringComparison.Ordinal)
                          || !string.Equals(oldQuant, targetQuant, StringComparison.Ordinal)
                          || !string.Equals(oldMethod, normalizedMethod, StringComparison.Ordinal)
                          || !string.Equals(oldGroupKey, targetGroupKey, StringComparison.Ordinal)
                          || oldBits != targetBits
                          || !string.Equals(oldGguf, record.ModelMetadata.GgufFile, StringComparison.Ordinal)
                          || !string.Equals(oldKvK, targetKvK, StringComparison.Ordinal)
                          || !string.Equals(oldKvV, targetKvV, StringComparison.Ordinal)
                          || !string.Equals(oldKv, targetKv, StringComparison.Ordinal)
                          || !string.Equals(oldEffort, targetEffort, StringComparison.Ordinal)
                          || !string.Equals(oldDrafterMode, targetDrafterMode, StringComparison.Ordinal)
                          || oldDraftNMax != targetDraftNMax
                          || oldDraftNMin != targetDraftNMin
                          || oldDraftGpuLayers != targetDraftGpuLayers
                          || oldDraftPMin != targetDraftPMin
                          || !string.Equals(oldPleShard, targetPleShard, StringComparison.Ordinal)
                          || !string.Equals(oldEngramQuant, targetEngramQuant, StringComparison.Ordinal)
                          || !string.Equals(oldEngramSource, targetEngramSource, StringComparison.Ordinal)
                          || !string.Equals(oldEngramFile, targetEngramFile, StringComparison.Ordinal)
                          || oldLoraCount != (targetLoras?.Count ?? 0)
                          || folderNeedsMove;

            if (!changed)
            {
                continue;
            }

            changedFiles++;
            var targetDirectory = Path.Combine(_archiveRoot, TextUtil.SafeFileNamePart(record.BenchmarkId), targetGroupKey);
            var oldFileName = Path.GetFileName(path);
            var sep = oldFileName.IndexOf('_');
            var stamp = sep >= 0 ? oldFileName[..sep] : Path.GetFileNameWithoutExtension(oldFileName);
            var newPath = Path.Combine(targetDirectory, $"{stamp}_{TextUtil.SafeFileNamePart(targetFamily)}.json");
            var caseOnlyRename = string.Equals(path, newPath, StringComparison.OrdinalIgnoreCase)
                                 && !string.Equals(path, newPath, StringComparison.Ordinal);
            var isDifferentPath = !string.Equals(path, newPath, StringComparison.Ordinal);
            if (isDifferentPath && !caseOnlyRename && File.Exists(newPath))
            {
                newPath = EnsureUniquePath(newPath);
            }

            string? backupPath = null;
            if (options.Write)
            {
                backupPath = BackupArchiveFile(path, options.BackupDirectory!);
                record.ModelFamily = targetFamily;
                record.Quant = targetQuant;
                record.GroupKey = targetGroupKey;
                record.ModelMetadata.Family = targetFamily;
                record.ModelMetadata.Quant = targetQuant;
                record.ModelMetadata.QuantMethod = normalizedMethod;
                record.ModelMetadata.QuantBits = targetBits;
                record.ServerMetadata.KvTypeK = targetKvK;
                record.ServerMetadata.KvTypeV = targetKvV;
                record.ServerMetadata.KvCacheQuant = targetKv;
                record.ServerMetadata.ReasoningEffort = targetEffort;
                record.ServerMetadata.ReasoningEffortSource = targetEffortSource;
                record.ServerMetadata.ReasoningBudget = targetBudget;
                record.ServerMetadata.ReasoningFormat = targetFormat;
                record.ServerMetadata.ReasoningPreserve = targetPreserve;
                record.ServerMetadata.DrafterMode = targetDrafterMode;
                record.ServerMetadata.DraftNMax = targetDraftNMax;
                record.ServerMetadata.DraftNMin = targetDraftNMin;
                record.ServerMetadata.DraftGpuLayers = targetDraftGpuLayers;
                record.ServerMetadata.DraftPMin = targetDraftPMin;
                record.ServerMetadata.PleShard = targetPleShard;
                record.ServerMetadata.EngramQuant = targetEngramQuant;
                record.ServerMetadata.EngramSource = targetEngramSource;
                record.ServerMetadata.EngramFile = targetEngramFile;
                record.ModelMetadata.EngramQuant = targetEngramQuant;
                record.ModelMetadata.EngramSource = targetEngramSource;
                record.ModelMetadata.EngramFile = targetEngramFile;
                if (targetLoras is { Count: > 0 })
                {
                    record.ServerMetadata.LoraAdapters = targetLoras;
                    record.ServerMetadata.LoraInitWithoutApply = targetLoraInitWithoutApply;
                    record.ServerMetadata.HasActiveLora = targetLoras.Any(a => a.Active && Math.Abs(a.Scale) > 1e-9);
                    record.ServerMetadata.ActiveLoraSummary = DrafterClassifier.FormatActiveLoraSummary(targetLoras);
                }

                var serialized = JsonSerializer.Serialize(record, WriteOptions);
                var oldParentDir = Path.GetDirectoryName(path)!;

                if (caseOnlyRename)
                {
                    // On Windows (case-insensitive NTFS), renaming Qwythos -> qwythos requires
                    // staging through a distinct temporary directory/file name.
                    var stageFile = Path.Combine(_archiveRoot, $".case-migrate-{Guid.NewGuid():N}.json");
                    File.WriteAllText(stageFile, serialized, Encoding.UTF8);
                    File.Delete(path);
                    TryDeleteEmptyDirectory(oldParentDir);
                    Directory.CreateDirectory(targetDirectory);
                    File.Move(stageFile, newPath, overwrite: true);
                    movedFiles++;
                }
                else
                {
                    Directory.CreateDirectory(targetDirectory);
                    var tempPath = Path.Combine(targetDirectory, $".{Path.GetFileName(newPath)}.tmp-{Guid.NewGuid():N}");
                    File.WriteAllText(tempPath, serialized, Encoding.UTF8);
                    File.Move(tempPath, newPath, overwrite: true);
                    if (isDifferentPath)
                    {
                        File.Delete(path);
                        TryDeleteEmptyDirectory(oldParentDir);
                        movedFiles++;
                    }
                }

                writtenFiles++;
            }
            else if (isDifferentPath)
            {
                movedFiles++;
            }

            files.Add(new ArchiveIdentityMigrationFileResult
            {
                Path = path,
                NewPath = newPath,
                OldGroupKey = $"{oldFamily}__{oldQuant}",
                NewGroupKey = targetGroupKey,
                QuantMethod = normalizedMethod,
                Changed = true,
                Moved = isDifferentPath,
                Written = options.Write,
                BackupPath = backupPath
            });
        }

        if (options.Write)
        {
            // On case-insensitive file systems (Windows NTFS), moving multiple files inside a
            // directory whose name differs only by case (e.g. Qwythos-9B -> qwythos-9b) keeps
            // the original folder casing until all files are out. Normalize casing explicitly.
            var desiredDirs = files
                .Where(f => f.Written && !string.IsNullOrWhiteSpace(f.NewPath))
                .Select(f => Path.GetDirectoryName(f.NewPath!)!)
                .Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var desired in desiredDirs)
            {
                NormalizeDirectoryCase(desired);
            }
        }

        return new ArchiveIdentityMigrationResult
        {
            FilesScanned = scanned,
            FilesChanged = changedFiles,
            FilesMoved = movedFiles,
            FilesWritten = writtenFiles,
            BackupDirectory = options.BackupDirectory,
            Files = files
        };
    }

    private static void NormalizeDirectoryCase(string desiredFullPath)
    {
        var parent = Path.GetDirectoryName(desiredFullPath);
        var desiredName = Path.GetFileName(desiredFullPath);
        if (string.IsNullOrWhiteSpace(parent) || string.IsNullOrWhiteSpace(desiredName) || !Directory.Exists(parent))
        {
            return;
        }

        var actualPath = Directory.EnumerateDirectories(parent)
            .FirstOrDefault(dir => string.Equals(Path.GetFileName(dir), desiredName, StringComparison.OrdinalIgnoreCase));
        if (actualPath is null || string.Equals(Path.GetFileName(actualPath), desiredName, StringComparison.Ordinal))
        {
            return;
        }

        var stage = Path.Combine(parent, $".case-dir-{Guid.NewGuid():N}");
        Directory.Move(actualPath, stage);
        Directory.Move(stage, desiredFullPath);
    }

    private static double? EstimateQuantBits(string quant) => ModelIdentity.EstimateQuantBits(quant);

    private static void TryDeleteEmptyDirectory(string? directory)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(directory)
                && Directory.Exists(directory)
                && !Directory.EnumerateFileSystemEntries(directory).Any())
            {
                Directory.Delete(directory);
            }
        }
        catch
        {
            // Best-effort cleanup only; stale empty folders must never break an edit.
        }
    }

    private static string WriteNewFileAtomically(string preferredPath, string content)
    {
        var directory = Path.GetDirectoryName(preferredPath)!;
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(preferredPath)}.tmp-{Guid.NewGuid():N}");
        File.WriteAllText(temporaryPath, content, Encoding.UTF8);
        try
        {
            var stem = Path.GetFileNameWithoutExtension(preferredPath);
            var extension = Path.GetExtension(preferredPath);
            for (var attempt = 1; attempt < 1000; attempt++)
            {
                var candidate = attempt == 1
                    ? preferredPath
                    : Path.Combine(directory, $"{stem}-{attempt}{extension}");
                try
                {
                    File.Move(temporaryPath, candidate);
                    return candidate;
                }
                catch (IOException) when (File.Exists(candidate))
                {
                    // Another process atomically claimed this name; try the next suffix.
                }
            }

            var fallback = Path.Combine(directory, $"{stem}-{Guid.NewGuid():N}{extension}");
            File.Move(temporaryPath, fallback);
            return fallback;
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch
            {
                // A stale temp file is ignored by archive enumeration and can be cleaned later.
            }
        }
    }

    private static string EnsureUniquePath(string path)
    {
        if (!File.Exists(path))
        {
            return path;
        }

        var directory = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        for (var i = 2; i < 1000; i++)
        {
            var candidate = Path.Combine(directory, $"{stem}-{i}{extension}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        // Extremely unlikely; fall back to a guid suffix.
        return Path.Combine(directory, $"{stem}-{Guid.NewGuid():N}{extension}");
    }
}
