using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using OdtTelemetry.Shared.Contracts;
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
    private const int MaxPasses = 64;

    private const int GpuEvtFrameBegin = 0x00010000;
    private const int GpuEvtFrameEnd   = 0x00020000;
    private const int GpuEvtPassBegin  = 0x00030000;
    private const int GpuEvtPassEnd    = 0x00040000;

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

    private static readonly JsonSerializerSettings SnakeSettings = new()
    {
        ContractResolver = new DefaultContractResolver { NamingStrategy = new SnakeCaseNamingStrategy() },
        NullValueHandling = NullValueHandling.Ignore
    };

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
        public CommandBuffer[] Originals;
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

    private static GpuProbeRunner _activeInstance;
    private static readonly ConcurrentDictionary<string, ManagedBufferBucket> BufferBuckets = new(StringComparer.Ordinal);
    [ThreadStatic] private static long _tlsStartQpc;

    private Texture2D _initTex;
    private bool _nativeGpuReady;
    private bool _running;
    private float _startedAt;
    private float _endsAt;
    private float _requestedDurationSec;
    private int _startFrame;
    private bool _sceneHooked;
    private Harmony _harmony;

    private readonly List<PassMeta> _passes = new();
    private readonly List<ModifiedCamEvent> _modifiedEvents = new();
    private readonly List<double> _clockSamplesMhz = new();
    private volatile GpuProbeResultDto _lastResult;
    private volatile string _lastError;

    internal bool IsRunning => _running;
    internal GpuProbeResultDto LastResult => _lastResult;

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
        if (!HangWatchdog.IsNativeLoaded)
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
        _lastError = null;

        try
        {
            Camera[] cams = Camera.allCameras;
            var targetCams = new List<Camera>();
            foreach (var c in cams.OrderBy(x => x != null ? x.depth : 999f))
            {
                if (c == null || !c.enabled || !c.gameObject.activeInHierarchy) continue;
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

            if (targetCams.Count == 0)
                throw new InvalidOperationException("No active matching cameras found for GPU probe.");

            // Bracket every existing CommandBuffer in exact execution order on each target camera.
            for (int ci = 0; ci < targetCams.Count && _passes.Count < MaxPasses; ci++)
            {
                Camera cam = targetCams[ci];
                for (int ei = 0; ei < AllCameraEvents.Length && _passes.Count < MaxPasses; ei++)
                {
                    CameraEvent evt = AllCameraEvents[ei];
                    CommandBuffer[] orig = cam.GetCommandBuffers(evt);
                    if (orig == null || orig.Length == 0) continue;

                    var mod = new ModifiedCamEvent
                    {
                        Camera = cam,
                        Evt = evt,
                        Originals = orig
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
                            beginCb.IssuePluginEvent(cbPtr, GpuEvtPassBegin | passIdx);
                            cam.AddCommandBuffer(evt, beginCb);
                            mod.Injected.Add(beginCb);

                            cam.AddCommandBuffer(evt, cb);

                            var endCb = new CommandBuffer { name = $"ODT_GpuEnd_{passIdx}" };
                            endCb.IssuePluginEvent(cbPtr, GpuEvtPassEnd | passIdx);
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
            }

            // Inject frame-begin at the earliest guaranteed stage of firstCam (DeferredShading
            // never executes BeforeDepthTexture; it begins at BeforeGBuffer) and frame-end at AfterEverything.
            Camera firstCam = targetCams[0];
            Camera lastCam = targetCams[targetCams.Count - 1];
            CameraEvent frameBeginEvt = firstCam.actualRenderingPath == RenderingPath.DeferredShading
                ? CameraEvent.BeforeGBuffer
                : CameraEvent.BeforeForwardOpaque;
            PrependFrameMarker(firstCam, frameBeginEvt, cbPtr, GpuEvtFrameBegin, "ODT_GpuFrameBegin");
            AppendFrameMarker(lastCam, CameraEvent.AfterEverything, cbPtr, GpuEvtFrameEnd, "ODT_GpuFrameEnd");

            int rc = OdtGpu_StartProbe(_passes.Count, hookD3dContext ? 1 : 0);
            if (rc != 0)
                throw new InvalidOperationException($"OdtGpu_StartProbe failed (rc={rc}).");

            _activeInstance = this;
            if (trackComputeBuffers)
                InstallComputeBufferPatches();

            _requestedDurationSec = durationSec;
            _startedAt = Time.realtimeSinceStartup;
            _endsAt = _startedAt + durationSec;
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
            if (HangWatchdog.TryQueryGpuInfo(out var gpu) && gpu.HasGfxClock && gpu.GpuClockMhz > 0)
                _clockSamplesMhz.Add(gpu.GpuClockMhz);

            if (Time.realtimeSinceStartup >= _endsAt)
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
                ? JObject.Parse(JsonConvert.SerializeObject(_lastResult, SnakeSettings))
                : null
        };
    }

    private void EnsureNativeGpuInitialized()
    {
        if (_nativeGpuReady) return;
        if (_initTex == null)
        {
            _initTex = new Texture2D(1, 1, TextureFormat.RGBA32, mipChain: false);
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
        var orig = cam.GetCommandBuffers(evt) ?? Array.Empty<CommandBuffer>();
        var marker = new CommandBuffer { name = name };
        marker.IssuePluginEvent(cbPtr, eventId);

        var mod = FindOrAddMod(cam, evt, orig);
        cam.RemoveCommandBuffers(evt);
        cam.AddCommandBuffer(evt, marker);
        for (int i = 0; i < orig.Length; i++)
            if (orig[i] != null) cam.AddCommandBuffer(evt, orig[i]);
        mod.Injected.Add(marker);
    }

    private void AppendFrameMarker(Camera cam, CameraEvent evt, IntPtr cbPtr, int eventId, string name)
    {
        var orig = cam.GetCommandBuffers(evt) ?? Array.Empty<CommandBuffer>();
        var marker = new CommandBuffer { name = name };
        marker.IssuePluginEvent(cbPtr, eventId);

        var mod = FindOrAddMod(cam, evt, orig);
        cam.AddCommandBuffer(evt, marker);
        mod.Injected.Add(marker);
    }

    private ModifiedCamEvent FindOrAddMod(Camera cam, CameraEvent evt, CommandBuffer[] orig)
    {
        for (int i = 0; i < _modifiedEvents.Count; i++)
        {
            if (ReferenceEquals(_modifiedEvents[i].Camera, cam) && _modifiedEvents[i].Evt == evt)
                return _modifiedEvents[i];
        }
        var mod = new ModifiedCamEvent { Camera = cam, Evt = evt, Originals = orig };
        _modifiedEvents.Add(mod);
        return mod;
    }

    private GpuProbeResultDto Finish()
    {
        float actualDur = Math.Max(0.01f, Time.realtimeSinceStartup - _startedAt);
        int elapsedFrames = Math.Max(1, Time.frameCount - _startFrame);

        try { OdtGpu_StopProbe(); } catch { }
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
            if (OdtGpu_PollResultsJson(out ptr) == 0 && ptr != IntPtr.Zero)
                rawJson = Marshal.PtrToStringUTF8(ptr);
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
            DurationSec = Math.Round(actualDur, 2)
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
                var root = JObject.Parse(rawJson);
                result.FramesSampled = root.Value<int?>("frames_sampled") ?? 0;
                result.DisjointDrops = root.Value<int?>("disjoint_drops") ?? 0;
                result.TotalGpuP50Ms = root.Value<double?>("total_gpu_p50_ms") ?? 0.0;

                if (root["passes"] is JArray passArr)
                {
                    foreach (var p in passArr.OfType<JObject>())
                    {
                        int idx = p.Value<int?>("pass_index") ?? -1;
                        if (idx < 0 || idx >= _passes.Count) continue;
                        var meta = _passes[idx];
                        double gpuP50 = p.Value<double?>("gpu_p50_ms") ?? 0.0;
                        double share = result.TotalGpuP50Ms > 0.01 ? Math.Round(100.0 * gpuP50 / result.TotalGpuP50Ms, 1) : 0.0;
                        var dto = new GpuPassTimingDto
                        {
                            Camera = meta.CameraName,
                            Stage = meta.StageName,
                            PassName = meta.PassName,
                            RtCpuP50Ms = p.Value<double?>("rt_cpu_p50_ms") ?? 0.0,
                            GpuP50Ms = gpuP50,
                            GpuP95Ms = p.Value<double?>("gpu_p95_ms") ?? 0.0,
                            GpuSharePct = share,
                            Dispatches = p.Value<int?>("dispatches") ?? 0,
                            Draws = p.Value<int?>("draws") ?? 0,
                            BufferUploadKb = p.Value<double?>("buffer_upload_kb") ?? 0.0,
                            BufferReadbackKb = p.Value<double?>("buffer_readback_kb") ?? 0.0,
                            BufferCpuMs = p.Value<double?>("buffer_cpu_ms") ?? 0.0,
                            UavHazards = p.Value<int?>("uav_hazards") ?? 0,
                            DispatchDims = p.Value<string>("dispatch_dims") ?? string.Empty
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
        for (int i = _modifiedEvents.Count - 1; i >= 0; i--)
        {
            var mod = _modifiedEvents[i];
            try
            {
                if (mod.Camera != null)
                {
                    mod.Camera.RemoveCommandBuffers(mod.Evt);
                    if (mod.Originals != null)
                    {
                        for (int j = 0; j < mod.Originals.Length; j++)
                            if (mod.Originals[j] != null) mod.Camera.AddCommandBuffer(mod.Evt, mod.Originals[j]);
                    }
                }
            }
            catch { }

            for (int j = 0; j < mod.Injected.Count; j++)
            {
                try { mod.Injected[j]?.Release(); } catch { }
            }
        }
        _modifiedEvents.Clear();
    }

    private void InstallComputeBufferPatches()
    {
        try
        {
            var h = new Harmony(GpuProbeHarmonyId);
            _harmony = h;

            var prefix = new HarmonyMethod(typeof(GpuProbeRunner), nameof(BufferOpPrefix));
            var setDataPost = new HarmonyMethod(typeof(GpuProbeRunner), nameof(ComputeBufferSetDataPostfix));
            var getDataPost = new HarmonyMethod(typeof(GpuProbeRunner), nameof(ComputeBufferGetDataPostfix));
            var copyCountPost = new HarmonyMethod(typeof(GpuProbeRunner), nameof(ComputeBufferCopyCountPostfix));
            var cmdDispatchPost = new HarmonyMethod(typeof(GpuProbeRunner), nameof(CmdDispatchComputePostfix));

            // Patch non-generic Array overloads of ComputeBuffer.SetData / GetData (safe under Mono, zero gshared hazard!)
            foreach (var m in typeof(ComputeBuffer).GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.IsGenericMethod) continue;
                if (m.Name == nameof(ComputeBuffer.SetData))
                {
                    var ps = m.GetParameters();
                    if (ps.Length == 1 && ps[0].ParameterType == typeof(Array))
                        try { h.Patch(m, prefix: prefix, postfix: setDataPost); } catch { }
                }
                else if (m.Name == nameof(ComputeBuffer.GetData))
                {
                    var ps = m.GetParameters();
                    if (ps.Length == 1 && ps[0].ParameterType == typeof(Array))
                        try { h.Patch(m, prefix: prefix, postfix: getDataPost); } catch { }
                }
            }

            var copyCount = typeof(ComputeBuffer).GetMethod(nameof(ComputeBuffer.CopyCount), BindingFlags.Public | BindingFlags.Static);
            if (copyCount != null)
                try { h.Patch(copyCount, prefix: prefix, postfix: copyCountPost); } catch { }

            foreach (var m in typeof(CommandBuffer).GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.IsGenericMethod) continue;
                if (m.Name == nameof(CommandBuffer.DispatchCompute))
                {
                    var ps = m.GetParameters();
                    if (ps.Length == 5 && ps[0].ParameterType == typeof(ComputeShader))
                        try { h.Patch(m, prefix: prefix, postfix: cmdDispatchPost); } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogDebug($"[ODT-Telemetry] GpuProbe managed buffer patch note: {ex.Message}");
        }
    }

    private void UninstallComputeBufferPatches()
    {
        var h = _harmony;
        _harmony = null;
        if (h != null)
        {
            try { h.UnpatchSelf(); } catch { }
        }
    }

    private static void BufferOpPrefix()
    {
        if (_activeInstance == null) return;
        _tlsStartQpc = QpcClock.Now();
    }

    private static void ComputeBufferSetDataPostfix(ComputeBuffer __instance, Array data)
    {
        if (_activeInstance == null) return;
        long dt = Math.Max(0L, QpcClock.Now() - _tlsStartQpc);
        long bufBytes = __instance != null ? (long)__instance.count * __instance.stride : 0L;
        long xfer = data != null ? (long)data.Length * (__instance?.stride ?? 4) : bufBytes;
        RecordManagedBufferOp("ComputeBuffer.SetData", dt, xfer, bufBytes, isSyncReadback: false);
    }

    private static void ComputeBufferGetDataPostfix(ComputeBuffer __instance, Array data)
    {
        if (_activeInstance == null) return;
        long dt = Math.Max(0L, QpcClock.Now() - _tlsStartQpc);
        long bufBytes = __instance != null ? (long)__instance.count * __instance.stride : 0L;
        long xfer = data != null ? (long)data.Length * (__instance?.stride ?? 4) : bufBytes;
        RecordManagedBufferOp("ComputeBuffer.GetData", dt, xfer, bufBytes, isSyncReadback: true);
    }

    private static void ComputeBufferCopyCountPostfix(ComputeBuffer src)
    {
        if (_activeInstance == null) return;
        long dt = Math.Max(0L, QpcClock.Now() - _tlsStartQpc);
        long bufBytes = src != null ? (long)src.count * src.stride : 0L;
        RecordManagedBufferOp("ComputeBuffer.CopyCount", dt, 4L, bufBytes, isSyncReadback: false);
    }

    private static void CmdDispatchComputePostfix(ComputeShader computeShader)
    {
        if (_activeInstance == null) return;
        long dt = Math.Max(0L, QpcClock.Now() - _tlsStartQpc);
        string shaderName = computeShader != null ? computeShader.name : "ComputeShader";
        RecordManagedBufferOp($"CommandBuffer.DispatchCompute({shaderName})", dt, 0L, 0L, isSyncReadback: false);
    }

    private static void RecordManagedBufferOp(string op, long dtQpc, long bytes, long bufBytes, bool isSyncReadback)
    {
        string ownerAsm = "Unknown";
        string caller = "(unknown)";
        try
        {
            var st = new StackTrace(2, false);
            int n = Math.Min(st.FrameCount, 8);
            for (int i = 0; i < n; i++)
            {
                var m = st.GetFrame(i)?.GetMethod();
                var dt = m?.DeclaringType;
                if (dt == null) continue;
                string asm = dt.Assembly.GetName().Name;
                if (asm == "0Harmony" || asm == "ODT-Telemetry" || asm.StartsWith("UnityEngine", StringComparison.Ordinal))
                    continue;
                ownerAsm = asm;
                caller = $"{dt.Name}.{m.Name}";
                break;
            }
        }
        catch { }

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
