using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SuperCalcBenchmark.Core;

/// <summary>
/// Lightweight rolling session logger and crash-report writer under
/// <c>&lt;dataRoot&gt;/Logs/</c>. Captures live diagnostics, memory stats, active run state,
/// and unhandled exception reports so crashes can always be inspected after the fact.
/// </summary>
public sealed class AppDiagnosticsLog : IDisposable
{
    private const int MaxRecentLines = 250;
    private const int MaxRetainedSessionLogs = 20;
    private const int MaxRetainedCrashLogs = 30;
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly object _gate = new();
    private readonly Queue<string> _recent = new(MaxRecentLines + 1);
    private StreamWriter? _writer;
    private string _activeContext = "idle";
    private bool _disposed;

    public AppDiagnosticsLog(string? logsDirectory = null, string appVersion = "0.8.4")
    {
        AppVersion = string.IsNullOrWhiteSpace(appVersion) ? "unknown" : appVersion.Trim();
        LogsDirectory = string.IsNullOrWhiteSpace(logsDirectory)
            ? Path.Combine(BenchmarkPathResolver.ResolveDataRoot(), "Logs")
            : Path.GetFullPath(logsDirectory);
        SessionLogPath = Path.Combine(LogsDirectory, $"session-{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}.log");

        try
        {
            Directory.CreateDirectory(LogsDirectory);
            PruneOldLogs("session-*.log", MaxRetainedSessionLogs);
            PruneOldLogs("crash-*.log", MaxRetainedCrashLogs);
            var stream = new FileStream(SessionLogPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, 4096);
            _writer = new StreamWriter(stream, Utf8NoBom, 4096) { AutoFlush = true };
            Info($"Session started: SuperCalc v{AppVersion} | .NET {Environment.Version} | OS {RuntimeInformation.OSDescription} | PID {Environment.ProcessId}");
        }
        catch
        {
            // Logging must never prevent the app from launching.
            _writer = null;
        }
    }

    public string AppVersion { get; }
    public string LogsDirectory { get; }
    public string SessionLogPath { get; }
    public bool VerboseEnabled { get; set; }

    public void SetActiveContext(string context)
    {
        lock (_gate)
        {
            _activeContext = string.IsNullOrWhiteSpace(context) ? "idle" : context.Trim();
        }
    }

    public void Info(string message) => WriteEntry("INFO", message);
    public void Warn(string message) => WriteEntry("WARN", message);
    public void Error(string message) => WriteEntry("ERROR", message);

    public void Debug(string message)
    {
        if (VerboseEnabled)
        {
            WriteEntry("DEBUG", message);
        }
    }

    public string WriteCrashReport(string source, Exception? exception, string? extraContext = null)
    {
        var path = Path.Combine(LogsDirectory, $"crash-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Environment.ProcessId}.log");
        var report = BuildDiagnosticReport($"UNHANDLED EXCEPTION ({source})", exception, extraContext);
        WriteEntry("CRASH", $"{source}: {exception?.GetType().Name}: {exception?.Message}");
        try
        {
            Directory.CreateDirectory(LogsDirectory);
            File.WriteAllText(path, report, Utf8NoBom);
        }
        catch
        {
            // Best effort only during crash handling.
        }

        return path;
    }

    public string WriteDebugSnapshot(string? extraContext = null)
    {
        var path = Path.Combine(LogsDirectory, $"debug-snapshot-{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}.log");
        var report = BuildDiagnosticReport("MANUAL DEBUG SNAPSHOT", exception: null, extraContext);
        Directory.CreateDirectory(LogsDirectory);
        File.WriteAllText(path, report, Utf8NoBom);
        Info($"Debug snapshot written: {path}");
        return path;
    }

    private string BuildDiagnosticReport(string heading, Exception? exception, string? extraContext)
    {
        string contextSnapshot;
        string[] recentSnapshot;
        lock (_gate)
        {
            contextSnapshot = _activeContext;
            recentSnapshot = _recent.ToArray();
        }

        var builder = new StringBuilder();
        builder.AppendLine($"=== SuperCalc Benchmark — {heading} ===");
        builder.AppendLine($"Timestamp (UTC):   {DateTimeOffset.UtcNow:O}");
        builder.AppendLine($"Timestamp (Local): {DateTimeOffset.Now:O}");
        builder.AppendLine($"App version:       v{AppVersion}");
        builder.AppendLine($".NET runtime:      {RuntimeInformation.FrameworkDescription}");
        builder.AppendLine($"OS:                {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        builder.AppendLine($"Process ID:        {Environment.ProcessId}");
        builder.AppendLine($"Active context:    {contextSnapshot}");
        builder.AppendLine($"Verbose debug:     {VerboseEnabled}");
        builder.AppendLine($"Session log:       {SessionLogPath}");

        try
        {
            using var proc = Process.GetCurrentProcess();
            var gcInfo = GC.GetGCMemoryInfo();
            builder.AppendLine($"Working set:       {proc.WorkingSet64 / (1024.0 * 1024.0):0.1} MB");
            builder.AppendLine($"Private memory:    {proc.PrivateMemorySize64 / (1024.0 * 1024.0):0.1} MB");
            builder.AppendLine($"Managed heap:      {GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0):0.1} MB");
            builder.AppendLine($"GC gen counts:     Gen0={GC.CollectionCount(0)}, Gen1={GC.CollectionCount(1)}, Gen2={GC.CollectionCount(2)}");
            builder.AppendLine($"GC memory load:    {gcInfo.MemoryLoadBytes / (1024.0 * 1024.0):0.0} / {gcInfo.TotalAvailableMemoryBytes / (1024.0 * 1024.0):0.0} MB");
            builder.AppendLine($"Thread count:      {proc.Threads.Count} | Handles: {proc.HandleCount}");
        }
        catch
        {
            // Ignore telemetry errors during shutdown/crash.
        }

        if (!string.IsNullOrWhiteSpace(extraContext))
        {
            builder.AppendLine();
            builder.AppendLine("--- Extra Context ---");
            builder.AppendLine(extraContext.TrimEnd());
        }

        if (exception is not null)
        {
            builder.AppendLine();
            builder.AppendLine("--- Exception ---");
            builder.AppendLine(exception.ToString());
        }

        builder.AppendLine();
        builder.AppendLine($"--- Recent Session Log ({recentSnapshot.Length} entries) ---");
        foreach (var line in recentSnapshot)
        {
            builder.AppendLine(line);
        }

        return builder.ToString();
    }

    private void WriteEntry(string level, string message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {message.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " | ", StringComparison.Ordinal)}";
        lock (_gate)
        {
            if (_recent.Count >= MaxRecentLines)
            {
                _recent.Dequeue();
            }

            _recent.Enqueue(line);
            if (_disposed || _writer is null)
            {
                return;
            }

            try
            {
                _writer.WriteLine(line);
            }
            catch
            {
                // Ignore disk write failures while logging.
            }
        }
    }

    private void PruneOldLogs(string pattern, int keep)
    {
        try
        {
            var files = Directory.EnumerateFiles(LogsDirectory, pattern)
                .Select(path => new FileInfo(path))
                .OrderByDescending(info => info.LastWriteTimeUtc)
                .Skip(keep);
            foreach (var old in files)
            {
                try { old.Delete(); } catch { /* best effort */ }
            }
        }
        catch
        {
            // Best effort only.
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try { _writer?.Dispose(); } catch { /* ignore */ }
            _writer = null;
        }
    }
}
