using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using Comfort.Common;
using EFT;
using EFT.CameraControl;
using EFT.Impostors;
using EFT.Settings;
using EFT.Settings.Graphics;
using EFT.UI.Screens;
using EFT.Visual;
using GPUInstancer;
using HarmonyLib;
using OdtTelemetry.Core;
using OdtTelemetry.Shared.Analysis;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using WindowsManagerUtilities;

namespace OdtTelemetry.Domains;

/// <summary>
/// On-demand Texture Mipmap Streaming diagnostic snapshot ("mipstreaming") for auditing
/// Unity streaming budgets/VRAM, EngineFixes MipStreamingFix/UnityMipStreamingPatch state,
/// camera StreamingController biases, first-person weapon/attachment/hands mip levels,
/// world Texture2D streaming vs non-streaming census, and TextureQuadTree decal state.
/// </summary>
internal sealed class MipStreamingDomain : ITelemetryDomain
{
    private const double BytesPerMb = 1048576.0;

    private static readonly Func<Texture2D, bool> GetLoadAllMips = BuildLoadAllMipsGetter();
    private static ulong _prevUploadCount;
    private static float _prevUploadSampleAt = -1f;
    private static string _prevUploadSceneKey;
    private const int UploadRingCapacity = 120; // 60 s at 2 Hz, zero per-frame cost
    private static readonly OdtTelemetry.Shared.Analysis.MipUploadRingSample[] _uploadRing = new OdtTelemetry.Shared.Analysis.MipUploadRingSample[UploadRingCapacity];
    private static int _uploadRingWrite;
    private static int _uploadRingCount;
    private static string _lastRingSceneKey;
    private static bool _lastRingLoading;

    private struct EngineFixesMipState
    {
        public bool Loaded;
        public bool? GateFixMipStreaming;
        public bool? Failed;
        public bool? Unavailable;
        public bool? EnableNativePatches;
        public bool? ProtectFirstPersonWeaponMips;
        public bool? HasAppliedCameraBias;
        public float? LastBiasMainOffset;
        public float? LastBiasOpticOffset;
        public bool? IsLowHeadroom;
        public int? ActiveSceneLoads;
        public bool? RetainUnusedMips;
    }

    public string Name => "mipstreaming";

    public void Register(TelemetryRegistry registry)
    {
        registry.RegisterSnapshot("mipstreaming", SnapshotMipStreaming, "top", "include_all_1p", "fast");
    }

    public void OnTick2Hz(ref WorldScalars scalars)
    {
        // One static ulong read + 1 struct write every 0.5 s (zero allocations).
        string sceneKey = BuildUploadSceneKey(scalars.InRaid, scalars.InHideout);
        bool isLoading = !scalars.InRaid && !scalars.InHideout && UnityEngine.SceneManagement.SceneManager.sceneCount > 1;
        if (!string.Equals(sceneKey, _lastRingSceneKey, StringComparison.Ordinal) || isLoading != _lastRingLoading)
        {
            _uploadRingWrite = 0;
            _uploadRingCount = 0;
            _lastRingSceneKey = sceneKey;
            _lastRingLoading = isLoading;
        }
        _uploadRing[_uploadRingWrite] = new OdtTelemetry.Shared.Analysis.MipUploadRingSample
        {
            RealtimeSec = Time.realtimeSinceStartup,
            UploadCount = Texture.streamingMipmapUploadCount,
            SceneKey = sceneKey,
            IsLoading = isLoading
        };
        _uploadRingWrite = (_uploadRingWrite + 1) % UploadRingCapacity;
        if (_uploadRingCount < UploadRingCapacity) _uploadRingCount++;
    }

    public void OnShutdown()
    {
        _prevUploadCount = 0;
        _prevUploadSampleAt = -1f;
        _prevUploadSceneKey = null;
        _uploadRingWrite = 0;
        _uploadRingCount = 0;
        _lastRingSceneKey = null;
    }

    private static Func<Texture2D, bool> BuildLoadAllMipsGetter()
    {
        try
        {
            MethodInfo getter = AccessTools.PropertyGetter(typeof(Texture2D), "loadAllMips");
            if (getter != null)
            {
                return (Func<Texture2D, bool>)Delegate.CreateDelegate(typeof(Func<Texture2D, bool>), getter);
            }
        }
        catch
        {
        }
        return null;
    }

    private static bool ReadLoadAllMips(Texture2D tex)
    {
        if (GetLoadAllMips == null || tex == null) return false;
        try { return GetLoadAllMips(tex); }
        catch { return false; }
    }

    private static object SnapshotMipStreaming(Dictionary<string, string> query)
    {
        int topN = 15;
        if (query != null && query.TryGetValue("top", out string topStr) && int.TryParse(topStr, out int parsedTop))
        {
            topN = Math.Clamp(parsedTop, 1, 100);
        }

        bool includeAll1p = query != null
            && query.TryGetValue("include_all_1p", out string all1pStr)
            && string.Equals(all1pStr, "true", StringComparison.OrdinalIgnoreCase);

        bool fastMode = query != null
            && query.TryGetValue("fast", out string fastVal)
            && (string.Equals(fastVal, "true", StringComparison.OrdinalIgnoreCase) || fastVal == "1");

        var anomalies = new List<string>();

        GameWorld gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        bool inRaid = RaidControlDomain.IsGameWorldInRaid(gw);
        bool inHideout = gw != null && gw is HideoutGameWorld;
        bool isHeadless = RaidControlDomain.IsHeadlessRuntime();
        bool baseIsLoading = IsGameLoadingState();

        // 1. Unity QualitySettings & Texture streaming live state
        bool streamingActive = QualitySettings.streamingMipmapsActive;
        float budgetMb = QualitySettings.streamingMipmapsMemoryBudget;
        int maxReduction = QualitySettings.streamingMipmapsMaxLevelReduction;
        int rpf = QualitySettings.streamingMipmapsRenderersPerFrame;
        int maxIo = QualitySettings.streamingMipmapsMaxFileIORequests;
        bool addAllCameras = QualitySettings.streamingMipmapsAddAllCameras;
        int globalMipLimit = QualitySettings.globalTextureMipmapLimit;
        int uploadSliceMs = QualitySettings.asyncUploadTimeSlice;
        int uploadBufMb = QualitySettings.asyncUploadBufferSize;
        bool discardUnused = Texture.streamingTextureDiscardUnusedMips;
        bool forceLoadAll = Texture.streamingTextureForceLoadAll;
        int gpuVramMb = SystemInfo.graphicsMemorySize;

        double currentTexMb = Math.Round(Texture.currentTextureMemory / BytesPerMb, 2);
        double desiredTexMb = Math.Round(Texture.desiredTextureMemory / BytesPerMb, 2);
        double targetTexMb = Math.Round(Texture.targetTextureMemory / BytesPerMb, 2);
        double nonStreamingMb = Math.Round(Texture.nonStreamingTextureMemory / BytesPerMb, 2);
        double headroomMb = Math.Round(budgetMb - nonStreamingMb, 2);
        double deficitMb = Math.Round(Math.Max(0.0, desiredTexMb - budgetMb), 2);

        if (streamingActive && nonStreamingMb >= budgetMb)
            anomalies.Add($"BUDGET_STARVED_BY_NON_STREAMING:nonStream={nonStreamingMb:F0}MB,budget={budgetMb:F0}MB");
        if (DiagHeuristics.IsDesiredSignificantlyExceedingBudget(streamingActive, desiredTexMb, currentTexMb, budgetMb))
            anomalies.Add($"DESIRED_EXCEEDS_BUDGET:desired={desiredTexMb:F0}MB,current={currentTexMb:F0}MB,budget={budgetMb:F0}MB");
        if (streamingActive && globalMipLimit != 0)
            anomalies.Add($"SDMODE_GLOBAL_MIP_LIMIT_STUCK:{globalMipLimit}");

        // 2. EFT graphics settings & active LevelSettings budgets
        int? eftTexQuality = null;
        bool? eftMipStreaming = null;
        int? eftMipBuf = null;
        int? eftMipIo = null;
        if (Singleton<SettingsManager>.Instantiated)
        {
            var grp = Singleton<SettingsManager>.Instance?.Graphics?.Settings;
            if (grp != null)
            {
                eftTexQuality = grp.TextureQuality.Value;
                eftMipStreaming = grp.MipStreaming.Value;
                eftMipBuf = grp.MipStreamingBufferSize.Value;
                eftMipIo = grp.MipStreamingIOCount.Value;
            }
        }

        bool sdModeActive = GraphicsSettingsController.ApplySDModeOnRuntime;
        int expectedQualityBias = DiagHeuristics.ComputeExpectedQualityBias(eftTexQuality, sdModeActive);

        float[] levelBudgets = null;
        if (Singleton<LevelSettings>.Instantiated && Singleton<LevelSettings>.Instance != null)
        {
            Vector4 v = Singleton<LevelSettings>.Instance.MaxMapTextureMemory;
            levelBudgets = new[] { v.x, v.y, v.z, v.w };
        }

        // 3. EngineFixes MipStreamingFix & UnityMipStreamingPatch live reflection audit
        object engineFixesInfo = InspectEngineFixes(
            streamingActive,
            isHeadless,
            baseIsLoading,
            uploadBufMb,
            eftMipBuf,
            anomalies,
            out EngineFixesMipState efState);
        bool isLoading = baseIsLoading || (efState.ActiveSceneLoads ?? 0) > 0;

        if (DiagHeuristics.ShouldFlagDiscardUnusedMipsOn(
            streamingActive,
            discardUnused,
            efState.GateFixMipStreaming,
            efState.RetainUnusedMips))
        {
            anomalies.Add("DISCARD_UNUSED_MIPS_ON");
        }

        // 4. Camera StreamingControllers & SSAA upscaler state
        var cameras = InspectCameras(streamingActive, isHeadless, expectedQualityBias, efState, anomalies);

        // 5. First-person held weapon, attachments, hands, and watches texture audit
        object firstPersonInfo = InspectFirstPersonTextures(
            streamingActive,
            inRaid,
            inHideout,
            isHeadless,
            isLoading,
            globalMipLimit,
            expectedQualityBias,
            efState,
            includeAll1p,
            anomalies);

        // 6. TextureQuadTree static deferred decal audit (collects quadtree Texture2D IDs for world ownership tags)
        var quadTreeTexIds = new HashSet<int>();
        object quadTreeInfo = InspectTextureQuadTrees(
            streamingActive,
            fastMode,
            inRaid,
            isHeadless,
            isLoading,
            anomalies,
            quadTreeTexIds);

        // 7. GPU-driven renderer cross-check (skipped when fast=true, e.g. F10 instant replay bundling)
        bool effectiveLowHeadroom = efState.IsLowHeadroom == true || (streamingActive && headroomMb < 512.0);
        int blindMipThreshold = DiagHeuristics.ComputeGpuDrivenBlindMipThreshold(
            expectedQualityBias,
            globalMipLimit,
            effectiveLowHeadroom);

