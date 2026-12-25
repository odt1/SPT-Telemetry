using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using Comfort.Common;
using EFT;
using UnityEngine;
using UnityEngine.Scripting;

namespace OdtTelemetry.Core;

// Time-boxed zero-native-DLL allocation profiler for SPT 5.0 (CoreCLR .NET 10 + IL2CPP Boehm GC).
// Subscribes an in-process System.Diagnostics.Tracing.EventListener to Microsoft-Windows-DotNETRuntime
// (GCAllocationTick, GCStart/GCEnd, ExceptionThrown) strictly for the profiling window and disables/disposes
// it immediately on finish or shutdown so idle overhead is 0.00%.
// Also samples start/end/delta of the IL2CPP Boehm GC heap and Il2CppObjectPool live wrapper counts.
internal sealed class AllocProfilerRunner
{
    private const double BytesPerMb = 1048576.0;
    private const string DotNetRuntimeProviderName = "Microsoft-Windows-DotNETRuntime";
    private const EventKeywords GcKeyword = (EventKeywords)0x1L;
    private const EventKeywords ExceptionKeyword = (EventKeywords)0x8000L;

    private sealed class TypeBucket
    {
        public long Bytes;
        public long Count;
        public long LargeObjectBytes;
        public long SmallObjectBytes;
    }

    private sealed class CoreClrAllocListener : EventListener
    {
        private readonly ConcurrentDictionary<string, TypeBucket> _byType = new(StringComparer.Ordinal);
        private readonly List<EventSource> _attachedSources = new();
        private readonly object _attachLock = new();
        private readonly Stopwatch _sw = Stopwatch.StartNew();

        private volatile bool _active = true;
        private long _totalBytes;
        private long _totalTicks;
        private long _gcStarts;
        private long _gcEnds;
        private long _exceptions;

        public double ElapsedSec => _sw.Elapsed.TotalSeconds;
        public long TotalBytes => Interlocked.Read(ref _totalBytes);
        public long TotalTicks => Interlocked.Read(ref _totalTicks);
        public long GcStarts => Interlocked.Read(ref _gcStarts);
        public long GcEnds => Interlocked.Read(ref _gcEnds);
        public long Exceptions => Interlocked.Read(ref _exceptions);

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (!_active || eventSource == null) return;
            if (!string.Equals(eventSource.Name, DotNetRuntimeProviderName, StringComparison.Ordinal)) return;

            lock (_attachLock)
            {
                if (!_active) return;
                try
                {
                    EnableEvents(eventSource, EventLevel.Verbose, GcKeyword | ExceptionKeyword);
                    _attachedSources.Add(eventSource);
                }
                catch { }
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (!_active || eventData == null) return;

            // EventId 10: GCAllocationTick_V3 / V4 (fires ~every 100 KB allocated on CoreCLR)
            if (eventData.EventId == 10 || string.Equals(eventData.EventName, "GCAllocationTick", StringComparison.Ordinal))
            {
                long amount = 0;
                string typeName = null;
                int allocKind = 0;

                var names = eventData.PayloadNames;
                var payload = eventData.Payload;
                if (names != null && payload != null)
                {
                    int n = Math.Min(names.Count, payload.Count);
                    for (int i = 0; i < n; i++)
                    {
                        string k = names[i];
                        object v = payload[i];
                        if (v == null) continue;
                        if (string.Equals(k, "AllocationAmount64", StringComparison.Ordinal))
                        {
                            amount = Convert.ToInt64(v);
                        }
                        else if (amount == 0 && string.Equals(k, "AllocationAmount", StringComparison.Ordinal))
                        {
                            amount = Convert.ToInt64(v);
                        }
                        else if (string.Equals(k, "TypeName", StringComparison.Ordinal))
                        {
                            typeName = v as string ?? v.ToString();
                        }
                        else if (string.Equals(k, "AllocationKind", StringComparison.Ordinal))
                        {
                            try { allocKind = Convert.ToInt32(v); } catch { }
                        }
                    }
                }

                if (amount > 0)
                {
                    Interlocked.Add(ref _totalBytes, amount);
                    Interlocked.Increment(ref _totalTicks);

                    string key = string.IsNullOrWhiteSpace(typeName) ? "(unknown)" : typeName;
                    var bucket = _byType.GetOrAdd(key, static _ => new TypeBucket());
                    Interlocked.Add(ref bucket.Bytes, amount);
                    Interlocked.Increment(ref bucket.Count);
                    if (allocKind == 1) Interlocked.Add(ref bucket.LargeObjectBytes, amount);
                    else Interlocked.Add(ref bucket.SmallObjectBytes, amount);
                }
                return;
            }

            if (eventData.EventId == 1 || string.Equals(eventData.EventName, "GCStart", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _gcStarts);
            }
            else if (eventData.EventId == 2 || string.Equals(eventData.EventName, "GCEnd", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _gcEnds);
            }
            else if (eventData.EventId == 80 || string.Equals(eventData.EventName, "ExceptionThrown", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _exceptions);
            }
        }

