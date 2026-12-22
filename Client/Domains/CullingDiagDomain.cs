using System;
using System.Collections.Generic;
using System.Linq;
using Comfort.Common;
using EFT;
using EFT.CameraControl;
using GPUInstancer;
using Koenigz.PerfectCulling;
using Koenigz.PerfectCulling.EFT;
using OdtTelemetry.Core;
using OdtTelemetry.Shared.Analysis;
using RenderStackStructure.HiZGpuCullingStructure;
using UnityEngine;

namespace OdtTelemetry.Domains;

/// <summary>
/// On-demand culling and LOD diagnostic snapshot ("culling") auditing PerfectCulling
/// cross-scene sampler/groups, ScreenDistanceSwitcher baked proxies, DisablerCullingObject,
/// active LODGroup/GPUI LOD bias parity, and EFT 1.3.5.1 RenderStack HiZGpuCulling.
/// Zero per-frame or 2 Hz cost.
/// </summary>
internal sealed class CullingDiagDomain : ITelemetryDomain
{
    public string Name => "culling";

    public void Register(TelemetryRegistry registry)
    {
        registry.RegisterSnapshot("culling", SnapshotCulling, "top", "fast");
    }

    public void OnTick2Hz(ref WorldScalars scalars)
    {
        // Purely on-demand snapshot; zero per-frame or 2 Hz overhead.
    }

    public void OnShutdown()
    {
    }

    private static object SnapshotCulling(Dictionary<string, string> query)
    {
        int topN = 20;
        if (query != null && query.TryGetValue("top", out string topStr) && int.TryParse(topStr, out int parsedTop))
        {
            topN = Math.Clamp(parsedTop, 1, 100);
        }

        bool fastMode = query != null
            && query.TryGetValue("fast", out string fastVal)
            && (string.Equals(fastVal, "true", StringComparison.OrdinalIgnoreCase) || fastVal == "1");

        var anomalies = new List<string>();

        GameWorld gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        bool inRaid = RaidControlDomain.IsGameWorldInRaid(gw);
        bool isHeadless = RaidControlDomain.IsHeadlessRuntime();

        Camera mainCam = CameraManager.Exist && CameraManager.Instance != null ? CameraManager.Instance.Camera : Camera.main;
        Vector3 refPos = Vector3.zero;
        try
        {
            if (mainCam != null) refPos = mainCam.transform.position;
            else if (gw != null && gw.MainPlayer != null && gw.MainPlayer.PlayerBones != null && gw.MainPlayer.Transform != null)
                refPos = gw.MainPlayer.Position;
        }
        catch { refPos = Vector3.zero; }

        float qualityLodBias = QualitySettings.lodBias;

        object perfectCulling = InspectPerfectCulling(inRaid, isHeadless, qualityLodBias, anomalies);
        object screenSwitchers = InspectScreenDistanceSwitchers(inRaid, isHeadless, refPos, topN, anomalies);
        object lodGroups = InspectLodGroups(mainCam, qualityLodBias, fastMode, anomalies);
        object disablerCulling = InspectDisablerCullingObjects(inRaid, isHeadless, mainCam, gw?.MainPlayer, fastMode, topN, anomalies);
        object hizGpuCulling = InspectHiZGpuCulling(allowSceneScan: !fastMode);

        return new
        {
            timestamp_utc = DateTime.UtcNow.ToString("O"),
            frame = Time.frameCount,
            in_raid = inRaid,
            is_headless = isHeadless,
            fast_mode = fastMode,
            anomaly_count = anomalies.Count,
            anomalies,
            perfect_culling = perfectCulling,
            screen_distance_switchers = screenSwitchers,
            lod_groups = lodGroups,
            disabler_culling_objects = disablerCulling,
            hiz_gpu_culling = hizGpuCulling
        };
    }

    private static object InspectHiZGpuCulling(bool allowSceneScan)
    {
        try
        {
            var stack = RenderStackDomain.TryGetPrimaryRenderStack(allowSceneScan);
            var hiz = RenderStackDomain.FindFeature<HiZGpuCulling>(stack);
            if (hiz == null)
            {
                return new { present = false };
            }

            var rendererRows = new List<object>();
            var dict = hiz._renderers;
            if (dict != null)
            {
                foreach (var kv in dict)
                {
                    var r = kv.Value;
                    if (r == null) continue;
                    rendererRows.Add(new
                    {
                        camera_type = kv.Key.ToString(),
                        is_alive = r.IsAlive,
                        recorded = r._recorded,
                        size_dirty = r._sizeDirty,
                        disposed = r._disposed,
                        requests_count = r._requests != null ? r._requests.Count : 0,
                        custom_requests_count = r._customRequests != null ? r._customRequests.Count : 0
                    });
                }
            }

            return new
            {
                present = true,
                has_pyramid_compute = hiz.PyramidCompute != null,
                has_culling_compute = hiz.CullingCompute != null,
                renderer_count = rendererRows.Count,
                renderers = rendererRows
            };
        }
        catch (Exception ex)
        {
            return new { present = false, error = ex.Message };
        }
    }

