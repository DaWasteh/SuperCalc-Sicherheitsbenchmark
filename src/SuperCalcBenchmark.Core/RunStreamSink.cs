using System.Text;

namespace SuperCalcBenchmark.Core;

/// <summary>
/// Writes incremental streaming output (raw SSE JSON lines, visible assistant content, and
/// visible reasoning/thinking trace) directly to disk inside a run directory so long or
/// looping generations never pin multi-megabyte SSE payloads in RAM and partial traces
/// survive crashes or power loss.
/// </summary>
public sealed class RunStreamSink : IDisposable
{
    public const long DefaultMaxRawBytes = 128L * 1024 * 1024; // 128 MB SSE raw stream cap
    public const int DefaultMaxChannelChars = 2_000_000;        // ~500k tokens per text channel

    private const int WriterBufferSize = 16 * 1024;
    private const int FlushIntervalBytes = 16 * 1024;
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(1);
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private readonly object _gate = new();
    private StreamWriter? _rawWriter;
    private StreamWriter? _contentWriter;
    private StreamWriter? _reasoningWriter;
    private int _bytesSinceFlush;
    private DateTimeOffset _lastFlush = DateTimeOffset.UtcNow;
    private bool _disposed;

    public RunStreamSink(
        string outputDirectory,
        string runFilePrefix,
        long maxRawBytes = DefaultMaxRawBytes,
        int maxChannelChars = DefaultMaxChannelChars)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            throw new ArgumentException("Output directory is required.", nameof(outputDirectory));
        }

        if (string.IsNullOrWhiteSpace(runFilePrefix))
        {
            throw new ArgumentException("Run file prefix is required.", nameof(runFilePrefix));
        }

        OutputDirectory = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(OutputDirectory);
        RunFilePrefix = runFilePrefix;
        MaxRawBytes = maxRawBytes > 0 ? maxRawBytes : DefaultMaxRawBytes;
        MaxChannelChars = maxChannelChars > 0 ? maxChannelChars : DefaultMaxChannelChars;

        RawResponseFileName = $"{runFilePrefix}_raw_response.json";
        ResponseFileName = $"{runFilePrefix}_response.txt";
        ReasoningFileName = $"{runFilePrefix}_reasoning.txt";

        RawResponsePath = Path.Combine(OutputDirectory, RawResponseFileName);
        ResponsePath = Path.Combine(OutputDirectory, ResponseFileName);
        ReasoningPath = Path.Combine(OutputDirectory, ReasoningFileName);

        OpenWriters();
    }

    public string OutputDirectory { get; }
    public string RunFilePrefix { get; }
    public string RawResponseFileName { get; }
    public string ResponseFileName { get; }
    public string ReasoningFileName { get; }
    public string RawResponsePath { get; }
    public string ResponsePath { get; }
    public string ReasoningPath { get; }
    public long MaxRawBytes { get; }
    public int MaxChannelChars { get; }

    public long RawResponseChars { get; private set; }
    public long RawResponseBytes { get; private set; }
    public long ResponseChars { get; private set; }
    public long ReasoningChars { get; private set; }
    public bool SafetyCapReached { get; private set; }
    public string SafetyCapReason { get; private set; } = string.Empty;

    /// <summary>
    /// Resets the live files before a fresh retry attempt (e.g. response_format fallback)
    /// so discarded attempt tokens do not mix with the new attempt's stream.
    /// </summary>
    public void ResetForNewAttempt()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            CloseWriters();
            RawResponseChars = 0;
            RawResponseBytes = 0;
            ResponseChars = 0;
            ReasoningChars = 0;
            SafetyCapReached = false;
            SafetyCapReason = string.Empty;
            _bytesSinceFlush = 0;
            OpenWriters();
        }
    }

    /// <summary>Appends one SSE payload line (without leading "data:") to the raw stream file.</summary>
    public bool WriteRawPayloadLine(string payload)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return true;
        }

        lock (_gate)
        {
            if (_disposed || _rawWriter is null)
            {
                return false;
            }

            var approxBytes = Utf8NoBom.GetByteCount(payload) + 1;
            if (RawResponseBytes + approxBytes > MaxRawBytes)
            {
                TripSafetyCap($"raw SSE stream exceeded safety cap ({MaxRawBytes / (1024 * 1024)} MB)");
                return false;
            }

            _rawWriter.Write(payload);
            _rawWriter.Write('\n');
            RawResponseChars += payload.Length + 1;
            RawResponseBytes += approxBytes;
            MaybeFlush(approxBytes);
            return true;
        }
    }

    /// <summary>Writes a complete non-SSE response body to the raw file.</summary>
    public void WriteRawText(string text)
    {
        lock (_gate)
        {
            if (_disposed || _rawWriter is null)
            {
                return;
            }

            text ??= string.Empty;
            _rawWriter.Write(text);
            RawResponseChars += text.Length;
            RawResponseBytes += Utf8NoBom.GetByteCount(text);
            FlushCore();
        }
    }

    public bool WriteContentDelta(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        lock (_gate)
        {
            if (_disposed || _contentWriter is null)
            {
                return false;
            }

            if (ResponseChars + text.Length > MaxChannelChars)
            {
                TripSafetyCap($"assistant content exceeded safety cap ({MaxChannelChars:N0} chars)");
                return false;
            }

            _contentWriter.Write(text);
            ResponseChars += text.Length;
            MaybeFlush(text.Length);
            return true;
        }
    }

    public bool WriteReasoningDelta(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return true;
        }

        lock (_gate)
        {
            if (_disposed || _reasoningWriter is null)
            {
                return false;
            }

            if (ReasoningChars + text.Length > MaxChannelChars)
            {
                TripSafetyCap($"reasoning trace exceeded safety cap ({MaxChannelChars:N0} chars)");
                return false;
            }

            _reasoningWriter.Write(text);
            ReasoningChars += text.Length;
            MaybeFlush(text.Length);
            return true;
        }
    }

    public void Flush()
    {
        lock (_gate)
        {
            if (!_disposed)
            {
                FlushCore();
            }
        }
    }

    private void TripSafetyCap(string reason)
    {
        if (!SafetyCapReached)
        {
            SafetyCapReached = true;
            SafetyCapReason = reason;
            FlushCore();
        }
    }

    private void MaybeFlush(int addedBytes)
    {
        _bytesSinceFlush += addedBytes;
        var now = DateTimeOffset.UtcNow;
        if (_bytesSinceFlush >= FlushIntervalBytes || now - _lastFlush >= FlushInterval)
        {
            FlushCore();
            _lastFlush = now;
        }
    }

    private void FlushCore()
    {
        _rawWriter?.Flush();
        _contentWriter?.Flush();
        _reasoningWriter?.Flush();
        _bytesSinceFlush = 0;
    }

    private void OpenWriters()
    {
        _rawWriter = OpenSharedWriter(RawResponsePath);
        _contentWriter = OpenSharedWriter(ResponsePath);
        _reasoningWriter = OpenSharedWriter(ReasoningPath);
        _lastFlush = DateTimeOffset.UtcNow;
    }

    private static StreamWriter OpenSharedWriter(string path)
    {
        // FileShare.Read allows external tools (editors, tail, diagnostics) to inspect a live
        // stream file on Windows without failing with sharing violations.
        var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite, WriterBufferSize, FileOptions.SequentialScan);
        return new StreamWriter(stream, Utf8NoBom, WriterBufferSize, leaveOpen: false);
    }

    private void CloseWriters()
    {
        FlushCore();
        _rawWriter?.Dispose();
        _contentWriter?.Dispose();
        _reasoningWriter?.Dispose();
        _rawWriter = null;
        _contentWriter = null;
        _reasoningWriter = null;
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
            CloseWriters();
        }
    }
}
