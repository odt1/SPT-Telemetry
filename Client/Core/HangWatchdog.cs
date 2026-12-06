using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OdtTelemetry.Config;
using UnityEngine;

namespace OdtTelemetry.Core;

// Managed lifecycle wrapper around Native/OdtHangWatch.dll (Milestone M6).
// - Calls lock-free OdtHang_Heartbeat() once per Unity Update() (~5 ns).
// - Polls completed hitch/freeze events only when OdtHang_GetPendingEventCount() > 0.
// - Resolves JIT / native code-cave IPs via live JitResolver on the main thread after recovery.
// - Automatically flushes captures/<ts>_hang/hang.json + ring frames on severe freezes (>= FreezeCaptureThresholdMs).
// - Exposes "hangs" snapshot (included in F10 bundles) and DXGI VRAM query helper.
internal sealed class HangWatchdog
{
    private const string NativeDllName = "OdtHangWatch.dll";
    private const int MaxStoredEvents = 64;
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string lpLibFileName);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtHang_Start(
        uint mainTid,
        uint hitchMs,
        uint freezeMs,
        uint pollMs,
        uint unrecoveredSec,
        byte[] capturesDirUtf8);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void OdtHang_Heartbeat(int frame, ulong qpcTicks, int suppress);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtHang_RegisterThread(
        uint tid,
        byte[] roleUtf8);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtHang_GetPendingEventCount();

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtHang_PollEventsJson(out IntPtr outJson);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtHang_GetStatsJson(out IntPtr outJson);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void OdtHang_FreeString(IntPtr ptr);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtHang_Stop();

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtHang_QueryVramInfo(
        out ulong outUsageBytes,
        out ulong outBudgetBytes,
        out ulong outNonlocalUsageBytes,
        out ulong outNonlocalBudgetBytes);

    private static readonly object _nativeLoadLock = new();
    private readonly object _sync = new();
    private readonly List<JObject> _recentEvents = new();
    private RingRecorder _recorder;
    private string _capturesDir;
    private static volatile bool _nativeLoaded;
    private static bool _nativeLoadAttempted;
    private static volatile string _nativeLoadError;

    private volatile bool _running;
    private uint _mainTid;
    private int _suppressDepth;
    private long _totalHitches;
    private long _totalFreezes;
    private int _freezeDumpsWritten;
    private float _lastFreezeDumpAt = -100f;

    internal bool IsRunning => _running;
    internal static bool IsNativeLoaded => _nativeLoaded;

    internal static bool EnsureNativeLoaded()
    {
        if (_nativeLoaded) return true;
        lock (_nativeLoadLock)
        {
            if (_nativeLoaded) return true;
            if (_nativeLoadAttempted) return false;
            _nativeLoadAttempted = true;

            try
            {
                string dllPath = !string.IsNullOrEmpty(Plugin.PluginDir)
                    ? Path.Combine(Plugin.PluginDir, NativeDllName)
                    : NativeDllName;
                if (!File.Exists(dllPath))
                {
                    _nativeLoadError = $"Native DLL not found at {dllPath}";
                    return false;
                }
                IntPtr h = LoadLibraryW(dllPath);
                if (h == IntPtr.Zero)
                {
                    _nativeLoadError = $"LoadLibraryW({dllPath}) failed (Win32={Marshal.GetLastWin32Error()})";
                    return false;
                }
                _nativeLoaded = true;
                return true;
            }
            catch (Exception ex)
            {
                _nativeLoadError = ex.Message;
                return false;
            }
        }
    }

    internal static bool TryQueryVramInfo(out double localUsageMb, out double localBudgetMb, out double nonlocalUsageMb, out double nonlocalBudgetMb)
    {
        localUsageMb = 0;
        localBudgetMb = 0;
        nonlocalUsageMb = 0;
        nonlocalBudgetMb = 0;
        if (!EnsureNativeLoaded()) return false;
        try
        {
            if (OdtHang_QueryVramInfo(out ulong lu, out ulong lb, out ulong nlu, out ulong nlb) == 0 && lb > 0)
            {
                const double mb = 1048576.0;
                localUsageMb = Math.Round(lu / mb, 2);
                localBudgetMb = Math.Round(lb / mb, 2);
                nonlocalUsageMb = Math.Round(nlu / mb, 2);
                nonlocalBudgetMb = Math.Round(nlb / mb, 2);
                return true;
            }
        }
        catch { }
        return false;
    }

    internal void Initialize(RingRecorder recorder, string capturesDir)
    {
        _recorder = recorder;
        _capturesDir = capturesDir;
        _mainTid = GetCurrentThreadId();
        ApplyConfig();
    }

    internal void ApplyConfig()
    {
        bool wantEnabled = TelemetryConfig.EnableHangWatchdog == null || TelemetryConfig.EnableHangWatchdog.Value;
        if (!wantEnabled)
        {
            Stop();
            return;
        }

        if (!EnsureNativeLoaded())
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] HangWatchdog unavailable: {_nativeLoadError ?? "unknown error"}");
            return;
        }

        uint hitchMs = (uint)Math.Max(0, TelemetryConfig.HitchSampleThresholdMs?.Value ?? 250);
        uint freezeMs = (uint)Math.Max(0, TelemetryConfig.FreezeCaptureThresholdMs?.Value ?? 2000);
        uint unrecSec = (uint)Math.Max(0, TelemetryConfig.FreezeUnrecoveredDumpSec?.Value ?? 15);
        if (freezeMs > 0 && hitchMs > freezeMs)
        {
            hitchMs = freezeMs;
        }

        try
        {
            byte[] dirBytes = ToUtf8Z(_capturesDir ?? string.Empty);
            int rc = OdtHang_Start(_mainTid, hitchMs, freezeMs, 50u, unrecSec, dirBytes);
            if (rc == 0)
            {
                _running = true;
                OdtHang_Heartbeat(Time.frameCount, (ulong)QpcClock.Now(), _suppressDepth > 0 ? 1 : 0);
            }
            else
            {
                Plugin.Log?.LogWarning($"[ODT-Telemetry] OdtHang_Start failed (rc={rc}).");
                _running = false;
            }
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] OdtHang_Start exception: {ex.Message}");
            _running = false;
        }
    }

    internal void BeginSuppress()
    {
        int depth = Interlocked.Increment(ref _suppressDepth);
        if (_running && depth > 0)
        {
            try { OdtHang_Heartbeat(EtwEmitter.CachedFrame, (ulong)QpcClock.Now(), 1); } catch { }
        }
    }

    internal void EndSuppress()
    {
        int depth = Interlocked.Decrement(ref _suppressDepth);
        if (depth < 0)
        {
            Interlocked.Exchange(ref _suppressDepth, 0);
            depth = 0;
        }
        if (_running)
        {
            try { OdtHang_Heartbeat(EtwEmitter.CachedFrame, (ulong)QpcClock.Now(), depth > 0 ? 1 : 0); } catch { }
        }
    }

    internal void TickHeartbeat()
    {
        if (!_running) return;

        int frame = Time.frameCount;
        long qpc = QpcClock.Now();
        int suppress = Volatile.Read(ref _suppressDepth) > 0 ? 1 : 0;

        try
        {
            OdtHang_Heartbeat(frame, (ulong)qpc, suppress);
            if (OdtHang_GetPendingEventCount() > 0)
            {
                DrainPendingEvents();
            }
        }
        catch { }
    }

    internal void Stop()
    {
        if (!_running) return;
        _running = false;
        try { OdtHang_Stop(); } catch { }
    }

    internal void Shutdown()
    {
        Stop();
    }

    internal object BuildSnapshot()
    {
        // Drain any pending events before snapshotting.
        if (_running)
        {
            try
            {
                if (OdtHang_GetPendingEventCount() > 0)
                {
                    DrainPendingEvents();
                }
            }
            catch { }
        }

        JObject nativeStats = null;
        if (_nativeLoaded)
        {
            try
            {
                if (OdtHang_GetStatsJson(out IntPtr ptr) == 0 && ptr != IntPtr.Zero)
                {
                    try
                    {
                        string raw = ReadUtf8Z(ptr);
                        if (!string.IsNullOrEmpty(raw))
                        {
                            nativeStats = JObject.Parse(raw);
                        }
                    }
                    finally
                    {
                        OdtHang_FreeString(ptr);
                    }
                }
            }
            catch { }
        }

        List<JObject> eventsCopy;
        long totalHitches;
        long totalFreezes;
        int dumpsWritten;
        lock (_sync)
        {
            eventsCopy = _recentEvents.Select(e => (JObject)e.DeepClone()).ToList();
            totalHitches = _totalHitches;
            totalFreezes = _totalFreezes;
            dumpsWritten = _freezeDumpsWritten;
        }

        return new
        {
            enabled = TelemetryConfig.EnableHangWatchdog?.Value ?? true,
            native_loaded = _nativeLoaded,
            native_error = _nativeLoadError,
            running = _running,
            hitch_threshold_ms = TelemetryConfig.HitchSampleThresholdMs?.Value ?? 250,
            freeze_threshold_ms = TelemetryConfig.FreezeCaptureThresholdMs?.Value ?? 2000,
            unrecovered_dump_sec = TelemetryConfig.FreezeUnrecoveredDumpSec?.Value ?? 15,
            total_hitches = totalHitches,
            total_freezes = totalFreezes,
            freeze_dumps_written = dumpsWritten,
            native_stats = nativeStats,
            events = eventsCopy
        };
    }

    // Opt-in test action (gated behind EnableRemoteControl via LoopbackServer /action/debug/hang).
    // Intentionally stalls the Unity main thread for `ms` milliseconds so M6 can be validated end-to-end on DEV1.
    internal object ActionDebugHang(JObject body)
    {
        int ms = body?.Value<int?>("ms") ?? 2500;
        ms = Math.Clamp(ms, 50, 10000);
        string mode = (body?.Value<string>("mode") ?? "managed").Trim().ToLowerInvariant();

        // Ensure watchdog is NOT suppressed while testing.
        if (_running)
        {
            OdtHang_Heartbeat(Time.frameCount, (ulong)QpcClock.Now(), 0);
        }

        var sw = Stopwatch.StartNew();
        if (mode == "spin")
        {
            SimulateManagedSpinHang(ms);
        }
        else
        {
            SimulateManagedSleepHang(ms);
        }
        sw.Stop();

        // Send recovery heartbeat and poll until the watchdog publishes the event (up to 400 ms).
        if (_running)
        {
            OdtHang_Heartbeat(Time.frameCount, (ulong)QpcClock.Now(), 0);
            for (int waitedMs = 0; waitedMs < 400 && OdtHang_GetPendingEventCount() <= 0; waitedMs += 10)
            {
                Thread.Sleep(10);
                OdtHang_Heartbeat(Time.frameCount, (ulong)QpcClock.Now(), 0);
            }
            DrainPendingEvents();
        }

        JObject latest;
        lock (_sync)
        {
            latest = _recentEvents.Count > 0 ? (JObject)_recentEvents[_recentEvents.Count - 1].DeepClone() : null;
        }

        return new
        {
            simulated_ms = Math.Round(sw.Elapsed.TotalMilliseconds, 1),
            mode,
            watchdog_running = _running,
            latest_event = latest
        };
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void SimulateManagedSleepHang(int ms)
    {
        Thread.Sleep(ms);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void SimulateManagedSpinHang(int ms)
    {
        var sw = Stopwatch.StartNew();
        long acc = 0;
        while (sw.ElapsedMilliseconds < ms)
        {
            for (int i = 0; i < 10000; i++) acc += i;
        }
        if (acc == -1) Plugin.Log?.LogDebug("spin");
    }

    private void DrainPendingEvents()
    {
        if (OdtHang_PollEventsJson(out IntPtr ptr) != 0 || ptr == IntPtr.Zero) return;
        string raw;
        try
        {
            raw = ReadUtf8Z(ptr);
        }
        finally
        {
            OdtHang_FreeString(ptr);
        }
        if (string.IsNullOrWhiteSpace(raw)) return;

        JObject envelope;
        try { envelope = JObject.Parse(raw); }
        catch { return; }

        var events = envelope["events"] as JArray;
        if (events == null || events.Count == 0) return;

        // Collect all JIT/unnamed IPs across drained events and resolve in a single fast JitResolver batch.
        var jitAddrs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tok in events)
        {
            if (tok is not JObject ev) continue;
            var threads = ev["threads"] as JArray;
            if (threads == null) continue;
            foreach (var tTok in threads)
            {
                var stacks = (tTok as JObject)?["unique_stacks"] as JArray;
                if (stacks == null) continue;
                foreach (var sTok in stacks)
                {
                    var frames = (sTok as JObject)?["frames"] as JArray;
                    if (frames == null) continue;
                    foreach (var fTok in frames)
                    {
                        if (fTok is not JObject fObj) continue;
                        bool isJit = fObj.Value<bool?>("is_jit") ?? false;
                        string mod = fObj.Value<string>("module");
                        string ip = fObj.Value<string>("ip");
                        if (!string.IsNullOrEmpty(ip) && (isJit || string.IsNullOrEmpty(mod)))
                        {
                            jitAddrs.Add(ip);
                        }
                    }
                }
            }
        }

        Dictionary<string, string> resolvedMap = null;
        if (jitAddrs.Count > 0)
        {
            try
            {
                var batch = JitResolver.ResolveBatch(jitAddrs.ToList(), includeSignature: false);
                resolvedMap = batch?.Resolved;
            }
            catch { }
        }

        string nowUtc = DateTime.UtcNow.ToString("O");
        foreach (var tok in events)
        {
            if (tok is not JObject ev) continue;
            ev["captured_at_utc"] = nowUtc;
            AttachResolvedSymbols(ev, resolvedMap);

            string kind = ev.Value<string>("kind") ?? "hitch";
            double durationMs = ev.Value<double?>("duration_ms") ?? 0.0;
            int frame = ev.Value<int?>("frame") ?? Time.frameCount;
            string topSym = ExtractTopSymbol(ev);

            lock (_sync)
            {
                if (string.Equals(kind, "freeze", StringComparison.OrdinalIgnoreCase))
                    _totalFreezes++;
                else
                    _totalHitches++;

                if (_recentEvents.Count >= MaxStoredEvents)
                {
                    _recentEvents.RemoveAt(0);
                }
                _recentEvents.Add(ev);
            }

            EventBus.Emit(
                string.Equals(kind, "freeze", StringComparison.OrdinalIgnoreCase) ? "hang_freeze" : "hang_hitch",
                "hangwatch",
                new
                {
                    kind,
                    duration_ms = Math.Round(durationMs, 1),
                    frame,
                    sample_count = ev.Value<int?>("sample_count") ?? 0,
                    top_symbol = topSym
                },
                frame,
                mirrorEtw: true);

            if (string.Equals(kind, "freeze", StringComparison.OrdinalIgnoreCase))
            {
                Plugin.Log?.LogWarning(
                    $"[ODT-Telemetry] Main-thread freeze captured ({durationMs:0} ms, top={topSym})");
                HudBanner.Flash($"Freeze captured ({durationMs / 1000.0:0.0}s) -> {topSym}", 5.0f);
                WriteFreezeCaptureAsync(ev);
            }
        }
    }

    private static void AttachResolvedSymbols(JObject ev, Dictionary<string, string> resolvedMap)
    {
        var threads = ev["threads"] as JArray;
        if (threads == null) return;

        foreach (var tTok in threads)
        {
            var stacks = (tTok as JObject)?["unique_stacks"] as JArray;
            if (stacks == null) continue;
            foreach (var sTok in stacks)
            {
                var frames = (sTok as JObject)?["frames"] as JArray;
                if (frames == null) continue;
                foreach (var fTok in frames)
                {
                    if (fTok is not JObject fObj) continue;
                    string ip = fObj.Value<string>("ip");
                    string mod = fObj.Value<string>("module");
                    string rva = fObj.Value<string>("rva");

                    if (resolvedMap != null && !string.IsNullOrEmpty(ip) &&
                        resolvedMap.TryGetValue(ip, out string sym) &&
                        !string.IsNullOrEmpty(sym) && sym != "?")
                    {
                        fObj["symbol"] = sym;
                    }
                    else if (!string.IsNullOrEmpty(mod))
                    {
                        fObj["symbol"] = !string.IsNullOrEmpty(rva) ? $"{mod}+{rva}" : mod;
                    }
                    else
                    {
                        fObj["symbol"] = ip ?? "?";
                    }
                }
            }
        }
    }

    private static bool IsOsWaitModule(string mod)
    {
        return mod.Equals("ntdll.dll", StringComparison.OrdinalIgnoreCase)
            || mod.Equals("KERNELBASE.dll", StringComparison.OrdinalIgnoreCase)
            || mod.Equals("kernel32.dll", StringComparison.OrdinalIgnoreCase)
            || mod.Equals("win32u.dll", StringComparison.OrdinalIgnoreCase)
            || mod.Equals("ucrtbase.dll", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsGenericManagedWaitHelper(string sym)
    {
        return sym.StartsWith("System.Threading.Thread:Sleep", StringComparison.Ordinal)
            || sym.StartsWith("System.Threading.WaitHandle:", StringComparison.Ordinal)
            || sym.StartsWith("System.Threading.Monitor:Enter", StringComparison.Ordinal)
            || sym.StartsWith("System.Threading.Monitor:Wait", StringComparison.Ordinal)
            || sym.StartsWith("System.Threading.Monitor:ObjWait", StringComparison.Ordinal)
            || sym.StartsWith("System.Threading.Monitor:ReliableEnter", StringComparison.Ordinal);
    }

    private static string ExtractTopSymbol(JObject ev)
    {
        var threads = ev["threads"] as JArray;
        if (threads == null || threads.Count == 0) return "(no-stack)";
        var firstStacks = (threads[0] as JObject)?["unique_stacks"] as JArray;
        if (firstStacks == null || firstStacks.Count == 0) return "(no-stack)";
        var frames = (firstStacks[0] as JObject)?["frames"] as JArray;
        if (frames == null || frames.Count == 0) return "(no-stack)";

        // Tiered preference:
        // 1. First real managed/game caller (skip OS waits, mono-2.0-bdwgc, UnityPlayer, Mono wrappers, Thread.Sleep/Monitor waits)
        // 2. First non-OS, non-Mono-runtime, non-wrapper frame (e.g., UnityPlayer.dll native hang or Thread.Sleep if top)
        // 3. First non-OS frame (e.g., mono-2.0-bdwgc.dll GC pause with no managed frames)
        // 4. Leaf frame 0
        string fallback = (frames[0] as JObject)?.Value<string>("symbol") ?? "(no-stack)";
        string bestNonRuntime = null;
        string bestNonOs = null;

        for (int i = 0; i < frames.Count; i++)
        {
            if (frames[i] is not JObject f) continue;
            string mod = f.Value<string>("module") ?? string.Empty;
            string sym = f.Value<string>("symbol");
            if (string.IsNullOrEmpty(sym)) continue;
            if (IsOsWaitModule(mod)) continue;

            if (bestNonOs == null) bestNonOs = sym;

            bool isMonoRuntime = mod.Equals("mono-2.0-bdwgc.dll", StringComparison.OrdinalIgnoreCase);
            bool isWrapper = sym.StartsWith("(wrapper ", StringComparison.Ordinal);
            if (isMonoRuntime || isWrapper) continue;

            if (bestNonRuntime == null) bestNonRuntime = sym;

            bool isUnityPlayer = mod.Equals("UnityPlayer.dll", StringComparison.OrdinalIgnoreCase);
            if (!isUnityPlayer && !IsGenericManagedWaitHelper(sym))
            {
                return sym;
            }
        }

        return bestNonRuntime ?? bestNonOs ?? fallback;
    }

    private void WriteFreezeCaptureAsync(JObject ev)
    {
        if (string.IsNullOrEmpty(_capturesDir) || _recorder == null) return;
        // Skip spawning standalone *_hang folders during initial game bootstrap while plugins/scenes initialize
        // (the freeze is still recorded inside hangs.json and EventBus).
        if (Time.frameCount < 30) return;
        float now = Time.realtimeSinceStartup;
        if (now - _lastFreezeDumpAt < 5f) return;
        _lastFreezeDumpAt = now;

        try
        {
            var handle = _recorder.FlushReplaySnapshot(_capturesDir, 15f, "hang", out var frames, flashHud: false);
            var evClone = (JObject)ev.DeepClone();
            lock (_sync) { _freezeDumpsWritten++; }

            Task.Run(() =>
            {
                try
                {
                    RingRecorder.WriteFramesCsv(handle.FramesCsvPath, frames);
                    string hangJsonPath = Path.Combine(handle.Directory, "hang.json");
                    string tmpPath = hangJsonPath + ".tmp";
                    File.WriteAllText(tmpPath, evClone.ToString(Formatting.Indented), Utf8NoBom);
                    RingRecorder.ReplaceFileAtomic(tmpPath, hangJsonPath);
                }
                catch (Exception ex)
                {
                    Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed writing hang capture ({handle.Directory}): {ex.Message}");
                }
            });
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed flushing freeze capture: {ex.Message}");
        }
    }

    private static byte[] ToUtf8Z(string text)
    {
        if (string.IsNullOrEmpty(text)) return new byte[] { 0 };
        int len = Utf8NoBom.GetByteCount(text);
        byte[] buf = new byte[len + 1];
        Utf8NoBom.GetBytes(text, 0, text.Length, buf, 0);
        buf[len] = 0;
        return buf;
    }

    private static unsafe string ReadUtf8Z(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return string.Empty;
        byte* p = (byte*)ptr;
        int len = 0;
        while (p[len] != 0) len++;
        if (len == 0) return string.Empty;
        byte[] buf = new byte[len];
        Marshal.Copy(ptr, buf, 0, len);
        return Utf8NoBom.GetString(buf);
    }
}