    private static object InspectDisablerCullingObjects(
        bool inRaid,
        bool isHeadless,
        Camera mainCam,
        Player mainPlayer,
        bool fastMode,
        int topN,
        List<string> anomalies)
    {
        int total = 0, enabledCount = 0, hasEnteredCount = 0, lockedCount = 0;
        var activeRows = new List<object>();
        double? camToPlayerDistM = null;
        try
        {
            if (mainCam != null && mainPlayer != null && mainPlayer.Transform != null)
                camToPlayerDistM = Math.Round(Vector3.Distance(mainCam.transform.position, mainPlayer.Position), 2);
        }
        catch { }

        try
        {
            if (!fastMode)
            {
                var dcos = UnityEngine.Object.FindObjectsByType<DisablerCullingObject>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
                for (int i = 0; i < dcos.Length; i++)
                {
                    var dco = dcos[i];
                    if (dco == null) continue;
                    total++;
                    if (dco.enabled) enabledCount++;
                    bool hasEntered = dco.HasEntered;
                    bool locked = dco._lockState;
                    if (hasEntered) hasEnteredCount++;
                    if (locked) lockedCount++;
                    if ((hasEntered || locked) && activeRows.Count < topN)
                    {
                        activeRows.Add(new
                        {
                            name = dco.name,
                            enabled = dco.enabled,
                            has_entered = hasEntered,
                            locked,
                            entered_colliders = dco._enteredColliders?.Count ?? 0,
                            components_to_turn_off = dco._componentsToTurnOff?.Count ?? 0
                        });
                    }
                }
            }
        }
        catch { }

        if (inRaid && !isHeadless && lockedCount > 0 && camToPlayerDistM.HasValue && camToPlayerDistM.Value > 5.0)
        {
            anomalies.Add($"DISABLER_CULLING_LOCKED_MISMATCH:locked={lockedCount},cam_to_player={camToPlayerDistM.Value:F1}m");
        }

        return new
        {
            total,
            enabled_count = enabledCount,
            has_entered_count = hasEnteredCount,
            locked_count = lockedCount,
            cam_to_player_dist_m = camToPlayerDistM,
            skipped_in_fast_mode = fastMode,
            active_or_locked = activeRows
        };
    }

    private static object InspectPerfectCulling(bool inRaid, bool isHeadless, float qualityLodBias, List<string> anomalies)
    {
        bool samplerExists = false;
        bool adaptiveGridReady = false;
        bool isUpdating = false;
        bool jobInFlight = false;
        bool cellLockContended = false;
        int crossGroupsLockContended = 0;
        bool disableWorkThread = false;
        bool disableSampling = false;
        float? samplerLodBias = null;
        int? cullingCellId = null;
        bool? activeCellNull = null;
        int numOverlapCells = 0;
        int? snapAllowedCount = null;
        int? snapInsideCount = null;
        float gridQueryRadius = 0f;
        int? recomputeMs = null;
        var crossGroupRows = new List<object>();