        public List<(string TypeName, long Bytes, long Count, long LohBytes)> StopAndSnapshot()
        {
            _active = false;
            _sw.Stop();
            lock (_attachLock)
            {
                for (int i = 0; i < _attachedSources.Count; i++)
                {
                    try { DisableEvents(_attachedSources[i]); } catch { }
                }
                _attachedSources.Clear();
            }

            var list = new List<(string TypeName, long Bytes, long Count, long LohBytes)>(_byType.Count);
            foreach (var kv in _byType)
            {
                list.Add((
                    kv.Key,
                    Interlocked.Read(ref kv.Value.Bytes),
                    Interlocked.Read(ref kv.Value.Count),
                    Interlocked.Read(ref kv.Value.LargeObjectBytes)));
            }
            list.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
            return list;
        }
    }

    private CoreClrAllocListener _listener;
    private bool _running;
    private float _startAt;
    private float _endAt;
    private int _startFrame;
    private int _startGc0;
    private int _startGc1;
    private int _startGc2;
    private double _startBoehmUsedMb;
    private double _startBoehmHeapMb;
    private double _startCoreClrTotalMb;
    private int _startPoolCached;
    private int _startPoolDisplaced;
    private string _startGcMode;
    private uint _topTypes = 40;
    private bool _gcAfter;
    private string _saveDir;
    private JsonObject _lastResult;

    internal bool IsRunning => _running;

    internal object Start(
        float durationSec = 5.0f,
        uint sampleStrideBytes = 4096u,
        uint largeAllocBytes = 1024u,
        bool captureStacks = true,
        uint topTypes = 40u,
        uint topStacks = 50u,
        bool gcAfter = false,
        string saveDir = null)
    {
        if (_running)
            throw new InvalidOperationException("An allocation profiler run is already active.");

        float safeDuration = (float.IsNaN(durationSec) || float.IsInfinity(durationSec))
            ? 5.0f
            : Math.Clamp(durationSec, 0.25f, 60.0f);
        uint safeTopTypes = Math.Clamp(topTypes == 0 ? 40u : topTypes, 5u, 200u);

        _topTypes = safeTopTypes;
        _gcAfter = gcAfter;
        _saveDir = saveDir;
        _startFrame = Time.frameCount;
        _startGc0 = GC.CollectionCount(0);
        _startGc1 = GC.CollectionCount(1);
        _startGc2 = GC.CollectionCount(2);
        _startBoehmUsedMb = Il2CppSymbolResolver.GetBoehmUsedMb();
        _startBoehmHeapMb = Il2CppSymbolResolver.GetBoehmHeapMb();
        _startCoreClrTotalMb = GC.GetTotalMemory(false) / BytesPerMb;
        Il2CppSymbolResolver.TryReadObjectPoolStats(out _startPoolCached, out _, out _startPoolDisplaced, out _);
        _startGcMode = GarbageCollector.GCMode.ToString();

        _listener = new CoreClrAllocListener();
        _startAt = Time.realtimeSinceStartup;
        _endAt = _startAt + safeDuration;
        _running = true;

        HudBanner.Flash($"CoreCLR Alloc profiler ({safeDuration:0.0}s)...", 2.0f);
        Plugin.Log?.LogInfo(
            $"[ODT-Telemetry] CoreCLR EventListener allocation profiler started ({safeDuration:0.0}s, gc_after={gcAfter})");

        return new
        {
            started = true,
            backend = "coreclr_eventlistener",
            duration_sec = Math.Round(safeDuration, 2),
            note = "CoreCLR .NET 10 GCAllocationTick (~100 KB stride) + IL2CPP Boehm GC & Il2CppObjectPool delta (zero native DLL).",
            gc_after = gcAfter
        };
    }

    internal void Tick()
    {
        if (!_running) return;
        if (Time.realtimeSinceStartup >= _endAt)
        {
            Finish();
        }
    }

    internal object StopEarly()
    {
        if (!_running)
            return new { stopped = false, running = false, last_result = _lastResult };
        Finish();
        return new { stopped = true, running = false, result = _lastResult };
    }

