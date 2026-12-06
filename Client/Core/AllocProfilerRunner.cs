using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Comfort.Common;
using EFT;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Scripting;

namespace OdtTelemetry.Core;

// Time-boxed native Mono BDWGC allocation profiler backed by OdtAllocProf.dll.
// Hooks `mono_profiler_set_gc_allocation_callback` strictly for the profiling window
// and detaches (`NULL`) immediately on finish or shutdown so idle overhead is 0.00%.
internal sealed class AllocProfilerRunner
{
    private const string NativeDllName = "OdtAllocProf.dll";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string lpLibFileName);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentThreadId();

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtAlloc_Init();

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtAlloc_Start(
        uint mainTid,
        uint durationMs,
        uint sampleStrideBytes,
        uint largeAllocBytes,
        int captureStacks);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtAlloc_Stop();

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtAlloc_IsActive();

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtAlloc_BuildReportJson(uint topTypes, uint topStacks, out IntPtr outJson);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void OdtAlloc_FreeString(IntPtr ptr);

    private bool _nativeLoaded;
    private string _nativeLoadError;
    private bool _running;
    private float _startAt;
    private float _endAt;
    private int _startFrame;
    private int _startGc0;
    private double _startMonoUsedMb;
    private double _startGcTotalMb;
    private string _startGcMode;
    private uint _topTypes = 40;
    private uint _topStacks = 50;
    private bool _gcAfter;
    private string _saveDir;
    private JObject _lastResult;

    internal bool IsRunning => _running;

    private void EnsureNativeLoaded()
    {
        if (_nativeLoaded) return;
        if (!string.IsNullOrEmpty(_nativeLoadError))
            throw new InvalidOperationException(_nativeLoadError);

        string dllPath = Path.Combine(Plugin.PluginDir ?? string.Empty, NativeDllName);
        if (!File.Exists(dllPath))
        {
            _nativeLoadError = $"Native allocation profiler DLL not found at '{dllPath}'.";
            throw new InvalidOperationException(_nativeLoadError);
        }

        IntPtr h = LoadLibraryW(dllPath);
        if (h == IntPtr.Zero)
        {
            int err = Marshal.GetLastWin32Error();
            _nativeLoadError = $"LoadLibraryW('{dllPath}') failed with Win32 error {err}.";
            throw new InvalidOperationException(_nativeLoadError);
        }

        int rc = OdtAlloc_Init();
        if (rc != 0)
        {
            _nativeLoadError = $"OdtAlloc_Init() failed with rc={rc} (mono-2.0-bdwgc.dll exports missing?).";
            throw new InvalidOperationException(_nativeLoadError);
        }

        _nativeLoaded = true;
    }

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

        EnsureNativeLoaded();

        float safeDuration = (float.IsNaN(durationSec) || float.IsInfinity(durationSec))
            ? 5.0f
            : Math.Clamp(durationSec, 0.25f, 60.0f);
        uint safeStride = Math.Min(sampleStrideBytes, 1024u * 1024u);
        uint safeLarge = Math.Clamp(largeAllocBytes, 64u, 1024u * 1024u);
        uint safeTopTypes = Math.Clamp(topTypes == 0 ? 40u : topTypes, 5u, 200u);
        uint safeTopStacks = Math.Clamp(topStacks == 0 ? 50u : topStacks, 5u, 200u);

        uint mainTid = GetCurrentThreadId();
        uint durationMs = (uint)Math.Max(250, (int)Math.Round(safeDuration * 1000.0));

        _topTypes = safeTopTypes;
        _topStacks = safeTopStacks;
        _gcAfter = gcAfter;
        _saveDir = saveDir;
        _startFrame = Time.frameCount;
        _startGc0 = GC.CollectionCount(0);
        _startMonoUsedMb = Profiler.GetMonoUsedSizeLong() / (1024.0 * 1024.0);
        _startGcTotalMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
        _startGcMode = GarbageCollector.GCMode.ToString();

        int rc = OdtAlloc_Start(mainTid, durationMs, safeStride, safeLarge, captureStacks ? 1 : 0);
        if (rc != 0)
            throw new InvalidOperationException($"OdtAlloc_Start failed with rc={rc}.");

        _startAt = Time.realtimeSinceStartup;
        _endAt = _startAt + safeDuration;
        _running = true;

        HudBanner.Flash($"Alloc profiler ({safeDuration:0.0}s)...", 2.0f);
        Plugin.Log?.LogInfo(
            $"[ODT-Telemetry] Allocation profiler started ({safeDuration:0.0}s, stride={safeStride}B, large={safeLarge}B, stacks={captureStacks}, mainTid={mainTid})");

        return new
        {
            started = true,
            duration_sec = Math.Round(safeDuration, 2),
            sample_stride_bytes = safeStride,
            large_alloc_bytes = safeLarge,
            capture_stacks = captureStacks,
            main_tid = mainTid,
            gc_after = gcAfter
        };
    }

    internal void Tick()
    {
        if (!_running) return;
        if (Time.realtimeSinceStartup >= _endAt || OdtAlloc_IsActive() == 0)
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
            remaining_sec = Math.Round(remaining, 2),
            native_loaded = _nativeLoaded,
            last_result = _running ? null : _lastResult
        };
    }

    internal void Shutdown()
    {
        if (!_nativeLoaded) return;
        try
        {
            OdtAlloc_Stop();
        }
        catch { }
        _running = false;
    }

    private void Finish()
    {
        _running = false;
        int stopRc = -1;
        try
        {
            stopRc = OdtAlloc_Stop();
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogError($"[ODT-Telemetry] OdtAlloc_Stop error: {ex}");
        }

        int frames = Math.Max(0, Time.frameCount - _startFrame);
        int endGc0 = GC.CollectionCount(0);
        double endMonoUsedMb = Profiler.GetMonoUsedSizeLong() / (1024.0 * 1024.0);
        double endGcTotalMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
        string endGcMode = GarbageCollector.GCMode.ToString();

        JObject report = null;
        if (stopRc != 0)
        {
            Plugin.Log?.LogError($"[ODT-Telemetry] OdtAlloc_Stop did not drain cleanly (stop_rc={stopRc}); skipping OdtAlloc_BuildReportJson.");
            report = new JObject
            {
                ["error"] = $"OdtAlloc_Stop failed to drain in-flight callbacks (stop_rc={stopRc}); report skipped."
            };
        }
        else
        {
            IntPtr jsonPtr = IntPtr.Zero;
            try
            {
                int brc = OdtAlloc_BuildReportJson(_topTypes, _topStacks, out jsonPtr);
                if (brc == 0 && jsonPtr != IntPtr.Zero)
                {
                    string raw = ReadUtf8Z(jsonPtr);
                    report = JObject.Parse(raw);
                }
                else
                {
                    report = new JObject { ["error"] = $"OdtAlloc_BuildReportJson failed (rc={brc}, stop_rc={stopRc})" };
                }
            }
            catch (Exception ex)
            {
                report = new JObject { ["error"] = $"Failed to build allocation report: {ex.Message}" };
            }
            finally
            {
                if (jsonPtr != IntPtr.Zero)
                {
                    try { OdtAlloc_FreeString(jsonPtr); } catch { }
                }
            }
        }

        double? postGcMonoUsedMb = null;
        double? postGcTotalMb = null;
        if (_gcAfter && stopRc == 0)
        {
            var prevMode = GarbageCollector.GCMode;
            try
            {
                if (prevMode != GarbageCollector.Mode.Enabled)
                    GarbageCollector.GCMode = GarbageCollector.Mode.Enabled;
                postGcTotalMb = GC.GetTotalMemory(true) / (1024.0 * 1024.0);
                postGcMonoUsedMb = Profiler.GetMonoUsedSizeLong() / (1024.0 * 1024.0);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[ODT-Telemetry] gc_after collection failed: {ex.Message}");
            }
            finally
            {
                try { GarbageCollector.GCMode = prevMode; } catch { }
            }
        }

        double elapsed = report.Value<double?>("elapsed_sec") ?? Math.Max(0.001, Time.realtimeSinceStartup - _startAt);
        double safeElapsed = Math.Max(0.001, elapsed);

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

        report["stop_rc"] = stopRc;
        report["frames"] = frames;
        report["fps"] = Math.Round(frames / safeElapsed, 1);
        report["map"] = mapId;
        report["bots_alive"] = botsAlive;
        report["gc_gen0_delta"] = Math.Max(0, endGc0 - _startGc0);
        report["gc_mode_start"] = _startGcMode;
        report["gc_mode_end"] = endGcMode;
        report["mono_used_start_mb"] = Math.Round(_startMonoUsedMb, 2);
        report["mono_used_end_mb"] = Math.Round(endMonoUsedMb, 2);
        report["mono_used_delta_mb"] = Math.Round(endMonoUsedMb - _startMonoUsedMb, 2);
        report["mono_used_delta_mb_per_s"] = Math.Round((endMonoUsedMb - _startMonoUsedMb) / safeElapsed, 3);
        report["gc_total_start_mb"] = Math.Round(_startGcTotalMb, 2);
        report["gc_total_end_mb"] = Math.Round(endGcTotalMb, 2);
        report["gc_total_delta_mb"] = Math.Round(endGcTotalMb - _startGcTotalMb, 2);

        if (postGcMonoUsedMb.HasValue && postGcTotalMb.HasValue)
        {
            report["post_gc_mono_used_mb"] = Math.Round(postGcMonoUsedMb.Value, 2);
            report["post_gc_total_mb"] = Math.Round(postGcTotalMb.Value, 2);
            report["retained_mono_delta_mb"] = Math.Round(postGcMonoUsedMb.Value - _startMonoUsedMb, 2);
            report["retained_gc_delta_mb"] = Math.Round(postGcTotalMb.Value - _startGcTotalMb, 2);
        }

        _lastResult = report;

        if (!string.IsNullOrEmpty(_saveDir))
        {
            try
            {
                Directory.CreateDirectory(_saveDir);
                File.WriteAllText(
                    Path.Combine(_saveDir, "alloc_profile.json"),
                    report.ToString(Formatting.Indented),
                    new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed to write alloc_profile.json: {ex.Message}");
            }
        }

        double rate = report.Value<double?>("mb_per_s") ?? 0.0;
        Plugin.Log?.LogInfo(
            $"[ODT-Telemetry] Allocation profiler finished: {rate:0.00} MB/s ({report.Value<double?>("total_mb") ?? 0:0.00} MB in {elapsed:0.00}s, heap Δ={endMonoUsedMb - _startMonoUsedMb:+0.00;-0.00} MB)");
        HudBanner.Flash($"Alloc done: {rate:0.00} MB/s", 2.5f);
    }

    private static string ReadUtf8Z(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return string.Empty;
        int len = 0;
        while (Marshal.ReadByte(ptr, len) != 0) len++;
        if (len == 0) return string.Empty;
        byte[] buf = new byte[len];
        Marshal.Copy(ptr, buf, 0, len);
        return Encoding.UTF8.GetString(buf);
    }
}