        try
        {
            samplerExists = PerfectCullingCrossSceneSampler.Exists;
            var sampler = samplerExists ? PerfectCullingCrossSceneSampler.Instance : null;
            var adaptiveGrid = PerfectCullingAdaptiveGrid.Instance;
            adaptiveGridReady = adaptiveGrid != null && adaptiveGrid.RuntimeBVH != null;
            isUpdating = sampler != null && sampler.IsUpdatingVisibility;
            // Passive snapshot: check IsCompleted only, never call .Complete().
            jobInFlight = sampler != null && !sampler._recomputeVisibilityJobHandle.IsCompleted;
            disableWorkThread = PerfectCullingCrossSceneSampler.disableWorkThread;
            disableSampling = PerfectCullingCrossSceneSampler.disableSampling;
            gridQueryRadius = PerfectCullingCrossSceneSampler.GRID_QUERY_RADIUS;

            if (inRaid && !isHeadless && samplerExists && adaptiveGridReady)
            {
                samplerLodBias = PerfectCullingCrossSceneSampler._lodBias;
                cullingCellId = PerfectCullingCrossSceneSampler._cullingCellId;
                recomputeMs = PerfectCullingCrossSceneSampler._recomputeVisibilityJobTimeMs;

                var cellLock = PerfectCullingCrossSceneSampler.kSetCullingCellLock;
                if (cellLock != null)
                {
                    bool lockTaken = false;
                    try
                    {
                        Il2CppSystem.Threading.Monitor.TryEnter(cellLock, 0, ref lockTaken);
                        if (lockTaken) activeCellNull = PerfectCullingCrossSceneSampler._activeCell == null;
                        else cellLockContended = true;
                    }
                    finally
                    {
                        if (lockTaken) Il2CppSystem.Threading.Monitor.Exit(cellLock);
                    }
                }

                if (!jobInFlight)
                {
                    int rawOverlap = PerfectCullingCrossSceneSampler._numOverlapCells;
                    numOverlapCells = rawOverlap > 0 ? rawOverlap : 0;

                    int allowed = 0;
                    var snapAllowedArr = PerfectCullingCrossSceneSampler.kTempOverlapSnapAllowed;
                    if (snapAllowedArr != null && numOverlapCells > 0)
                    {
                        int n = Math.Min(numOverlapCells, snapAllowedArr.Length);
                        for (int i = 0; i < n; i++)
                            if (snapAllowedArr[i]) allowed++;
                    }
                    snapAllowedCount = allowed;

                    int inside = 0;
                    var snapInsideArr = PerfectCullingCrossSceneSampler._snapTestInsideFlag;
                    if (snapInsideArr != null && numOverlapCells > 0)
                    {
                        int n = Math.Min(numOverlapCells, snapInsideArr.Length);
                        for (int i = 0; i < n; i++)
                            if (snapInsideArr[i]) inside++;
                    }
                    snapInsideCount = inside;
                }
            }

            var allCrossGroups = PerfectCullingCrossSceneGroup.AllCrossGroups;
            if (allCrossGroups != null)
            {
                for (int i = 0; i < allCrossGroups.Count; i++)
                {
                    var grp = allCrossGroups[i];
                    if (grp == null) continue;

                    bool grpContended = false;
                    int? queueActivate = null;
                    int? queueDeactivate = null;
                    int? switchStatsOn = null;
                    int? switchStatsOff = null;
                    bool? isReady = null;

                    var qLock = grp.lockUpdateVisibilityQueues;
                    if (qLock != null)
                    {
                        bool lockTaken = false;
                        try
                        {
                            Il2CppSystem.Threading.Monitor.TryEnter(qLock, 0, ref lockTaken);
                            if (lockTaken)
                            {
                                var switchStats = grp.SwitchStats;
                                queueActivate = grp._queueActivate != null ? grp._queueActivate.Count : 0;
                                queueDeactivate = grp._queueDeactivate != null ? grp._queueDeactivate.Count : 0;
                                switchStatsOn = switchStats.Item1;
                                switchStatsOff = switchStats.Item2;
                                isReady = grp.IsCullingReady;
                            }
                            else
                            {
                                grpContended = true;
                                crossGroupsLockContended++;
                            }
                        }
                        finally
                        {
                            if (lockTaken) Il2CppSystem.Threading.Monitor.Exit(qLock);
                        }
                    }

                    crossGroupRows.Add(new
                    {
                        name = grp.name,
                        scene = grp.gameObject != null && grp.gameObject.scene.IsValid() ? grp.gameObject.scene.name : null,
                        disable_on_runtime = grp.disableOnRuntime,
                        bake_group_count = grp.bakeGroups != null ? grp.bakeGroups.Length : 0,
                        lock_contended = grpContended,
                        queue_activate = queueActivate,
                        queue_deactivate = queueDeactivate,
                        switch_stats_on = switchStatsOn,
                        switch_stats_off = switchStatsOff,
                        is_ready = isReady
                    });
                }
            }
        }
        catch { }

        if (DiagHeuristics.ShouldFlagPerfectCullingActiveCellNull(
            inRaid, isHeadless, samplerExists, adaptiveGridReady, isUpdating, cellLockContended, activeCellNull))
            anomalies.Add("PERFECT_CULLING_ACTIVE_CELL_NULL");

        if (DiagHeuristics.ShouldFlagPerfectCullingAllSnapRaysBlocked(
            inRaid, isHeadless, samplerExists, adaptiveGridReady, jobInFlight, numOverlapCells, snapAllowedCount))
            anomalies.Add("PERFECT_CULLING_ALL_SNAP_RAYS_BLOCKED");

