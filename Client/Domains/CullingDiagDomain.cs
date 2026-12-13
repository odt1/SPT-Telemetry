using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using BepInEx.Bootstrap;
using Comfort.Common;
using EFT;
using EFT.CameraControl;
using GPUInstancer;
using Koenigz.PerfectCulling;
using Koenigz.PerfectCulling.EFT;
using OdtTelemetry.Core;
using OdtTelemetry.Shared.Analysis;
using UnityEngine;

namespace OdtTelemetry.Domains;

/// <summary>
/// On-demand culling and LOD diagnostic snapshot ("culling") auditing PerfectCulling
/// cross-scene sampler/groups, ScreenDistanceSwitcher baked proxies, active LODGroup/GPUI
/// LOD bias parity, and EngineFixes culling subsystem state. Zero per-frame or 2 Hz cost.
/// </summary>
internal sealed class CullingDiagDomain : ITelemetryDomain
{
    public string Name => "culling";

    public void Register(TelemetryRegistry registry)
    {
        registry.RegisterSnapshot("culling", SnapshotCulling);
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
        var infoNotes = new List<string>();

        GameWorld gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        bool inRaid = RaidControlDomain.IsGameWorldInRaid(gw);
        bool isHeadless = RaidControlDomain.IsHeadlessRuntime();

        Camera mainCam = CameraManager.Exist && CameraManager.Instance != null ? CameraManager.Instance.Camera : Camera.main;
        Vector3 refPos = Vector3.zero;
        try
        {
            if (mainCam != null)
            {
                refPos = mainCam.transform.position;
            }
            else if (gw != null && gw.MainPlayer != null && gw.MainPlayer.PlayerBones != null && gw.MainPlayer.Transform != null)
            {
                refPos = gw.MainPlayer.Position;
            }
        }
        catch
        {
            refPos = Vector3.zero;
        }

        float qualityLodBias = QualitySettings.lodBias;

        object perfectCulling = InspectPerfectCulling(inRaid, isHeadless, qualityLodBias, anomalies);
        object screenSwitchers = InspectScreenDistanceSwitchers(inRaid, isHeadless, refPos, topN, anomalies);
        object lodGroups = InspectLodGroups(mainCam, qualityLodBias, fastMode, anomalies);
        object disablerCulling = InspectDisablerCullingObjects(inRaid, isHeadless, mainCam, gw?.MainPlayer, fastMode, topN, anomalies);
        object engineFixes = InspectEngineFixesCulling(infoNotes);

        return new
        {
            timestamp_utc = DateTime.UtcNow.ToString("O"),
            frame = Time.frameCount,
            in_raid = inRaid,
            is_headless = isHeadless,
            fast_mode = fastMode,
            anomaly_count = anomalies.Count,
            anomalies,
            info_note_count = infoNotes.Count,
            info_notes = infoNotes,
            perfect_culling = perfectCulling,
            screen_distance_switchers = screenSwitchers,
            lod_groups = lodGroups,
            disabler_culling_objects = disablerCulling,
            enginefixes = engineFixes
        };
    }

