using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Comfort.Common;
using EFT;
using EFT.CameraControl;
using EFT.Settings;
using EFT.Settings.Graphics;
using EFT.UI.Screens;
using EFT.Visual;
using OdtTelemetry.Core;
using OdtTelemetry.Shared.Analysis;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace OdtTelemetry.Domains;

/// <summary>
/// On-demand Texture Mipmap Streaming diagnostic snapshot ("mipstreaming") for auditing
/// Unity 6 streaming budgets/VRAM, DXGI oversubscription, 2 Hz rolling upload ring,
/// camera StreamingController biases, 1P weapon/hands mip levels, world Texture2D census,
/// and TextureQuadTree decal state.
/// </summary>
internal sealed class MipStreamingDomain : ITelemetryDomain
{
    private const double BytesPerMb = 1048576.0;

    private static volatile bool _loadAllMipsUnsupported;
    private static volatile bool _minimumMipUnsupported;
    private static ulong _prevUploadCount;
    private static float _prevUploadSampleAt = -1f;
    private static string _prevUploadSceneKey;
    private const int UploadRingCapacity = 120; // 60 s at 2 Hz, zero per-frame cost
    private static readonly MipUploadRingSample[] _uploadRing = new MipUploadRingSample[UploadRingCapacity];
    private static int _uploadRingWrite;
    private static int _uploadRingCount;
    private static string _lastRingSceneKey;
    private static bool _lastRingLoading;

    public string Name => "mipstreaming";

    public void Register(TelemetryRegistry registry)
    {
        registry.RegisterSnapshot("mipstreaming", SnapshotMipStreaming, "top", "include_all_1p", "fast");
    }

