using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using Newtonsoft.Json;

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
    private static readonly object Sync = new();
    private static readonly TelemetryEvent[] Ring = new TelemetryEvent[RingSize];
    private static int _head;
    private static int _count;
    private static long _startQpc;
    private static readonly double InvFreq = 1.0 / Stopwatch.Frequency;

    private static StreamWriter _activeCaptureWriter;

    internal static void Initialize(long startQpc)
    {
        lock (Sync)
        {
            _startQpc = startQpc;
            _head = 0;
            _count = 0;
        }
    }

    internal static void Emit(string kind, string domain, object data = null, int frame = -1, bool mirrorEtw = false)
    {
        long qpc = Stopwatch.GetTimestamp();
        if (frame < 0)
        {
            try { frame = UnityEngine.Time.frameCount; } catch { frame = -1; }
        }

        var ev = new TelemetryEvent
        {
            QpcTicks = qpc,
            TimeSec = _startQpc > 0 ? (qpc - _startQpc) * InvFreq : 0.0,
            Frame = frame,
            Kind = kind ?? "event",
            Domain = domain ?? "core",
            Data = data
        };

        if (mirrorEtw)
        {
            string summary = data is string s ? s : (data != null ? SafeSerialize(data) : string.Empty);
            if (summary.Length > 220) summary = summary.Substring(0, 220);
            EtwEmitter.Emit(ev.Kind, $"{ev.Domain}:{summary}");
        }

        lock (Sync)
        {
            Ring[_head] = ev;
            _head = (_head + 1) % RingSize;
            if (_count < RingSize) _count++;

            if (_activeCaptureWriter != null)
            {
                try
                {
                    _activeCaptureWriter.WriteLine(SafeSerialize(ev));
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
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            _activeCaptureWriter = new StreamWriter(path, append: false, new UTF8Encoding(false))
            {
                AutoFlush = true
            };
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
        if (_activeCaptureWriter == null) return;
        try { _activeCaptureWriter.Flush(); } catch { }
        try { _activeCaptureWriter.Dispose(); } catch { }
        _activeCaptureWriter = null;
    }

    internal static List<TelemetryEvent> SnapshotSince(long minQpcTicks)
    {
        var list = new List<TelemetryEvent>();
        lock (Sync)
        {
            int start = (_head - _count + RingSize) % RingSize;
            for (int i = 0; i < _count; i++)
            {
                var ev = Ring[(start + i) % RingSize];
                if (ev != null && ev.QpcTicks >= minQpcTicks)
                {
                    list.Add(ev);
                }
            }
        }
        return list;
    }

    internal static void WriteEventsJsonl(string path, long minQpcTicks)
    {
        var events = SnapshotSince(minQpcTicks);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        using var sw = new StreamWriter(path, append: false, new UTF8Encoding(false));
        for (int i = 0; i < events.Count; i++)
        {
            sw.WriteLine(SafeSerialize(events[i]));
        }
    }

    internal static void Shutdown()
    {
        EndCaptureStream();
    }

    private static string SafeSerialize(object obj)
    {
        try
        {
            return JsonConvert.SerializeObject(obj, Formatting.None);
        }
        catch
        {
            return "{}";
        }
    }
}
