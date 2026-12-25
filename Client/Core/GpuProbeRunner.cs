using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using HarmonyLib;
using Il2CppInterop.Common.Attributes;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using OdtTelemetry.Shared.Contracts;
using OdtTelemetry.Shared.Serialization;
using SPTushonka.Reflection.Patching;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace OdtTelemetry.Core;

/// <summary>
/// Strictly time-boxed per-stage CPU + Render-Thread + GPU hardware timestamp &amp; ComputeBuffer profiler
/// designed for shader and compute optimization (XeGTAO, NRD, volumetric/post-process CommandBuffers).
/// Zero overhead when idle: attaches CommandBuffer brackets, native D3D11 queries/vtable hooks,
/// and ComputeBuffer Harmony timers ONLY for the requested duration (default 3 s) and cleanly
/// restores all original CommandBuffers and hooks on stop, abort, scene unload, or shutdown.
/// </summary>
internal sealed class GpuProbeRunner
{
    private const string NativeDllName = "OdtHangWatch.dll";
    private const string GpuProbeHarmonyId = "com.odt.telemetry.gpuprobe";
    internal const int MaxPasses = 160;

    private const int GpuEvtFrameBegin = 0x00010000;
    private const int GpuEvtFrameEnd   = 0x00020000;
    private const int GpuEvtPassBegin  = 0x00030000;
    private const int GpuEvtPassEnd    = 0x00040000;
    private const int GpuEvtGenShift   = 24;

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtGpu_InitFromTexture(IntPtr nativeTexturePtr);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern IntPtr OdtGpu_GetRenderEventCallback();

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtGpu_StartProbe(int passCount, int hookD3dContext);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtGpu_StopProbe();

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtGpu_PollResultsJson(out IntPtr outJson);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern uint OdtGpu_GetDeviceRemovedReason();

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void OdtHang_FreeString(IntPtr ptr);

    private static readonly CameraEvent[] AllCameraEvents =
        (CameraEvent[])Enum.GetValues(typeof(CameraEvent));

    private sealed class PassMeta
    {
        public int Index;
        public string CameraName;
        public string StageName;
        public string PassName;
    }

    private sealed class ModifiedCamEvent
    {
        public Camera Camera;
        public CameraEvent Evt;
        public List<CommandBuffer> Injected = new();
    }

    private sealed class ManagedBufferBucket
    {
        public string OwnerAssembly;
        public string Caller;
        public string Op;
        public bool IsSyncReadback;
        public long Calls;
        public long CpuQpcTicks;
        public long TotalBytes;
        public long MaxBufferBytes;
    }

    private static volatile GpuProbeRunner _activeInstance;
    private static readonly ConcurrentDictionary<string, ManagedBufferBucket> BufferBuckets = new(StringComparer.Ordinal);
    private static readonly object BufferPatchSync = new();
    private static readonly HashSet<MethodBase> PatchedBufferMethods = new();

    private Texture2D _initTex;
    private bool _nativeGpuReady;
    private bool _running;
    private float _startedAt;
    private float _endsAt;
    private float _nextClockSampleAt;
    private int _startFrame;
    private int _passesClipped;
    private bool _sceneHooked;
    private readonly List<ModulePatch> _activeBufferPatches = new();

    private readonly List<PassMeta> _passes = new();
    private readonly List<ModifiedCamEvent> _modifiedEvents = new();
    private readonly List<double> _clockSamplesMhz = new();
    private volatile GpuProbeResultDto _lastResult;
    private volatile string _lastError;

    internal bool IsRunning => _running;

    internal static uint QueryDeviceRemovedReasonSafe()
    {
        if (!HangWatchdog.IsNativeLoaded) return 0u;
        try { return OdtGpu_GetDeviceRemovedReason(); }
        catch { return 0u; }
    }