    public void OnTick2Hz(ref WorldScalars scalars)
    {
        string sceneKey = BuildUploadSceneKey(scalars.InRaid, scalars.InHideout);
        bool isLoading = !scalars.InRaid && !scalars.InHideout && SceneManager.sceneCount > 1;
        if (!string.Equals(sceneKey, _lastRingSceneKey, StringComparison.Ordinal) || isLoading != _lastRingLoading)
        {
            _uploadRingWrite = 0;
            _uploadRingCount = 0;
            _lastRingSceneKey = sceneKey;
            _lastRingLoading = isLoading;
        }
        _uploadRing[_uploadRingWrite] = new MipUploadRingSample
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

    private static bool ReadLoadAllMips(Texture2D tex)
    {
        if (_loadAllMipsUnsupported || tex == null) return false;
        try { return tex.loadAllMips; }
        catch
        {
            _loadAllMipsUnsupported = true;
            return false;
        }
    }

    private static int ReadMinimumMipmapLevel(Texture2D tex)
    {
        if (_minimumMipUnsupported || tex == null) return 0;
        try
        {
            return tex.minimumMipmapLevel;
        }
        catch
        {
            // Unity 6000.5.7f1 / EFT 1.3.5.1 strips Texture2D::get_minimumMipmapLevel_Injected.
            _minimumMipUnsupported = true;
            return 0;
        }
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
        bool inHideout = gw != null && gw.TryCast<HideoutGameWorld>() != null;
        bool isHeadless = RaidControlDomain.IsHeadlessRuntime();
        bool isLoading = IsGameLoadingState();

        // 1. Unity 6 QualitySettings & Texture streaming live state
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
        if (DiagHeuristics.ShouldFlagDiscardUnusedMipsOn(streamingActive, discardUnused, null, null))
            anomalies.Add("DISCARD_UNUSED_MIPS_ON");

        // 2. EFT graphics settings & active LevelSettings budgets
        int? eftTexQuality = null;
        bool? eftMipStreaming = GraphicsSettingsController.IsMipStreamingEnabled;
        int? eftMipBuf = null;
        int? eftMipIo = null;
        if (Singleton<SettingsManager>.Instantiated)
        {
            var grp = Singleton<SettingsManager>.Instance?.Graphics?.Settings;
            if (grp != null)
            {
                eftTexQuality = grp.TextureQuality.Value;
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

        // 3. Camera StreamingControllers
        var cameras = InspectCameras(streamingActive, isHeadless, expectedQualityBias, anomalies);

        // 4. First-person held weapon, attachments, hands, and watches texture audit
        object firstPersonInfo = InspectFirstPersonTextures(
            streamingActive,
            inRaid,
            inHideout,
            isHeadless,
            isLoading,
            globalMipLimit,
            expectedQualityBias,
            includeAll1p,
            anomalies);

        // 5. TextureQuadTree static deferred decal audit
        var quadTreeTexIds = new HashSet<int>();
        object quadTreeInfo = InspectTextureQuadTrees(
            streamingActive,
            inRaid,
            isHeadless,
            isLoading,
            anomalies,
            quadTreeTexIds);

        // 6. World Texture2D census (fastMode avoids full Resources.FindObjectsOfTypeAll<Texture2D>)
        object worldCensus = fastMode
            ? InspectWorldTexturesFast(currentTexMb, nonStreamingMb, out double estimatedTotalGpuMb)
            : InspectWorldTextures(streamingActive, topN, quadTreeTexIds, out estimatedTotalGpuMb);

        // 7. Real WDDM VRAM usage vs budget via DXGI 1.4 (when OdtHangWatch.dll is loaded)
        object dxgiVram = null;
        double? dormantNonstreamMb = null;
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
            dormantNonstreamMb = Math.Round(Math.Max(0.0, currentTexMb - localUsageMb), 2);
            if (localBudgetMb > 0.1 && localUsageMb >= localBudgetMb * 0.95)
            {
                anomalies.Add($"VRAM_OVERSUBSCRIBED:dxgi_usage={localUsageMb:F0}MB,dxgi_budget={localBudgetMb:F0}MB");
            }
        }
        else if (!isHeadless && gpuVramMb > 0 && estimatedTotalGpuMb >= gpuVramMb * 0.95)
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
            var ordered = new List<MipUploadRingSample>(_uploadRingCount);
            int start = _uploadRingCount < UploadRingCapacity ? 0 : _uploadRingWrite;
            for (int i = 0; i < _uploadRingCount; i++)
                ordered.Add(_uploadRing[(start + i) % UploadRingCapacity]);
            if (DiagHeuristics.TryComputeRollingUploadRate(ordered, nowRt, sceneKey, 10.0, out double r10, out _))
                uploadRate10s = r10;
            if (DiagHeuristics.TryComputeRollingUploadRate(ordered, nowRt, sceneKey, 60.0, out double r60, out ulong d60))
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

        double budgetMinusDesiredMb = Math.Round(budgetMb - desiredTexMb, 2);
        double dlssParamsMipBias = 0.0;
        try { dlssParamsMipBias = Math.Round(Shader.GetGlobalVector("_DLSSParams").x, 3); } catch { }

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
                dlss_params_mip_bias = dlssParamsMipBias,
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
            cameras,
            first_person = firstPersonInfo,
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
                var ag = Singleton<AbstractGame>.Instance;
                GameStatus status = ag.Status;
                if (status == GameStatus.Starting || status == GameStatus.Stopping || status == GameStatus.SoftStopping)
                    return true;
                // Fika.Headless stays on TimeHasComeScreenController during an active raid;
                // once HeadlessGame reaches GameStatus.Started it is no longer loading.
                if (status == GameStatus.Started && Il2CppSymbolResolver.IsHeadlessRuntime() && ag.TryCast<HideoutGame>() == null)
                    return false;
            }
        }
        catch { }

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
        catch { }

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

    private static List<object> InspectCameras(
        bool streamingActive,
        bool isHeadless,
        int expectedQualityBias,
        List<string> anomalies)
    {
        var list = new List<object>();
        var allCams = UnityEngine.Object.FindObjectsByType<Camera>(FindObjectsInactive.Include, FindObjectsSortMode.None);
        Camera mainCam = CameraManager.Exist && CameraManager.Instance != null ? CameraManager.Instance.Camera : null;
        Camera opticCam = CameraManager.Exist && CameraManager.Instance?.OpticCameraManager != null
            ? CameraManager.Instance.OpticCameraManager.Camera
            : null;
        IntPtr mainPtr = mainCam != null ? mainCam.Pointer : IntPtr.Zero;
        IntPtr opticPtr = opticCam != null ? opticCam.Pointer : IntPtr.Zero;
        bool usesDlss = false;
        try { if (CameraManager.Exist && CameraManager.Instance != null) usesDlss = CameraManager.Instance.UsesDLSSUpscaler(); } catch { }

        for (int i = 0; i < allCams.Length; i++)
        {
            Camera cam = allCams[i];
            if (cam == null) continue;
            StreamingController sc = cam.GetComponent<StreamingController>();
            bool isMain = mainPtr != IntPtr.Zero && cam.Pointer == mainPtr;
            bool isOptic = opticPtr != IntPtr.Zero && cam.Pointer == opticPtr;

            if (sc != null && isOptic
                && DiagHeuristics.IsOpticCameraOverbiased(streamingActive, isHeadless, sc.streamingMipmapBias, expectedQualityBias, false, null))
            {
                anomalies.Add($"OPTIC_CAMERA_OVERBIASED:{sc.streamingMipmapBias:F2}");
            }

            list.Add(new
            {
                name = cam.name,
                active = cam.gameObject.activeInHierarchy,
                enabled = cam.enabled,
                is_main = isMain,
                is_optic = isOptic,
                has_streaming_controller = sc != null,
                streaming_bias = sc != null ? Math.Round(sc.streamingMipmapBias, 3) : (double?)null,
                uses_dlss_upscaler = isMain ? usesDlss : (bool?)null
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
        bool includeAll,
        List<string> anomalies)
    {
        GameWorld world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        Player player = world != null ? world.MainPlayer : null;
        if (player == null) return new { player_present = false };

        bool playerAlive = true;
        bool isFirstPerson = true;
        string povName = null;
        try
        {
            if (player.HealthController != null) playerAlive = player.HealthController.IsAlive;
            EPointOfView pov = player.PointOfView;
            povName = pov.ToString();
            isFirstPerson = pov == EPointOfView.FirstPerson;
        }
        catch { }

        int expectedMaxMip = DiagHeuristics.ComputeFirstPersonMaxExpectedMip(false, globalMipLimit, expectedQualityBias);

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
        var propIds = new Il2CppSystem.Collections.Generic.List<int>();
        var allEntries = new List<object>();
        var blurredEntries = new List<object>();
        int totalCount = 0, streamingCount = 0, nonStreamingCount = 0, atMip0Count = 0, blurredCount = 0;

        void ScanRoot(GameObject root, string sourceLabel)
        {
            if (root == null) return;
            var renderers = root.GetComponentsInChildren<Renderer>(false);
            for (int r = 0; r < renderers.Length; r++)
            {
                Renderer rend = renderers[r];
                if (rend == null || !rend.enabled || !rend.gameObject.activeInHierarchy) continue;
                var mats = rend.sharedMaterials;
                if (mats == null) continue;

                for (int m = 0; m < mats.Length; m++)
                {
                    Material mat = mats[m];
                    if (mat == null) continue;

                    // Use the List<int> overload in Unity 6 / Il2CppInterop: parameterless
                    // Material.GetTexturePropertyNameIDs() throws MemberAccessException inside
                    // BlittableArrayWrapper.Unmarshal<int>() (abstract Il2CppArrayBase<int>), and
                    // Shader.GetPropertyType / Material.GetTexturePropertyNames icalls are stripped.
                    propIds.Clear();
                    try { mat.GetTexturePropertyNameIDs(propIds); }
                    catch { continue; }
                    int propCount = propIds.Count;
                    if (propCount == 0) continue;

                    for (int p = 0; p < propCount; p++)
                    {
                        Texture raw;
                        try { raw = mat.GetTexture(propIds[p]); }
                        catch { continue; }
                        if (raw == null || raw.dimension != TextureDimension.Tex2D) continue;
                        Texture2D tex = raw.TryCast<Texture2D>();
                        if (tex == null) continue;

                        int id = tex.GetInstanceID();
                        if (!seenIds.Add(id)) continue;

                        totalCount++;
                        bool isStream = tex.streamingMipmaps && tex.mipmapCount > 1;
                        if (isStream) streamingCount++;
                        else nonStreamingCount++;

                        int loaded = isStream ? tex.loadedMipmapLevel : 0;
                        int desired = isStream ? tex.desiredMipmapLevel : 0;
                        int requested = isStream ? tex.requestedMipmapLevel : -1;
                        int minMip = isStream ? ReadMinimumMipmapLevel(tex) : 0;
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
                ScanRoot(handsSkin.gameObject, "body_hands");
            if (body._watches != null)
                ScanRoot(body._watches.gameObject, "watches");
        }

        if (DiagHeuristics.ShouldFlagFirstPersonWeaponBlurred(
            streamingActive, inRaid, inHideout, isHeadless, isLoading, playerAlive, isFirstPerson, blurredCount))
        {
            anomalies.Add($"FIRST_PERSON_WEAPON_BLURRED:{blurredCount}");
        }

        return new
        {
            player_present = true,
            skipped = false,
            player_alive = playerAlive,
            point_of_view = povName,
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
        public int Width, Height, MipCount, LoadedMip, DesiredMip, RequestedMip, MinMip;
        public bool LoadAllMips;
        public long Score;
    }

    private struct LargeTexInfo
    {
        public string Name, Format;
        public int Width, Height, MipCount;
        public bool IsReadable;
        public long EstGpuBytes;
    }

    private static double GetBitsPerPixel(TextureFormat format) => format switch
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
                total += (long)bw * bh * (int)(bpp * 2.0);
            }
            else
            {
                total += (long)Math.Ceiling(w * (double)h * bpp / 8.0);
            }
        }
        return total;
    }

    private static object InspectWorldTexturesFast(double currentTexMb, double nonStreamingMb, out double estimatedTotalGpuMb)
    {
        long rtEstBytes = 0;
        int createdRtCount = 0;
        var sharedRts = ReplaySnapshotBundler.SharedRenderTexturesForBundle;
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
        HashSet<int> quadTreeTexIds,
        out double estimatedTotalGpuMb)
    {
        var allTex = Resources.FindObjectsOfTypeAll<Texture2D>();
        int total2d = 0, streaming2d = 0, nonStreaming2d = 0, readableNonStreaming2d = 0;
        int degradedCount = 0, lowDesired512PlusCount = 0, pinnedLoadAllCount = 0;
        int biased2dCount = 0;
        float minMipBias = float.PositiveInfinity, maxMipBias = float.NegativeInfinity;
        long streamingLoadedEstBytes = 0, streamingFullEstBytes = 0, nonStreamingEstBytes = 0, readableNonStreamingEstBytes = 0;

        var degraded = new List<DegradedTexInfo>(64);
        var largeNonStream = new List<LargeTexInfo>(64);

        for (int i = 0; i < allTex.Length; i++)
        {
            Texture2D tex = allTex[i];
            if (tex == null) continue;

            total2d++;
            float texMipBias = tex.mipMapBias;
            if (texMipBias != 0f)
            {
                biased2dCount++;
                if (texMipBias < minMipBias) minMipBias = texMipBias;
                if (texMipBias > maxMipBias) maxMipBias = texMipBias;
            }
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
                    degraded.Add(new DegradedTexInfo
                    {
                        Name = tex.name,
                        Width = w,
                        Height = h,
                        MipCount = mips,
                        LoadedMip = loaded,
                        DesiredMip = desired,
                        RequestedMip = tex.requestedMipmapLevel,
                        MinMip = ReadMinimumMipmapLevel(tex),
                        LoadAllMips = loadAll,
                        Score = (long)w * h * (loaded - desired)
                    });
                }

                if (streamingActive && (w >= 512 || h >= 512) && desired >= 2 && loaded >= 2)
                {
                    lowDesired512PlusCount++;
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

        var arrays = Resources.FindObjectsOfTypeAll<Texture2DArray>();
        long arrayEstBytes = 0;
        for (int i = 0; i < arrays.Length; i++)
        {
            var a = arrays[i];
            if (a != null) arrayEstBytes += Estimate2DMipChainBytes(a.width, a.height, a.format, a.mipmapCount, 0) * Math.Max(1, a.depth);
        }

        var cubes = Resources.FindObjectsOfTypeAll<Cubemap>();
        long cubeEstBytes = 0;
        for (int i = 0; i < cubes.Length; i++)
        {
            var c = cubes[i];
            if (c != null) cubeEstBytes += Estimate2DMipChainBytes(c.width, c.height, c.format, c.mipmapCount, 0) * 6L;
        }

        var rts = ReplaySnapshotBundler.SharedRenderTexturesForBundle ?? Resources.FindObjectsOfTypeAll<RenderTexture>();
        long rtEstBytes = 0;
        int createdRtCount = 0;
        for (int i = 0; i < rts.Length; i++)
        {
            var rt = rts[i];
            if (rt == null || !rt.IsCreated()) continue;
            createdRtCount++;
            rtEstBytes += UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(rt);
        }

        degraded.Sort((a, b) => b.Score.CompareTo(a.Score));
        largeNonStream.Sort((a, b) => b.EstGpuBytes.CompareTo(a.EstGpuBytes));

        estimatedTotalGpuMb = Math.Round(
            (streamingLoadedEstBytes + nonStreamingEstBytes + arrayEstBytes + cubeEstBytes + rtEstBytes) / BytesPerMb,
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
            render_texture_created_count = createdRtCount,
            render_texture_est_mb = Math.Round(rtEstBytes / BytesPerMb, 2),
            mip_map_bias = new
            {
                biased_count = biased2dCount,
                min = biased2dCount > 0 ? Math.Round(minMipBias, 3) : 0.0,
                max = biased2dCount > 0 ? Math.Round(maxMipBias, 3) : 0.0
            },
            degraded_streaming_count = degradedCount,
            low_desired_512plus_count = lowDesired512PlusCount,
            pinned_load_all_mips_count = pinnedLoadAllCount,
            quadtree_2d_count = quadTreeTexIds?.Count ?? 0,
            top_degraded = degraded.Take(topN).Select(x => new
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
            }).ToList(),
            top_non_streaming_512plus = largeNonStream.Take(topN).Select(x => new
            {
                name = x.Name,
                width = x.Width,
                height = x.Height,
                format = x.Format,
                mip_count = x.MipCount,
                is_readable = x.IsReadable,
                est_gpu_mb = Math.Round(x.EstGpuBytes / BytesPerMb, 2)
            }).ToList()
        };
    }

    private static object InspectTextureQuadTrees(
        bool streamingActive,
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
            var treesLock = TextureQuadTree._treesLock;
            var trees = TextureQuadTree._trees;
            if (treesLock != null && trees != null)
            {
                bool lockTaken = false;
                try
                {
                    Il2CppSystem.Threading.Monitor.TryEnter(treesLock, 0, ref lockTaken);
                    if (lockTaken)
                    {
                        treeCount = trees.Count;
                        foreach (TextureQuadTree tree in trees)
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
                    if (lockTaken) Il2CppSystem.Threading.Monitor.Exit(treesLock);
                }
            }
        }
        catch { }

        if (invalidBoundsCount > 0)
            anomalies.Add($"QUADTREE_INVALID_BOUNDS:{invalidBoundsCount}");

        bool workerAlive = false;
        bool ctsCancelled = false;
        try
        {
            var workerThread = TextureQuadTree._workThreads;
            workerAlive = workerThread != null && workerThread.IsAlive;
            ctsCancelled = TextureQuadTree._terminateToken.IsCancellationRequested;
        }
        catch { }

        if (DiagHeuristics.ShouldFlagQuadTreeWorkerDead(
            streamingActive, inRaid, isHeadless, isLoading, lockContended, treeCount, workerAlive))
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
}