        if (samplerLodBias.HasValue && DiagHeuristics.ShouldFlagPerfectCullingLodBiasDesync(
            inRaid, isHeadless, samplerExists, adaptiveGridReady, samplerLodBias.Value, qualityLodBias))
            anomalies.Add("PERFECT_CULLING_LOD_BIAS_DESYNC");

        return new
        {
            sampler_exists = samplerExists,
            adaptive_grid_ready = adaptiveGridReady,
            is_updating = isUpdating,
            job_in_flight = jobInFlight,
            cell_lock_contended = cellLockContended,
            cross_groups_lock_contended = crossGroupsLockContended,
            disable_work_thread = disableWorkThread,
            disable_sampling = disableSampling,
            sampler_lod_bias = samplerLodBias.HasValue ? Math.Round(samplerLodBias.Value, 4) : (double?)null,
            quality_lod_bias = Math.Round(qualityLodBias, 4),
            culling_cell_id = cullingCellId,
            active_cell_null = activeCellNull,
            num_overlap_cells = numOverlapCells,
            snap_allowed_count = snapAllowedCount,
            snap_inside_count = snapInsideCount,
            grid_query_radius = Math.Round(gridQueryRadius, 3),
            recompute_ms = recomputeMs,
            cross_group_count = crossGroupRows.Count,
            cross_groups = crossGroupRows
        };
    }

    private struct SwitcherProxyEntry
    {
        public string Name;
        public float DistM, RuntimeSize, SwitchHeight;
        public bool IsBakedVisible, IsAutocullVisible;
        public int ActiveProxyRenderers, TotalProxyRenderers, HiddenBakeGroups;
    }

    private static object InspectScreenDistanceSwitchers(bool inRaid, bool isHeadless, Vector3 refPos, int topN, List<string> anomalies)
    {
        bool allowRuntimeUpdate = false;
        int total = 0, enabledCount = 0, bakedVisibleCount = 0, autocullVisibleCount = 0;
        int showingProxyCount = 0, proxyMissingRenderersCount = 0;
        var showingEntries = new List<SwitcherProxyEntry>(32);

        try
        {
            allowRuntimeUpdate = ScreenDistanceSwitcher.AllowRuntimeUpdate;
            var allSwitchers = ScreenDistanceSwitcher.AllSwitchers;
            if (allSwitchers != null)
            {
                for (int i = 0; i < allSwitchers.Count; i++)
                {
                    var sw = allSwitchers[i];
                    if (sw == null) continue;

                    total++;
                    bool isEnabled = sw._enableSwitch;
                    bool isComponentActive = sw.gameObject.activeInHierarchy && sw.enabled;
                    if (isEnabled) enabledCount++;
                    if (sw.IsBakedAutocullVisible) bakedVisibleCount++;
                    if (sw.IsAutocullVisible) autocullVisibleCount++;

                    if (sw.IsVisible)
                    {
                        showingProxyCount++;
                        int totalProxy = 0, activeProxy = 0;
                        var rts = sw._runtimeRenderers;
                        if (rts != null)
                        {
                            totalProxy = rts.Length;
                            for (int r = 0; r < rts.Length; r++)
                            {
                                var rend = rts[r];
                                if (rend != null && rend.enabled && rend.gameObject.activeInHierarchy)
                                    activeProxy++;
                            }
                        }

                        if (isComponentActive && isEnabled && activeProxy == 0)
                            proxyMissingRenderersCount++;

                        int hiddenBakeGroups = 0;
                        var delegates = sw._runtimeDelegates;
                        if (delegates != null)
                        {
                            for (int d = 0; d < delegates.Length; d++)
                            {
                                var del = delegates[d];
                                if (del == null || del.TryCast<BakedLodContent>() != null) continue;
                                var content = del.TryCast<PerfectCullingCrossSceneContent>();
                                if (content != null && content.RuntimeCullingGroup != null && content._bakeGroups != null)
                                {
                                    for (int b = 0; b < content._bakeGroups.Length; b++)
                                    {
                                        var bg = content._bakeGroups[b];
                                        if (bg != null
                                            && bg.groupType != PerfectCullingBakeGroup.GroupType.BakedLod
                                            && bg.renderers != null
                                            && bg.renderers.Length > 0)
                                        {
                                            hiddenBakeGroups++;
                                        }
                                    }
                                }
                            }
                        }

                        showingEntries.Add(new SwitcherProxyEntry
                        {
                            Name = sw.name,
                            DistM = Vector3.Distance(refPos, sw.RuntimeCenter),
                            RuntimeSize = sw.RuntimeSize,
                            SwitchHeight = sw.RuntimeRelativeScreenSwitchHeight,
                            IsBakedVisible = sw.IsBakedAutocullVisible,
                            IsAutocullVisible = sw.IsAutocullVisible,
                            ActiveProxyRenderers = activeProxy,
                            TotalProxyRenderers = totalProxy,
                            HiddenBakeGroups = hiddenBakeGroups
                        });
                    }
                }
            }
        }
        catch { }

