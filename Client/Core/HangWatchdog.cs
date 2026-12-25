using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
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

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void OdtHang_ConfigureLowFps(
        uint thresholdMs,
        uint sustainMs,
        uint cooldownSec,
        uint samples,
        uint intervalMs);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void OdtHang_SetLowFpsArmed(int armed);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtHang_TriggerBurst(uint samples, uint intervalMs);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeGpuInfo
    {
        public uint GpuUtilPct;
        public uint MemUtilPct;
        public uint GpuClockMhz;
        public uint MemClockMhz;
        public uint TempC;
        public uint PowerMw;
        public ulong ThrottleReasons;
        public uint Flags;
        public uint Pad;
    }

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtHang_QueryGpuInfo(out NativeGpuInfo outInfo);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int OdtCrash_Init(string capturesDir, string blackboxPath, uint flags);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void OdtCrash_RechainHandlers();

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void OdtCrash_SetBreadcrumb(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string phase,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string detail);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void OdtCrash_AppendLog(
        ulong qpcTicks,
        int frame,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string line);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void OdtCrash_UpdateVitals(
        int frame, ulong qpcTicks, float ramMb, float monoMb, float vramLocalMb, float vramNonlocalMb);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void OdtCrash_MarkCleanExit();

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtCrash_GetWineProton(byte[] outBuf, int outCap);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int OdtCrash_ReadBlackBoxJson(string bbPath, out IntPtr outJson);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void OdtHang_SetGameplayContext(
        int inRaid,
        int isLoading,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string screen);

    internal static void InitCrashWatchdogFromPlugin(string pluginDir, string capturesDir)
    {
        if (!EnsureNativeLoaded()) return;
        try
        {
            string bbPath = Path.Combine(pluginDir, $"blackbox_{Environment.ProcessId}.bin");
            OdtCrash_Init(capturesDir, bbPath, 0u);
            OdtCrash_RechainHandlers();
            OdtCrash_SetBreadcrumb("telemetry_awake", "ODT-Telemetry initialized");
        }
        catch { }
    }

    internal static void SetGameplayContext(bool inRaid, bool isLoading, string screenType)
    {
        if (!_nativeLoaded) return;
        try { OdtHang_SetGameplayContext(inRaid ? 1 : 0, isLoading ? 1 : 0, screenType ?? string.Empty); }
        catch { }
    }

    internal static void SetCrashBreadcrumb(string phase, string detail)
    {
        if (!_nativeLoaded) return;
        try { OdtCrash_SetBreadcrumb(phase ?? string.Empty, detail ?? string.Empty); }
        catch { }
    }

    internal static void AppendBlackBoxLog(long qpc, int frame, string line)
    {
        if (!_nativeLoaded || string.IsNullOrEmpty(line)) return;
        try { OdtCrash_AppendLog((ulong)Math.Max(0L, qpc), frame, line); }
        catch { }
    }

    internal static void UpdateBlackBoxVitals(int frame, long qpc, float ramMb, float monoMb, float vramLocalMb, float vramNonlocalMb)
    {
        if (!_nativeLoaded) return;
        try { OdtCrash_UpdateVitals(frame, (ulong)Math.Max(0L, qpc), ramMb, monoMb, vramLocalMb, vramNonlocalMb); }
        catch { }
    }

    internal static void MarkCleanExit()
    {
        if (!EnsureNativeLoaded()) return;
        try { OdtCrash_MarkCleanExit(); }
        catch { }
    }

    internal static string QueryWineProtonString()
    {
        if (!EnsureNativeLoaded()) return string.Empty;
        try
        {
            byte[] buf = new byte[128];
            int rc = OdtCrash_GetWineProton(buf, buf.Length);
            if (rc > 0)
            {
                int nul = Array.IndexOf(buf, (byte)0);
                return Encoding.UTF8.GetString(buf, 0, nul >= 0 ? nul : buf.Length);
            }
        }
        catch { }
        return string.Empty;
    }

    internal static string TryReadPreviousBlackBoxJson(string prevBlackBoxPath)
    {
        if (!EnsureNativeLoaded() || string.IsNullOrEmpty(prevBlackBoxPath) || !File.Exists(prevBlackBoxPath))
            return null;
        IntPtr ptr = IntPtr.Zero;
        try
        {
            if (OdtCrash_ReadBlackBoxJson(prevBlackBoxPath, out ptr) == 0 && ptr != IntPtr.Zero)
                return Marshal.PtrToStringUTF8(ptr);
        }
        catch { }
        finally
        {
            if (ptr != IntPtr.Zero)
            {
                try { OdtHang_FreeString(ptr); } catch { }
            }
        }
        return null;
    }

    internal struct GpuLiveInfo
    {
        public bool HasUtil;
        public bool HasGfxClock;
        public bool HasMemClock;
        public bool HasTemp;
        public bool HasPower;
        public bool HasThrottle;
        public int GpuUtilPct;
        public int MemUtilPct;
        public int GpuClockMhz;
        public int MemClockMhz;
        public int TempC;
        public double PowerW;
        public ulong ThrottleReasons;
    }

    private const uint GpuFlagUtil     = 0x01u;
    private const uint GpuFlagGfxClk   = 0x02u;
    private const uint GpuFlagMemClk   = 0x04u;
    private const uint GpuFlagTemp     = 0x08u;
    private const uint GpuFlagPower    = 0x10u;
    private const uint GpuFlagThrottle = 0x20u;

    private static readonly object _nativeLoadLock = new();
    private readonly object _sync = new();
    private readonly List<JsonObject> _recentEvents = new();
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
    private long _totalBursts;
    private int _freezeDumpsWritten;
    private long _lastFreezeDumpQpc;
    private int _lastLowFpsArmed = -1;
    private int _cachedLowFpsThreshMs = 50;
    private int _cachedHitchMs = 250;
    private int _cachedFreezeMs = 2000;
    private readonly List<Task> _pendingFreezeWrites = new();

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
        if (Il2CppSymbolResolver.IsHeadlessRuntime()) return false;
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

    internal static bool TryQueryGpuInfo(out GpuLiveInfo info)
    {
        info = default;
        if (Il2CppSymbolResolver.IsHeadlessRuntime()) return false;
        if (!EnsureNativeLoaded()) return false;
        try
        {
            if (OdtHang_QueryGpuInfo(out NativeGpuInfo raw) == 0 && raw.Flags != 0u)
            {
                info.HasUtil = (raw.Flags & GpuFlagUtil) != 0u;
                info.HasGfxClock = (raw.Flags & GpuFlagGfxClk) != 0u;
                info.HasMemClock = (raw.Flags & GpuFlagMemClk) != 0u;
                info.HasTemp = (raw.Flags & GpuFlagTemp) != 0u;
                info.HasPower = (raw.Flags & GpuFlagPower) != 0u;
                info.HasThrottle = (raw.Flags & GpuFlagThrottle) != 0u;
                info.GpuUtilPct = info.HasUtil ? (int)raw.GpuUtilPct : -1;
                info.MemUtilPct = info.HasUtil ? (int)raw.MemUtilPct : -1;
                info.GpuClockMhz = info.HasGfxClock ? (int)raw.GpuClockMhz : -1;
                info.MemClockMhz = info.HasMemClock ? (int)raw.MemClockMhz : -1;
                info.TempC = info.HasTemp ? (int)raw.TempC : -1;
                info.PowerW = info.HasPower ? Math.Round(raw.PowerMw / 1000.0, 1) : -1.0;
                info.ThrottleReasons = info.HasThrottle ? raw.ThrottleReasons : 0UL;
                return true;
            }
        }
        catch { }
        return false;
    }

    internal static string[] FormatThrottleReasons(ulong mask)
    {
        if (mask == 0UL) return Array.Empty<string>();
        var list = new List<string>(4);
        if ((mask & 0x001UL) != 0UL) list.Add("gpu_idle");
        if ((mask & 0x002UL) != 0UL) list.Add("applications_clocks");
        if ((mask & 0x004UL) != 0UL) list.Add("sw_power_cap");
        if ((mask & 0x008UL) != 0UL) list.Add("hw_slowdown");
        if ((mask & 0x010UL) != 0UL) list.Add("sync_boost");
        if ((mask & 0x020UL) != 0UL) list.Add("sw_thermal_slowdown");
        if ((mask & 0x040UL) != 0UL) list.Add("hw_thermal_slowdown");
        if ((mask & 0x080UL) != 0UL) list.Add("hw_power_brake_slowdown");
        if ((mask & 0x100UL) != 0UL) list.Add("display_clock_setting");
        if ((mask & 0x200UL) != 0UL) list.Add("board_limit");
        if ((mask & 0x400UL) != 0UL) list.Add("reliability");
        ulong unknown = mask & ~0x7FFUL;
        if (unknown != 0UL) list.Add($"other_0x{unknown:X}");
        return list.ToArray();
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

        bool autoSave = TelemetryConfig.AutoSaveFreezeDumps?.Value ?? false;
        uint hitchMs = (uint)Math.Max(0, TelemetryConfig.HitchSampleThresholdMs?.Value ?? 250);
        uint freezeMs = (uint)Math.Max(0, TelemetryConfig.FreezeCaptureThresholdMs?.Value ?? 2000);
        uint unrecSec = autoSave ? (uint)Math.Max(0, TelemetryConfig.FreezeUnrecoveredDumpSec?.Value ?? 15) : 0u;
        if (freezeMs > 0 && hitchMs > freezeMs)
        {
            hitchMs = freezeMs;
        }

        bool lowFpsEnabled = TelemetryConfig.EnableLowFpsStackBurst?.Value ?? true;
        uint lowFpsThreshMs = lowFpsEnabled
            ? (uint)Math.Clamp(TelemetryConfig.LowFpsBurstThresholdMs?.Value ?? 50, 20, 500)
            : 0u;
        uint lowFpsSustainMs = (uint)Math.Clamp(TelemetryConfig.LowFpsBurstSustainMs?.Value ?? 3000, 500, 30000);
        _cachedLowFpsThreshMs = (int)lowFpsThreshMs;
        _cachedHitchMs = (int)hitchMs;
        _cachedFreezeMs = (int)freezeMs;
        _lastLowFpsArmed = -1;

        try
        {
            OdtHang_ConfigureLowFps(lowFpsThreshMs, lowFpsSustainMs, 30u, 16u, 40u);
            byte[] dirBytes = ToUtf8Z(autoSave ? (_capturesDir ?? string.Empty) : string.Empty);
            int rc = OdtHang_Start(_mainTid, hitchMs, freezeMs, 50u, unrecSec, dirBytes);
            if (rc == 0)
            {
                _running = true;
                int startFrame = Time.frameCount;
                int initSuppress = (_suppressDepth > 0 || startFrame < 2) ? 1 : 0;
                OdtHang_Heartbeat(startFrame, (ulong)QpcClock.Now(), initSuppress);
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

    internal void TickHeartbeat(int frame, long qpc, bool isFocused, int targetFrameRate)
    {
        if (!_running) return;

        // Suppress during BepInEx Chainloader bootstrap (frame < 2) and whenever an intentional low
        // targetFrameRate cap (e.g. Fika.Headless idle targetFrameRate = 1 -> 1000 ms/frame) exceeds
        // or approaches the hitch threshold so the watchdog does not storm SuspendThread at 1 Hz.
        int activeThreshMs = _cachedHitchMs > 0 ? _cachedHitchMs : _cachedFreezeMs;
        bool capExceedsHitch = targetFrameRate > 0 && activeThreshMs > 0
            && (1000.0 / targetFrameRate) >= activeThreshMs * 0.85;
        int suppress = (Volatile.Read(ref _suppressDepth) > 0 || frame < 2 || capExceedsHitch) ? 1 : 0;

        // Disarm sustained low-FPS bursts while unfocused, during startup, or when FPS is intentionally capped near threshold.
        int wantArmed = 0;
        if (_cachedLowFpsThreshMs > 0 && isFocused && frame >= 120)
        {
            bool capTooLow = targetFrameRate > 0 && (1000.0 / targetFrameRate) >= _cachedLowFpsThreshMs * 0.85;
            wantArmed = capTooLow ? 0 : 1;
        }

        try
        {
            if (wantArmed != _lastLowFpsArmed)
            {
                _lastLowFpsArmed = wantArmed;
                OdtHang_SetLowFpsArmed(wantArmed);
            }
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
        Task[] pending;
        lock (_sync)
        {
            pending = _pendingFreezeWrites.Where(t => t != null && !t.IsCompleted).ToArray();
            _pendingFreezeWrites.Clear();
        }
        if (pending.Length > 0)
        {
            try { Task.WaitAll(pending, 2000); } catch { }
        }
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

        JsonObject nativeStats = null;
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
                            nativeStats = TelemetryJson.ParseObject(raw);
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

        List<JsonObject> eventsCopy;
        long totalHitches;
        long totalFreezes;
        long totalBursts;
        int dumpsWritten;
        lock (_sync)
        {
            eventsCopy = _recentEvents.Select(e => (JsonObject)e.DeepClone()).ToList();
            totalHitches = _totalHitches;
            totalFreezes = _totalFreezes;
            totalBursts = _totalBursts;
            dumpsWritten = _freezeDumpsWritten;
        }

        object modCpuSummary = BuildCpuAttribution(eventsCopy);

        return new
        {
            enabled = TelemetryConfig.EnableHangWatchdog?.Value ?? true,
            native_loaded = _nativeLoaded,
            native_error = _nativeLoadError,
            running = _running,
            auto_save_freeze_dumps = TelemetryConfig.AutoSaveFreezeDumps?.Value ?? false,
            hitch_threshold_ms = TelemetryConfig.HitchSampleThresholdMs?.Value ?? 250,
            freeze_threshold_ms = TelemetryConfig.FreezeCaptureThresholdMs?.Value ?? 2000,
            unrecovered_dump_sec = TelemetryConfig.FreezeUnrecoveredDumpSec?.Value ?? 15,
            low_fps_burst_enabled = TelemetryConfig.EnableLowFpsStackBurst?.Value ?? true,
            low_fps_threshold_ms = TelemetryConfig.LowFpsBurstThresholdMs?.Value ?? 50,
            low_fps_sustain_ms = TelemetryConfig.LowFpsBurstSustainMs?.Value ?? 3000,
            total_hitches = totalHitches,
            total_freezes = totalFreezes,
            total_bursts = totalBursts,
            freeze_dumps_written = dumpsWritten,
            mod_cpu_summary = modCpuSummary,
            native_stats = nativeStats,
            events = eventsCopy
        };
    }

    // Opt-in on-demand multi-thread stack burst (/action/debug/burst) for zero-detour per-mod CPU attribution at any FPS.
    internal object ActionDebugBurst(JsonObject body)
    {
        if (!_running)
        {
            throw new InvalidOperationException("HangWatchdog is not running.");
        }
        uint samples = (uint)Math.Clamp(body.GetInt("samples") ?? 20, 4, 48);
        uint intervalMs = (uint)Math.Clamp(body.GetInt("interval_ms") ?? 30, 20, 200);
        int rc = OdtHang_TriggerBurst(samples, intervalMs);
        return new
        {
            status = rc == 0 ? "queued" : (rc == 1 ? "already_in_progress" : "failed"),
            rc,
            samples,
            interval_ms = intervalMs,
            est_duration_ms = samples * intervalMs
        };
    }

    // Opt-in test action (gated behind EnableRemoteControl via LoopbackServer /action/debug/hang).
    // Intentionally stalls the Unity main thread for `ms` milliseconds so M6 can be validated end-to-end on DEV1.
    internal object ActionDebugHang(JsonObject body)
    {
        int ms = body.GetInt("ms") ?? 2500;
        ms = Math.Clamp(ms, 50, 10000);
        string mode = (body.GetString("mode") ?? "managed").Trim().ToLowerInvariant();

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

        JsonObject latest;
        lock (_sync)
        {
            latest = _recentEvents.Count > 0 ? (JsonObject)_recentEvents[_recentEvents.Count - 1].DeepClone() : null;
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

        JsonObject envelope;
        try { envelope = TelemetryJson.ParseObject(raw); }
        catch { return; }

        var events = envelope.GetArray("events");
        if (events == null || events.Count == 0) return;

        // Collect all GameAssembly.dll / JIT / unnamed IPs across drained events and resolve in one fast batch.
        var jitAddrs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tok in events)
        {
            if (tok is not JsonObject ev) continue;
            var threads = ev.GetArray("threads");
            if (threads == null) continue;
            foreach (var tTok in threads)
            {
                var stacks = (tTok as JsonObject).GetArray("unique_stacks");
                if (stacks == null) continue;
                foreach (var sTok in stacks)
                {
                    var frames = (sTok as JsonObject).GetArray("frames");
                    if (frames == null) continue;
                    foreach (var fTok in frames)
                    {
                        if (fTok is not JsonObject fObj) continue;
                        bool isJit = fObj.GetBool("is_jit") ?? false;
                        string mod = fObj.GetString("module");
                        string ip = fObj.GetString("ip");
                        bool isGameAsm = !string.IsNullOrEmpty(mod) &&
                            string.Equals(mod, "GameAssembly.dll", StringComparison.OrdinalIgnoreCase);
                        if (!string.IsNullOrEmpty(ip) && (isJit || isGameAsm || string.IsNullOrEmpty(mod)))
                        {
                            jitAddrs.Add(ip);
                        }
                    }
                }
            }
        }

        Dictionary<string, string> resolvedMap = null;
        Dictionary<string, string> assemblyMap = null;
        if (jitAddrs.Count > 0)
        {
            try
            {
                var batch = Il2CppSymbolResolver.ResolveBatch(jitAddrs.ToList(), includeSignature: false);
                resolvedMap = batch?.Resolved;
                assemblyMap = batch?.Assemblies;
            }
            catch { }
        }

        bool autoSaveDumps = TelemetryConfig.AutoSaveFreezeDumps?.Value ?? false;
        string nowUtc = DateTime.UtcNow.ToString("O");
        foreach (var tok in events)
        {
            if (tok is not JsonObject ev) continue;
            ev["captured_at_utc"] = nowUtc;
            AttachResolvedSymbols(ev, resolvedMap, assemblyMap);
            ev["mod_cpu_attribution"] = TelemetryJson.FromObject(BuildCpuAttribution(new[] { ev }));

            string kind = ev.GetString("kind") ?? "hitch";
            double durationMs = ev.GetDouble("duration_ms") ?? 0.0;
            int frame = ev.GetInt("frame") ?? Time.frameCount;
            string topSym = ExtractTopSymbol(ev);
            bool isFreeze = string.Equals(kind, "freeze", StringComparison.OrdinalIgnoreCase);
            bool isBurst = string.Equals(kind, "low_fps_burst", StringComparison.OrdinalIgnoreCase);

            lock (_sync)
            {
                if (isFreeze) _totalFreezes++;
                else if (isBurst) _totalBursts++;
                else _totalHitches++;

                if (_recentEvents.Count >= MaxStoredEvents)
                {
                    _recentEvents.RemoveAt(0);
                }
                _recentEvents.Add((JsonObject)ev.DeepClone());
            }

            string eventType = isFreeze ? "hang_freeze" : (isBurst ? "hang_low_fps_burst" : "hang_hitch");
            EventBus.Emit(
                eventType,
                "hangwatch",
                new
                {
                    kind,
                    duration_ms = Math.Round(durationMs, 1),
                    frame,
                    sample_count = ev.GetInt("sample_count") ?? 0,
                    top_symbol = topSym
                },
                frame,
                mirrorEtw: true);

            if (isFreeze)
            {
                if (autoSaveDumps)
                {
                    Plugin.Log?.LogWarning(
                        $"[ODT-Telemetry] Main-thread freeze captured ({durationMs:0} ms, top={topSym})");
                    HudBanner.Flash($"Freeze captured ({durationMs / 1000.0:0.0}s) -> {topSym}", 5.0f);
                    WriteFreezeCaptureAsync(ev);
                }
                else
                {
                    Plugin.Log?.LogDebug(
                        $"[ODT-Telemetry] Main-thread freeze buffered in memory for F10 ({durationMs:0} ms, top={topSym})");
                }
            }
        }
    }

    private static void AttachResolvedSymbols(
        JsonObject ev,
        Dictionary<string, string> resolvedMap,
        Dictionary<string, string> assemblyMap)
    {
        var threads = ev.GetArray("threads");
        if (threads == null) return;

        foreach (var tTok in threads)
        {
            var stacks = (tTok as JsonObject).GetArray("unique_stacks");
            if (stacks == null) continue;
            foreach (var sTok in stacks)
            {
                var frames = (sTok as JsonObject).GetArray("frames");
                if (frames == null) continue;
                foreach (var fTok in frames)
                {
                    if (fTok is not JsonObject fObj) continue;
                    string ip = fObj.GetString("ip");
                    string mod = fObj.GetString("module");
                    string rva = fObj.GetString("rva");

                    string asmName = null;
                    if (assemblyMap != null && !string.IsNullOrEmpty(ip) &&
                        assemblyMap.TryGetValue(ip, out string resolvedAsm) &&
                        !string.IsNullOrEmpty(resolvedAsm))
                    {
                        asmName = resolvedAsm;
                    }

                    ModOwnerInfo owner;
                    if (resolvedMap != null && !string.IsNullOrEmpty(ip) &&
                        resolvedMap.TryGetValue(ip, out string sym) &&
                        !string.IsNullOrEmpty(sym) && sym != "?")
                    {
                        fObj["symbol"] = sym;
                        owner = !string.IsNullOrEmpty(asmName)
                            ? ModOwnership.ResolveAssemblyName(asmName)
                            : (!string.IsNullOrEmpty(mod) ? ModOwnership.ResolveNativeModule(mod) : new ModOwnerInfo(null, null, null, "other"));
                    }
                    else if (!string.IsNullOrEmpty(mod))
                    {
                        fObj["symbol"] = !string.IsNullOrEmpty(rva) ? $"{mod}+{rva}" : mod;
                        owner = ModOwnership.ResolveNativeModule(mod);
                    }
                    else
                    {
                        fObj["symbol"] = ip ?? "?";
                        owner = new ModOwnerInfo(null, null, null, "other");
                    }

                    if (!string.IsNullOrEmpty(owner.AssemblyName))
                    {
                        fObj["assembly"] = owner.AssemblyName;
                    }
                    if (owner.IsPlugin)
                    {
                        fObj["mod_guid"] = owner.ModGuid;
                        if (!string.IsNullOrEmpty(owner.ModName))
                        {
                            fObj["mod_name"] = owner.ModName;
                        }
                    }
                    fObj["category"] = owner.Category;
                }
            }
        }
    }

    private sealed class CpuAttribRow
    {
        public string Key;
        public string Guid;
        public string Name;
        public string Assembly;
        public string Category;
        public long MainInclusive;
        public long MainSelf;
        public long WorkerInclusive;
        public long WorkerSelf;
        public readonly Dictionary<string, long> Methods = new(StringComparer.Ordinal);
    }

    private static object BuildCpuAttribution(IEnumerable<JsonObject> events)
    {
        long totalMainSamples = 0;
        long totalWorkerSamples = 0;
        var plugins = new Dictionary<string, CpuAttribRow>(StringComparer.OrdinalIgnoreCase);
        var buckets = new Dictionary<string, CpuAttribRow>(StringComparer.OrdinalIgnoreCase);

        foreach (var ev in events)
        {
            var threads = ev.GetArray("threads");
            if (threads == null) continue;
            foreach (var tTok in threads)
            {
                if (tTok is not JsonObject tObj) continue;
                string role = tObj.GetString("role") ?? "worker";
                bool isMain = string.Equals(role, "main", StringComparison.OrdinalIgnoreCase);
                var stacks = tObj.GetArray("unique_stacks");
                if (stacks == null) continue;

                foreach (var sTok in stacks)
                {
                    if (sTok is not JsonObject sObj) continue;
                    long cnt = sObj.GetLong("count") ?? 0;
                    if (cnt <= 0) continue;

                    if (isMain) totalMainSamples += cnt;
                    else totalWorkerSamples += cnt;

                    var frames = sObj.GetArray("frames");
                    if (frames == null || frames.Count == 0) continue;

                    var seenPlugins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var seenBuckets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    bool sawNonNoiseFrame = false;
                    string selfPluginGuid = null;
                    string selfBucketKey = null;

                    for (int i = 0; i < frames.Count; i++)
                    {
                        if (frames[i] is not JsonObject f) continue;
                        string sym = f.GetString("symbol") ?? "?";
                        string mod = f.GetString("module");
                        if (string.IsNullOrWhiteSpace(mod)) mod = null;
                        string asm = f.GetString("assembly");
                        if (string.IsNullOrWhiteSpace(asm)) asm = null;
                        string guid = f.GetString("mod_guid");
                        string modName = f.GetString("mod_name");
                        string cat = f.GetString("category") ?? "other";

                        bool isNoise = cat == "os" || cat == "runtime" ||
                            sym.StartsWith("(wrapper ", StringComparison.Ordinal) ||
                            (mod != null && (
                                mod.Equals("mono-2.0-bdwgc.dll", StringComparison.OrdinalIgnoreCase) ||
                                mod.Equals("coreclr.dll", StringComparison.OrdinalIgnoreCase) ||
                                mod.Equals("clrjit.dll", StringComparison.OrdinalIgnoreCase)));

                        if (!string.IsNullOrEmpty(guid) && !isNoise)
                        {
                            if (seenPlugins.Add(guid))
                            {
                                if (!plugins.TryGetValue(guid, out var pr))
                                {
                                    pr = new CpuAttribRow
                                    {
                                        Key = guid,
                                        Guid = guid,
                                        Name = modName ?? guid,
                                        Assembly = asm ?? mod,
                                        Category = "plugin"
                                    };
                                    plugins[guid] = pr;
                                }
                                if (isMain) pr.MainInclusive += cnt;
                                else pr.WorkerInclusive += cnt;
                                pr.Methods.TryGetValue(sym, out long prevM);
                                pr.Methods[sym] = prevM + cnt;
                            }
                            if (!sawNonNoiseFrame)
                            {
                                selfPluginGuid = guid;
                            }
                        }

                        string bucketKey;
                        string bucketName;
                        if (!string.IsNullOrEmpty(guid))
                        {
                            bucketKey = "plugin:" + guid;
                            bucketName = modName ?? guid;
                        }
                        else if (cat == "game")
                        {
                            bucketKey = "game:" + (asm ?? "Assembly-CSharp");
                            bucketName = asm ?? "Assembly-CSharp";
                        }
                        else if (cat == "gpu_driver")
                        {
                            bucketKey = "gpu_driver:" + (mod ?? "d3d11");
                            bucketName = mod ?? "gpu_driver";
                        }
                        else if (cat == "engine")
                        {
                            bucketKey = "engine:" + (mod ?? "UnityPlayer.dll");
                            bucketName = mod ?? "UnityPlayer.dll";
                        }
                        else if (cat == "unity")
                        {
                            bucketKey = "unity:" + (asm ?? "UnityEngine");
                            bucketName = asm ?? "UnityEngine";
                        }
                        else
                        {
                            bucketKey = cat + ":" + (asm ?? mod ?? "unknown");
                            bucketName = asm ?? mod ?? "unknown";
                        }

                        if (!isNoise && seenBuckets.Add(bucketKey))
                        {
                            if (!buckets.TryGetValue(bucketKey, out var br))
                            {
                                br = new CpuAttribRow
                                {
                                    Key = bucketKey,
                                    Guid = guid,
                                    Name = bucketName,
                                    Assembly = asm ?? mod,
                                    Category = cat
                                };
                                buckets[bucketKey] = br;
                            }
                            if (isMain) br.MainInclusive += cnt;
                            else br.WorkerInclusive += cnt;
                            br.Methods.TryGetValue(sym, out long prevBm);
                            br.Methods[sym] = prevBm + cnt;
                        }

                        if (!sawNonNoiseFrame && !isNoise)
                        {
                            selfBucketKey = bucketKey;
                            sawNonNoiseFrame = true;
                        }
                    }

                    if (selfPluginGuid != null && plugins.TryGetValue(selfPluginGuid, out var sp))
                    {
                        if (isMain) sp.MainSelf += cnt;
                        else sp.WorkerSelf += cnt;
                    }
                    if (selfBucketKey != null && buckets.TryGetValue(selfBucketKey, out var sb))
                    {
                        if (isMain) sb.MainSelf += cnt;
                        else sb.WorkerSelf += cnt;
                    }
                }
            }
        }

        double mainDenom = totalMainSamples > 0 ? (double)totalMainSamples : 1.0;
        double workerDenom = totalWorkerSamples > 0 ? (double)totalWorkerSamples : 1.0;

        var byPlugin = plugins.Values
            .OrderByDescending(r => r.MainInclusive + r.WorkerInclusive)
            .ThenByDescending(r => r.MainSelf + r.WorkerSelf)
            .Take(20)
            .Select(r => new
            {
                guid = r.Guid,
                name = r.Name,
                assembly = r.Assembly,
                main_inclusive_samples = r.MainInclusive,
                main_inclusive_pct = totalMainSamples > 0 ? Math.Round(100.0 * r.MainInclusive / mainDenom, 1) : 0.0,
                main_self_pct = totalMainSamples > 0 ? Math.Round(100.0 * r.MainSelf / mainDenom, 1) : 0.0,
                worker_inclusive_samples = r.WorkerInclusive,
                worker_inclusive_pct = totalWorkerSamples > 0 ? Math.Round(100.0 * r.WorkerInclusive / workerDenom, 1) : 0.0,
                top_methods = r.Methods.OrderByDescending(kv => kv.Value).Take(5)
                    .Select(kv => new { method = kv.Key, samples = kv.Value }).ToArray()
            })
            .ToArray();

        var byBucket = buckets.Values
            .OrderByDescending(r => r.MainInclusive + r.WorkerInclusive)
            .ThenByDescending(r => r.MainSelf + r.WorkerSelf)
            .Take(16)
            .Select(r => new
            {
                bucket = r.Key,
                category = r.Category,
                name = r.Name,
                main_inclusive_pct = totalMainSamples > 0 ? Math.Round(100.0 * r.MainInclusive / mainDenom, 1) : 0.0,
                main_self_pct = totalMainSamples > 0 ? Math.Round(100.0 * r.MainSelf / mainDenom, 1) : 0.0,
                worker_inclusive_pct = totalWorkerSamples > 0 ? Math.Round(100.0 * r.WorkerInclusive / workerDenom, 1) : 0.0,
                top_methods = r.Methods.OrderByDescending(kv => kv.Value).Take(3)
                    .Select(kv => new { method = kv.Key, samples = kv.Value }).ToArray()
            })
            .ToArray();

        return new
        {
            total_main_samples = totalMainSamples,
            total_worker_samples = totalWorkerSamples,
            by_plugin = byPlugin,
            by_bucket = byBucket
        };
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

    private static string ExtractTopSymbol(JsonObject ev)
    {
        var threads = ev.GetArray("threads");
        if (threads == null || threads.Count == 0) return "(no-stack)";
        var firstStacks = (threads[0] as JsonObject).GetArray("unique_stacks");
        if (firstStacks == null || firstStacks.Count == 0) return "(no-stack)";
        var frames = (firstStacks[0] as JsonObject).GetArray("frames");
        if (frames == null || frames.Count == 0) return "(no-stack)";

        // Tiered preference:
        // 1. First real managed/game caller (skip OS waits, mono-2.0-bdwgc, UnityPlayer, Mono wrappers, Thread.Sleep/Monitor waits)
        // 2. First non-OS, non-Mono-runtime, non-wrapper frame (e.g., UnityPlayer.dll native hang or Thread.Sleep if top)
        // 3. First non-OS frame (e.g., mono-2.0-bdwgc.dll GC pause with no managed frames)
        // 4. Leaf frame 0
        string fallback = (frames[0] as JsonObject).GetString("symbol") ?? "(no-stack)";
        string bestNonRuntime = null;
        string bestNonOs = null;

        for (int i = 0; i < frames.Count; i++)
        {
            if (frames[i] is not JsonObject f) continue;
            string mod = f.GetString("module") ?? string.Empty;
            string sym = f.GetString("symbol");
            if (string.IsNullOrEmpty(sym)) continue;
            if (IsOsWaitModule(mod)) continue;

            if (bestNonOs == null) bestNonOs = sym;

            bool isRuntimeDll = mod.Equals("mono-2.0-bdwgc.dll", StringComparison.OrdinalIgnoreCase)
                || mod.Equals("coreclr.dll", StringComparison.OrdinalIgnoreCase)
                || mod.Equals("clrjit.dll", StringComparison.OrdinalIgnoreCase);
            bool isWrapper = sym.StartsWith("(wrapper ", StringComparison.Ordinal);
            if (isRuntimeDll || isWrapper) continue;

            if (bestNonRuntime == null) bestNonRuntime = sym;

            bool isUnityPlayer = mod.Equals("UnityPlayer.dll", StringComparison.OrdinalIgnoreCase);
            if (!isUnityPlayer && !IsGenericManagedWaitHelper(sym))
            {
                return sym;
            }
        }

        return bestNonRuntime ?? bestNonOs ?? fallback;
    }

    private void WriteFreezeCaptureAsync(JsonObject ev)
    {
        if (string.IsNullOrEmpty(_capturesDir) || _recorder == null) return;
        // Skip spawning standalone *_hang folders during initial game bootstrap while plugins/scenes initialize
        // (the freeze is still recorded inside hangs.json and EventBus).
        if (Time.frameCount < 30) return;
        long nowQpc = QpcClock.Now();
        if (_lastFreezeDumpQpc > 0 && (nowQpc - _lastFreezeDumpQpc) < QpcClock.Frequency * 5L) return;
        _lastFreezeDumpQpc = nowQpc;

        try
        {
            var handle = _recorder.FlushReplaySnapshot(_capturesDir, 15f, "hang", out var frames, flashHud: false);
            var evClone = (JsonObject)ev.DeepClone();
            lock (_sync) { _freezeDumpsWritten++; }

            var task = Task.Run(() =>
            {
                try
                {
                    RingRecorder.WriteFramesCsv(handle.FramesCsvPath, frames);
                    string hangJsonPath = Path.Combine(handle.Directory, "hang.json");
                    string tmpPath = hangJsonPath + ".tmp";
                    File.WriteAllText(tmpPath, evClone.ToJsonString(TelemetryJson.IndentedOptions), Utf8NoBom);
                    RingRecorder.ReplaceFileAtomic(tmpPath, hangJsonPath);
                }
                catch (Exception ex)
                {
                    Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed writing hang capture ({handle.Directory}): {ex.Message}");
                }
            });
            lock (_sync)
            {
                _pendingFreezeWrites.RemoveAll(t => t.IsCompleted);
                _pendingFreezeWrites.Add(task);
            }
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
