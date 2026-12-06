namespace SuperCalcBenchmark.Core;

public sealed class ArchiveIdentityMigrationOptions
{
    public bool Write { get; init; }
    public string? BackupDirectory { get; init; }
    public bool BackfillRuntimeMetadata { get; init; } = true;
}

public sealed class ArchiveIdentityMigrationFileResult
{
    public string Path { get; init; } = string.Empty;
    public string? NewPath { get; init; }
    public string OldGroupKey { get; init; } = string.Empty;
    public string NewGroupKey { get; init; } = string.Empty;
    public string? QuantMethod { get; init; }
    public bool Changed { get; init; }
    public bool Moved { get; init; }
    public bool Written { get; init; }
    public string? BackupPath { get; init; }
    public string? Warning { get; init; }
}

public sealed class ArchiveIdentityMigrationResult
{
    public int FilesScanned { get; init; }
    public int FilesChanged { get; init; }
    public int FilesMoved { get; init; }
    public int FilesWritten { get; init; }
    public string? BackupDirectory { get; init; }
    public List<ArchiveIdentityMigrationFileResult> Files { get; init; } = [];
    public bool HasWarnings => Files.Any(f => !string.IsNullOrWhiteSpace(f.Warning));
}