    internal object Start(
        float durationSec = 3.0f,
        bool trackComputeBuffers = true,
        bool hookD3dContext = true,
        string cameraFilter = null)
    {
        if (_running) throw new InvalidOperationException("A GPU probe is already running.");
        if (Il2CppSymbolResolver.IsHeadlessRuntime())
            throw new InvalidOperationException("GPU probe is unavailable in headless/batchmode runtime (even if SystemInfo.graphicsDeviceType is spoofed as Direct3D11 by Fika.Headless).");
        if (!HangWatchdog.EnsureNativeLoaded())
            throw new InvalidOperationException("OdtHangWatch.dll is not loaded; native D3D11 timestamps unavailable.");
        if (SystemInfo.graphicsDeviceType != GraphicsDeviceType.Direct3D11)
            throw new InvalidOperationException($"GPU probe requires Direct3D11 (active: {SystemInfo.graphicsDeviceType}).");

        durationSec = Math.Clamp(durationSec, 0.5f, 15.0f);
        EnsureNativeGpuInitialized();

        IntPtr cbPtr = OdtGpu_GetRenderEventCallback();
        if (cbPtr == IntPtr.Zero)
            throw new InvalidOperationException("OdtGpu_GetRenderEventCallback returned null.");

        _passes.Clear();
        _modifiedEvents.Clear();
        _clockSamplesMhz.Clear();
        BufferBuckets.Clear();
        _passesClipped = 0;
        _lastError = null;

        try
        {
            var cams = Camera.allCameras;
            var targetCams = new List<Camera>();
            var activeCams = new List<Camera>();
            if (cams != null)
            {
                for (int i = 0; i < cams.Length; i++)
                {
                    var c = cams[i];
                    if (c == null || !c.enabled || !c.gameObject.activeInHierarchy) continue;
                    activeCams.Add(c);
                }
            }
            activeCams.Sort((a, b) => a.depth.CompareTo(b.depth));

            foreach (var c in activeCams)
            {
                if (!string.IsNullOrWhiteSpace(cameraFilter))
                {
                    if (c.name.IndexOf(cameraFilter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                }
                else
                {
                    // Default: focus on primary gameplay cameras (FPS Camera, BaseOpticCamera, or any camera with CommandBuffers)
                    if (c.commandBufferCount == 0 &&
                        !string.Equals(c.name, "FPS Camera", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(c.name, "BaseOpticCamera", StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                targetCams.Add(c);
            }

            // Fallback in Menu/Hideout when no gameplay camera has CommandBuffers attached yet
            if (targetCams.Count == 0 && string.IsNullOrWhiteSpace(cameraFilter) && activeCams.Count > 0)
            {
                Camera mainCam = Camera.main;
                targetCams.Add(mainCam != null && mainCam.enabled && mainCam.gameObject.activeInHierarchy ? mainCam : activeCams[0]);
            }

            if (targetCams.Count == 0)
                throw new InvalidOperationException("No active matching cameras found for GPU probe.");

            // Discover all existing CommandBuffers first so we know exact pass count before starting native probe.
            var planned = new List<(Camera Cam, CameraEvent Evt, Il2CppReferenceArray<CommandBuffer> Orig)>();
            int totalPasses = 0;
            int totalDiscoveredPasses = 0;
            for (int ci = 0; ci < targetCams.Count; ci++)
            {
                Camera cam = targetCams[ci];
                for (int ei = 0; ei < AllCameraEvents.Length; ei++)
                {
                    CameraEvent evt = AllCameraEvents[ei];
                    var orig = cam.GetCommandBuffers(evt);
                    if (orig == null || orig.Length == 0) continue;
                    int nonNull = 0;
                    for (int j = 0; j < orig.Length; j++)
                    {
                        if (orig[j] != null) nonNull++;
                    }
                    if (nonNull == 0) continue;
                    totalDiscoveredPasses += nonNull;
                    if (totalPasses < MaxPasses)
                    {
                        planned.Add((cam, evt, orig));
                        totalPasses = Math.Min(MaxPasses, totalPasses + nonNull);
                    }
                }
            }
            _passesClipped = Math.Max(0, totalDiscoveredPasses - totalPasses);

            // Start native probe first to obtain a fresh 4-bit probe generation (1..15) so stale
            // queued IssuePluginEvent calls from any prior probe are ignored by the RenderThread.
            int gen = OdtGpu_StartProbe(totalPasses, hookD3dContext ? 1 : 0);
            if (gen <= 0)
                throw new InvalidOperationException($"OdtGpu_StartProbe failed (rc={gen}).");
            int genBits = (gen & 0x0F) << GpuEvtGenShift;

            // Bracket every existing CommandBuffer in exact execution order on each target camera.
            for (int pi = 0; pi < planned.Count && _passes.Count < MaxPasses; pi++)
            {
                var (cam, evt, orig) = planned[pi];
                var mod = new ModifiedCamEvent
                {
                    Camera = cam,
                    Evt = evt
                };

                cam.RemoveCommandBuffers(evt);
                for (int j = 0; j < orig.Length; j++)
                {
                    var cb = orig[j];
                    if (cb == null) continue;
                    if (_passes.Count < MaxPasses)
                    {
                        int passIdx = _passes.Count;
                        _passes.Add(new PassMeta
                        {
                            Index = passIdx,
                            CameraName = cam.name,
                            StageName = evt.ToString(),
                            PassName = string.IsNullOrEmpty(cb.name) ? $"(unnamed #{j})" : cb.name
                        });

                        var beginCb = new CommandBuffer { name = $"ODT_GpuBegin_{passIdx}" };
                        beginCb.IssuePluginEvent(cbPtr, genBits | GpuEvtPassBegin | passIdx);
                        cam.AddCommandBuffer(evt, beginCb);
                        mod.Injected.Add(beginCb);

                        cam.AddCommandBuffer(evt, cb);

                        var endCb = new CommandBuffer { name = $"ODT_GpuEnd_{passIdx}" };
                        endCb.IssuePluginEvent(cbPtr, genBits | GpuEvtPassEnd | passIdx);
                        cam.AddCommandBuffer(evt, endCb);
                        mod.Injected.Add(endCb);
                    }
                    else
                    {
                        cam.AddCommandBuffer(evt, cb);
                    }
                }
                _modifiedEvents.Add(mod);
            }

            // Inject frame-begin at the earliest guaranteed stage of firstCam (DeferredShading
            // skips BeforeDepthTexture unless depthTextureMode is enabled) and frame-end at AfterEverything.
            Camera firstCam = targetCams[0];
            Camera lastCam = targetCams[targetCams.Count - 1];
            CameraEvent frameBeginEvt = firstCam.actualRenderingPath == RenderingPath.DeferredShading
                ? CameraEvent.BeforeGBuffer
                : CameraEvent.BeforeForwardOpaque;
            bool depthStagesActive = firstCam.actualRenderingPath != RenderingPath.DeferredShading ||
                                     firstCam.depthTextureMode != DepthTextureMode.None;
            for (int pi = 0; pi < planned.Count; pi++)
            {
                if (planned[pi].Cam == null || planned[pi].Cam.Pointer != firstCam.Pointer) continue;
                var ev = planned[pi].Evt;
                if (ev < frameBeginEvt && (depthStagesActive || ev >= CameraEvent.BeforeGBuffer))
                    frameBeginEvt = ev;
            }
            PrependFrameMarker(firstCam, frameBeginEvt, cbPtr, genBits | GpuEvtFrameBegin, "ODT_GpuFrameBegin");
            AppendFrameMarker(lastCam, CameraEvent.AfterEverything, cbPtr, genBits | GpuEvtFrameEnd, "ODT_GpuFrameEnd");

            _activeInstance = this;
            if (trackComputeBuffers)
                InstallComputeBufferPatches();

            _startedAt = Time.realtimeSinceStartup;
            _endsAt = _startedAt + durationSec;
            _nextClockSampleAt = _startedAt;
            _startFrame = Time.frameCount;
            _running = true;
            HookSceneUnloaded(true);
            HudBanner.SetPersistent("gpuprobe", $"GPU PROBE ({_passes.Count} passes, {durationSec:0.0}s)");

            return new
            {
                status = "running",
                duration_sec = durationSec,
                pass_count = _passes.Count,
                cameras = targetCams.Select(c => c.name).ToArray(),
                track_compute_buffers = trackComputeBuffers,
                hook_d3d_context = hookD3dContext
            };
        }
        catch
        {
            CleanupInternal();
            throw;
        }
    }

    internal void Tick()
    {
        if (!_running) return;
        try
        {
            float now = Time.realtimeSinceStartup;
            if (now >= _nextClockSampleAt)
            {
                _nextClockSampleAt = now + 0.25f;
                if (HangWatchdog.TryQueryGpuInfo(out var gpu) && gpu.HasGfxClock && gpu.GpuClockMhz > 0)
                    _clockSamplesMhz.Add(gpu.GpuClockMhz);
            }

            if (now >= _endsAt)
                Finish();
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            CleanupInternal();
        }
    }

    internal GpuProbeResultDto StopEarly()
    {
        if (!_running) return _lastResult;
        return Finish();
    }

    internal void Shutdown()
    {
        CleanupInternal();
        if (_initTex != null)
        {
            try { UnityEngine.Object.Destroy(_initTex); } catch { }
            _initTex = null;
        }
    }

    internal object GetStatus()
    {
        return new
        {
            running = _running,
            native_ready = _nativeGpuReady,
            pass_count = _passes.Count,
            remaining_sec = _running ? Math.Round(Math.Max(0f, _endsAt - Time.realtimeSinceStartup), 2) : 0.0,
            last_error = _lastError,
            last_result = _lastResult != null
                ? TelemetryJson.ParseObject(JsonSerializer.Serialize(_lastResult, TelemetryJsonContext.Default.GpuProbeResultDto))
                : null
        };
    }

    private void EnsureNativeGpuInitialized()
    {
        if (_nativeGpuReady) return;
        if (_initTex == null)
        {
            _initTex = new Texture2D(1, 1, TextureFormat.RGBA32, mipChain: false)
            {
                hideFlags = HideFlags.DontSave
            };
            _initTex.Apply(updateMipmaps: false, makeNoLongerReadable: true);
        }
        IntPtr nativePtr = _initTex.GetNativeTexturePtr();
        if (nativePtr == IntPtr.Zero)
            throw new InvalidOperationException("Texture2D.GetNativeTexturePtr returned IntPtr.Zero.");
        int rc = OdtGpu_InitFromTexture(nativePtr);
        if (rc != 0)
            throw new InvalidOperationException($"OdtGpu_InitFromTexture failed (rc={rc}).");
        _nativeGpuReady = true;
    }

    private void PrependFrameMarker(Camera cam, CameraEvent evt, IntPtr cbPtr, int eventId, string name)
    {
        var orig = cam.GetCommandBuffers(evt);
        var marker = new CommandBuffer { name = name };
        marker.IssuePluginEvent(cbPtr, eventId);

        var mod = FindOrAddMod(cam, evt);
        cam.RemoveCommandBuffers(evt);
        cam.AddCommandBuffer(evt, marker);
        if (orig != null)
        {
            for (int i = 0; i < orig.Length; i++)
                if (orig[i] != null) cam.AddCommandBuffer(evt, orig[i]);
        }
        mod.Injected.Add(marker);
    }

    private void AppendFrameMarker(Camera cam, CameraEvent evt, IntPtr cbPtr, int eventId, string name)
    {
        var marker = new CommandBuffer { name = name };
        marker.IssuePluginEvent(cbPtr, eventId);

        var mod = FindOrAddMod(cam, evt);
        cam.AddCommandBuffer(evt, marker);
        mod.Injected.Add(marker);
    }

    private ModifiedCamEvent FindOrAddMod(Camera cam, CameraEvent evt)
    {
        IntPtr camPtr = cam != null ? cam.Pointer : IntPtr.Zero;
        for (int i = 0; i < _modifiedEvents.Count; i++)
        {
            var curCam = _modifiedEvents[i].Camera;
            if (curCam != null && curCam.Pointer == camPtr && _modifiedEvents[i].Evt == evt)
                return _modifiedEvents[i];
        }
        var mod = new ModifiedCamEvent { Camera = cam, Evt = evt };
        _modifiedEvents.Add(mod);
        return mod;
    }

    private GpuProbeResultDto Finish()
    {
        float actualDur = Math.Max(0.01f, Time.realtimeSinceStartup - _startedAt);
        int elapsedFrames = Math.Max(1, Time.frameCount - _startFrame);

        int stopRc = 0;
        try { stopRc = OdtGpu_StopProbe(); } catch (Exception ex) { stopRc = -99; _lastError = ex.Message; }
        if (stopRc != 0)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] OdtGpu_StopProbe returned {stopRc} (RenderThread drain still pending).");
        }
        UninstallComputeBufferPatches();
        RestoreCommandBuffers();
        HookSceneUnloaded(false);
        _running = false;
        _activeInstance = null;
        HudBanner.SetPersistent("gpuprobe", null);

        string rawJson = null;
        IntPtr ptr = IntPtr.Zero;
        try
        {
            int pollRc = OdtGpu_PollResultsJson(out ptr);
            for (int retry = 0; retry < 10 && pollRc == -3; retry++)
            {
                System.Threading.Thread.Sleep(15);
                pollRc = OdtGpu_PollResultsJson(out ptr);
            }
            if (pollRc == 0 && ptr != IntPtr.Zero)
                rawJson = Marshal.PtrToStringUTF8(ptr);
            else if (pollRc != 0)
                _lastError = $"OdtGpu_PollResultsJson returned {pollRc}";
        }
        catch (Exception ex) { _lastError = ex.Message; }
        finally
        {
            if (ptr != IntPtr.Zero)
            {
                try { OdtHang_FreeString(ptr); } catch { }
            }
        }

        var result = new GpuProbeResultDto
        {
            DurationSec = Math.Round(actualDur, 2),
            PassesClipped = _passesClipped
        };

        if (_clockSamplesMhz.Count > 0)
        {
            _clockSamplesMhz.Sort();
            result.GpuClockMedianMhz = Math.Round(_clockSamplesMhz[_clockSamplesMhz.Count / 2], 0);
            double minClk = _clockSamplesMhz[0];
            double maxClk = _clockSamplesMhz[_clockSamplesMhz.Count - 1];
            if (maxClk > 0 && (maxClk - minClk) / maxClk > 0.12)
            {
                result.Findings.Add(new Finding
                {
                    Id = "GPU_CLOCK_DRIFT_DURING_PROBE",
                    Severity = FindingSeverity.Medium,
                    Category = "gpu",
                    Domain = "gpuprobe",
                    Title = $"GPU boost clock shifted {minClk:F0}-{maxClk:F0} MHz during GPU probe",
                    Detail = "Dynamic GPU boost/throttling confounds absolute pass GPU ms comparisons.",
                    Recommendation = "Lock GPU clocks or compare passes under steady load when tuning shaders."
                });
            }
        }

        if (!string.IsNullOrWhiteSpace(rawJson))
        {
            try
            {
                var root = TelemetryJson.ParseObject(rawJson);
                result.FramesSampled = root.GetInt("frames_sampled") ?? 0;
                result.DisjointDrops = root.GetInt("disjoint_drops") ?? 0;
                result.TotalGpuP50Ms = root.GetDouble("total_gpu_p50_ms") ?? 0.0;

                if (root["passes"] is JsonArray passArr)
                {
                    double sumPassGpuP50 = 0.0;
                    foreach (var p in passArr.OfType<JsonObject>())
                    {
                        int idx = p.GetInt("pass_index") ?? -1;
                        if (idx < 0 || idx >= _passes.Count) continue;
                        var meta = _passes[idx];
                        double gpuP50 = p.GetDouble("gpu_p50_ms") ?? 0.0;
                        sumPassGpuP50 += gpuP50;
                        double share = result.TotalGpuP50Ms > 0.01 ? Math.Round(100.0 * gpuP50 / result.TotalGpuP50Ms, 1) : 0.0;
                        var dto = new GpuPassTimingDto
                        {
                            Camera = meta.CameraName,
                            Stage = meta.StageName,
                            PassName = meta.PassName,
                            RtCpuP50Ms = p.GetDouble("rt_cpu_p50_ms") ?? 0.0,
                            GpuP50Ms = gpuP50,
                            GpuP95Ms = p.GetDouble("gpu_p95_ms") ?? 0.0,
                            GpuSharePct = share,
                            Dispatches = p.GetInt("dispatches") ?? 0,
                            Draws = p.GetInt("draws") ?? 0,
                            BufferUploadKb = p.GetDouble("buffer_upload_kb") ?? 0.0,
                            BufferReadbackKb = p.GetDouble("buffer_readback_kb") ?? 0.0,
                            BufferCpuMs = p.GetDouble("buffer_cpu_ms") ?? 0.0,
                            UavHazards = p.GetInt("uav_hazards") ?? 0,
                            DispatchDims = p.GetString("dispatch_dims") ?? string.Empty
                        };
                        result.Passes.Add(dto);

                        if (dto.UavHazards >= 4)
                        {
                            result.Findings.Add(new Finding
                            {
                                Id = $"GPU_UAV_HAZARDS_{idx}",
                                Severity = FindingSeverity.Medium,
                                Category = "gpu",
                                Domain = "gpuprobe",
                                Title = $"UAV-to-SRV/RTV hazards in {dto.PassName} ({dto.UavHazards}/frame)",
                                Detail = $"{dto.Camera}/{dto.Stage} triggered {dto.UavHazards} UAV->SRV transitions per frame.",
                                Recommendation = "Explicitly unbind UAVs or batch compute passes before sampling them as SRVs to avoid D3D11 pipeline flushes."
                            });
                        }
                        if (dto.BufferReadbackKb > 0.5)
                        {
                            result.Findings.Add(new Finding
                            {
                                Id = $"GPU_SYNC_READBACK_{idx}",
                                Severity = FindingSeverity.High,
                                Category = "gpu",
                                Domain = "gpuprobe",
                                Title = $"Synchronous GPU buffer readback in {dto.PassName} ({dto.BufferReadbackKb:F1} KB/f, {dto.BufferCpuMs:F2} ms CPU stall)",
                                Detail = "CPU-blocking Map(READ) stalls the entire D3D11 command queue.",
                                Recommendation = "Replace synchronous readbacks with AsyncGPUReadback or double-buffered staging buffers."
                            });
                        }
                    }
                    result.MeasuredPassesGpuP50Ms = Math.Round(sumPassGpuP50, 3);
                }
                result.Passes.Sort((a, b) => b.GpuP50Ms.CompareTo(a.GpuP50Ms));
            }
            catch (Exception ex) { _lastError = ex.Message; }
        }

        // Aggregate managed ComputeBuffer / GraphicsBuffer / CommandBuffer caller stats
        double qpcToMs = 1000.0 / QpcClock.Frequency;
        foreach (var b in BufferBuckets.Values.OrderByDescending(x => x.CpuQpcTicks).Take(32))
        {
            var dto = new ComputeBufferCallerDto
            {
                OwnerAssembly = b.OwnerAssembly,
                Caller = b.Caller,
                Op = b.Op,
                CallsPerFrame = (int)Math.Round((double)b.Calls / elapsedFrames),
                CpuMsPerFrame = Math.Round((b.CpuQpcTicks * qpcToMs) / elapsedFrames, 3),
                BytesPerFrameKb = Math.Round((b.TotalBytes / (double)elapsedFrames) / 1024.0, 2),
                MaxBufferSizeKb = Math.Round(b.MaxBufferBytes / 1024.0, 2),
                IsSyncReadback = b.IsSyncReadback
            };
            result.ManagedBufferCallers.Add(dto);
            if (dto.IsSyncReadback && b.Calls > 0)
            {
                result.Findings.Add(new Finding
                {
                    Id = $"MANAGED_SYNC_READBACK_{b.Caller}",
                    Severity = FindingSeverity.High,
                    Category = "gpu",
                    Domain = "gpuprobe",
                    Title = $"Managed ComputeBuffer.GetData sync readback by {b.OwnerAssembly} ({b.Caller})",
                    Detail = $"{dto.CallsPerFrame} calls/f, {dto.CpuMsPerFrame:F2} ms/f CPU stall, {dto.BytesPerFrameKb:F1} KB/f.",
                    Recommendation = "Use UnityEngine.Rendering.AsyncGPUReadback instead of ComputeBuffer.GetData."
                });
            }
        }

        _lastResult = result;
        EventBus.Emit("gpuprobe_completed", "gpuprobe", new
        {
            frames_sampled = result.FramesSampled,
            total_gpu_p50_ms = result.TotalGpuP50Ms,
            passes = result.Passes.Count,
            managed_buffer_callers = result.ManagedBufferCallers.Count
        });
        return result;
    }

    private void CleanupInternal()
    {
        try { OdtGpu_StopProbe(); } catch { }
        UninstallComputeBufferPatches();
        RestoreCommandBuffers();
        HookSceneUnloaded(false);
        _running = false;
        _activeInstance = null;
        HudBanner.SetPersistent("gpuprobe", null);
    }

    private void RestoreCommandBuffers()
    {
        // Remove ONLY our injected probe markers so any CommandBuffers added or removed by
        // game/mod code mid-probe remain untouched and disposed buffers are never re-attached.
        for (int i = _modifiedEvents.Count - 1; i >= 0; i--)
        {
            var mod = _modifiedEvents[i];
            for (int j = 0; j < mod.Injected.Count; j++)
            {
                var cb = mod.Injected[j];
                if (cb == null) continue;
                try
                {
                    if (mod.Camera != null)
                        mod.Camera.RemoveCommandBuffer(mod.Evt, cb);
                }
                catch { }
                try { cb.Release(); } catch { }
            }
        }
        _modifiedEvents.Clear();
    }

    private static bool HasOwnHarmonyPatch(MethodBase method)
    {
        if (method == null) return false;
        try
        {
            var info = Harmony.GetPatchInfo(method);
            return info != null && info.Owners != null && info.Owners.Contains(GpuProbeHarmonyId);
        }
        catch { return false; }
    }

    private sealed class InternalSetDataPatch : ModulePatch
    {
        private readonly MethodBase _target;
        public InternalSetDataPatch(MethodBase target) : base(GpuProbeHarmonyId) => _target = target;
        protected override MethodBase GetTargetMethod() => _target;
        [PatchPrefix] private static void Prefix(out long __state) => BufferOpPrefix(out __state);
        [PatchPostfix] private static void Postfix(ComputeBuffer __instance, int count, int elemSize, long __state) => ComputeBufferInternalSetDataPostfix(__instance, count, elemSize, __state);
    }

    private sealed class InternalGetDataPatch : ModulePatch
    {
        private readonly MethodBase _target;
        public InternalGetDataPatch(MethodBase target) : base(GpuProbeHarmonyId) => _target = target;
        protected override MethodBase GetTargetMethod() => _target;
        [PatchPrefix] private static void Prefix(out long __state) => BufferOpPrefix(out __state);
        [PatchPostfix] private static void Postfix(ComputeBuffer __instance, int count, int elemSize, long __state) => ComputeBufferInternalGetDataPostfix(__instance, count, elemSize, __state);
    }

    private sealed class SetDataPatch : ModulePatch
    {
        private readonly MethodBase _target;
        public SetDataPatch(MethodBase target) : base(GpuProbeHarmonyId) => _target = target;
        protected override MethodBase GetTargetMethod() => _target;
        [PatchPrefix] private static void Prefix(out long __state) => BufferOpPrefix(out __state);
        [PatchPostfix] private static void Postfix(ComputeBuffer __instance, object data, long __state) => ComputeBufferSetDataPostfix(__instance, data, __state);
    }

    private sealed class GetDataPatch : ModulePatch
    {
        private readonly MethodBase _target;
        public GetDataPatch(MethodBase target) : base(GpuProbeHarmonyId) => _target = target;
        protected override MethodBase GetTargetMethod() => _target;
        [PatchPrefix] private static void Prefix(out long __state) => BufferOpPrefix(out __state);
        [PatchPostfix] private static void Postfix(ComputeBuffer __instance, object data, long __state) => ComputeBufferGetDataPostfix(__instance, data, __state);
    }

    private sealed class CopyCountPatch : ModulePatch
    {
        private readonly MethodBase _target;
        public CopyCountPatch(MethodBase target) : base(GpuProbeHarmonyId) => _target = target;
        protected override MethodBase GetTargetMethod() => _target;
        [PatchPrefix] private static void Prefix(out long __state) => BufferOpPrefix(out __state);
        [PatchPostfix] private static void Postfix(ComputeBuffer src, long __state) => ComputeBufferCopyCountPostfix(src, __state);
    }

    private sealed class CmdDispatchPatch : ModulePatch
    {
        private readonly MethodBase _target;
        public CmdDispatchPatch(MethodBase target) : base(GpuProbeHarmonyId) => _target = target;
        protected override MethodBase GetTargetMethod() => _target;
        [PatchPrefix] private static void Prefix(out long __state) => BufferOpPrefix(out __state);
        [PatchPostfix] private static void Postfix(ComputeShader computeShader, long __state) => CmdDispatchComputePostfix(computeShader, __state);
    }

    private bool TryPatchBufferMethod(
        MethodBase method,
        Func<MethodBase, ModulePatch> patchFactory,
        bool allowSameTypeSharedAlias = false,
        HashSet<ulong> seenNativeRvas = null)
    {
        if (method == null || patchFactory == null) return false;
        // Never patch cross-type IL2CPP shared-body or zero-direct-call inlined methods
        // (D3D11 vtable hooks still capture all native GPU ops). When allowSameTypeSharedAlias
        // is true (e.g. CommandBuffer.DispatchCompute / Internal_DispatchCompute), permit a
        // shared body whose sharers all belong to the exact same declaring type and deduplicate by RVA.
        try
        {
            var sbAttr = method.GetCustomAttribute<SharedBodyAttribute>();
            if (sbAttr != null && sbAttr.Count > 1)
            {
                bool safeSameType = allowSameTypeSharedAlias
                    && sbAttr.Methods != null
                    && sbAttr.Methods.Length == sbAttr.Count
                    && method.DeclaringType?.FullName is string declFull;
                if (safeSameType)
                {
                    string prefix = method.DeclaringType.FullName + ".";
                    for (int i = 0; i < sbAttr.Methods.Length; i++)
                    {
                        if (string.IsNullOrEmpty(sbAttr.Methods[i]) ||
                            !sbAttr.Methods[i].StartsWith(prefix, StringComparison.Ordinal))
                        {
                            safeSameType = false;
                            break;
                        }
                    }
                }
                if (!safeSameType) return false;
            }
            var inlAttr = method.GetCustomAttribute<InlinedIntoAttribute>();
            if (inlAttr != null && inlAttr.DirectCalls == 0) return false;
        }
        catch { }

        if (seenNativeRvas != null)
        {
            ulong nativeRva = SurgicalProbeRunner.TryReadNativeRva(method);
            if (nativeRva != 0 && !seenNativeRvas.Add(nativeRva))
                return true;
        }

        // Guard against stacking duplicate detours if HarmonyX/MonoMod failed to detach a prior
        // InternalCall NativeDetour on teardown (which would otherwise multiply counts 2x/3x/4x).
        if (PatchedBufferMethods.Contains(method) || HasOwnHarmonyPatch(method))
        {
            PatchedBufferMethods.Add(method);
            return true;
        }
        ModulePatch patch = null;
        try
        {
            patch = patchFactory(method);
            patch.Enable();
            _activeBufferPatches.Add(patch);
            PatchedBufferMethods.Add(method);
            return true;
        }
        catch
        {
            try { patch?.Disable(); } catch { }
            if (patch != null) TelemetryRegistry.PruneEphemeralModulePatchMissing(patch.GetType().Name);
            return false;
        }
    }

    private void InstallComputeBufferPatches()
    {
        lock (BufferPatchSync)
        {
            try
            {
                // Prefer Unity's non-generic internal entrypoints (covers Array, List<T>, NativeArray<T>
                // with exact count * elemSize bytes); fall back to public Array overloads.
                var seenNativeRvas = new HashSet<ulong>();
                bool patchedSet = false;
                bool patchedGet = false;
                const BindingFlags anyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var internalSet = typeof(ComputeBuffer).GetMethod("InternalSetData", anyInstance);
                if (internalSet != null && !internalSet.IsGenericMethod)
                    patchedSet = TryPatchBufferMethod(internalSet, m => new InternalSetDataPatch(m), seenNativeRvas: seenNativeRvas);
                var internalSetNative = typeof(ComputeBuffer).GetMethod("InternalSetNativeData", anyInstance);
                if (internalSetNative != null && !internalSetNative.IsGenericMethod)
                    TryPatchBufferMethod(internalSetNative, m => new InternalSetDataPatch(m), seenNativeRvas: seenNativeRvas);
                var internalGet = typeof(ComputeBuffer).GetMethod("InternalGetData", anyInstance);
                if (internalGet != null && !internalGet.IsGenericMethod)
                    patchedGet = TryPatchBufferMethod(internalGet, m => new InternalGetDataPatch(m), seenNativeRvas: seenNativeRvas);

                if (!patchedSet || !patchedGet)
                {
                    foreach (var m in typeof(ComputeBuffer).GetMethods(BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (m.IsGenericMethod) continue;
                        var ps = m.GetParameters();
                        bool isArrayParam = ps.Length == 1 && (ps[0].ParameterType == typeof(Il2CppSystem.Array) || ps[0].ParameterType == typeof(Array));
                        if (!patchedSet && m.Name == nameof(ComputeBuffer.SetData) && isArrayParam)
                            TryPatchBufferMethod(m, target => new SetDataPatch(target), seenNativeRvas: seenNativeRvas);
                        else if (!patchedGet && m.Name == nameof(ComputeBuffer.GetData) && isArrayParam)
                            TryPatchBufferMethod(m, target => new GetDataPatch(target), seenNativeRvas: seenNativeRvas);
                    }
                }

                var copyCount = typeof(ComputeBuffer).GetMethod(nameof(ComputeBuffer.CopyCount), BindingFlags.Public | BindingFlags.Static);
                if (copyCount != null)
                    TryPatchBufferMethod(copyCount, m => new CopyCountPatch(m), seenNativeRvas: seenNativeRvas);

                bool patchedDirect = false;
                bool patchedIndirect = false;
                foreach (var m in typeof(CommandBuffer).GetMethods(anyInstance))
                {
                    if (m.IsGenericMethod) continue;
                    if (m.Name == "Internal_DispatchCompute")
                    {
                        if (TryPatchBufferMethod(m, target => new CmdDispatchPatch(target), allowSameTypeSharedAlias: true, seenNativeRvas: seenNativeRvas))
                            patchedDirect = true;
                    }
                    else if (m.Name == "Internal_DispatchComputeIndirect")
                    {
                        if (TryPatchBufferMethod(m, target => new CmdDispatchPatch(target), allowSameTypeSharedAlias: true, seenNativeRvas: seenNativeRvas))
                            patchedIndirect = true;
                    }
                }
                if (!patchedDirect || !patchedIndirect)
                {
                    foreach (var m in typeof(CommandBuffer).GetMethods(BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (m.IsGenericMethod) continue;
                        if (m.Name == nameof(CommandBuffer.DispatchCompute))
                        {
                            var ps = m.GetParameters();
                            if (ps.Length >= 3 && ps[0].ParameterType == typeof(ComputeShader))
                            {
                                bool isIndirect = ps[2].ParameterType == typeof(ComputeBuffer)
                                    || ps[2].ParameterType == typeof(GraphicsBuffer);
                                if ((isIndirect && !patchedIndirect) || (!isIndirect && !patchedDirect))
                                    TryPatchBufferMethod(m, target => new CmdDispatchPatch(target), allowSameTypeSharedAlias: true, seenNativeRvas: seenNativeRvas);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogDebug($"[ODT-Telemetry] GpuProbe managed buffer patch note: {ex.Message}");
            }
        }
    }

    private void UninstallComputeBufferPatches()
    {
        lock (BufferPatchSync)
        {
            for (int i = _activeBufferPatches.Count - 1; i >= 0; i--)
            {
                try { _activeBufferPatches[i].Disable(); }
                catch (Exception ex)
                {
                    Plugin.Log?.LogDebug($"[ODT-Telemetry] GpuProbe Disable note: {ex.Message}");
                }
            }
            _activeBufferPatches.Clear();

            var snapshot = PatchedBufferMethods.ToArray();
            Harmony cleaner = null;
            for (int i = 0; i < snapshot.Length; i++)
            {
                var m = snapshot[i];
                if (HasOwnHarmonyPatch(m))
                {
                    try
                    {
                        cleaner ??= new Harmony(GpuProbeHarmonyId);
                        cleaner.Unpatch(m, HarmonyPatchType.All, GpuProbeHarmonyId);
                    }
                    catch (Exception ex)
                    {
                        Plugin.Log?.LogDebug($"[ODT-Telemetry] GpuProbe unpatch note ({m.DeclaringType?.Name}.{m.Name}): {ex.Message}");
                    }
                }
                if (!HasOwnHarmonyPatch(m))
                    PatchedBufferMethods.Remove(m);
            }

            // Re-verify: only keep methods that HarmonyX/MonoMod actually left attached so
            // subsequent probes never stack a duplicate detour.
            foreach (var m in PatchedBufferMethods.ToArray())
            {
                if (!HasOwnHarmonyPatch(m))
                    PatchedBufferMethods.Remove(m);
            }
        }
    }

    private static void BufferOpPrefix(out long __state)
    {
        __state = _activeInstance != null ? QpcClock.Now() : 0L;
    }

    private static void ComputeBufferInternalSetDataPostfix(ComputeBuffer __instance, int count, int elemSize, long __state)
    {
        if (_activeInstance == null || __state <= 0L) return;
        long dt = Math.Max(0L, QpcClock.Now() - __state);
        long bufBytes = __instance != null ? (long)__instance.count * __instance.stride : 0L;
        long xfer = count > 0 && elemSize > 0 ? (long)count * elemSize : bufBytes;
        RecordManagedBufferOp("ComputeBuffer.SetData", dt, xfer, bufBytes, isSyncReadback: false);
    }

    private static void ComputeBufferInternalGetDataPostfix(ComputeBuffer __instance, int count, int elemSize, long __state)
    {
        if (_activeInstance == null || __state <= 0L) return;
        long dt = Math.Max(0L, QpcClock.Now() - __state);
        long bufBytes = __instance != null ? (long)__instance.count * __instance.stride : 0L;
        long xfer = count > 0 && elemSize > 0 ? (long)count * elemSize : bufBytes;
        RecordManagedBufferOp("ComputeBuffer.GetData", dt, xfer, bufBytes, isSyncReadback: true);
    }

    private static int GetAnyArrayLength(object data)
    {
        if (data is Array a) return a.Length;
        if (data is Il2CppSystem.Array ia) return ia.Length;
        return 0;
    }

    private static void ComputeBufferSetDataPostfix(ComputeBuffer __instance, object data, long __state)
    {
        if (_activeInstance == null || __state <= 0L) return;
        long dt = Math.Max(0L, QpcClock.Now() - __state);
        long bufBytes = __instance != null ? (long)__instance.count * __instance.stride : 0L;
        int len = GetAnyArrayLength(data);
        long xfer = len > 0 ? (long)len * (__instance?.stride ?? 4) : bufBytes;
        RecordManagedBufferOp("ComputeBuffer.SetData", dt, xfer, bufBytes, isSyncReadback: false);
    }

    private static void ComputeBufferGetDataPostfix(ComputeBuffer __instance, object data, long __state)
    {
        if (_activeInstance == null || __state <= 0L) return;
        long dt = Math.Max(0L, QpcClock.Now() - __state);
        long bufBytes = __instance != null ? (long)__instance.count * __instance.stride : 0L;
        int len = GetAnyArrayLength(data);
        long xfer = len > 0 ? (long)len * (__instance?.stride ?? 4) : bufBytes;
        RecordManagedBufferOp("ComputeBuffer.GetData", dt, xfer, bufBytes, isSyncReadback: true);
    }

    private static void ComputeBufferCopyCountPostfix(ComputeBuffer src, long __state)
    {
        if (_activeInstance == null || __state <= 0L) return;
        long dt = Math.Max(0L, QpcClock.Now() - __state);
        long bufBytes = src != null ? (long)src.count * src.stride : 0L;
        RecordManagedBufferOp("ComputeBuffer.CopyCount", dt, 4L, bufBytes, isSyncReadback: false);
    }

    private static void CmdDispatchComputePostfix(ComputeShader computeShader, long __state)
    {
        if (_activeInstance == null || __state <= 0L) return;
        long dt = Math.Max(0L, QpcClock.Now() - __state);
        string shaderName = computeShader != null ? computeShader.name : "ComputeShader";
        RecordManagedBufferOp($"CommandBuffer.DispatchCompute({shaderName})", dt, 0L, 0L, isSyncReadback: false);
    }

    internal static bool ShouldSkipManagedCallerFrame(string assemblyName, string typeName, string methodName, bool isDynamicAssembly)
    {
        if (isDynamicAssembly) return true;
        if (string.IsNullOrEmpty(assemblyName)) return true;
        if (assemblyName == "0Harmony" ||
            assemblyName == "HarmonyLib" ||
            assemblyName == "ODT-Telemetry" ||
            assemblyName == "mscorlib" ||
            assemblyName == "System" ||
            assemblyName.StartsWith("System.", StringComparison.Ordinal) ||
            assemblyName.StartsWith("MonoMod", StringComparison.Ordinal) ||
            assemblyName.StartsWith("UnityEngine", StringComparison.Ordinal))
            return true;
        if (!string.IsNullOrEmpty(typeName) && typeName.StartsWith("DynamicMethodDefinition", StringComparison.Ordinal))
            return true;
        if (!string.IsNullOrEmpty(methodName) &&
            (methodName.StartsWith("NativeDetour_Wrapper", StringComparison.Ordinal) ||
             methodName.StartsWith("Trampoline<", StringComparison.Ordinal)))
            return true;
        return false;
    }

    private static void RecordManagedBufferOp(string op, long dtQpc, long bytes, long bufBytes, bool isSyncReadback)
    {
        string ownerAsm = "Unknown";
        string caller = "(unknown)";
        try
        {
            var st = new StackTrace(2, false);
            int n = Math.Min(st.FrameCount, 24);
            for (int i = 0; i < n; i++)
            {
                var m = st.GetFrame(i)?.GetMethod();
                var dt = m?.DeclaringType;
                if (dt == null) continue;
                string asm = dt.Assembly.GetName().Name;
                if (ShouldSkipManagedCallerFrame(asm, dt.Name, m.Name, dt.Assembly.IsDynamic))
                    continue;
                ownerAsm = asm;
                caller = $"{dt.Name}.{m.Name}";
                break;
            }
        }
        catch { }

        if (caller == "(unknown)")
        {
            if (Il2CppSymbolResolver.TryCaptureNativeCaller(out string nativeSym, out string nativeAsm))
            {
                ownerAsm = !string.IsNullOrEmpty(nativeAsm) ? $"IL2CPP:{nativeAsm}" : "GameAssembly.dll";
                caller = nativeSym;
            }
            else
            {
                ownerAsm = "EFT/IL2CPP";
                caller = "(EFT/IL2CPP native)";
            }
        }

        string key = $"{ownerAsm}|{caller}|{op}";
        var bucket = BufferBuckets.GetOrAdd(key, _ => new ManagedBufferBucket
        {
            OwnerAssembly = ownerAsm,
            Caller = caller,
            Op = op,
            IsSyncReadback = isSyncReadback
        });
        lock (bucket)
        {
            bucket.Calls++;
            bucket.CpuQpcTicks += dtQpc;
            bucket.TotalBytes += Math.Max(0L, bytes);
            if (bufBytes > bucket.MaxBufferBytes) bucket.MaxBufferBytes = bufBytes;
        }
    }

    private void HookSceneUnloaded(bool on)
    {
        if (on == _sceneHooked) return;
        if (on) { SceneManager.sceneUnloaded += OnSceneUnloaded; _sceneHooked = true; }
        else { try { SceneManager.sceneUnloaded -= OnSceneUnloaded; } catch { } _sceneHooked = false; }
    }

    private void OnSceneUnloaded(Scene scene)
    {
        if (_running) CleanupInternal();
    }
}