        HashSet<int> standardRendererTexIds = null;
        HashSet<int> gpuiTexIds = null;
        HashSet<int> windowsTexIds = null;
        HashSet<int> impostorsTexIds = null;
        object gpuDrivenInfo = fastMode
            ? (object)new { skipped_in_fast_mode = true, blind_mip_threshold = blindMipThreshold }
            : InspectGpuDrivenRenderers(
                streamingActive,
                inRaid,
                isHeadless,
                isLoading,
                topN,
                blindMipThreshold,
                efState.GateFixMipStreaming == true,
                quadTreeTexIds,
                anomalies,
                out standardRendererTexIds,
                out gpuiTexIds,
                out windowsTexIds,
                out impostorsTexIds);

        // 8. World Texture2D census (fastMode skips full 15k-25k Texture2D + isReadable walk for sub-2 ms F10)
        object worldCensus = fastMode
            ? InspectWorldTexturesFast(currentTexMb, nonStreamingMb, out double estimatedTotalGpuMb)
            : InspectWorldTextures(
                streamingActive,
                topN,
                standardRendererTexIds,
                gpuiTexIds,
                windowsTexIds,
                impostorsTexIds,
                quadTreeTexIds,
                out estimatedTotalGpuMb);

        // 9. Real WDDM VRAM usage vs budget via DXGI 1.4 (when OdtHangWatch.dll is loaded)
        object dxgiVram = null;
        if (HangWatchdog.TryQueryVramInfo(out double localUsageMb, out double localBudgetMb, out double nonlocalUsageMb, out double nonlocalBudgetMb))
        {
            dxgiVram = new
            {
                local_usage_mb = localUsageMb,
                local_budget_mb = localBudgetMb,
                nonlocal_usage_mb = nonlocalUsageMb,
                nonlocal_budget_mb = nonlocalBudgetMb,
                utilization_pct = localBudgetMb > 0.1 ? Math.Round(100.0 * localUsageMb / localBudgetMb, 1) : 0.0
            };
            if (localBudgetMb > 0.1 && localUsageMb >= localBudgetMb * 0.95)
            {
                anomalies.Add($"VRAM_OVERSUBSCRIBED:dxgi_usage={localUsageMb:F0}MB,dxgi_budget={localBudgetMb:F0}MB");
            }
        }
        else if (gpuVramMb > 0 && estimatedTotalGpuMb >= gpuVramMb * 0.95)
        {
            anomalies.Add($"VRAM_OVERSUBSCRIBED:est_gpu={estimatedTotalGpuMb:F0}MB,gpu_vram={gpuVramMb}MB");
        }

        if (streamingActive && headroomMb < 512.0 && !anomalies.Any(a => a.StartsWith("BUDGET_STARVED_BY_NON_STREAMING", StringComparison.Ordinal)))
        {
            anomalies.Add($"LOW_STREAMING_HEADROOM:headroom={headroomMb:F0}MB");
        }

        ulong uploadCount = Texture.streamingMipmapUploadCount;
        ulong pendingCount = Texture.streamingTexturePendingLoadCount;
        float nowRt = Time.realtimeSinceStartup;
        string sceneKey = BuildUploadSceneKey(inRaid, inHideout);
        double? uploadRatePerSec = DiagHeuristics.TryComputeBoundedUploadRate(
            uploadCount,
            nowRt,
            sceneKey,
            isLoading,
            ref _prevUploadCount,
            ref _prevUploadSampleAt,
            ref _prevUploadSceneKey,
            out double computedUploadRate)
            ? computedUploadRate
            : (double?)null;

        double? uploadRate10s = null;
        double? uploadRate60s = null;
        ulong? uploadDelta60s = null;
        if (_uploadRingCount >= 2)
        {
            var ordered = new List<OdtTelemetry.Shared.Analysis.MipUploadRingSample>(_uploadRingCount);
            int start = _uploadRingCount < UploadRingCapacity ? 0 : _uploadRingWrite;
            for (int i = 0; i < _uploadRingCount; i++)
                ordered.Add(_uploadRing[(start + i) % UploadRingCapacity]);
            if (OdtTelemetry.Shared.Analysis.DiagHeuristics.TryComputeRollingUploadRate(ordered, nowRt, sceneKey, 10.0, out double r10, out _))
                uploadRate10s = r10;
            if (OdtTelemetry.Shared.Analysis.DiagHeuristics.TryComputeRollingUploadRate(ordered, nowRt, sceneKey, 60.0, out double r60, out ulong d60))
            {
                uploadRate60s = r60;
                uploadDelta60s = d60;
            }
        }

        double? effectiveChurnRate = uploadRatePerSec ?? uploadRate10s ?? uploadRate60s;
        if (DiagHeuristics.IsHighUploadChurn(streamingActive, isLoading, isHeadless, effectiveChurnRate, pendingCount))
        {
            string rateText = effectiveChurnRate.HasValue ? $"{effectiveChurnRate.Value:F1}/s" : "n/a";
            anomalies.Add($"HIGH_UPLOAD_CHURN:rate={rateText},pending={pendingCount}");
        }

        double? dormantNonstreamMb = null;
        if (HangWatchdog.TryQueryVramInfo(out double localVramMb, out _, out _, out _))
            dormantNonstreamMb = Math.Round(Math.Max(0.0, currentTexMb - localVramMb), 2);
        double budgetMinusDesiredMb = Math.Round(budgetMb - desiredTexMb, 2);

        return new
        {
            timestamp_utc = DateTime.UtcNow.ToString("O"),
            frame = Time.frameCount,
            in_raid = inRaid,
            in_hideout = inHideout,
            is_headless = isHeadless,
            is_loading = isLoading,
            fast_mode = fastMode,
            anomaly_count = anomalies.Count,
            anomalies,
            estimated_total_gpu_mb = estimatedTotalGpuMb,
            dxgi_vram = dxgiVram,
            unity = new
            {
                streaming_active = streamingActive,
                budget_mb = Math.Round(budgetMb, 2),
                max_level_reduction = maxReduction,
                renderers_per_frame = rpf,
                max_file_io_requests = maxIo,
                add_all_cameras = addAllCameras,
                global_mip_limit = globalMipLimit,
                async_upload_time_slice_ms = uploadSliceMs,
                async_upload_buffer_size_mb = uploadBufMb,
                discard_unused_mips = discardUnused,
                force_load_all = forceLoadAll,
                gpu_vram_mb = gpuVramMb
            },
            memory = new
            {
                current_texture_mb = currentTexMb,
                desired_texture_mb = desiredTexMb,
                target_texture_mb = targetTexMb,
                non_streaming_mb = nonStreamingMb,
                streaming_headroom_mb = headroomMb,
                budget_deficit_mb = deficitMb,
                estimated_total_gpu_mb = estimatedTotalGpuMb,
                streaming_texture_count = Texture.streamingTextureCount,
                non_streaming_texture_count = Texture.nonStreamingTextureCount,
                upload_count = uploadCount,
                upload_rate_per_sec = uploadRatePerSec.HasValue ? Math.Round(uploadRatePerSec.Value, 2) : (double?)null,
                upload_rate_10s_per_sec = uploadRate10s.HasValue ? Math.Round(uploadRate10s.Value, 2) : (double?)null,
                upload_rate_60s_per_sec = uploadRate60s.HasValue ? Math.Round(uploadRate60s.Value, 2) : (double?)null,
                upload_count_60s_delta = uploadDelta60s,
                dormant_nonstream_mb = dormantNonstreamMb,
                budget_minus_desired_mb = budgetMinusDesiredMb,
                pending_load_count = pendingCount,
                loading_count = Texture.streamingTextureLoadingCount
            },
            eft = new
            {
                texture_quality = eftTexQuality,
                mip_streaming_setting = eftMipStreaming,
                mip_buffer_setting = eftMipBuf,
                mip_io_setting = eftMipIo,
                gsc_budget_mb = Math.Round(GraphicsSettingsController.MipStreamingMemoryBudget, 2),
                gsc_max_level_reduction = GraphicsSettingsController.StreamingMipmapsMaxLevelReduction,
                sd_mode_level = GraphicsSettingsController.SDModeLevel,
                sd_mode_active = GraphicsSettingsController.ApplySDModeOnRuntime,
                level_max_map_texture_memory = levelBudgets
            },
            enginefixes = engineFixesInfo,
            cameras,
            first_person = firstPersonInfo,
            gpu_driven_renderers = gpuDrivenInfo,
            world_census = worldCensus,
            quadtrees = quadTreeInfo
        };
    }

    private static bool IsGameLoadingState()
    {
        try
        {
            if (Singleton<AbstractGame>.Instantiated && Singleton<AbstractGame>.Instance != null)
            {
                GameStatus status = Singleton<AbstractGame>.Instance.Status;
                if (status == GameStatus.Starting || status == GameStatus.Stopping || status == GameStatus.SoftStopping)
                    return true;
            }
        }
        catch
        {
        }

        try
        {
            var ctrl = EftScreenManager.Instance?.CurrentScreenController;
            if (ctrl != null)
            {
                EEftScreenType screen = ctrl.ScreenType;
                if (screen == EEftScreenType.None
                    || screen == EEftScreenType.Login
                    || screen == EEftScreenType.ProfileLoading
                    || screen == EEftScreenType.TimeHasCome
                    || screen == EEftScreenType.FinalCountdown)
                {
                    return true;
                }
            }
        }
        catch
        {
        }

        return false;
    }

    private static int _cachedSceneHandle = int.MinValue;
    private static bool _cachedSceneInRaid;
    private static bool _cachedSceneInHideout;
    private static string _cachedSceneKey;

    private static string BuildUploadSceneKey(bool inRaid, bool inHideout)
    {
        try
        {
            Scene active = SceneManager.GetActiveScene();
            int handle = active.handle;
            if (handle == _cachedSceneHandle &&
                inRaid == _cachedSceneInRaid &&
                inHideout == _cachedSceneInHideout &&
                _cachedSceneKey != null)
            {
                return _cachedSceneKey;
            }
            string sceneName = active.name ?? string.Empty;
            string mode = inRaid ? "raid" : (inHideout ? "hideout" : "menu");
            string key = $"{sceneName}|{mode}";
            _cachedSceneHandle = handle;
            _cachedSceneInRaid = inRaid;
            _cachedSceneInHideout = inHideout;
            _cachedSceneKey = key;
            return key;
        }
        catch
        {
            return inRaid ? "|raid" : (inHideout ? "|hideout" : "|menu");
        }
    }

    private static bool? ReadConfigEntryBool(Type settingsType, string fieldName, out ConfigEntryBase entry)
    {
        entry = null;
        if (settingsType == null) return null;
        try
        {
            object raw = settingsType.GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
            if (raw is ConfigEntryBase ceb)
            {
                entry = ceb;
                if (ceb.BoxedValue is bool b) return b;
            }
        }
        catch
        {
        }
        return null;
    }