    internal object GetStatus()
    {
        float remaining = _running ? Math.Max(0f, _endAt - Time.realtimeSinceStartup) : 0f;
        return new
        {
            running = _running,
            backend = "coreclr_eventlistener",
            remaining_sec = Math.Round(remaining, 2),
            native_loaded = true,
            last_result = _running ? null : _lastResult
        };
    }

    internal void Shutdown()
    {
        _running = false;
        var listener = Interlocked.Exchange(ref _listener, null);
        if (listener != null)
        {
            try { listener.StopAndSnapshot(); } catch { }
            try { listener.Dispose(); } catch { }
        }
    }

    private void Finish()
    {
        _running = false;
        var listener = Interlocked.Exchange(ref _listener, null);

        List<(string TypeName, long Bytes, long Count, long LohBytes)> typeRows = new();
        double elapsed = Math.Max(0.001, Time.realtimeSinceStartup - _startAt);
        long totalBytes = 0;
        long totalTicks = 0;
        long gcStarts = 0;
        long gcEnds = 0;
        long excCount = 0;

        if (listener != null)
        {
            try
            {
                typeRows = listener.StopAndSnapshot();
                if (listener.ElapsedSec > 0.001) elapsed = listener.ElapsedSec;
                totalBytes = listener.TotalBytes;
                totalTicks = listener.TotalTicks;
                gcStarts = listener.GcStarts;
                gcEnds = listener.GcEnds;
                excCount = listener.Exceptions;
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogError($"[ODT-Telemetry] AllocProfiler listener stop error: {ex}");
            }
            finally
            {
                try { listener.Dispose(); } catch { }
            }
        }

        int frames = Math.Max(0, Time.frameCount - _startFrame);
        int endGc0 = GC.CollectionCount(0);
        int endGc1 = GC.CollectionCount(1);
        int endGc2 = GC.CollectionCount(2);
        double endBoehmUsedMb = Il2CppSymbolResolver.GetBoehmUsedMb();
        double endBoehmHeapMb = Il2CppSymbolResolver.GetBoehmHeapMb();
        double endCoreClrTotalMb = GC.GetTotalMemory(false) / BytesPerMb;
        var gcMemInfo = GC.GetGCMemoryInfo();
        Il2CppSymbolResolver.TryReadObjectPoolStats(out int endPoolCached, out int endPoolLive, out int endPoolDisplaced, out _);
        string endGcMode = GarbageCollector.GCMode.ToString();

        double? postGcBoehmMb = null;
        double? postGcCoreClrMb = null;
        if (_gcAfter)
        {
            try
            {
                postGcCoreClrMb = GC.GetTotalMemory(true) / BytesPerMb;
                Il2CppInterop.Runtime.IL2CPP.il2cpp_gc_collect(0);
                postGcBoehmMb = Il2CppSymbolResolver.GetBoehmUsedMb();
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[ODT-Telemetry] gc_after collection failed: {ex.Message}");
            }
        }

        double safeElapsed = Math.Max(0.001, elapsed);
        double totalMb = totalBytes / BytesPerMb;
        double mbPerS = totalMb / safeElapsed;

        string mapId = "none";
        int botsAlive = 0;
        try
        {
            if (Singleton<GameWorld>.Instantiated && Singleton<GameWorld>.Instance != null)
            {
                var gw = Singleton<GameWorld>.Instance;
                mapId = gw.LocationId ?? "raid";
                botsAlive = gw.AllAlivePlayersList?.Count ?? 0;
            }
        }
        catch { }

        var topTypesArr = new JsonArray();
        int take = Math.Min((int)_topTypes, typeRows.Count);
        for (int i = 0; i < take; i++)
        {
            var r = typeRows[i];
            double rMb = r.Bytes / BytesPerMb;
            topTypesArr.Add(new JsonObject
            {
                ["type"] = r.TypeName,
                ["bytes"] = r.Bytes,
                ["mb"] = Math.Round(rMb, 3),
                ["mb_per_s"] = Math.Round(rMb / safeElapsed, 3),
                ["ticks"] = r.Count,
                ["loh_mb"] = Math.Round(r.LohBytes / BytesPerMb, 3),
                ["pct"] = totalBytes > 0 ? Math.Round(100.0 * r.Bytes / totalBytes, 2) : 0.0
            });
        }

        var report = new JsonObject
        {
            ["backend"] = "coreclr_eventlistener",
            ["elapsed_sec"] = Math.Round(elapsed, 3),
            ["total_bytes"] = totalBytes,
            ["total_mb"] = Math.Round(totalMb, 3),
            ["mb_per_s"] = Math.Round(mbPerS, 3),
            ["alloc_ticks"] = totalTicks,
            ["distinct_types"] = typeRows.Count,
            ["coreclr_gc_starts"] = gcStarts,
            ["coreclr_gc_ends"] = gcEnds,
            ["coreclr_exceptions_thrown"] = excCount,
            ["top_types"] = topTypesArr,
            ["top_stacks"] = new JsonArray(),
            ["stop_rc"] = 0,
            ["frames"] = frames,
            ["fps"] = Math.Round(frames / safeElapsed, 1),
            ["map"] = mapId,
            ["bots_alive"] = botsAlive,
            ["gc_gen0_delta"] = Math.Max(0, endGc0 - _startGc0),
            ["gc_gen1_delta"] = Math.Max(0, endGc1 - _startGc1),
            ["gc_gen2_delta"] = Math.Max(0, endGc2 - _startGc2),
            ["gc_mode_start"] = _startGcMode,
            ["gc_mode_end"] = endGcMode,
            // Legacy mono_* keys populated with IL2CPP Boehm GC heap so existing telem CLI views stay compatible
            ["mono_used_start_mb"] = Math.Round(_startBoehmUsedMb, 2),
            ["mono_used_end_mb"] = Math.Round(endBoehmUsedMb, 2),
            ["mono_used_delta_mb"] = Math.Round(endBoehmUsedMb - _startBoehmUsedMb, 2),
            ["mono_used_delta_mb_per_s"] = Math.Round((endBoehmUsedMb - _startBoehmUsedMb) / safeElapsed, 3),
            ["boehm_used_start_mb"] = Math.Round(_startBoehmUsedMb, 2),
            ["boehm_used_end_mb"] = Math.Round(endBoehmUsedMb, 2),
            ["boehm_used_delta_mb"] = Math.Round(endBoehmUsedMb - _startBoehmUsedMb, 2),
            ["boehm_heap_start_mb"] = Math.Round(_startBoehmHeapMb, 2),
            ["boehm_heap_end_mb"] = Math.Round(endBoehmHeapMb, 2),
            ["gc_total_start_mb"] = Math.Round(_startCoreClrTotalMb, 2),
            ["gc_total_end_mb"] = Math.Round(endCoreClrTotalMb, 2),
            ["gc_total_delta_mb"] = Math.Round(endCoreClrTotalMb - _startCoreClrTotalMb, 2),
            ["coreclr_committed_mb"] = Math.Round(gcMemInfo.TotalCommittedBytes / BytesPerMb, 2),
            ["coreclr_fragmented_mb"] = Math.Round(gcMemInfo.FragmentedBytes / BytesPerMb, 2),
            ["coreclr_pause_pct"] = Math.Round(gcMemInfo.PauseTimePercentage, 2),
            ["il2cpp_pool_start"] = _startPoolCached,
            ["il2cpp_pool_end"] = endPoolCached,
            ["il2cpp_pool_live_end"] = endPoolLive,
            ["il2cpp_pool_delta"] = endPoolCached - _startPoolCached,
            ["il2cpp_pool_displaced_delta"] = endPoolDisplaced - _startPoolDisplaced
        };

        if (postGcBoehmMb.HasValue && postGcCoreClrMb.HasValue)
        {
            report["post_gc_mono_used_mb"] = Math.Round(postGcBoehmMb.Value, 2);
            report["post_gc_boehm_used_mb"] = Math.Round(postGcBoehmMb.Value, 2);
            report["post_gc_total_mb"] = Math.Round(postGcCoreClrMb.Value, 2);
            report["retained_mono_delta_mb"] = Math.Round(postGcBoehmMb.Value - _startBoehmUsedMb, 2);
            report["retained_gc_delta_mb"] = Math.Round(postGcCoreClrMb.Value - _startCoreClrTotalMb, 2);
        }

        _lastResult = report;

        if (!string.IsNullOrEmpty(_saveDir))
        {
            try
            {
                Directory.CreateDirectory(_saveDir);
                File.WriteAllText(
                    Path.Combine(_saveDir, "alloc_profile.json"),
                    report.ToJsonString(TelemetryJson.IndentedOptions),
                    new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed to write alloc_profile.json: {ex.Message}");
            }
        }

        Plugin.Log?.LogInfo(
            $"[ODT-Telemetry] CoreCLR alloc profiler finished: {mbPerS:0.00} MB/s ({totalMb:0.00} MB in {elapsed:0.00}s, Boehm Δ={endBoehmUsedMb - _startBoehmUsedMb:+0.00;-0.00} MB, Pool Δ={endPoolCached - _startPoolCached:+0;-0})");
        HudBanner.Flash($"Alloc done: {mbPerS:0.00} MB/s", 2.5f);
    }
}
