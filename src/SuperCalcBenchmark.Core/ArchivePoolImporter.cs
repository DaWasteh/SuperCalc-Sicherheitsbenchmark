using System.Security.Cryptography;
using System.Text.Json;

namespace SuperCalcBenchmark.Core;

public sealed class ArchiveImportResult
{
    public int Scanned { get; init; }
    public int Imported { get; init; }
    public int AlreadyPresent { get; init; }
    public int Failed { get; init; }
    public List<string> Warnings { get; init; } = [];
}

/// <summary>
/// Non-destructively copies compact archive scorecards between the tracked repository seed
/// and the shared per-user pool. Full imports deduplicate by record id/byte hash; the
/// single-scorecard fast path mirrors a newly saved run without rescanning the whole archive.
/// </summary>
public static class ArchivePoolImporter
{
    public static ArchiveImportResult ImportLegacyArchive(string sourceRoot, string targetRoot)
        => CopyScorecards(sourceRoot, targetRoot, singleSourcePath: null);

    /// <summary>
    /// Mirrors one newly written scorecard while preserving its archive-relative path.
    /// Unlike a full import, this fast path does not rescan every target scorecard; the
    /// atomic destination check keeps immediate post-save retries idempotent.
    /// </summary>
    public static ArchiveImportResult ImportScorecard(string sourcePath, string sourceRoot, string targetRoot)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            throw new ArgumentException("Source scorecard path is required.", nameof(sourcePath));
        }

        return CopyScorecards(sourceRoot, targetRoot, Path.GetFullPath(sourcePath));
    }

    /// <summary>
    /// Mirrors an updated scorecard into <paramref name="targetRoot"/>, replacing the existing
    /// mirrored copy in-place (or relocating it when <paramref name="previousRelativePath"/> moved)
    /// so resuming or redoing a stage updates the repository mirror without creating duplicates.
    /// </summary>
    public static ArchiveImportResult SyncScorecard(
        string sourcePath,
        string sourceRoot,
        string targetRoot,
        string? previousRelativePath = null)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            throw new ArgumentException("Source scorecard path is required.", nameof(sourcePath));
        }

        if (string.IsNullOrWhiteSpace(sourceRoot) || string.IsNullOrWhiteSpace(targetRoot))
        {
            throw new ArgumentException("Source and target archive roots are required.");
        }

        sourceRoot = Path.GetFullPath(sourceRoot);
        targetRoot = Path.GetFullPath(targetRoot);
        var fullSource = Path.GetFullPath(sourcePath);
        if (BenchmarkPathResolver.SamePath(sourceRoot, targetRoot) || !File.Exists(fullSource))
        {
            return new ArchiveImportResult();
        }

        if (!IsInside(sourceRoot, fullSource)
            || !string.Equals(Path.GetExtension(fullSource), ".json", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Source scorecard must be a JSON file inside the source archive root.", nameof(sourcePath));
        }

        Directory.CreateDirectory(targetRoot);
        using var importLock = TryAcquireImportLock(targetRoot, TimeSpan.FromSeconds(30));
        if (importLock is null)
        {
            return new ArchiveImportResult
            {
                Scanned = 1,
                Failed = 1,
                Warnings = ["Could not acquire the shared archive import lock within 30 seconds."]
            };
        }

        var relative = Path.GetRelativePath(sourceRoot, fullSource);
        var targetPath = Path.GetFullPath(Path.Combine(targetRoot, relative));
        if (!IsInside(targetRoot, targetPath))
        {
            return new ArchiveImportResult
            {
                Scanned = 1,
                Failed = 1,
                Warnings = [$"Skipped archive path outside target root: {relative}"]
            };
        }

        try
        {
            var directory = Path.GetDirectoryName(targetPath)!;
            Directory.CreateDirectory(directory);
            var temp = Path.Combine(directory, $".{Path.GetFileName(targetPath)}.sync-{Guid.NewGuid():N}.tmp");
            File.Copy(fullSource, temp, overwrite: true);
            try
            {
                File.Move(temp, targetPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(temp))
                {
                    try { File.Delete(temp); } catch { }
                }
            }

            if (!string.IsNullOrWhiteSpace(previousRelativePath))
            {
                var previousTarget = Path.GetFullPath(Path.Combine(targetRoot, previousRelativePath));
                if (IsInside(targetRoot, previousTarget)
                    && !BenchmarkPathResolver.SamePath(previousTarget, targetPath)
                    && File.Exists(previousTarget))
                {
                    try
                    {
                        File.Delete(previousTarget);
                        var prevDir = Path.GetDirectoryName(previousTarget);
                        if (!string.IsNullOrWhiteSpace(prevDir)
                            && Directory.Exists(prevDir)
                            && !Directory.EnumerateFileSystemEntries(prevDir).Any())
                        {
                            Directory.Delete(prevDir);
                        }
                    }
                    catch
                    {
                        // Best-effort cleanup of moved mirror path.
                    }
                }
            }

            return new ArchiveImportResult { Scanned = 1, Imported = 1 };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new ArchiveImportResult
            {
                Scanned = 1,
                Failed = 1,
                Warnings = [$"Could not sync '{fullSource}': {ex.Message}"]
            };
        }
    }

    private static ArchiveImportResult CopyScorecards(string sourceRoot, string targetRoot, string? singleSourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourceRoot) || string.IsNullOrWhiteSpace(targetRoot))
        {
            throw new ArgumentException("Source and target archive roots are required.");
        }

        sourceRoot = Path.GetFullPath(sourceRoot);
        targetRoot = Path.GetFullPath(targetRoot);
        if (BenchmarkPathResolver.SamePath(sourceRoot, targetRoot) || !Directory.Exists(sourceRoot))
        {
            return new ArchiveImportResult();
        }

        IReadOnlyList<string> sourceFiles;
        if (singleSourcePath is null)
        {
            sourceFiles = EnumerateScorecards(sourceRoot)
                .Where(path => !IsInside(targetRoot, path))
                .ToList();
        }
        else
        {
            if (!File.Exists(singleSourcePath))
            {
                return new ArchiveImportResult
                {
                    Failed = 1,
                    Warnings = [$"Source scorecard was not found: {singleSourcePath}"]
                };
            }

            if (!IsInside(sourceRoot, singleSourcePath)
                || !string.Equals(Path.GetExtension(singleSourcePath), ".json", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("Source scorecard must be a JSON file inside the source archive root.", nameof(singleSourcePath));
            }

            sourceFiles = [singleSourcePath];
        }

        Directory.CreateDirectory(targetRoot);
        using var importLock = TryAcquireImportLock(targetRoot, TimeSpan.FromSeconds(30));
        if (importLock is null)
        {
            return new ArchiveImportResult
            {
                Failed = 1,
                Warnings = ["Could not acquire the shared archive import lock within 30 seconds."]
            };
        }

        // A full startup import deduplicates by record id across renamed/moved files. A
        // freshly saved single scorecard cannot already exist at another relative path,
        // so avoid reparsing the complete (potentially large) public archive on every run.
        var targetFiles = singleSourcePath is null ? EnumerateScorecards(targetRoot).ToList() : [];
        var targetIds = targetFiles
            .Select(TryReadRecordId)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var targetHashes = targetFiles
            .Where(path => string.IsNullOrWhiteSpace(TryReadRecordId(path)))
            .Select(TryHash)
            .Where(hash => !string.IsNullOrWhiteSpace(hash))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var scanned = 0;
        var imported = 0;
        var alreadyPresent = 0;
        var failed = 0;
        var warnings = new List<string>();
        foreach (var sourcePath in sourceFiles)
        {
            scanned++;
            try
            {
                var recordId = TryReadRecordId(sourcePath);
                if (!string.IsNullOrWhiteSpace(recordId) && targetIds.Contains(recordId))
                {
                    alreadyPresent++;
                    continue;
                }

                var hash = TryHash(sourcePath);
                if (!string.IsNullOrWhiteSpace(hash) && targetHashes.Contains(hash))
                {
                    alreadyPresent++;
                    continue;
                }

                var relative = Path.GetRelativePath(sourceRoot, sourcePath);
                var preferredTarget = Path.GetFullPath(Path.Combine(targetRoot, relative));
                if (!IsInside(targetRoot, preferredTarget))
                {
                    failed++;
                    warnings.Add($"Skipped archive path outside target root: {relative}");
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(preferredTarget)!);
                if (!PublishCopyAtomically(sourcePath, preferredTarget, hash))
                {
                    alreadyPresent++;
                    continue;
                }

                imported++;
                if (!string.IsNullOrWhiteSpace(recordId))
                {
                    targetIds.Add(recordId);
                }

                if (!string.IsNullOrWhiteSpace(hash))
                {
                    targetHashes.Add(hash);
                }
            }
            catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or JsonException
                                              or ArgumentException
                                              or NotSupportedException)
            {
                failed++;
                warnings.Add($"Could not import '{sourcePath}': {exception.Message}");
            }
        }

        return new ArchiveImportResult
        {
            Scanned = scanned,
            Imported = imported,
            AlreadyPresent = alreadyPresent,
            Failed = failed,
            Warnings = warnings
        };
    }

    private static FileStream? TryAcquireImportLock(string targetRoot, TimeSpan timeout)
    {
        var lockPath = Path.Combine(targetRoot, ".archive-import.lock");
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            try
            {
                return new FileStream(
                    lockPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 1,
                    FileOptions.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(50);
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    private static IReadOnlyList<string> EnumerateScorecards(string root)
    {
        try
        {
            return Directory.EnumerateFiles(root, "*.json", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.ReparsePoint
                })
                .Where(path =>
                {
                    var relative = Path.GetRelativePath(root, path);
                    var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
                    return !segments.Any(segment => string.Equals(segment, "_reports", StringComparison.OrdinalIgnoreCase)
                                                   || string.Equals(segment, "_migration-backup", StringComparison.OrdinalIgnoreCase));
                })
                .ToList();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string? TryReadRecordId(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name.Equals("recordId", StringComparison.OrdinalIgnoreCase)
                    && property.Value.ValueKind == JsonValueKind.String)
                {
                    return property.Value.GetString();
                }
            }
        }
        catch (Exception exception) when (exception is JsonException
                                          or IOException
                                          or UnauthorizedAccessException)
        {
            // Malformed legacy files can still be imported/deduplicated by byte hash.
        }

        return null;
    }

    private static string? TryHash(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool PublishCopyAtomically(string sourcePath, string preferredTarget, string? sourceHash)
    {
        var directory = Path.GetDirectoryName(preferredTarget)!;
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(preferredTarget)}.import-{Guid.NewGuid():N}.tmp");
        File.Copy(sourcePath, temporaryPath, overwrite: false);
        try
        {
            var stem = Path.GetFileNameWithoutExtension(preferredTarget);
            var extension = Path.GetExtension(preferredTarget);
            for (var attempt = 1; attempt < 1000; attempt++)
            {
                var candidate = attempt == 1
                    ? preferredTarget
                    : Path.Combine(directory, $"{stem}-import-{attempt}{extension}");
                if (File.Exists(candidate))
                {
                    if (!string.IsNullOrWhiteSpace(sourceHash)
                        && string.Equals(sourceHash, TryHash(candidate), StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }

                    continue;
                }

                try
                {
                    File.Move(temporaryPath, candidate);
                    return true;
                }
                catch (IOException) when (File.Exists(candidate))
                {
                    // A parallel importer claimed this candidate between the existence
                    // check and move. Identical content means that import already won.
                    if (!string.IsNullOrWhiteSpace(sourceHash)
                        && string.Equals(sourceHash, TryHash(candidate), StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }
            }

            throw new IOException($"Could not reserve a unique import target for '{preferredTarget}'.");
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch
            {
                // Import temp files do not match *.json and are safe to ignore.
            }
        }
    }

    private static bool IsInside(string root, string candidate)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return candidate.StartsWith(root + Path.DirectorySeparatorChar, comparison);
    }
}