    private static FieldInfo _dcoComponentsField;
    private static bool _dcoComponentsFieldResolved;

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
            IList<DisablerCullingObjectBase> list = null;
            if (Singleton<IComponentSystem<DisablerCullingObjectBase>>.Instantiated)
            {
                var dcoSys = Singleton<IComponentSystem<DisablerCullingObjectBase>>.Instance;
                if (dcoSys != null && !(dcoSys is UnityEngine.Object uo && uo == null))
                {
                    if (!_dcoComponentsFieldResolved)
                    {
                        _dcoComponentsFieldResolved = true;
                        for (Type t = dcoSys.GetType(); t != null; t = t.BaseType)
                        {
                            var fi = t.GetField("Components", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
                            if (fi != null) { _dcoComponentsField = fi; break; }
                        }
                    }
                    list = _dcoComponentsField?.GetValue(dcoSys) as IList<DisablerCullingObjectBase>;
                }
            }

            IEnumerable<DisablerCullingObject> seq = list != null
                ? list.OfType<DisablerCullingObject>()
                : (!fastMode ? UnityEngine.Object.FindObjectsByType<DisablerCullingObject>(FindObjectsInactive.Exclude, FindObjectsSortMode.None) : Array.Empty<DisablerCullingObject>());

            foreach (var dco in seq)
            {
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
            PerfectCullingCrossSceneSampler sampler = samplerExists ? PerfectCullingCrossSceneSampler.Instance : null;
            PerfectCullingAdaptiveGrid adaptiveGrid = PerfectCullingAdaptiveGrid.Instance;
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

                object cellLock = PerfectCullingCrossSceneSampler.kSetCullingCellLock;
                if (cellLock != null)
                {
                    bool lockTaken = false;
                    try
                    {
                        Monitor.TryEnter(cellLock, 0, ref lockTaken);
                        if (lockTaken)
                        {
                            activeCellNull = PerfectCullingCrossSceneSampler._activeCell == null;
                        }
                        else
                        {
                            cellLockContended = true;
                        }
                    }
                    finally
                    {
                        if (lockTaken) Monitor.Exit(cellLock);
                    }
                }

                if (!jobInFlight)
                {
                    int rawOverlap = PerfectCullingCrossSceneSampler._numOverlapCells;
                    numOverlapCells = rawOverlap > 0 ? rawOverlap : 0;

                    int allowed = 0;
                    bool[] snapAllowedArr = PerfectCullingCrossSceneSampler.kTempOverlapSnapAllowed;
                    if (snapAllowedArr != null && numOverlapCells > 0)
                    {
                        int n = Math.Min(numOverlapCells, snapAllowedArr.Length);
                        for (int i = 0; i < n; i++)
                        {
                            if (snapAllowedArr[i]) allowed++;
                        }
                    }
                    snapAllowedCount = allowed;

                    int inside = 0;
                    bool[] snapInsideArr = PerfectCullingCrossSceneSampler._snapTestInsideFlag;
                    if (snapInsideArr != null && numOverlapCells > 0)
                    {
                        int n = Math.Min(numOverlapCells, snapInsideArr.Length);
                        for (int i = 0; i < n; i++)
                        {
                            if (snapInsideArr[i]) inside++;
                        }
                    }
                    snapInsideCount = inside;
                }
            }

            List<PerfectCullingCrossSceneGroup> allCrossGroups = PerfectCullingCrossSceneGroup.AllCrossGroups;
            if (allCrossGroups != null)
            {
                for (int i = 0; i < allCrossGroups.Count; i++)
                {
                    PerfectCullingCrossSceneGroup grp = allCrossGroups[i];
                    if (grp == null) continue;

                    bool grpContended = false;
                    int? queueActivate = null;
                    int? queueDeactivate = null;
                    int? switchStatsOn = null;
                    int? switchStatsOff = null;
                    bool? isReady = null;

                    object qLock = grp.lockUpdateVisibilityQueues;
                    if (qLock != null)
                    {
                        bool lockTaken = false;
                        try
                        {
                            Monitor.TryEnter(qLock, 0, ref lockTaken);
                            if (lockTaken)
                            {
                                (int onCount, int offCount) switchStats = grp.SwitchStats;
                                queueActivate = grp._queueActivate != null ? grp._queueActivate.Count : 0;
                                queueDeactivate = grp._queueDeactivate != null ? grp._queueDeactivate.Count : 0;
                                switchStatsOn = switchStats.onCount;
                                switchStatsOff = switchStats.offCount;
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
                            if (lockTaken) Monitor.Exit(qLock);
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
        catch
        {
        }

        if (DiagHeuristics.ShouldFlagPerfectCullingActiveCellNull(
            inRaid,
            isHeadless,
            samplerExists,
            adaptiveGridReady,
            isUpdating,
            cellLockContended,
            activeCellNull))
        {
            anomalies.Add("PERFECT_CULLING_ACTIVE_CELL_NULL");
        }
        if (DiagHeuristics.ShouldFlagPerfectCullingAllSnapRaysBlocked(
            inRaid,
            isHeadless,
            samplerExists,
            adaptiveGridReady,
            jobInFlight,
            numOverlapCells,
            snapAllowedCount))
        {
            anomalies.Add("PERFECT_CULLING_ALL_SNAP_RAYS_BLOCKED");
        }
        if (samplerLodBias.HasValue && DiagHeuristics.ShouldFlagPerfectCullingLodBiasDesync(
            inRaid,
            isHeadless,
            samplerExists,
            adaptiveGridReady,
            samplerLodBias.Value,
            qualityLodBias))
        {
            anomalies.Add("PERFECT_CULLING_LOD_BIAS_DESYNC");
        }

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
        public float DistM;
        public float RuntimeSize;
        public float SwitchHeight;
        public bool IsBakedVisible;
        public bool IsAutocullVisible;
        public int ActiveProxyRenderers;
        public int TotalProxyRenderers;
        public int HiddenBakeGroups;
    }

    private static object InspectScreenDistanceSwitchers(bool inRaid, bool isHeadless, Vector3 refPos, int topN, List<string> anomalies)
    {
        bool allowRuntimeUpdate = false;
        int total = 0;
        int enabledCount = 0;
        int bakedVisibleCount = 0;
        int autocullVisibleCount = 0;
        int showingProxyCount = 0;
        int proxyMissingRenderersCount = 0;
        var showingEntries = new List<SwitcherProxyEntry>(32);

        try
        {
            allowRuntimeUpdate = ScreenDistanceSwitcher.AllowRuntimeUpdate;
            List<ScreenDistanceSwitcher> allSwitchers = ScreenDistanceSwitcher.AllSwitchers;
            if (allSwitchers != null)
            {
                for (int i = 0; i < allSwitchers.Count; i++)
                {
                    ScreenDistanceSwitcher sw = allSwitchers[i];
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

                        int totalProxy = 0;
                        int activeProxy = 0;
                        Renderer[] rts = sw._runtimeRenderers;
                        if (rts != null)
                        {
                            totalProxy = rts.Length;
                            for (int r = 0; r < rts.Length; r++)
                            {
                                Renderer rend = rts[r];
                                if (rend != null && rend.enabled && rend.gameObject.activeInHierarchy)
                                {
                                    activeProxy++;
                                }
                            }
                        }

                        if (isComponentActive && isEnabled && activeProxy == 0)
                        {
                            proxyMissingRenderersCount++;
                        }

                        int hiddenBakeGroups = 0;
                        IBakedLODDelegate[] delegates = sw._runtimeDelegates;
                        if (delegates != null)
                        {
                            for (int d = 0; d < delegates.Length; d++)
                            {
                                // Exclude no-op BakedLodContent subclasses so distant proxies are not double-counted.
                                if (delegates[d] is BakedLodContent) continue;
                                if (delegates[d] is PerfectCullingCrossSceneContent content
                                    && content != null
                                    && content.RuntimeCullingGroup != null
                                    && content._bakeGroups != null)
                                {
                                    for (int b = 0; b < content._bakeGroups.Length; b++)
                                    {
                                        PerfectCullingBakeGroup bg = content._bakeGroups[b];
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

                        float dist = Vector3.Distance(refPos, sw.RuntimeCenter);
                        showingEntries.Add(new SwitcherProxyEntry
                        {
                            Name = sw.name,
                            DistM = dist,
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
        catch
        {
        }

        if (inRaid && !isHeadless && proxyMissingRenderersCount > 0)
        {
            anomalies.Add("SCREEN_SWITCHER_MISSING_PROXY");
        }

        showingEntries.Sort((a, b) => a.DistM.CompareTo(b.DistM));
        var nearestShowingProxy = showingEntries.Take(topN).Select(x => new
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
        }).ToList();

        return new
        {
            allow_runtime_update = allowRuntimeUpdate,
            total,
            enabled_count = enabledCount,
            baked_visible_count = bakedVisibleCount,
            autocull_visible_count = autocullVisibleCount,
            showing_proxy_count = showingProxyCount,
            proxy_missing_renderers_count = proxyMissingRenderersCount,
            nearest_showing_proxy = nearestShowingProxy
        };
    }

    private static object InspectLodGroups(Camera mainCam, float qualityLodBias, bool fastMode, List<string> anomalies)
    {
        int maxLodLevel = QualitySettings.maximumLODLevel;
        double? camLodBiasFactor = null;
        try
        {
            CameraLodBiasController ctrl = (CameraManager.Exist && CameraManager.Instance != null)
                ? CameraManager.Instance._cameraLodBiasController
                : null;
            if (ctrl == null && mainCam != null)
            {
                ctrl = mainCam.GetComponent<CameraLodBiasController>();
            }
            if (ctrl != null)
            {
                camLodBiasFactor = Math.Round(ctrl.LodBiasFactor, 4);
            }
        }
        catch
        {
        }

        int? totalActive = null;
        int? lod7PlusCount = null;
        if (!fastMode)
        {
            try
            {
                LODGroup[] activeLods = UnityEngine.Object.FindObjectsByType<LODGroup>(
                    FindObjectsInactive.Exclude,
                    FindObjectsSortMode.None);
                int count = 0;
                int sevenPlus = 0;
                for (int i = 0; i < activeLods.Length; i++)
                {
                    LODGroup lg = activeLods[i];
                    if (lg == null) continue;
                    count++;
                    if (lg.lodCount >= 7) sevenPlus++;
                }
                totalActive = count;
                lod7PlusCount = sevenPlus;
            }
            catch
            {
            }
        }

        int gpuiPrototypes = 0;
        int gpuiLodBiasMismatchCount = 0;
        try
        {
            List<GPUInstancerManager> managers = GPUInstancerManager.activeManagerList;
            if (managers != null)
            {
                for (int i = 0; i < managers.Count; i++)
                {
                    GPUInstancerManager mgr = managers[i];
                    if (mgr == null || !mgr.isActiveAndEnabled) continue;

                    List<GPUInstancerRuntimeData> rdList = mgr.runtimeDataList;
                    if (rdList == null) continue;
                    for (int r = 0; r < rdList.Count; r++)
                    {
                        GPUInstancerRuntimeData rd = rdList[r];
                        if (rd == null) continue;
                        gpuiPrototypes++;
                        if (rd.lodBiasApplied > 0f && Math.Abs(rd.lodBiasApplied - qualityLodBias) > 0.01f)
                        {
                            gpuiLodBiasMismatchCount++;
                        }
                    }
                }
            }
        }
        catch
        {
        }

        if (gpuiLodBiasMismatchCount > 0)
        {
            anomalies.Add("GPU_INSTANCER_LOD_BIAS_DESYNC");
        }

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

    private static object InspectEngineFixesCulling(List<string> infoNotes)
    {
        if (!Chainloader.PluginInfos.TryGetValue("com.odt.enginefixes", out var info) || info?.Instance == null)
        {
            return new { loaded = false };
        }

        try
        {
            Assembly asm = info.Instance.GetType().Assembly;
            Type lodNativeType = asm.GetType("EngineFixes.Core.LodGroupNative");
            Type lodLoopV2Type = asm.GetType("EngineFixes.NativePatches.UnityLodLoopV2Patch");
            Type staticLodType = asm.GetType("EngineFixes.Systems.StaticLodCuller");
            Type shadowType = asm.GetType("EngineFixes.Systems.ShadowCasterCuller");
            Type idleGateType = shadowType?.GetNestedType("DistantShadowIdleGate", BindingFlags.Public | BindingFlags.NonPublic);
            Type camTrackerType = asm.GetType("EngineFixes.Systems.CameraCullTracker");

            bool? lodNativeReady = ReadStatic<bool?>(lodNativeType, "IsReady");
            int? lodBitsetCapacity = ReadStatic<int?>(lodNativeType, "_bitCapacity");
            bool? lodBitsetControlNonNull = ReadStaticNonNullIntPtr(lodNativeType, "_bitsetControlPtr");
            bool? lodBitsNonNull = ReadStaticNonNullIntPtr(lodNativeType, "_bitsPtr");
            bool? lodLoopV2Applied = ReadStatic<bool?>(lodLoopV2Type, "Applied")
                ?? ReadStatic<bool?>(lodLoopV2Type, "IsActive");

            int? staticLodManaged = ReadStatic<int?>(staticLodType, "ManagedGroups");
            int? staticLodCells = ReadStatic<int?>(staticLodType, "CellCount");
            int? staticLodForced = ReadStatic<int?>(staticLodType, "ForcedGroups");
            bool? staticLodBuilding = ReadStatic<bool?>(staticLodType, "IsBuilding");
            bool? staticLodPendingBuild = ReadStatic<bool?>(staticLodType, "IsPendingBuild");

            int? shadowManagedRenderers = ReadStatic<int?>(shadowType, "ManagedRenderers");
            int? shadowDeadLayerRenderers = ReadStatic<int?>(shadowType, "DeadLayerRenderers");
            int? shadowDisabledRenderers = ReadStatic<int?>(shadowType, "DisabledRenderers");
            int? shadowLocalOnlyRenderers = ReadStatic<int?>(shadowType, "LocalOnlyRenderers");
            int? shadowManagedLods = ReadStatic<int?>(shadowType, "ManagedLodGroups");
            int? shadowDisabledLods = ReadStatic<int?>(shadowType, "DisabledLodGroups");
            bool? distantShadowPaused = ReadStatic<bool?>(shadowType, "DistantShadowPaused");

            bool? distantShadowTrackedNonNull = null;
            bool? distantShadowTrackedAlive = null;
            if (idleGateType != null)
            {
                FieldInfo trackedField = idleGateType.GetField("_tracked", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (trackedField != null)
                {
                    object rawTracked = trackedField.GetValue(null);
                    distantShadowTrackedNonNull = !ReferenceEquals(rawTracked, null);
                    distantShadowTrackedAlive = rawTracked is UnityEngine.Object uo && uo != null;
                }
            }

            bool? multiCamSuspended = ReadStatic<bool?>(camTrackerType, "IsMultiCameraSuspended");
            if (multiCamSuspended == true)
            {
                // Expected during PiP scope ADS or secondary cameras; record as informational note rather than anomaly.
                infoNotes.Add("ENGINEFIXES_MULTI_CAM_SUSPENDED");
            }

            return new
            {
                loaded = true,
                lod_native_ready = lodNativeReady,
                lod_loop_v2_applied = lodLoopV2Applied,
                lod_bitset_capacity = lodBitsetCapacity,
                lod_bitset_control_nonnull = lodBitsetControlNonNull,
                lod_bits_nonnull = lodBitsNonNull,
                static_lod_managed = staticLodManaged,
                static_lod_cells = staticLodCells,
                static_lod_forced = staticLodForced,
                static_lod_building = staticLodBuilding,
                static_lod_pending_build = staticLodPendingBuild,
                shadow_managed_renderers = shadowManagedRenderers,
                shadow_dead_layer_renderers = shadowDeadLayerRenderers,
                shadow_disabled_renderers = shadowDisabledRenderers,
                shadow_local_only_renderers = shadowLocalOnlyRenderers,
                shadow_managed_lods = shadowManagedLods,
                shadow_disabled_lods = shadowDisabledLods,
                distant_shadow_paused = distantShadowPaused,
                distant_shadow_tracked_nonnull = distantShadowTrackedNonNull,
                distant_shadow_tracked_alive = distantShadowTrackedAlive,
                multi_cam_suspended = multiCamSuspended
            };
        }
        catch (Exception ex)
        {
            return new { loaded = true, error = ex.Message };
        }
    }

    private static T ReadStatic<T>(Type type, string memberName)
    {
        if (type == null) return default;
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        try
        {
            PropertyInfo pi = type.GetProperty(memberName, flags);
            if (pi != null && pi.GetIndexParameters().Length == 0)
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

    private static bool? ReadStaticNonNullIntPtr(Type type, string fieldName)
    {
        if (type == null) return null;
        try
        {
            FieldInfo fi = type.GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (fi == null) return null;
            object v = fi.GetValue(null);
            if (v is IntPtr ptr) return ptr != IntPtr.Zero;
        }
        catch
        {
        }
        return null;
    }
}