    private static string TryReadLegacyFailureReason(Type gateType, ConfigEntryBase entry)
    {
        if (gateType == null || entry == null) return null;
        try
        {
            FieldInfo failedField = gateType.GetField("FailedFeatures", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (failedField?.GetValue(null) is IEnumerable<KeyValuePair<ConfigEntryBase, string>> failedDict)
            {
                foreach (var kv in failedDict)
                {
                    if (ReferenceEquals(kv.Key, entry))
                        return kv.Value;
                }
            }
        }
        catch
        {
        }
        return null;
    }

    private static object InspectEngineFixes(
        bool streamingActive,
        bool isHeadless,
        bool baseIsLoading,
        int uploadBufMb,
        int? eftMipBuf,
        List<string> anomalies,
        out EngineFixesMipState state)
    {
        state = default;
        if (!Chainloader.PluginInfos.TryGetValue("com.odt.enginefixes", out var info) || info?.Instance == null)
        {
            if (DiagHeuristics.IsUploadBufferLeaked(streamingActive, baseIsLoading, uploadBufMb, 0, false, null, eftMipBuf))
                anomalies.Add($"UPLOAD_BUFFER_LEAKED:{uploadBufMb}MB");
            return new { loaded = false };
        }

        state.Loaded = true;
        try
        {
            Assembly asm = info.Instance.GetType().Assembly;
            Type gateType = asm.GetType("EngineFixes.Core.RuntimeGate");
            Type settingsType = asm.GetType("EngineFixes.Config.Settings");
            Type fixType = asm.GetType("EngineFixes.Systems.MipStreamingFix");
            Type nativeType = asm.GetType("EngineFixes.NativePatches.UnityMipStreamingPatch");

            bool? gateOn = ReadStatic<bool?>(gateType, "GateFixMipStreaming");
            bool? nativeActive = ReadStatic<bool?>(nativeType, "IsActive");
            bool? nativeCombineActive = ReadStatic<bool?>(nativeType, "IsCombineActive");
            bool? appliedOverrides = ReadStatic<bool?>(fixType, "_appliedStreamingOverrides");
            int? activeSceneLoads = ReadStatic<int?>(fixType, "_activeSceneLoads");
            int? quadTreeMode = ReadStatic<int?>(fixType, "_quadTreeWorkerMode");
            bool? hasMapBudgets = ReadStatic<bool?>(fixType, "_hasActiveMapBudgets");
            float? vanillaBudgetMb = ReadStatic<float?>(fixType, "_vanillaBudgetMb");
            int? targetUploadBufMb = ReadStatic<int?>(fixType, "_activeTargetUploadBufferMb");
            bool? hasAppliedCameraBias = ReadStatic<bool?>(fixType, "_hasAppliedCameraBias");
            bool? lastBiasUpscalerActive = ReadStatic<bool?>(fixType, "_lastBiasUpscalerActive");
            float? lastBiasScaleRatio = ReadStatic<float?>(fixType, "_lastBiasScaleRatio");
            int? lastBiasQuality = ReadStatic<int?>(fixType, "_lastBiasQuality");
            bool? lastBiasSdMode = ReadStatic<bool?>(fixType, "_lastBiasSdMode");
            float? lastBiasMainOffset = ReadStatic<float?>(fixType, "_lastBiasMainOffset");
            float? lastBiasOpticOffset = ReadStatic<float?>(fixType, "_lastBiasOpticOffset");
            int? managedGpuDrivenCount = ReadStatic<int?>(fixType, "ManagedGpuDrivenCount");
            float? lastDxgiLocalUsageMb = ReadStatic<float?>(fixType, "_lastDxgiLocalUsageMb");
            float? lastDxgiLocalBudgetMb = ReadStatic<float?>(fixType, "_lastDxgiLocalBudgetMb");
            float? lastDxgiNonLocalUsageMb = ReadStatic<float?>(fixType, "_lastDxgiNonLocalUsageMb");
            float? lastConfirmedExternalNonTexMb = ReadStatic<float?>(fixType, "_lastConfirmedExternalNonTexMb");
            float? lastStreamingHeadroomMb = ReadStatic<float?>(fixType, "_lastStreamingHeadroomMb");
            float? lastAppliedBudgetMb = ReadStatic<float?>(fixType, "_lastAppliedBudgetMb");
            bool? hasAppliedBudget = ReadStatic<bool?>(fixType, "_hasAppliedBudget");
            bool? lastDxgiBudgetRejected = ReadStatic<bool?>(fixType, "_lastDxgiBudgetRejected");
            bool? mipLimitOwned = ReadStatic<bool?>(fixType, "_mipLimitOwned");
            int? ownedMipLimit = ReadStatic<int?>(fixType, "_ownedMipLimit");
            bool? isLowHeadroom = ReadStatic<bool?>(fixType, "_isLowHeadroom");

            int pinnedTotal = ReadStaticCollectionCount(fixType, "PinnedTextures");
            int pinned1p = ReadStaticCollectionCount(fixType, "CurrentFirstPersonTexIds");
            int trackedPreviews = ReadStaticCollectionCount(fixType, "TrackedWeaponPreviewControllers");

            bool? fixMipSetting = ReadConfigEntryBool(settingsType, "FixMipStreaming", out ConfigEntryBase fixEntry);
            bool? enableNativePatchesSetting = ReadConfigEntryBool(settingsType, "EnableNativePatches", out ConfigEntryBase enableNativeEntry);
            bool? fastUnityMipSetting = ReadConfigEntryBool(settingsType, "FastUnityMipStreaming", out ConfigEntryBase fastUnityMipEntry);
            bool? useDxgiBudgetSetting = ReadConfigEntryBool(settingsType, "MipStreamingUseDxgiBudget", out _);
            bool? retainUnusedMipsSetting = ReadConfigEntryBool(settingsType, "MipStreamingRetainUnusedMips", out _);
            bool? protect1pSetting = ReadConfigEntryBool(settingsType, "ProtectFirstPersonWeaponMips", out _);

            bool? failed = null;
            bool? unavailable = null;
            bool? nativeUnavailable = null;
            bool? fastUnityMipUnavailable = null;
            if (gateType != null)
            {
                const BindingFlags gateMethodFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                Type configEntryBaseType = typeof(ConfigEntryBase);
                MethodInfo isFailedMi = gateType.GetMethod("IsFailed", gateMethodFlags, null, new[] { configEntryBaseType }, null);
                MethodInfo isUnavailableMi = gateType.GetMethod("IsUnavailable", gateMethodFlags, null, new[] { configEntryBaseType }, null);
                bool hasExplicitUnavailable = isUnavailableMi != null;

                if (fixEntry != null)
                {
                    bool? rawFailed = isFailedMi != null ? (bool)isFailedMi.Invoke(null, new object[] { fixEntry }) : (bool?)null;
                    bool? rawUnavailable = isUnavailableMi != null ? (bool)isUnavailableMi.Invoke(null, new object[] { fixEntry }) : (bool?)null;
                    bool legacyIsFailure = !hasExplicitUnavailable && !isHeadless && rawFailed == true
                        && MemoryDiagDomain.IsRuntimeFailureEntry(fixEntry, TryReadLegacyFailureReason(gateType, fixEntry));

                    RuntimeGateToggleState fixState = DiagHeuristics.ClassifyRuntimeGateToggle(
                        rawFailed,
                        rawUnavailable,
                        hasExplicitUnavailable,
                        legacyIsFailure);
                    failed = fixState == RuntimeGateToggleState.Failed;
                    unavailable = fixState == RuntimeGateToggleState.Unavailable || (isHeadless && !hasExplicitUnavailable && rawFailed == true);
                }

                if (enableNativeEntry != null)
                {
                    bool? rawNatFailed = isFailedMi != null ? (bool)isFailedMi.Invoke(null, new object[] { enableNativeEntry }) : (bool?)null;
                    bool? rawNatUnavailable = isUnavailableMi != null ? (bool)isUnavailableMi.Invoke(null, new object[] { enableNativeEntry }) : (bool?)null;
                    bool legacyNatFailure = !hasExplicitUnavailable && !isHeadless && rawNatFailed == true
                        && MemoryDiagDomain.IsRuntimeFailureEntry(enableNativeEntry, TryReadLegacyFailureReason(gateType, enableNativeEntry));

                    RuntimeGateToggleState natState = DiagHeuristics.ClassifyRuntimeGateToggle(
                        rawNatFailed,
                        rawNatUnavailable,
                        hasExplicitUnavailable,
                        legacyNatFailure);
                    nativeUnavailable = natState == RuntimeGateToggleState.Unavailable;
                }

                if (fastUnityMipEntry != null)
                {
                    bool? rawFastFailed = isFailedMi != null ? (bool)isFailedMi.Invoke(null, new object[] { fastUnityMipEntry }) : (bool?)null;
                    bool? rawFastUnavailable = isUnavailableMi != null ? (bool)isUnavailableMi.Invoke(null, new object[] { fastUnityMipEntry }) : (bool?)null;
                    bool legacyFastFailure = !hasExplicitUnavailable && !isHeadless && rawFastFailed == true
                        && MemoryDiagDomain.IsRuntimeFailureEntry(fastUnityMipEntry, TryReadLegacyFailureReason(gateType, fastUnityMipEntry));

                    RuntimeGateToggleState fastState = DiagHeuristics.ClassifyRuntimeGateToggle(
                        rawFastFailed,
                        rawFastUnavailable,
                        hasExplicitUnavailable,
                        legacyFastFailure);
                    fastUnityMipUnavailable = fastState == RuntimeGateToggleState.Unavailable;
                }
            }

            state.GateFixMipStreaming = gateOn;
            state.Failed = failed;
            state.Unavailable = unavailable;
            state.EnableNativePatches = enableNativePatchesSetting;
            state.ProtectFirstPersonWeaponMips = protect1pSetting;
            state.HasAppliedCameraBias = hasAppliedCameraBias;
            state.LastBiasMainOffset = lastBiasMainOffset;
            state.LastBiasOpticOffset = lastBiasOpticOffset;
            state.IsLowHeadroom = isLowHeadroom;
            state.ActiveSceneLoads = activeSceneLoads;
            state.RetainUnusedMips = retainUnusedMipsSetting;

            if (DiagHeuristics.ShouldFlagEngineFixesMipStreamingFailed(failed, unavailable, isHeadless))
                anomalies.Add("ENGINEFIXES_MIPSTREAMING_FAILED");

            bool combinedNativeUnavailable = unavailable == true || nativeUnavailable == true || fastUnityMipUnavailable == true;
            if (DiagHeuristics.ShouldFlagNativeDistSqPatchInactive(
                streamingActive,
                isHeadless,
                gateOn,
                enableNativePatchesSetting,
                combinedNativeUnavailable,
                nativeActive,
                fastUnityMipSetting))
            {
                anomalies.Add("NATIVE_DISTSQ_PATCH_INACTIVE");
            }

            bool isLoading = baseIsLoading || (activeSceneLoads ?? 0) > 0;
            if (DiagHeuristics.IsUploadBufferLeaked(
                streamingActive,
                isLoading,
                uploadBufMb,
                activeSceneLoads ?? 0,
                gateOn == true,
                targetUploadBufMb,
                eftMipBuf))
            {
                anomalies.Add($"UPLOAD_BUFFER_LEAKED:{uploadBufMb}MB");
            }

            return new
            {
                loaded = true,
                version = info.Metadata?.Version?.ToString(),
                fix_mip_streaming_setting = fixMipSetting,
                enable_native_patches_setting = enableNativePatchesSetting,
                fast_unity_mip_streaming_setting = fastUnityMipSetting,
                fast_unity_mip_unavailable = fastUnityMipUnavailable,
                mip_use_dxgi_budget_setting = useDxgiBudgetSetting,
                mip_retain_unused_mips_setting = retainUnusedMipsSetting,
                protect_1p_weapon_mips_setting = protect1pSetting,
                gate_fix_mip_streaming = gateOn,
                failed,
                unavailable,
                native_distsq_active = nativeActive,
                native_combine_active = nativeCombineActive,
                applied_overrides = appliedOverrides,
                active_scene_loads = activeSceneLoads,
                quadtree_worker_mode = quadTreeMode,
                has_active_map_budgets = hasMapBudgets,
                vanilla_budget_mb = vanillaBudgetMb.HasValue ? Math.Round(vanillaBudgetMb.Value, 2) : (double?)null,
                target_upload_buffer_mb = targetUploadBufMb,
                last_dxgi_local_usage_mb = lastDxgiLocalUsageMb.HasValue ? Math.Round(lastDxgiLocalUsageMb.Value, 2) : (double?)null,
                last_dxgi_local_budget_mb = lastDxgiLocalBudgetMb.HasValue ? Math.Round(lastDxgiLocalBudgetMb.Value, 2) : (double?)null,
                last_dxgi_nonlocal_usage_mb = lastDxgiNonLocalUsageMb.HasValue ? Math.Round(lastDxgiNonLocalUsageMb.Value, 2) : (double?)null,
                last_confirmed_external_non_tex_mb = lastConfirmedExternalNonTexMb.HasValue ? Math.Round(lastConfirmedExternalNonTexMb.Value, 2) : (double?)null,
                last_streaming_headroom_mb = lastStreamingHeadroomMb.HasValue ? Math.Round(lastStreamingHeadroomMb.Value, 2) : (double?)null,
                last_applied_budget_mb = lastAppliedBudgetMb.HasValue ? Math.Round(lastAppliedBudgetMb.Value, 2) : (double?)null,
                has_applied_budget = hasAppliedBudget,
                last_dxgi_budget_rejected = lastDxgiBudgetRejected,
                mip_limit_owned = mipLimitOwned,
                owned_mip_limit = ownedMipLimit,
                is_low_headroom = isLowHeadroom,
                managed_gpu_driven_count = managedGpuDrivenCount,
                has_applied_camera_bias = hasAppliedCameraBias,
                last_bias_upscaler_active = lastBiasUpscalerActive,
                last_bias_scale_ratio = lastBiasScaleRatio.HasValue ? Math.Round(lastBiasScaleRatio.Value, 4) : (double?)null,
                last_bias_quality = lastBiasQuality,
                last_bias_sd_mode = lastBiasSdMode,
                last_bias_main_offset = lastBiasMainOffset.HasValue ? Math.Round(lastBiasMainOffset.Value, 3) : (double?)null,
                last_bias_optic_offset = lastBiasOpticOffset.HasValue ? Math.Round(lastBiasOpticOffset.Value, 3) : (double?)null,
                pinned_textures_count = pinnedTotal,
                pinned_1p_count = pinned1p,
                tracked_preview_cameras = trackedPreviews
            };
        }
        catch (Exception ex)
        {
            return new { loaded = true, error = ex.Message };
        }
    }

    private static List<object> InspectCameras(
        bool streamingActive,
        bool isHeadless,
        int expectedQualityBias,
        EngineFixesMipState efState,
        List<string> anomalies)
    {
        var list = new List<object>();
        Camera[] allCams = UnityEngine.Object.FindObjectsByType<Camera>(FindObjectsInactive.Include, FindObjectsSortMode.None);
        Camera mainCam = CameraManager.Exist && CameraManager.Instance != null ? CameraManager.Instance.Camera : null;
        SSAA mainSsaa = CameraManager.Exist && CameraManager.Instance != null ? CameraManager.Instance._sSAA : null;
        Camera opticCam = CameraManager.Exist && CameraManager.Instance?.OpticCameraManager != null
            ? CameraManager.Instance.OpticCameraManager.Camera
            : null;

        bool efBiasApplied = efState.Loaded
            && efState.GateFixMipStreaming == true
            && efState.HasAppliedCameraBias == true;

        for (int i = 0; i < allCams.Length; i++)
        {
            Camera cam = allCams[i];
            if (cam == null) continue;

            StreamingController sc = cam.GetComponent<StreamingController>();
            SSAA ssaa = cam.GetComponent<SSAA>();
            if (ssaa == null && mainCam != null && ReferenceEquals(cam, mainCam))
            {
                ssaa = mainSsaa;
            }

            bool upscaler = false;
            float ssRatio = 1f;
            int inputW = 0;
            int outputW = 0;
            if (ssaa != null)
            {
                upscaler = ssaa.UsesDLSSUpscaler()
                    || ssaa.UsesFSRUpscaler()
                    || ssaa.UsesFSR2Upscaler()
                    || ssaa.UsesFSR3Upscaler();
                ssRatio = ssaa.GetCurrentSSRatio();
                inputW = ssaa.GetInputWidth();
                outputW = ssaa.GetOutputWidth();
            }

            if (sc != null && ReferenceEquals(cam, opticCam)
                && DiagHeuristics.IsOpticCameraOverbiased(
                    streamingActive,
                    isHeadless,
                    sc.streamingMipmapBias,
                    expectedQualityBias,
                    efBiasApplied,
                    efState.LastBiasOpticOffset))
            {
                anomalies.Add($"OPTIC_CAMERA_OVERBIASED:{sc.streamingMipmapBias:F2}");
            }

            if (sc != null && mainCam != null && ReferenceEquals(cam, mainCam)
                && DiagHeuristics.IsMainCameraUpscalerBiasMissing(
                    streamingActive,
                    isHeadless,
                    upscaler,
                    ssRatio,
                    sc.streamingMipmapBias,
                    expectedQualityBias,
                    efBiasApplied,
                    efState.LastBiasMainOffset))
            {
                anomalies.Add($"MAIN_CAMERA_UPSCALER_BIAS_MISSING:bias={sc.streamingMipmapBias:F2},expected_quality_bias={expectedQualityBias},ratio={ssRatio:F3}");
            }

            list.Add(new
            {
                name = cam.name,
                active = cam.gameObject.activeInHierarchy,
                enabled = cam.enabled,
                has_streaming_controller = sc != null,
                streaming_bias = sc != null ? Math.Round(sc.streamingMipmapBias, 3) : (double?)null,
                ssaa_upscaler = ssaa != null ? upscaler : (bool?)null,
                ssaa_ratio = ssaa != null ? Math.Round(ssRatio, 4) : (double?)null,
                input_w = ssaa != null ? inputW : (int?)null,
                output_w = ssaa != null ? outputW : (int?)null
            });
        }

        return list;
    }

    private static object InspectFirstPersonTextures(
        bool streamingActive,
        bool inRaid,
        bool inHideout,
        bool isHeadless,
        bool isLoading,
        int globalMipLimit,
        int expectedQualityBias,
        EngineFixesMipState efState,
        bool includeAll,
        List<string> anomalies)
    {
        GameWorld world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        Player player = world != null ? world.MainPlayer : null;
        if (player == null)
        {
            return new { player_present = false };
        }

        bool playerAlive = true;
        bool isFirstPerson = true;
        string povName = null;
        try
        {
            if (player.HealthController != null)
            {
                playerAlive = player.HealthController.IsAlive;
            }
            EPointOfView pov = player.PointOfView;
            povName = pov.ToString();
            isFirstPerson = pov == EPointOfView.FirstPerson;
        }
        catch
        {
        }

        bool ef1pPinningActive = efState.Loaded
            && efState.GateFixMipStreaming == true
            && efState.ProtectFirstPersonWeaponMips == true
            && efState.Failed != true
            && efState.Unavailable != true;
        int expectedMaxMip = DiagHeuristics.ComputeFirstPersonMaxExpectedMip(
            ef1pPinningActive,
            globalMipLimit,
            expectedQualityBias);

        if (!inRaid || inHideout || isHeadless || isLoading || !playerAlive || !isFirstPerson)
        {
            return new
            {
                player_present = true,
                skipped = true,
                in_raid = inRaid,
                in_hideout = inHideout,
                player_alive = playerAlive,
                point_of_view = povName,
                ef_1p_pinning_active = ef1pPinningActive,
                expected_max_mip = expectedMaxMip,
                total_textures = 0,
                streaming_count = 0,
                non_streaming_count = 0,
                at_mip0_count = 0,
                blurred_count = 0
            };
        }

        GameObject handsRoot = player.HandsController != null ? player.HandsController.ControllerGameObject : null;
        PlayerBody body = player.PlayerBody;

        var seenIds = new HashSet<int>();
        var allEntries = new List<object>();
        var blurredEntries = new List<object>();
        int totalCount = 0;
        int streamingCount = 0;
        int nonStreamingCount = 0;
        int atMip0Count = 0;
        int blurredCount = 0;

        void ScanRoot(GameObject root, string sourceLabel)
        {
            if (root == null) return;
            Renderer[] renderers = root.GetComponentsInChildren<Renderer>(false);
            var mats = new List<Material>(8);
            var propIds = new List<int>(16);

            for (int r = 0; r < renderers.Length; r++)
            {
                Renderer rend = renderers[r];
                if (rend == null || !rend.enabled || !rend.gameObject.activeInHierarchy) continue;
                mats.Clear();
                rend.GetSharedMaterials(mats);

                for (int m = 0; m < mats.Count; m++)
                {
                    Material mat = mats[m];
                    if (mat == null) continue;
                    propIds.Clear();
                    mat.GetTexturePropertyNameIDs(propIds);

                    for (int p = 0; p < propIds.Count; p++)
                    {
                        Texture raw = mat.GetTexture(propIds[p]);
                        if (raw == null || raw.dimension != TextureDimension.Tex2D || raw is not Texture2D tex)
                            continue;

                        int id = tex.GetInstanceID();
                        if (!seenIds.Add(id))
                            continue;

                        totalCount++;
                        bool isStream = tex.streamingMipmaps && tex.mipmapCount > 1;
                        if (isStream) streamingCount++;
                        else nonStreamingCount++;

                        int loaded = isStream ? tex.loadedMipmapLevel : 0;
                        int desired = isStream ? tex.desiredMipmapLevel : 0;
                        int requested = isStream ? tex.requestedMipmapLevel : -1;
                        int minMip = isStream ? tex.minimumMipmapLevel : 0;
                        bool loadAll = isStream && ReadLoadAllMips(tex);

                        bool blurred = DiagHeuristics.IsFirstPersonTextureBlurred(streamingActive, isStream, loaded, expectedMaxMip);
                        if (isStream && loaded == 0) atMip0Count++;
                        if (blurred) blurredCount++;

                        if (blurred || includeAll)
                        {
                            var entry = new
                            {
                                source = sourceLabel,
                                renderer = rend.name,
                                renderer_active = rend.gameObject.activeInHierarchy && rend.enabled,
                                name = tex.name,
                                width = tex.width,
                                height = tex.height,
                                mip_count = tex.mipmapCount,
                                streaming = isStream,
                                loaded_mip = loaded,
                                desired_mip = desired,
                                requested_mip = requested,
                                min_mip = minMip,
                                load_all_mips = loadAll
                            };
                            if (blurred) blurredEntries.Add(entry);
                            if (includeAll) allEntries.Add(entry);
                        }
                    }
                }
            }
        }

        ScanRoot(handsRoot, "hands_controller");
        if (body != null)
        {
            if (body.BodySkins != null && body.BodySkins.TryGetValue(EBodyModelPart.Hands, out LoddedSkin handsSkin) && handsSkin != null)
            {
                ScanRoot(handsSkin.gameObject, "body_hands");
            }
            if (body._watches != null)
            {
                ScanRoot(body._watches.gameObject, "watches");
            }
        }

        if (DiagHeuristics.ShouldFlagFirstPersonWeaponBlurred(
            streamingActive,
            inRaid,
            inHideout,
            isHeadless,
            isLoading,
            playerAlive,
            isFirstPerson,
            blurredCount))
        {
            anomalies.Add($"FIRST_PERSON_WEAPON_BLURRED:{blurredCount}");
        }

        return new
        {
            player_present = true,
            skipped = false,
            player_alive = playerAlive,
            point_of_view = povName,
            ef_1p_pinning_active = ef1pPinningActive,
            expected_max_mip = expectedMaxMip,
            hands_root = handsRoot != null ? handsRoot.name : null,
            total_textures = totalCount,
            streaming_count = streamingCount,
            non_streaming_count = nonStreamingCount,
            at_mip0_count = atMip0Count,
            blurred_count = blurredCount,
            blurred_textures = blurredEntries,
            all_textures = includeAll ? allEntries : null
        };
    }

    private struct DegradedTexInfo
    {
        public string Name;
        public int Width;
        public int Height;
        public int MipCount;
        public int LoadedMip;
        public int DesiredMip;
        public int RequestedMip;
        public int MinMip;
        public bool LoadAllMips;
        public long Score;
    }

    private struct LowDesiredTexInfo
    {
        public string Name;
        public int Width;
        public int Height;
        public int MipCount;
        public int LoadedMip;
        public int DesiredMip;
        public int RequestedMip;
        public int MinMip;
        public bool LoadAllMips;
        public bool? OnStandardRenderer;
        public bool? OnGpuInstancer;
        public bool? OnWindows;
        public bool? OnImpostors;
        public bool OnQuadTree;
        public long Score;
    }

    private struct GpuDrivenLowResEntry
    {
        public string Name;
        public int Width;
        public int Height;
        public int MipCount;
        public int LoadedMip;
        public int DesiredMip;
        public int RequestedMip;
        public int MinMip;
        public bool LoadAllMips;
        public bool AlsoOnStandardRenderer;
        public bool OnQuadTree;
        public string Owner;
        public long Score;
    }

    private sealed class GpuDrivenSourceAccumulator
    {
        public readonly HashSet<int> SeenTexIds = new();
        public readonly HashSet<int> VisitedMatIds = new();
        public readonly List<GpuDrivenLowResEntry> LowRes = new(32);
        public int Total2D;
        public int Streaming2D;
        public int ExclusiveStreaming2D;
        public int ManagedCount;
        public int ManagedByMinMipCount;
        public int ManagedByRequestedMipCount;
        public int BlindLowResCount;
        public int ExclusiveBlindLowResCount;
        public int DegradedCount;
        public long LoadedEstBytes;
        public long FullEstBytes;
        public string Error;

        public void RecordTexture(
            Texture2D tex,
            string owner,
            bool streamingActive,
            int blindMipThreshold,
            HashSet<int> standardTexIds,
            HashSet<int> quadTreeTexIds)
        {
            if (tex == null) return;
            int id = tex.GetInstanceID();
            if (!SeenTexIds.Add(id)) return;

            Total2D++;
            int w = tex.width;
            int h = tex.height;
            int mips = tex.mipmapCount;
            TextureFormat fmt = tex.format;
            long fullBytes = Estimate2DMipChainBytes(w, h, fmt, mips, 0);
            FullEstBytes += fullBytes;

            bool isStream = tex.streamingMipmaps && mips > 1;
            if (!isStream)
            {
                LoadedEstBytes += fullBytes;
                return;
            }

            Streaming2D++;
            bool alsoOnStd = standardTexIds != null && standardTexIds.Contains(id);
            bool onQuadTree = quadTreeTexIds != null && quadTreeTexIds.Contains(id);
            bool alsoExternallyTracked = alsoOnStd || onQuadTree;
            if (!alsoExternallyTracked) ExclusiveStreaming2D++;

            int loaded = tex.loadedMipmapLevel;
            int desired = tex.desiredMipmapLevel;
            int requested = tex.requestedMipmapLevel;
            int minMip = tex.minimumMipmapLevel;
            bool loadAll = ReadLoadAllMips(tex);
            LoadedEstBytes += Estimate2DMipChainBytes(w, h, fmt, mips, Math.Max(0, loaded));

            if (desired >= 0 && loaded > desired) DegradedCount++;

            bool explicitManaged = DiagHeuristics.IsTextureManagedByExplicitMip(requested, minMip, out bool byReq, out bool byMin);
            if (byReq) ManagedByRequestedMipCount++;
            if (byMin) ManagedByMinMipCount++;
            if (explicitManaged || loadAll) ManagedCount++;

            bool isBlind = DiagHeuristics.IsGpuDrivenTextureBlind(
                streamingActive,
                desired,
                requested,
                minMip,
                loadAll,
                blindMipThreshold);
            if (isBlind)
            {
                BlindLowResCount++;
                if (!alsoExternallyTracked) ExclusiveBlindLowResCount++;
            }

            if (streamingActive && (isBlind || (desired >= blindMipThreshold && loaded >= blindMipThreshold)))
            {
                LowRes.Add(new GpuDrivenLowResEntry
                {
                    Name = tex.name,
                    Width = w,
                    Height = h,
                    MipCount = mips,
                    LoadedMip = loaded,
                    DesiredMip = desired,
                    RequestedMip = requested,
                    MinMip = minMip,
                    LoadAllMips = loadAll,
                    AlsoOnStandardRenderer = alsoOnStd,
                    OnQuadTree = onQuadTree,
                    Owner = owner ?? string.Empty,
                    Score = (long)w * h * loaded
                });
            }
        }

        public void ScanMaterial(
            Material mat,
            string owner,
            bool streamingActive,
            int blindMipThreshold,
            HashSet<int> standardTexIds,
            HashSet<int> quadTreeTexIds,
            List<int> propIds,
            HashSet<int> seenArrayIds = null,
            List<Texture2DArray> arraysOut = null)
        {
            if (mat == null) return;
            if (!VisitedMatIds.Add(mat.GetInstanceID())) return;
            propIds.Clear();
            mat.GetTexturePropertyNameIDs(propIds);
            for (int p = 0; p < propIds.Count; p++)
            {
                Texture raw = mat.GetTexture(propIds[p]);
                if (raw == null) continue;
                if (raw.dimension == TextureDimension.Tex2D && raw is Texture2D tex2d)
                {
                    RecordTexture(tex2d, owner, streamingActive, blindMipThreshold, standardTexIds, quadTreeTexIds);
                }
                else if (arraysOut != null && raw.dimension == TextureDimension.Tex2DArray && raw is Texture2DArray arr)
                {
                    if (seenArrayIds == null || seenArrayIds.Add(arr.GetInstanceID()))
                    {
                        arraysOut.Add(arr);
                    }
                }
            }
        }

        public List<object> BuildTopLowRes(int topN)
        {
            LowRes.Sort((a, b) =>
            {
                int cmp = b.Score.CompareTo(a.Score);
                if (cmp != 0) return cmp;
                return b.DesiredMip.CompareTo(a.DesiredMip);
            });
            return LowRes.Take(topN).Select(x => (object)new
            {
                name = x.Name,
                width = x.Width,
                height = x.Height,
                mip_count = x.MipCount,
                loaded_mip = x.LoadedMip,
                desired_mip = x.DesiredMip,
                requested_mip = x.RequestedMip,
                min_mip = x.MinMip,
                load_all_mips = x.LoadAllMips,
                also_on_standard_renderer = x.AlsoOnStandardRenderer,
                on_quadtree = x.OnQuadTree,
                owner = x.Owner
            }).ToList();
        }
    }

    private static void ScanMaterialTex2DIds(Material mat, List<int> propIds, HashSet<int> outTexIds)
    {
        if (mat == null) return;
        propIds.Clear();
        mat.GetTexturePropertyNameIDs(propIds);
        for (int p = 0; p < propIds.Count; p++)
        {
            Texture raw = mat.GetTexture(propIds[p]);
            if (raw != null && raw.dimension == TextureDimension.Tex2D && raw is Texture2D tex)
            {
                outTexIds.Add(tex.GetInstanceID());
            }
        }
    }

    private static object InspectGpuDrivenRenderers(
        bool streamingActive,
        bool inRaid,
        bool isHeadless,
        bool isLoading,
        int topN,
        int blindMipThreshold,
        bool engineFixesMipActive,
        HashSet<int> quadTreeTexIds,
        List<string> anomalies,
        out HashSet<int> standardRendererTexIds,
        out HashSet<int> gpuiTexIds,
        out HashSet<int> windowsTexIds,
        out HashSet<int> impostorsTexIds)
    {
        int quadTree2DCount = quadTreeTexIds != null ? quadTreeTexIds.Count : 0;
        standardRendererTexIds = new HashSet<int>(1024);
        var mats = new List<Material>(8);
        var propIds = new List<int>(16);
        var visitedStdMatIds = new HashSet<int>(512);

        // 1. Active standard Unity Renderers (visible to Unity's TextureStreamingManager)
        try
        {
            Renderer[] renderers = UnityEngine.Object.FindObjectsByType<Renderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer rend = renderers[i];
                if (rend == null || !rend.enabled) continue;
                mats.Clear();
                rend.GetSharedMaterials(mats);
                for (int m = 0; m < mats.Count; m++)
                {
                    Material mat = mats[m];
                    if (mat == null) continue;
                    if (!visitedStdMatIds.Add(mat.GetInstanceID())) continue;
                    ScanMaterialTex2DIds(mat, propIds, standardRendererTexIds);
                }
            }
        }
        catch
        {
        }

        // Active Terrains (terrain layers + splatmaps + custom material template)
        try
        {
            Terrain[] terrains = Terrain.activeTerrains;
            if (terrains != null)
            {
                for (int i = 0; i < terrains.Length; i++)
                {
                    Terrain t = terrains[i];
                    if (t == null || !t.isActiveAndEnabled) continue;
                    if (t.materialTemplate != null && visitedStdMatIds.Add(t.materialTemplate.GetInstanceID()))
                    {
                        ScanMaterialTex2DIds(t.materialTemplate, propIds, standardRendererTexIds);
                    }
                    TerrainData td = t.terrainData;
                    if (td == null) continue;
                    TerrainLayer[] layers = td.terrainLayers;
                    if (layers != null)
                    {
                        for (int l = 0; l < layers.Length; l++)
                        {
                            TerrainLayer layer = layers[l];
                            if (layer == null) continue;
                            if (layer.diffuseTexture != null) standardRendererTexIds.Add(layer.diffuseTexture.GetInstanceID());
                            if (layer.normalMapTexture != null) standardRendererTexIds.Add(layer.normalMapTexture.GetInstanceID());
                            if (layer.maskMapTexture != null) standardRendererTexIds.Add(layer.maskMapTexture.GetInstanceID());
                        }
                    }
                    Texture2D[] splats = td.alphamapTextures;
                    if (splats != null)
                    {
                        for (int s = 0; s < splats.Length; s++)
                        {
                            if (splats[s] != null) standardRendererTexIds.Add(splats[s].GetInstanceID());
                        }
                    }
                }
            }
        }
        catch
        {
        }

        // 2. GPUInstancer (Graphics.DrawMeshInstancedIndirect)
        var gpuiAcc = new GpuDrivenSourceAccumulator();
        int gpuiManagers = 0;
        int gpuiPrototypes = 0;
        long gpuiInstances = 0;
        try
        {
            List<GPUInstancerManager> managers = GPUInstancerManager.activeManagerList;
            if (managers != null)
            {
                for (int i = 0; i < managers.Count; i++)
                {
                    GPUInstancerManager mgr = managers[i];
                    if (mgr == null || !mgr.isActiveAndEnabled || mgr.isCulled) continue;
                    gpuiManagers++;

                    List<GPUInstancerRuntimeData> rdList = mgr.runtimeDataList;
                    if (rdList == null) continue;
                    for (int r = 0; r < rdList.Count; r++)
                    {
                        GPUInstancerRuntimeData rd = rdList[r];
                        if (rd == null) continue;
                        gpuiPrototypes++;
                        if (rd.instanceCount <= 0) continue;
                        gpuiInstances += rd.instanceCount;

                        string owner = rd.prototype != null && !string.IsNullOrEmpty(rd.prototype.name)
                            ? rd.prototype.name
                            : mgr.name;

                        List<GPUInstancerPrototypeLOD> lods = rd.instanceLODs;
                        if (lods != null)
                        {
                            for (int l = 0; l < lods.Count; l++)
                            {
                                GPUInstancerPrototypeLOD lod = lods[l];
                                if (lod == null || lod.renderers == null) continue;
                                for (int gr = 0; gr < lod.renderers.Count; gr++)
                                {
                                    GPUInstancerRenderer grend = lod.renderers[gr];
                                    if (grend == null || grend.materials == null) continue;
                                    for (int m = 0; m < grend.materials.Count; m++)
                                    {
                                        gpuiAcc.ScanMaterial(grend.materials[m], owner, streamingActive, blindMipThreshold, standardRendererTexIds, quadTreeTexIds, propIds);
                                    }
                                }
                            }
                        }

                        if (rd.shadowCasterMaterial != null)
                        {
                            gpuiAcc.ScanMaterial(rd.shadowCasterMaterial, owner, streamingActive, blindMipThreshold, standardRendererTexIds, quadTreeTexIds, propIds);
                        }

                        if (rd.prototype is GPUInstancerDetailPrototype detailProto)
                        {
                            gpuiAcc.RecordTexture(detailProto.prototypeTexture, owner, streamingActive, blindMipThreshold, standardRendererTexIds, quadTreeTexIds);
                            gpuiAcc.RecordTexture(detailProto.bumpMap, owner, streamingActive, blindMipThreshold, standardRendererTexIds, quadTreeTexIds);
                            gpuiAcc.RecordTexture(detailProto.healthyDryNoiseTexture, owner, streamingActive, blindMipThreshold, standardRendererTexIds, quadTreeTexIds);
                            if (detailProto.textureDetailCustomMaterial != null)
                            {
                                gpuiAcc.ScanMaterial(detailProto.textureDetailCustomMaterial, owner, streamingActive, blindMipThreshold, standardRendererTexIds, quadTreeTexIds, propIds);
                            }
                        }

                        if (rd.prototype != null && rd.prototype.billboard != null)
                        {
                            GPUInstancerBillboard bb = rd.prototype.billboard;
                            gpuiAcc.RecordTexture(bb.albedoAtlasTexture, owner, streamingActive, blindMipThreshold, standardRendererTexIds, quadTreeTexIds);
                            gpuiAcc.RecordTexture(bb.normalAtlasTexture, owner, streamingActive, blindMipThreshold, standardRendererTexIds, quadTreeTexIds);
                            if (bb.customBillboardMaterial != null)
                            {
                                gpuiAcc.ScanMaterial(bb.customBillboardMaterial, owner, streamingActive, blindMipThreshold, standardRendererTexIds, quadTreeTexIds, propIds);
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            gpuiAcc.Error = ex.Message;
        }

        // 3. WindowsManager (CommandBuffer.DrawProceduralIndirect)
        var windowsAcc = new GpuDrivenSourceAccumulator();
        int windowsActiveCount = 0;
        int windowsInstanceCount = 0;
        var windowsArrays = new List<Texture2DArray>(2);
        var windowsArrayIds = new HashSet<int>();
        try
        {
            if (WindowsManager.InstanceIsActive() && WindowsManager.Instance != null)
            {
                WindowsManager wm = WindowsManager.Instance;
                windowsActiveCount = 1;
                windowsInstanceCount = (wm._instancesGeometry != null && wm._instancesGeometry._allTransforms != null)
                    ? wm._instancesGeometry._allTransforms.Count
                    : 0;

                if (windowsInstanceCount > 0)
                {
                    if (wm.WindowsMaterial != null)
                    {
                        windowsAcc.ScanMaterial(
                            wm.WindowsMaterial,
                            "WindowsManager.WindowsMaterial",
                            streamingActive,
                            blindMipThreshold,
                            standardRendererTexIds,
                            quadTreeTexIds,
                            propIds,
                            windowsArrayIds,
                            windowsArrays);
                    }

                    if (wm._commandBuffers != null)
                    {
                        foreach (CameraRenderData crd in wm._commandBuffers.Values)
                        {
                            if (crd != null && crd.WindowsMaterial != null)
                            {
                                windowsAcc.ScanMaterial(
                                    crd.WindowsMaterial,
                                    "WindowsManager.CameraRenderData",
                                    streamingActive,
                                    blindMipThreshold,
                                    standardRendererTexIds,
                                    quadTreeTexIds,
                                    propIds,
                                    windowsArrayIds,
                                    windowsArrays);
                            }
                        }
                    }

                    if (wm._requiredTexturesList != null)
                    {
                        for (int i = 0; i < wm._requiredTexturesList.Count; i++)
                        {
                            windowsAcc.RecordTexture(
                                wm._requiredTexturesList[i],
                                "WindowsManager._requiredTexturesList",
                                streamingActive,
                                blindMipThreshold,
                                standardRendererTexIds,
                                quadTreeTexIds);
                        }
                    }
                }

                if (wm._texture2DArray != null && windowsArrayIds.Add(wm._texture2DArray.GetInstanceID()))
                {
                    windowsArrays.Add(wm._texture2DArray);
                }
            }
        }
        catch (Exception ex)
        {
            windowsAcc.Error = ex.Message;
        }

        long windowsArrayEstBytes = 0;
        for (int i = 0; i < windowsArrays.Count; i++)
        {
            Texture2DArray a = windowsArrays[i];
            if (a != null)
                windowsArrayEstBytes += Estimate2DMipChainBytes(a.width, a.height, a.format, a.mipmapCount, 0) * Math.Max(1, a.depth);
        }

        // 4. EFT ImpostorsRenderer (CommandBuffer.DrawMeshInstancedIndirect)
        var impostorsAcc = new GpuDrivenSourceAccumulator();
        int impostorsActiveCount = 0;
        int impostorsElementCount = 0;
        int impostorsGroupCount = 0;
        bool impostorsHasRuntimeMat = false;
        var impostorArrays = new List<Texture2DArray>(4);
        var impostorArrayIds = new HashSet<int>();
        try
        {
            if (ImpostorsRenderer.Exist(out ImpostorsRenderer imp) && imp != null && imp.isActiveAndEnabled)
            {
                impostorsActiveCount = 1;
                impostorsElementCount = imp.ImpostorsToRenderCount;
                impostorsGroupCount = imp._groups?.Count ?? 0;

                ImpostorsDrawInstance drawInst = imp._drawInstance;
                Material runtimeMat = drawInst?._materialLoader?.Material;
                if (runtimeMat != null)
                {
                    impostorsHasRuntimeMat = true;
                    if (impostorsElementCount > 0)
                    {
                        impostorsAcc.ScanMaterial(
                            runtimeMat,
                            "ImpostorsRenderer.DrawInstance",
                            streamingActive,
                            blindMipThreshold,
                            standardRendererTexIds,
                            quadTreeTexIds,
                            propIds,
                            impostorArrayIds,
                            impostorArrays);
                    }
                }

                ImpostorsMaterialLoader.State loaderState = drawInst?._materialLoader?._state;
                if (loaderState != null)
                {
                    if (loaderState._array0 != null && impostorArrayIds.Add(loaderState._array0.GetInstanceID()))
                        impostorArrays.Add(loaderState._array0);
                    if (loaderState._array1 != null && impostorArrayIds.Add(loaderState._array1.GetInstanceID()))
                        impostorArrays.Add(loaderState._array1);
                }

                Material arrayMat = imp._impostorsArray != null ? imp._impostorsArray.ArrayMaterial : null;
                if (arrayMat != null && impostorsElementCount > 0)
                {
                    impostorsAcc.ScanMaterial(
                        arrayMat,
                        "AmplifyImpostorsArray.ArrayMaterial",
                        streamingActive,
                        blindMipThreshold,
                        standardRendererTexIds,
                        quadTreeTexIds,
                        propIds,
                        impostorArrayIds,
                        impostorArrays);
                }
            }
        }
        catch (Exception ex)
        {
            impostorsAcc.Error = ex.Message;
        }

        long impostorArrayEstBytes = 0;
        for (int i = 0; i < impostorArrays.Count; i++)
        {
            Texture2DArray a = impostorArrays[i];
            if (a != null)
                impostorArrayEstBytes += Estimate2DMipChainBytes(a.width, a.height, a.format, a.mipmapCount, 0) * Math.Max(1, a.depth);
        }

        if (DiagHeuristics.ShouldFlagGpuDrivenStreamingBlind(
            streamingActive,
            inRaid,
            isHeadless,
            isLoading,
            gpuiAcc.ExclusiveBlindLowResCount,
            impostorsAcc.ExclusiveBlindLowResCount,
            windowsAcc.ExclusiveBlindLowResCount,
            engineFixesMipActive,
            gpuiAcc.ManagedCount,
            impostorsAcc.ManagedCount,
            windowsAcc.ManagedCount))
        {
            anomalies.Add(
                $"GPU_DRIVEN_STREAMING_BLIND:gpui={gpuiAcc.ExclusiveBlindLowResCount},impostors={impostorsAcc.ExclusiveBlindLowResCount},windows={windowsAcc.ExclusiveBlindLowResCount}");
        }

        gpuiTexIds = gpuiAcc.SeenTexIds;
        windowsTexIds = windowsAcc.SeenTexIds;
        impostorsTexIds = impostorsAcc.SeenTexIds;

        return new
        {
            skipped_in_fast_mode = false,
            blind_mip_threshold = blindMipThreshold,
            standard_renderer_2d_count = standardRendererTexIds.Count,
            quadtree_2d_count = quadTree2DCount,
            gpu_instancer = new
            {
                active_count = gpuiManagers,
                prototype_count = gpuiPrototypes,
                instance_count = gpuiInstances,
                total_2d = gpuiAcc.Total2D,
                streaming_2d = gpuiAcc.Streaming2D,
                exclusive_streaming_2d = gpuiAcc.ExclusiveStreaming2D,
                managed_count = gpuiAcc.ManagedCount,
                managed_by_min_mip = gpuiAcc.ManagedByMinMipCount,
                managed_by_requested_mip = gpuiAcc.ManagedByRequestedMipCount,
                blind_low_res_count = gpuiAcc.BlindLowResCount,
                exclusive_blind_low_res_count = gpuiAcc.ExclusiveBlindLowResCount,
                degraded_count = gpuiAcc.DegradedCount,
                loaded_est_mb = Math.Round(gpuiAcc.LoadedEstBytes / BytesPerMb, 2),
                full_mip0_est_mb = Math.Round(gpuiAcc.FullEstBytes / BytesPerMb, 2),
                top_low_res = gpuiAcc.BuildTopLowRes(topN),
                error = gpuiAcc.Error
            },
            windows_manager = new
            {
                active_count = windowsActiveCount,
                instance_count = windowsInstanceCount,
                tex2d_array_count = windowsArrays.Count,
                tex2d_array_est_mb = Math.Round(windowsArrayEstBytes / BytesPerMb, 2),
                total_2d = windowsAcc.Total2D,
                streaming_2d = windowsAcc.Streaming2D,
                exclusive_streaming_2d = windowsAcc.ExclusiveStreaming2D,
                managed_count = windowsAcc.ManagedCount,
                managed_by_min_mip = windowsAcc.ManagedByMinMipCount,
                managed_by_requested_mip = windowsAcc.ManagedByRequestedMipCount,
                blind_low_res_count = windowsAcc.BlindLowResCount,
                exclusive_blind_low_res_count = windowsAcc.ExclusiveBlindLowResCount,
                degraded_count = windowsAcc.DegradedCount,
                loaded_est_mb = Math.Round(windowsAcc.LoadedEstBytes / BytesPerMb, 2),
                full_mip0_est_mb = Math.Round(windowsAcc.FullEstBytes / BytesPerMb, 2),
                top_low_res = windowsAcc.BuildTopLowRes(topN),
                error = windowsAcc.Error
            },
            impostors = new
            {
                active_count = impostorsActiveCount,
                impostor_count = impostorsElementCount,
                group_count = impostorsGroupCount,
                has_runtime_material = impostorsHasRuntimeMat,
                tex2d_array_count = impostorArrays.Count,
                tex2d_array_est_mb = Math.Round(impostorArrayEstBytes / BytesPerMb, 2),
                total_2d = impostorsAcc.Total2D,
                streaming_2d = impostorsAcc.Streaming2D,
                exclusive_streaming_2d = impostorsAcc.ExclusiveStreaming2D,
                managed_count = impostorsAcc.ManagedCount,
                managed_by_min_mip = impostorsAcc.ManagedByMinMipCount,
                managed_by_requested_mip = impostorsAcc.ManagedByRequestedMipCount,
                blind_low_res_count = impostorsAcc.BlindLowResCount,
                exclusive_blind_low_res_count = impostorsAcc.ExclusiveBlindLowResCount,
                degraded_count = impostorsAcc.DegradedCount,
                loaded_est_mb = Math.Round(impostorsAcc.LoadedEstBytes / BytesPerMb, 2),
                full_mip0_est_mb = Math.Round(impostorsAcc.FullEstBytes / BytesPerMb, 2),
                top_low_res = impostorsAcc.BuildTopLowRes(topN),
                error = impostorsAcc.Error
            }
        };
    }

    private struct LargeTexInfo
    {
        public string Name;
        public int Width;
        public int Height;
        public string Format;
        public int MipCount;
        public bool IsReadable;
        public long EstGpuBytes;
    }

    private static double GetBitsPerPixel(TextureFormat format)
    {
        return format switch
        {
            TextureFormat.DXT1 or TextureFormat.DXT1Crunched or TextureFormat.BC4 or TextureFormat.EAC_R or TextureFormat.EAC_R_SIGNED => 4.0,
            TextureFormat.DXT5 or TextureFormat.DXT5Crunched or TextureFormat.BC5 or TextureFormat.BC6H or TextureFormat.BC7
                or TextureFormat.Alpha8 or TextureFormat.R8 or TextureFormat.EAC_RG or TextureFormat.EAC_RG_SIGNED => 8.0,
            TextureFormat.RGB565 or TextureFormat.ARGB4444 or TextureFormat.RGBA4444 or TextureFormat.R16
                or TextureFormat.RHalf or TextureFormat.RG16 => 16.0,
            TextureFormat.RGB24 => 24.0,
            TextureFormat.RGBA32 or TextureFormat.ARGB32 or TextureFormat.BGRA32 or TextureFormat.RFloat
                or TextureFormat.RGHalf or TextureFormat.RG32 or TextureFormat.RGB9e5Float => 32.0,
            TextureFormat.RGBAHalf or TextureFormat.RGFloat or TextureFormat.RGBA64 => 64.0,
            TextureFormat.RGBAFloat => 128.0,
            _ => 8.0
        };
    }

    private static long Estimate2DMipChainBytes(int width, int height, TextureFormat format, int mipCount, int startMip = 0)
    {
        if (width <= 0 || height <= 0) return 0;
        double bpp = GetBitsPerPixel(format);
        int levels = Math.Max(1, mipCount);
        int s = Math.Clamp(startMip, 0, levels - 1);
        long total = 0;
        for (int m = s; m < levels; m++)
        {
            int w = Math.Max(1, width >> m);
            int h = Math.Max(1, height >> m);
            if (bpp <= 8.0 && (format == TextureFormat.DXT1 || format == TextureFormat.DXT5
                || format == TextureFormat.BC4 || format == TextureFormat.BC5
                || format == TextureFormat.BC6H || format == TextureFormat.BC7))
            {
                int bw = (w + 3) / 4;
                int bh = (h + 3) / 4;
                int blockBytes = (int)(bpp * 2.0); // 4 bpp -> 8 B/block, 8 bpp -> 16 B/block
                total += (long)bw * bh * blockBytes;
            }
            else
            {
                total += (long)Math.Ceiling(w * (double)h * bpp / 8.0);
            }
        }
        return total;
    }

    private static object InspectWorldTexturesFast(
        double currentTexMb,
        double nonStreamingMb,
        out double estimatedTotalGpuMb)
    {
        long rtEstBytes = 0;
        int createdRtCount = 0;
        RenderTexture[] sharedRts = RenderShadowsDomain.SharedRenderTexturesForBundle;
        if (sharedRts != null)
        {
            for (int i = 0; i < sharedRts.Length; i++)
            {
                RenderTexture rt = sharedRts[i];
                if (rt == null || !rt.IsCreated()) continue;
                createdRtCount++;
                rtEstBytes += UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(rt);
            }
        }

        double rtEstMb = Math.Round(rtEstBytes / BytesPerMb, 2);
        estimatedTotalGpuMb = Math.Round(currentTexMb + rtEstMb, 2);

        return new
        {
            world_textures_skipped_fast = true,
            skipped_in_fast_mode = true,
            streaming_texture_count = Texture.streamingTextureCount,
            non_streaming_texture_count = Texture.nonStreamingTextureCount,
            current_texture_mb = currentTexMb,
            non_streaming_mb = nonStreamingMb,
            render_texture_created_count = sharedRts != null ? createdRtCount : (int?)null,
            render_texture_est_mb = sharedRts != null ? rtEstMb : (double?)null
        };
    }

    private static object InspectWorldTextures(
        bool streamingActive,
        int topN,
        HashSet<int> standardRendererTexIds,
        HashSet<int> gpuiTexIds,
        HashSet<int> windowsTexIds,
        HashSet<int> impostorsTexIds,
        HashSet<int> quadTreeTexIds,
        out double estimatedTotalGpuMb)
    {
        Texture2D[] allTex = Resources.FindObjectsOfTypeAll<Texture2D>();
        int total2d = 0;
        int streaming2d = 0;
        int nonStreaming2d = 0;
        int readableNonStreaming2d = 0;
        int degradedCount = 0;
        int lowDesired512PlusCount = 0;
        int pinnedLoadAllCount = 0;
        long streamingLoadedEstBytes = 0;
        long streamingFullEstBytes = 0;
        long nonStreamingEstBytes = 0;
        long readableNonStreamingEstBytes = 0;

        var degraded = new List<DegradedTexInfo>(64);
        var lowDesired = new List<LowDesiredTexInfo>(64);
        var largeNonStream = new List<LargeTexInfo>(64);

        for (int i = 0; i < allTex.Length; i++)
        {
            Texture2D tex = allTex[i];
            if (tex == null) continue;

            total2d++;
            int w = tex.width;
            int h = tex.height;
            int mips = tex.mipmapCount;
            TextureFormat fmt = tex.format;

            if (tex.streamingMipmaps && mips > 1)
            {
                streaming2d++;
                bool loadAll = ReadLoadAllMips(tex);
                if (loadAll) pinnedLoadAllCount++;

                int loaded = tex.loadedMipmapLevel;
                int desired = tex.desiredMipmapLevel;
                streamingFullEstBytes += Estimate2DMipChainBytes(w, h, fmt, mips, 0);
                streamingLoadedEstBytes += Estimate2DMipChainBytes(w, h, fmt, mips, Math.Max(0, loaded));

                if (desired >= 0 && loaded > desired)
                {
                    degradedCount++;
                    long score = (long)w * h * (loaded - desired);
                    degraded.Add(new DegradedTexInfo
                    {
                        Name = tex.name,
                        Width = w,
                        Height = h,
                        MipCount = mips,
                        LoadedMip = loaded,
                        DesiredMip = desired,
                        RequestedMip = tex.requestedMipmapLevel,
                        MinMip = tex.minimumMipmapLevel,
                        LoadAllMips = loadAll,
                        Score = score
                    });
                }

                if (streamingActive && (w >= 512 || h >= 512) && desired >= 2 && loaded >= 2)
                {
                    lowDesired512PlusCount++;
                    int id = tex.GetInstanceID();
                    lowDesired.Add(new LowDesiredTexInfo
                    {
                        Name = tex.name,
                        Width = w,
                        Height = h,
                        MipCount = mips,
                        LoadedMip = loaded,
                        DesiredMip = desired,
                        RequestedMip = tex.requestedMipmapLevel,
                        MinMip = tex.minimumMipmapLevel,
                        LoadAllMips = loadAll,
                        OnStandardRenderer = standardRendererTexIds != null ? standardRendererTexIds.Contains(id) : (bool?)null,
                        OnGpuInstancer = gpuiTexIds != null ? gpuiTexIds.Contains(id) : (bool?)null,
                        OnWindows = windowsTexIds != null ? windowsTexIds.Contains(id) : (bool?)null,
                        OnImpostors = impostorsTexIds != null ? impostorsTexIds.Contains(id) : (bool?)null,
                        OnQuadTree = quadTreeTexIds != null && quadTreeTexIds.Contains(id),
                        Score = (long)w * h * loaded
                    });
                }
            }
            else
            {
                nonStreaming2d++;
                long estBytes = Estimate2DMipChainBytes(w, h, fmt, mips, 0);
                nonStreamingEstBytes += estBytes;
                bool isReadable = tex.isReadable;
                if (isReadable)
                {
                    readableNonStreaming2d++;
                    readableNonStreamingEstBytes += estBytes;
                }

                if (w >= 512 || h >= 512)
                {
                    largeNonStream.Add(new LargeTexInfo
                    {
                        Name = tex.name,
                        Width = w,
                        Height = h,
                        Format = fmt.ToString(),
                        MipCount = mips,
                        IsReadable = isReadable,
                        EstGpuBytes = estBytes
                    });
                }
            }
        }

        // Breakdown of non-Texture2D GPU resources included in Texture.nonStreamingTextureMemory
        Texture2DArray[] arrays = Resources.FindObjectsOfTypeAll<Texture2DArray>();
        long arrayEstBytes = 0;
        for (int i = 0; i < arrays.Length; i++)
        {
            Texture2DArray a = arrays[i];
            if (a == null) continue;
            arrayEstBytes += Estimate2DMipChainBytes(a.width, a.height, a.format, a.mipmapCount, 0) * Math.Max(1, a.depth);
        }

        Cubemap[] cubes = Resources.FindObjectsOfTypeAll<Cubemap>();
        long cubeEstBytes = 0;
        for (int i = 0; i < cubes.Length; i++)
        {
            Cubemap c = cubes[i];
            if (c == null) continue;
            cubeEstBytes += Estimate2DMipChainBytes(c.width, c.height, c.format, c.mipmapCount, 0) * 6L;
        }

        Texture3D[] tex3ds = Resources.FindObjectsOfTypeAll<Texture3D>();
        long tex3dEstBytes = 0;
        for (int i = 0; i < tex3ds.Length; i++)
        {
            Texture3D t3 = tex3ds[i];
            if (t3 == null) continue;
            double bpp = GetBitsPerPixel(t3.format);
            long baseBytes = (long)Math.Ceiling((double)t3.width * t3.height * Math.Max(1, t3.depth) * bpp / 8.0);
            tex3dEstBytes += t3.mipmapCount > 1 ? (long)(baseBytes * 1.143) : baseBytes;
        }

        RenderTexture[] rts = RenderShadowsDomain.SharedRenderTexturesForBundle
            ?? Resources.FindObjectsOfTypeAll<RenderTexture>();
        long rtEstBytes = 0;
        int createdRtCount = 0;
        for (int i = 0; i < rts.Length; i++)
        {
            RenderTexture rt = rts[i];
            if (rt == null || !rt.IsCreated()) continue;
            createdRtCount++;
            rtEstBytes += UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(rt);
        }

        degraded.Sort((a, b) => b.Score.CompareTo(a.Score));
        lowDesired.Sort((a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0) return cmp;
            return b.DesiredMip.CompareTo(a.DesiredMip);
        });
        largeNonStream.Sort((a, b) => b.EstGpuBytes.CompareTo(a.EstGpuBytes));

        var topDegraded = degraded.Take(topN).Select(x => new
        {
            name = x.Name,
            width = x.Width,
            height = x.Height,
            mip_count = x.MipCount,
            loaded_mip = x.LoadedMip,
            desired_mip = x.DesiredMip,
            requested_mip = x.RequestedMip,
            min_mip = x.MinMip,
            load_all_mips = x.LoadAllMips
        }).ToList();

        var topLowDesired = lowDesired.Take(topN).Select(x => new
        {
            name = x.Name,
            width = x.Width,
            height = x.Height,
            mip_count = x.MipCount,
            loaded_mip = x.LoadedMip,
            desired_mip = x.DesiredMip,
            requested_mip = x.RequestedMip,
            min_mip = x.MinMip,
            load_all_mips = x.LoadAllMips,
            on_standard_renderer = x.OnStandardRenderer,
            on_gpu_instancer = x.OnGpuInstancer,
            on_windows = x.OnWindows,
            on_impostors = x.OnImpostors,
            on_quadtree = x.OnQuadTree
        }).ToList();

        var topNonStreaming = largeNonStream.Take(topN).Select(x => new
        {
            name = x.Name,
            width = x.Width,
            height = x.Height,
            format = x.Format,
            mip_count = x.MipCount,
            is_readable = x.IsReadable,
            est_gpu_mb = Math.Round(x.EstGpuBytes / BytesPerMb, 2)
        }).ToList();

        estimatedTotalGpuMb = Math.Round(
            (streamingLoadedEstBytes + nonStreamingEstBytes + arrayEstBytes + cubeEstBytes + tex3dEstBytes + rtEstBytes) / BytesPerMb,
            2);

        return new
        {
            world_textures_skipped_fast = false,
            total_2d = total2d,
            streaming_2d = streaming2d,
            non_streaming_2d = nonStreaming2d,
            readable_non_streaming_2d_count = readableNonStreaming2d,
            readable_non_streaming_2d_est_mb = Math.Round(readableNonStreamingEstBytes / BytesPerMb, 2),
            streaming_loaded_est_mb = Math.Round(streamingLoadedEstBytes / BytesPerMb, 2),
            streaming_full_mip0_est_mb = Math.Round(streamingFullEstBytes / BytesPerMb, 2),
            non_streaming_2d_est_mb = Math.Round(nonStreamingEstBytes / BytesPerMb, 2),
            tex2d_array_count = arrays.Length,
            tex2d_array_est_mb = Math.Round(arrayEstBytes / BytesPerMb, 2),
            cubemap_count = cubes.Length,
            cubemap_est_mb = Math.Round(cubeEstBytes / BytesPerMb, 2),
            tex3d_count = tex3ds.Length,
            tex3d_est_mb = Math.Round(tex3dEstBytes / BytesPerMb, 2),
            render_texture_created_count = createdRtCount,
            render_texture_est_mb = Math.Round(rtEstBytes / BytesPerMb, 2),
            degraded_streaming_count = degradedCount,
            low_desired_512plus_count = lowDesired512PlusCount,
            pinned_load_all_mips_count = pinnedLoadAllCount,
            top_degraded = topDegraded,
            top_low_desired = topLowDesired,
            top_non_streaming_512plus = topNonStreaming
        };
    }

    private static object InspectTextureQuadTrees(
        bool streamingActive,
        bool fastMode,
        bool inRaid,
        bool isHeadless,
        bool isLoading,
        List<string> anomalies,
        HashSet<int> outTexIds)
    {
        int treeCount = 0;
        int invalidBoundsCount = 0;
        int explicitRequestCount = 0;
        int clearedRequestCount = 0;
        bool lockContended = false;

        try
        {
            object treesLock = TextureQuadTree._treesLock;
            if (treesLock != null && TextureQuadTree._trees != null)
            {
                bool lockTaken = false;
                try
                {
                    Monitor.TryEnter(treesLock, fastMode ? 0 : 10, ref lockTaken);
                    if (lockTaken)
                    {
                        treeCount = TextureQuadTree._trees.Count;
                        foreach (TextureQuadTree tree in TextureQuadTree._trees)
                        {
                            if (tree == null) continue;
                            if (tree.Bounds.width <= 0f || tree.Bounds.height <= 0f)
                                invalidBoundsCount++;
                            if (tree._texture != null)
                            {
                                outTexIds?.Add(tree._texture.GetInstanceID());
                                if (tree._texture.requestedMipmapLevel >= 0)
                                    explicitRequestCount++;
                                else
                                    clearedRequestCount++;
                            }
                        }
                    }
                    else
                    {
                        lockContended = true;
                    }
                }
                finally
                {
                    if (lockTaken)
                    {
                        Monitor.Exit(treesLock);
                    }
                }
            }
        }
        catch
        {
        }

        if (invalidBoundsCount > 0)
            anomalies.Add($"QUADTREE_INVALID_BOUNDS:{invalidBoundsCount}");

        Thread workerThread = TextureQuadTree._workThreads;
        bool workerAlive = workerThread != null && workerThread.IsAlive;
        bool ctsCancelled = TextureQuadTree._terminateToken.IsCancellationRequested;
        if (DiagHeuristics.ShouldFlagQuadTreeWorkerDead(
            streamingActive,
            inRaid,
            isHeadless,
            isLoading,
            lockContended,
            treeCount,
            workerAlive))
        {
            anomalies.Add("QUADTREE_WORKER_DEAD");
        }

        return new
        {
            lock_contended = lockContended,
            tree_count = treeCount,
            worker_alive = workerAlive,
            cts_cancelled = ctsCancelled,
            invalid_bounds_count = invalidBoundsCount,
            explicit_request_count = explicitRequestCount,
            cleared_request_count = clearedRequestCount
        };
    }

    private static T ReadStatic<T>(Type type, string memberName)
    {
        if (type == null) return default;
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        try
        {
            PropertyInfo pi = type.GetProperty(memberName, flags);
            if (pi != null)
            {
                object v = pi.GetValue(null);
                return v != null ? (T)v : default;
            }
            FieldInfo fi = type.GetField(memberName, flags);
            if (fi != null)
            {
                object v = fi.GetValue(null);
                return v != null ? (T)v : default;
            }
        }
        catch
        {
        }
        return default;
    }

    private static int ReadStaticCollectionCount(Type type, string fieldName)
    {
        if (type == null) return -1;
        try
        {
            FieldInfo fi = type.GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            object col = fi?.GetValue(null);
            if (col == null) return -1;
            PropertyInfo countPi = col.GetType().GetProperty("Count", BindingFlags.Public | BindingFlags.Instance);
            if (countPi != null)
                return (int)countPi.GetValue(col);
        }
        catch
        {
        }
        return -1;
    }
}