        if (inRaid && !isHeadless && proxyMissingRenderersCount > 0)
            anomalies.Add("SCREEN_SWITCHER_MISSING_PROXY");

        showingEntries.Sort((a, b) => a.DistM.CompareTo(b.DistM));
        return new
        {
            allow_runtime_update = allowRuntimeUpdate,
            total,
            enabled_count = enabledCount,
            baked_visible_count = bakedVisibleCount,
            autocull_visible_count = autocullVisibleCount,
            showing_proxy_count = showingProxyCount,
            proxy_missing_renderers_count = proxyMissingRenderersCount,
            nearest_showing_proxy = showingEntries.Take(topN).Select(x => new
            {
                name = x.Name,
                dist_m = Math.Round(x.DistM, 2),
                runtime_size = Math.Round(x.RuntimeSize, 2),
                switch_height = Math.Round(x.SwitchHeight, 5),
                is_baked_visible = x.IsBakedVisible,
                is_autocull_visible = x.IsAutocullVisible,
                active_proxy_renderers = x.ActiveProxyRenderers,
                total_proxy_renderers = x.TotalProxyRenderers,
                hidden_bake_groups = x.HiddenBakeGroups
            }).ToList()
        };
    }

    private static object InspectLodGroups(Camera mainCam, float qualityLodBias, bool fastMode, List<string> anomalies)
    {
        int maxLodLevel = QualitySettings.maximumLODLevel;
        double? camLodBiasFactor = null;
        try
        {
            CameraLodBiasController ctrl = null;
            if (CameraManager.Exist && CameraManager.Instance != null)
            {
                ctrl = CameraManager.Instance.TryCast<CameraManagerRs>()?._cameraLodBiasController
                    ?? CameraManager.Instance.TryCast<CameraManagerMono>()?._cameraLodBiasController;
            }
            if (ctrl == null && mainCam != null) ctrl = mainCam.GetComponent<CameraLodBiasController>();
            if (ctrl != null) camLodBiasFactor = Math.Round(ctrl.LodBiasFactor, 4);
        }
        catch { }

        int? totalActive = null;
        int? lod7PlusCount = null;
        if (!fastMode)
        {
            try
            {
                var activeLods = UnityEngine.Object.FindObjectsByType<LODGroup>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
                int count = 0, sevenPlus = 0;
                for (int i = 0; i < activeLods.Length; i++)
                {
                    var lg = activeLods[i];
                    if (lg == null) continue;
                    count++;
                    if (lg.lodCount >= 7) sevenPlus++;
                }
                totalActive = count;
                lod7PlusCount = sevenPlus;
            }
            catch { }
        }

        int gpuiPrototypes = 0, gpuiLodBiasMismatchCount = 0;
        try
        {
            var managers = GPUInstancerManager.activeManagerList;
            if (managers != null)
            {
                for (int i = 0; i < managers.Count; i++)
                {
                    var mgr = managers[i];
                    if (mgr == null || !mgr.isActiveAndEnabled) continue;
                    var rdList = mgr.runtimeDataList;
                    if (rdList == null) continue;
                    for (int r = 0; r < rdList.Count; r++)
                    {
                        var rd = rdList[r];
                        if (rd == null) continue;
                        gpuiPrototypes++;
                        if (rd.lodBiasApplied > 0f && Math.Abs(rd.lodBiasApplied - qualityLodBias) > 0.01f)
                            gpuiLodBiasMismatchCount++;
                    }
                }
            }
        }
        catch { }

        if (gpuiLodBiasMismatchCount > 0) anomalies.Add("GPU_INSTANCER_LOD_BIAS_DESYNC");

        return new
        {
            quality_lod_bias = Math.Round(qualityLodBias, 4),
            maximum_lod_level = maxLodLevel,
            camera_lod_bias_factor = camLodBiasFactor,
            total_active = totalActive,
            lod_7plus_count = lod7PlusCount,
            gpu_instancer_prototypes = gpuiPrototypes,
            gpu_instancer_lod_bias_mismatch_count = gpuiLodBiasMismatchCount
        };
    }
}
