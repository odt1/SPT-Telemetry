using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using Comfort.Common;
using EFT;
using EFT.CameraControl;
using GPUInstancer;
using Koenigz.PerfectCulling;
using Koenigz.PerfectCulling.EFT;
using OdtTelemetry.Core;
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

        GameWorld gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        bool inRaid = RaidControlDomain.IsGameWorldInRaid(gw);

        Camera mainCam = CameraManager.Exist && CameraManager.Instance != null ? CameraManager.Instance.Camera : Camera.main;
        Vector3 refPos = mainCam != null
            ? mainCam.transform.position
            : (gw != null && gw.MainPlayer != null ? gw.MainPlayer.Position : Vector3.zero);

        float qualityLodBias = QualitySettings.lodBias;

        object perfectCulling = InspectPerfectCulling(inRaid, qualityLodBias, anomalies);
        object screenSwitchers = InspectScreenDistanceSwitchers(refPos, topN, anomalies);
        object lodGroups = InspectLodGroups(mainCam, qualityLodBias, fastMode, anomalies);
        object engineFixes = InspectEngineFixesCulling(anomalies);

        return new
        {
            timestamp_utc = DateTime.UtcNow.ToString("O"),
            frame = Time.frameCount,
            in_raid = inRaid,
            fast_mode = fastMode,
            anomaly_count = anomalies.Count,
            anomalies,
            perfect_culling = perfectCulling,
            screen_distance_switchers = screenSwitchers,
            lod_groups = lodGroups,
            enginefixes = engineFixes
        };
    }

    private static object InspectPerfectCulling(bool inRaid, float qualityLodBias, List<string> anomalies)
    {
        bool samplerExists = false;
        bool isUpdating = false;
        bool disableWorkThread = false;
        bool disableSampling = false;
        float samplerLodBias = 0f;
        int cullingCellId = 0;
        bool activeCellNull = true;
        int numOverlapCells = 0;
        int snapAllowedCount = 0;
        int snapInsideCount = 0;
        float gridQueryRadius = 0f;
        int recomputeMs = 0;
        var crossGroupRows = new List<object>();

        try
        {
            samplerExists = PerfectCullingCrossSceneSampler.Exists;
            PerfectCullingCrossSceneSampler sampler = samplerExists ? PerfectCullingCrossSceneSampler.Instance : null;
            isUpdating = sampler != null && sampler.IsUpdatingVisibility;
            disableWorkThread = PerfectCullingCrossSceneSampler.disableWorkThread;
            disableSampling = PerfectCullingCrossSceneSampler.disableSampling;
            samplerLodBias = PerfectCullingCrossSceneSampler._lodBias;
            gridQueryRadius = PerfectCullingCrossSceneSampler.GRID_QUERY_RADIUS;

            if (samplerExists)
            {
                cullingCellId = PerfectCullingCrossSceneSampler._cullingCellId;
                activeCellNull = PerfectCullingCrossSceneSampler._activeCell == null;
                int rawOverlap = PerfectCullingCrossSceneSampler._numOverlapCells;
                numOverlapCells = rawOverlap > 0 ? rawOverlap : 0;
                recomputeMs = PerfectCullingCrossSceneSampler._recomputeVisibilityJobTimeMs;

                bool[] snapAllowedArr = PerfectCullingCrossSceneSampler.kTempOverlapSnapAllowed;
                if (snapAllowedArr != null && numOverlapCells > 0)
                {
                    int n = Math.Min(numOverlapCells, snapAllowedArr.Length);
                    for (int i = 0; i < n; i++)
                    {
                        if (snapAllowedArr[i]) snapAllowedCount++;
                    }
                }

                bool[] snapInsideArr = PerfectCullingCrossSceneSampler._snapTestInsideFlag;
                if (snapInsideArr != null && numOverlapCells > 0)
                {
                    int n = Math.Min(numOverlapCells, snapInsideArr.Length);
                    for (int i = 0; i < n; i++)
                    {
                        if (snapInsideArr[i]) snapInsideCount++;
                    }
                }
            }

            List<PerfectCullingCrossSceneGroup> allCrossGroups = PerfectCullingCrossSceneGroup.AllCrossGroups;
            if (allCrossGroups != null)
            {
                for (int i = 0; i < allCrossGroups.Count; i++)
                {
                    PerfectCullingCrossSceneGroup grp = allCrossGroups[i];
                    if (grp == null) continue;
                    (int onCount, int offCount) switchStats = grp.SwitchStats;
                    crossGroupRows.Add(new
                    {
                        name = grp.name,
                        scene = grp.gameObject != null && grp.gameObject.scene.IsValid() ? grp.gameObject.scene.name : null,
                        disable_on_runtime = grp.disableOnRuntime,
                        bake_group_count = grp.bakeGroups != null ? grp.bakeGroups.Length : 0,
                        queue_activate = grp._queueActivate != null ? grp._queueActivate.Count : 0,
                        queue_deactivate = grp._queueDeactivate != null ? grp._queueDeactivate.Count : 0,
                        switch_stats_on = switchStats.onCount,
                        switch_stats_off = switchStats.offCount,
                        is_ready = grp.IsCullingReady
                    });
                }
            }
        }
        catch
        {
        }

        if (samplerExists && isUpdating && activeCellNull && inRaid)
        {
            anomalies.Add("PERFECT_CULLING_ACTIVE_CELL_NULL");
        }
        if (samplerExists && numOverlapCells > 0 && snapAllowedCount == 0)
        {
            anomalies.Add("PERFECT_CULLING_ALL_SNAP_RAYS_BLOCKED");
        }
        if (samplerExists && inRaid && Math.Abs(samplerLodBias - qualityLodBias) > 0.01f)
        {
            anomalies.Add("PERFECT_CULLING_LOD_BIAS_DESYNC");
        }

        return new
        {
            sampler_exists = samplerExists,
            is_updating = isUpdating,
            disable_work_thread = disableWorkThread,
            disable_sampling = disableSampling,
            sampler_lod_bias = Math.Round(samplerLodBias, 4),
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

    private static object InspectScreenDistanceSwitchers(Vector3 refPos, int topN, List<string> anomalies)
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

                        if (isEnabled && activeProxy == 0)
                        {
                            proxyMissingRenderersCount++;
                        }

                        int hiddenBakeGroups = 0;
                        IBakedLODDelegate[] delegates = sw._runtimeDelegates;
                        if (delegates != null)
                        {
                            for (int d = 0; d < delegates.Length; d++)
                            {
                                if (delegates[d] is PerfectCullingCrossSceneContent content
                                    && content != null
                                    && content._bakeGroups != null)
                                {
                                    hiddenBakeGroups += content._bakeGroups.Length;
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

        if (proxyMissingRenderersCount > 0)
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

    private static object InspectEngineFixesCulling(List<string> anomalies)
    {
        if (!Chainloader.PluginInfos.TryGetValue("com.odt.enginefixes", out var info) || info?.Instance == null)
        {
            return new { loaded = false };
        }

        try
        {
            Assembly asm = info.Instance.GetType().Assembly;
            Type lodNativeType = asm.GetType("EngineFixes.Core.LodGroupNative");
            Type staticLodType = asm.GetType("EngineFixes.Systems.StaticLodCuller");
            Type shadowType = asm.GetType("EngineFixes.Systems.ShadowCasterCuller");
            Type idleGateType = shadowType?.GetNestedType("DistantShadowIdleGate", BindingFlags.Public | BindingFlags.NonPublic);
            Type camTrackerType = asm.GetType("EngineFixes.Systems.CameraCullTracker");

            bool? lodNativeReady = ReadStatic<bool?>(lodNativeType, "IsReady");
            int? lodBitsetCapacity = ReadStatic<int?>(lodNativeType, "_bitCapacity");
            bool? lodBitsetControlNonNull = ReadStaticNonNullIntPtr(lodNativeType, "_bitsetControlPtr");
            bool? lodBitsNonNull = ReadStaticNonNullIntPtr(lodNativeType, "_bitsPtr");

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
                anomalies.Add("ENGINEFIXES_MULTI_CAM_SUSPENDED");
            }

            return new
            {
                loaded = true,
                lod_native_ready = lodNativeReady,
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
