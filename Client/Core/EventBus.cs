using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace OdtTelemetry.Core;

internal sealed class TelemetryEvent
{
    public long QpcTicks { get; set; }
    public double TimeSec { get; set; }
    public int Frame { get; set; }
    public string Kind { get; set; }
    public string Domain { get; set; }
    public object Data { get; set; }
}

internal static class EventBus
{
    private const int RingSize = 4096;
    private const int CaptureFlushIntervalLines = 50;
    private static readonly object Sync = new();
    private static readonly (long QpcTicks, string JsonLine)[] Ring = new (long, string)[RingSize];

    private static int _head;
    private static int _count;
    private static long _startQpc;
    private static readonly double InvFreq = 1.0 / QpcClock.Frequency;

    private static StreamWriter _activeCaptureWriter;
    private static int _captureLinesSinceFlush;

    internal static void Initialize(long startQpc)
    {
        lock (Sync)
        {
            Interlocked.Exchange(ref _startQpc, startQpc);
            _head = 0;
            _count = 0;
            Array.Clear(Ring, 0, RingSize);
        }
    }

    internal static void Emit(string kind, string domain, object data = null, int frame = -1, bool mirrorEtw = false)
    {
        long qpc = QpcClock.Now();
        if (frame < 0)
        {
            frame = EtwEmitter.CachedFrame;
        }

        long startQpc = Interlocked.Read(ref _startQpc);
        var ev = new TelemetryEvent
        {
            QpcTicks = qpc,
            TimeSec = startQpc > 0 ? (qpc - startQpc) * InvFreq : 0.0,
            Frame = frame,
            Kind = kind ?? "event",
            Domain = domain ?? "core",
            Data = data
        };

        // Serialize once outside lock (Sync) so mutable Data objects are snapshotted immediately
        // and the lock is never held across JSON serialization.
        string jsonLine = SafeSerialize(ev);

        if (mirrorEtw)
        {
            string summary = ExtractEtwSummary(data, jsonLine);
            EtwEmitter.Emit(ev.Kind, $"{ev.Domain}:{summary}", frame: ev.Frame);
        }

        lock (Sync)
        {
            Ring[_head] = (qpc, jsonLine);
            _head = (_head + 1) % RingSize;
            if (_count < RingSize) _count++;

            if (_activeCaptureWriter != null)
            {
                try
                {
                    _activeCaptureWriter.WriteLine(jsonLine);
                    if (++_captureLinesSinceFlush >= CaptureFlushIntervalLines)
                    {
                        _activeCaptureWriter.Flush();
                        _captureLinesSinceFlush = 0;
                    }
                }
                catch
                {
                    // Never throw inside event emission.
                }
            }
        }
    }

    internal static void BeginCaptureStream(string path)
    {
        lock (Sync)
        {
            EndCaptureStreamLocked();
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            _activeCaptureWriter = new StreamWriter(path, append: false, new UTF8Encoding(false), 16384);
            _captureLinesSinceFlush = 0;
        }
    }

    internal static void EndCaptureStream()
    {
        lock (Sync)
        {
            EndCaptureStreamLocked();
        }
    }

    private static void EndCaptureStreamLocked()
    {
        _captureLinesSinceFlush = 0;
        if (_activeCaptureWriter == null) return;
        try { _activeCaptureWriter.Flush(); } catch { }
        try { _activeCaptureWriter.Dispose(); } catch { }
        _activeCaptureWriter = null;
    }

    internal static string[] SnapshotLinesSince(long minQpcTicks)
    {
        lock (Sync)
        {
            if (_count == 0) return Array.Empty<string>();
            int start = (_head - _count + RingSize) % RingSize;
            int matchCount = 0;
            for (int i = 0; i < _count; i++)
            {
                var entry = Ring[(start + i) % RingSize];
                if (entry.JsonLine != null && entry.QpcTicks >= minQpcTicks)
                {
                    matchCount++;
                }
            }
            if (matchCount == 0) return Array.Empty<string>();
            var result = new string[matchCount];
            int dst = 0;
            for (int i = 0; i < _count; i++)
            {
                var entry = Ring[(start + i) % RingSize];
                if (entry.JsonLine != null && entry.QpcTicks >= minQpcTicks)
                {
                    result[dst++] = entry.JsonLine;
                }
            }
            return result;
        }
    }

    internal static void WriteLinesAtomic(string path, string[] lines)
    {
        string dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmpPath = path + ".tmp";
        try
        {
            using (var sw = new StreamWriter(tmpPath, append: false, new UTF8Encoding(false)))
            {
                if (lines != null)
                {
                    for (int i = 0; i < lines.Length; i++)
                    {
                        sw.WriteLine(lines[i]);
                    }
                }
            }
            RingRecorder.ReplaceFileAtomic(tmpPath, path);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
    }

    internal static void WriteEventsJsonl(string path, long minQpcTicks)
    {
        string[] lines = SnapshotLinesSince(minQpcTicks);
        WriteLinesAtomic(path, lines);
    }

    internal static void Shutdown()
    {
        EndCaptureStream();
    }

    private static string ExtractEtwSummary(object data, string jsonLine)
    {
        if (data == null) return string.Empty;
        if (data is string s)
        {
            return s.Length > 220 ? s.Substring(0, 220) : s;
        }

        const string dataMarker = "\"Data\":";
        int idx = jsonLine.IndexOf(dataMarker, StringComparison.Ordinal);
        if (idx >= 0 && jsonLine.EndsWith("}", StringComparison.Ordinal))
        {
            int start = idx + dataMarker.Length;
            int len = jsonLine.Length - 1 - start;
            if (len > 0)
            {
                return jsonLine.Substring(start, Math.Min(len, 220));
            }
            return string.Empty;
        }

        return jsonLine.Length > 220 ? jsonLine.Substring(0, 220) : jsonLine;
    }

    private static string SafeSerialize(TelemetryEvent ev)
    {
        try
        {
            return TelemetryJson.Serialize(ev);
        }
        catch (Exception ex)
        {
            try
            {
                string fallbackData = null;
                if (ev?.Data != null)
                {
                    try { fallbackData = ev.Data.ToString(); } catch { fallbackData = ev.Data.GetType().FullName; }
                }
                return TelemetryJson.Serialize(new TelemetryEvent
                {
                    QpcTicks = ev?.QpcTicks ?? 0L,
                    TimeSec = ev?.TimeSec ?? 0.0,
                    Frame = ev?.Frame ?? 0,
                    Kind = ev?.Kind ?? "unknown",
                    Domain = ev?.Domain ?? "unknown",
                    Data = new { fallback = fallbackData, serialize_error = ex.Message }
                });
            }
            catch
            {
                return "{}";
            }
        }
    }
}
