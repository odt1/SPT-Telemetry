using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Configuration;
using BepInEx.Unity.IL2CPP;
using Comfort.Common;
using EFT;
using OdtTelemetry.Core;
using OdtTelemetry.Shared.Analysis;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Scripting;

namespace OdtTelemetry.Domains;

/// <summary>
/// On-demand memory, GC, AssetBundle, and EngineFixes health diagnostic snapshot ("memory").
/// Zero per-frame or 2 Hz cost.
/// </summary>
internal sealed class MemoryDiagDomain : ITelemetryDomain
{
    private const double BytesPerMb = 1048576.0;
    private static bool _gfxDriverMemUnsupported;

    public string Name => "memory";

    public void Register(TelemetryRegistry registry)
    {
        registry.RegisterSnapshot("memory", SnapshotMemory);
    }

    public void OnTick2Hz(ref WorldScalars scalars)
    {
        // Purely on-demand snapshot; zero per-frame or 2 Hz overhead.
    }

    public void OnShutdown()
    {
    }

    private static object SnapshotMemory(Dictionary<string, string> query)
    {
        int topN = 25;
        if (query != null && query.TryGetValue("top", out string topStr) && int.TryParse(topStr, out int parsedTop))
        {
            topN = Math.Clamp(parsedTop, 1, 200);
        }

        var anomalies = new List<string>();
        var infoNotes = new List<string>();

        GameWorld gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        bool inRaid = Il2CppSymbolResolver.IsGameWorldInRaid(gw);
        bool isLoading = !inRaid && UnityEngine.SceneManagement.SceneManager.sceneCount > 1;

        object managedAndNative = InspectManagedAndNative(anomalies);
        object gcInfo = InspectGc(inRaid, anomalies, infoNotes);
        object assetBundles = InspectAssetBundles(inRaid, topN, anomalies);
        object objectsFactory = InspectObjectsFactory(inRaid, isLoading, topN, anomalies);
        object physicsSim = InspectPhysicsAndCloth(inRaid, anomalies);
        object singletons = InspectCoreSingletons(anomalies);
        object engineFixesHealth = InspectEngineFixesHealth(anomalies);
        object contributors = ModContributors.CollectSnapshot();

        return new
        {
            timestamp_utc = DateTime.UtcNow.ToString("O"),
            frame = Time.frameCount,
            in_raid = inRaid,
            anomaly_count = anomalies.Count,
            anomalies,
            info_note_count = infoNotes.Count,
            info_notes = infoNotes,
            managed_and_native = managedAndNative,
            gc = gcInfo,
            asset_bundles = assetBundles,
            objects_factory = objectsFactory,
            physics_simulation = physicsSim,
            core_singletons = singletons,
            enginefixes_health = engineFixesHealth,
            mod_contributors = contributors
        };
    }

    private static object InspectObjectsFactory(bool inRaid, bool isLoading, int topN, List<string> anomalies)
    {
        try
        {
            if (!Singleton<ObjectsFactory>.Instantiated || Singleton<ObjectsFactory>.Instance == null)
                return new { instantiated = false };

            var factory = Singleton<ObjectsFactory>.Instance;
            int currentRaidNum = factory.CurrentRaidNum;
            int totalPools = 0, ddPools = 0, tempPools = 0;
            int curRaid = 0, stale1 = 0, stale2Plus = 0, raid0OrHideout = 0, staleTotal = 0;
            int nullData = 0, srcNull = 0, taskIncomplete = 0, taskCanceled = 0, taskFaulted = 0, nullParent = 0, disposed = 0;
            bool playerPoolAlive = false, playerZombiePoolAlive = false;

            if (factory._pools != null)
            {
                foreach (var kv in factory._pools)
                {
                    var pools = kv.Value;
                    if (pools == null) continue;
                    try
                    {
                        if (pools.PlayerAssetPool != null && !pools.PlayerAssetPool.IsDisposed) playerPoolAlive = true;
                        if (pools.PlayerZombieAssetPool != null && !pools.PlayerZombieAssetPool.IsDisposed) playerZombiePoolAlive = true;
                    }
                    catch { }

                    var dict = pools.PoolsDictionary;
                    if (dict == null) continue;
                    foreach (var pk in dict)
                    {
                        totalPools++;
                        var data = pk.Value;
                        if (data == null) { nullData++; continue; }
                        if (data.DontDestroy)
                        {
                            ddPools++;
                            int lastUse = data.LastRaidUseNumber;
                            if (lastUse <= 0) raid0OrHideout++;
                            else if (lastUse == currentRaidNum) curRaid++;
                            else if (lastUse < currentRaidNum)
                            {
                                staleTotal++;
                                int delta = currentRaidNum - lastUse;
                                if (delta == 1) stale1++; else stale2Plus++;
                            }
                        }
                        else
                        {
                            tempPools++;
                        }

                        var src = data.Source;
                        if (src == null) { srcNull++; continue; }
                        var task = src.Task;
                        if (task == null || !task.IsCompleted) { taskIncomplete++; continue; }
                        if (task.IsCanceled) { taskCanceled++; continue; }
                        if (task.IsFaulted) { taskFaulted++; continue; }
                        try
                        {
                            var pool = task.Result;
                            if (pool != null)
                            {
                                if (pool.IsDisposed) disposed++;
                                else if (pool.ParentObject == null) nullParent++;
                            }
                        }
                        catch { taskFaulted++; }
                    }
                }
            }

            int zombieTotal = nullData + srcNull + taskIncomplete + taskCanceled + taskFaulted;
            if (OdtTelemetry.Shared.Analysis.DiagHeuristics.IsObjectsFactoryZombiePoolsPresent(zombieTotal, isLoading))
                anomalies.Add($"OBJECTSFACTORY_ZOMBIE_POOLS:{zombieTotal}");
            if (OdtTelemetry.Shared.Analysis.DiagHeuristics.IsObjectsFactoryStaleCrossRaidHigh(inRaid, currentRaidNum, staleTotal))
                anomalies.Add($"OBJECTSFACTORY_STALE_CROSS_RAID_POOLS:{staleTotal}");
            if (OdtTelemetry.Shared.Analysis.DiagHeuristics.IsPlayerZombiePoolLeaked(inRaid, isLoading, playerZombiePoolAlive))
                anomalies.Add("PLAYER_ZOMBIE_POOL_LEAKED");

            int loadedBundlesKeys = 0, loadedBundlesTokens = 0;
            if (factory._loadedBundles != null)
            {
                loadedBundlesKeys = factory._loadedBundles.Count;
                foreach (var kv in factory._loadedBundles)
                    if (kv.Value != null) loadedBundlesTokens += kv.Value.Count;
            }

            object depGraphSummary = null;
            try
            {
                var ea = factory.EasyAssets?.TryCast<Diz.Resources.EasyAssets>();
                if (ea != null && ea.System?.Nodes != null)
                {
                    var nodes = ea.System.Nodes;
                    int loadedN = 0, loadingN = 0, failedN = 0, unloadingN = 0;
                    var incomingLoaded = new Dictionary<string, int>(StringComparer.Ordinal);
                    var loadedList = new List<(string Key, int RefCount)>();
                    foreach (var nkv in nodes)
                    {
                        var node = nkv.Value;
                        if (node == null) continue;
                        string state = node.Data?.LoadState?.Value.ToString() ?? string.Empty;
                        if (state == "Loaded")
                        {
                            loadedN++;
                            loadedList.Add((nkv.Key, node.RefCount));
                            var deps = node.Dependencies;
                            if (deps != null)
                            {
                                for (int d = 0; d < deps.Length; d++)
                                {
                                    string dk = deps[d]?.Data?.Key;
                                    if (!string.IsNullOrEmpty(dk))
                                        incomingLoaded[dk] = incomingLoaded.TryGetValue(dk, out int prev) ? prev + 1 : 1;
                                }
                            }
                        }
                        else if (state == "Loading") loadingN++;
                        else if (state == "Failed") failedN++;
                        else if (state == "Unloading") unloadingN++;
                    }

                    var topRoots = loadedList
                        .Select(x =>
                        {
                            incomingLoaded.TryGetValue(x.Key, out int inc);
                            return new { key = x.Key, ref_count = x.RefCount, incoming_loaded_edges = inc, excess_refcount = Math.Max(0, x.RefCount - inc) };
                        })
                        .OrderByDescending(x => x.excess_refcount)
                        .ThenByDescending(x => x.ref_count)
                        .Take(Math.Min(topN, 15))
                        .ToArray();

                    depGraphSummary = new
                    {
                        total_nodes = nodes.Count,
                        loaded_nodes = loadedN,
                        loading_nodes = loadingN,
                        failed_nodes = failedN,
                        unloading_nodes = unloadingN,
                        top_high_refcount_roots = topRoots
                    };
                }
            }
            catch { }

            return new
            {
                instantiated = true,
                current_raid_num = currentRaidNum,
                total_pools = totalPools,
                dont_destroy_pools = ddPools,
                temporary_pools = tempPools,
                current_raid_count = curRaid,
                stale_age_1_count = stale1,
                stale_age_2_plus_count = stale2Plus,
                hideout_or_raid0_count = raid0OrHideout,
                stale_cross_raid_total = staleTotal,
                null_data_count = nullData,
                source_null_count = srcNull,
                task_incomplete_count = taskIncomplete,
                task_canceled_count = taskCanceled,
                task_faulted_count = taskFaulted,
                null_parent_count = nullParent,
                already_disposed_count = disposed,
                zombie_total = zombieTotal,
                player_pool_alive = playerPoolAlive,
                player_zombie_pool_alive = playerZombiePoolAlive,
                loaded_bundles_keys = loadedBundlesKeys,
                loaded_bundles_tokens = loadedBundlesTokens,
                dependency_graph = depGraphSummary
            };
        }
        catch (Exception ex)
        {
            return new { error = ex.Message };
        }
    }

    private static object InspectPhysicsAndCloth(bool inRaid, List<string> anomalies)
    {
        try
        {
            int activeClothCount = 0;
            try
            {
                var cloths = UnityEngine.Object.FindObjectsByType<Cloth>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
                for (int i = 0; i < cloths.Length; i++)
                    if (cloths[i] != null && cloths[i].enabled) activeClothCount++;
            }
            catch { }

            int physBodies = -1;
            bool? canRunSimulate = null;
            try
            {
                physBodies = PhysicsExtensions.UpdateController._rigidbodies?.Count ?? 0;
                canRunSimulate = PhysicsExtensions.Simulation.CanRunSimulate;
            }
            catch { }

            return new
            {
                unity_simulation_mode = Physics.simulationMode.ToString(),
                fixed_delta_time_ms = Math.Round(Time.fixedDeltaTime * 1000.0, 3),
                physics_extensions_rigidbodies = physBodies,
                physics_extensions_can_simulate = canRunSimulate,
                active_cloth_count = activeClothCount
            };
        }
        catch (Exception ex)
        {
            return new { error = ex.Message };
        }
    }

    private static object InspectCoreSingletons(List<string> anomalies)
    {
        bool hasEnv = false, haveRoot = false, zombieRoot = false;
        string envScene = null;
        try
        {
            var env = EnvironmentManagerBase.Instance;
            hasEnv = !ReferenceEquals(env, null) && env != null;
            if (hasEnv)
            {
                envScene = env.gameObject.scene.IsValid() ? env.gameObject.scene.name : null;
                haveRoot = env._haveRoot;
                var rtg = env._rootTriggerGroup;
                bool rtgDead = ReferenceEquals(rtg, null) || rtg == null;
                zombieRoot = OdtTelemetry.Shared.Analysis.DiagHeuristics.IsZombieEnvironmentTriggerGroup(true, haveRoot, rtgDead);
                if (zombieRoot)
                    anomalies.Add("ZOMBIE_ENVIRONMENT_TRIGGER_GROUP");
            }
        }
        catch { }

        return new
        {
            environment_manager = new
            {
                present = hasEnv,
                scene = envScene,
                have_root = haveRoot,
                zombie_root_trigger_group = zombieRoot
            }
        };
    }

    private static object InspectManagedAndNative(List<string> anomalies)
    {
        // Layer 1: IL2CPP Boehm GC (game heap)
        bool hasBoehm = Il2CppSymbolResolver.TryReadBoehmGcBytes(out long boehmUsedBytes, out long boehmHeapBytes, out bool boehmDisabled);
        double boehmUsedMb = Math.Round(Il2CppSymbolResolver.GetBoehmUsedMb(), 2);
        double boehmHeapMb = Math.Round(Il2CppSymbolResolver.GetBoehmHeapMb(), 2);

        // Layer 2: CoreCLR .NET 10 GC (BepInEx plugins / managed interop)
        double coreClrTotalMb = Math.Round(GC.GetTotalMemory(false) / BytesPerMb, 2);
        var gcInfo = GC.GetGCMemoryInfo();
        double coreClrHeapSizeMb = Math.Round(gcInfo.HeapSizeBytes / BytesPerMb, 2);
        double coreClrCommittedMb = Math.Round(gcInfo.TotalCommittedBytes / BytesPerMb, 2);
        double coreClrFragmentedMb = Math.Round(gcInfo.FragmentedBytes / BytesPerMb, 2);
        double coreClrPausePct = Math.Round(gcInfo.PauseTimePercentage, 2);

        // Layer 3: Il2CppObjectPool wrapper pressure (threshold >250k avoids false alarms right after full-scene 100k+ renderer/LOD scans)
        bool hasPool = Il2CppSymbolResolver.TryReadObjectPoolStats(
            out int poolCached, out int poolLiveCached, out int poolDisplaced, out int poolLiveDisplaced);
        if (hasPool && poolLiveCached > 250000)
        {
            anomalies.Add($"IL2CPP_OBJECT_POOL_HIGH:{poolLiveCached}");
        }

        double unityAllocMb = Math.Round(Profiler.GetTotalAllocatedMemoryLong() / BytesPerMb, 2);
        double unityReservedMb = Math.Round(Profiler.GetTotalReservedMemoryLong() / BytesPerMb, 2);
        double unityUnusedReservedMb = Math.Round(Profiler.GetTotalUnusedReservedMemoryLong() / BytesPerMb, 2);
        double unityGfxDriverMb = 0.0;
        if (!_gfxDriverMemUnsupported)
        {
            try
            {
                unityGfxDriverMb = Math.Round(Profiler.GetAllocatedMemoryForGraphicsDriver() / BytesPerMb, 2);
            }
            catch
            {
                // Unity 6 Release builds strip this profiler counter; latch once to avoid 2 Hz FirstChanceException spam.
                _gfxDriverMemUnsupported = true;
            }
        }

        ReplaySnapshotBundler.QueryProcessMemoryBytes(out long workingSetBytes, out long privateBytes);

        object dxgiVram = null;
        if (HangWatchdog.TryQueryVramInfo(
            out double localUsageMb,
            out double localBudgetMb,
            out double nonlocalUsageMb,
            out double nonlocalBudgetMb))
        {
            dxgiVram = new
            {
                local_usage_mb = localUsageMb,
                local_budget_mb = localBudgetMb,
                nonlocal_usage_mb = nonlocalUsageMb,
                nonlocal_budget_mb = nonlocalBudgetMb,
                utilization_pct = localBudgetMb > 0.1 ? Math.Round(100.0 * localUsageMb / localBudgetMb, 1) : 0.0
            };
            if (DiagHeuristics.IsVramSpilloverHigh(localUsageMb, localBudgetMb, nonlocalUsageMb))
            {
                anomalies.Add("VRAM_SPILLOVER_HIGH");
            }
        }

        return new
        {
            // Legacy fields preserved for Shared/telem compatibility (mapped to Boehm game heap + CoreCLR GC)
            gc_total_memory_mb = coreClrTotalMb,
            mono_used_mb = boehmUsedMb,
            mono_heap_mb = boehmHeapMb,
            // SPT 5.0 tri-layer breakdown
            il2cpp_boehm = new
            {
                available = hasBoehm,
                used_mb = boehmUsedMb,
                heap_mb = boehmHeapMb,
                disabled = boehmDisabled
            },
            coreclr = new
            {
                total_memory_mb = coreClrTotalMb,
                heap_size_mb = coreClrHeapSizeMb,
                committed_mb = coreClrCommittedMb,
                fragmented_mb = coreClrFragmentedMb,
                pause_time_pct = coreClrPausePct,
                gen0_collections = GC.CollectionCount(0),
                gen1_collections = GC.CollectionCount(1),
                gen2_collections = GC.CollectionCount(2)
            },
            il2cpp_object_pool = new
            {
                available = hasPool,
                cached_entries = poolCached,
                live_cached_entries = poolLiveCached,
                displaced_entries = poolDisplaced,
                live_displaced_entries = poolLiveDisplaced
            },
            unity_total_allocated_mb = unityAllocMb,
            unity_total_reserved_mb = unityReservedMb,
            unity_unused_reserved_mb = unityUnusedReservedMb,
            unity_graphics_driver_mb = unityGfxDriverMb,
            process_working_set_mb = Math.Round(workingSetBytes / BytesPerMb, 2),
            process_private_bytes_mb = Math.Round(privateBytes / BytesPerMb, 2),
            dxgi_vram = dxgiVram
        };
    }

    private static object InspectGc(bool inRaid, List<string> anomalies, List<string> infoNotes)
    {
        GarbageCollector.Mode gcMode = GarbageCollector.GCMode;
        bool isIncremental = GarbageCollector.isIncremental;
        double incrementalSliceMs = Math.Round(GarbageCollector.incrementalTimeSliceNanoseconds / 1_000_000.0, 3);
        int gen0Collections = GC.CollectionCount(0);

        object raidGcController = null;
        var plugins = IL2CPPChainloader.Instance?.Plugins;
        if (plugins != null && plugins.TryGetValue("com.odt.enginefixes", out var info) && info?.Instance != null)
        {
            try
            {
                Assembly asm = info.Instance.GetType().Assembly;
                Type gcCtrlType = asm.GetType("EngineFixes.Systems.RaidGcController");
                Type gcMathType = asm.GetType("EngineFixes.Systems.RaidGcMath");
                Type settingsType = asm.GetType("EngineFixes.Config.Settings");

                bool? wePausedGc = ReadStatic<bool?>(gcCtrlType, "_wePausedGc");
                bool? inInventoryScreen = ReadStatic<bool?>(gcCtrlType, "_inInventoryScreen");
                bool? cycleInProgress = ReadStatic<bool?>(gcCtrlType, "_inventoryCycleInProgress");
                bool? inventoryTargetResolved = ReadStatic<bool?>(gcCtrlType, "InventoryTargetResolved");
                long? raidBaselineBytes = ReadStatic<long?>(gcCtrlType, "_raidBaselineBytes");
                long? invBaselineBytes = ReadStatic<long?>(gcCtrlType, "_invBaselineBytes");
                int? lastGcCount = ReadStatic<int?>(gcCtrlType, "_lastGcCount");
                int? externalEnabledUnchangedChecks = ReadStatic<int?>(gcCtrlType, "_externalEnabledUnchangedChecks");
                int maxExternalEnabledChecks = ReadStatic<int?>(gcMathType, "MaxExternalEnabledChecksBeforeRepause")
                    ?? DiagHeuristics.DefaultMaxExternalEnabledChecks;
                long? safetyCollectionsRun = ReadStatic<long?>(gcCtrlType, "SafetyCollectionsRun");
                long? inventorySlicesRun = ReadStatic<long?>(gcCtrlType, "InventorySlicesRun");
                long? inventorySlicesSkipped = ReadStatic<long?>(gcCtrlType, "InventorySlicesSkipped");
                long? inventoryCyclesCompleted = ReadStatic<long?>(gcCtrlType, "InventoryCyclesCompleted");

                bool? hasSufficientRam = InvokeStaticBoolMethod(gcCtrlType, "HasSufficientRam")
                    ?? ReadStatic<bool?>(gcCtrlType, "_hasSufficientRam");

                bool? pauseRaidGcSetting = null;
                if (settingsType != null)
                {
                    object pauseObj = settingsType.GetField("PauseRaidGc", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
                    if (pauseObj is ConfigEntryBase entry && entry.BoxedValue is bool enabled)
                    {
                        pauseRaidGcSetting = enabled;
                    }
                }

                RaidGcPauseAnomalyState pauseState = DiagHeuristics.EvaluateRaidGcPauseState(
                    inRaid,
                    pauseRaidGcSetting,
                    wePausedGc,
                    gcMode == GarbageCollector.Mode.Enabled,
                    hasSufficientRam,
                    externalEnabledUnchangedChecks,
                    maxExternalEnabledChecks);

                if (pauseState == RaidGcPauseAnomalyState.StuckEnabled)
                {
                    anomalies.Add("GC_MODE_ENABLED_WITH_PAUSE_RAID_GC");
                }
                else if (pauseState == RaidGcPauseAnomalyState.TransientExternalWait)
                {
                    infoNotes.Add("GC_MODE_EXTERNAL_ENABLE_TRANSIENT_WAIT");
                }

                raidGcController = new
                {
                    pause_raid_gc_setting = pauseRaidGcSetting,
                    has_sufficient_ram = hasSufficientRam,
                    we_paused_gc = wePausedGc,
                    external_enabled_unchanged_checks = externalEnabledUnchangedChecks,
                    external_enable_transient_wait = pauseState == RaidGcPauseAnomalyState.TransientExternalWait,
                    in_inventory_screen = inInventoryScreen,
                    cycle_in_progress = cycleInProgress,
                    inventory_target_resolved = inventoryTargetResolved,
                    raid_baseline_mb = raidBaselineBytes.HasValue ? Math.Round(raidBaselineBytes.Value / BytesPerMb, 2) : (double?)null,
                    inv_baseline_mb = invBaselineBytes.HasValue ? Math.Round(invBaselineBytes.Value / BytesPerMb, 2) : (double?)null,
                    last_gc_count = lastGcCount,
                    safety_collections_run = safetyCollectionsRun,
                    inventory_slices_run = inventorySlicesRun,
                    inventory_slices_skipped = inventorySlicesSkipped,
                    inventory_cycles_completed = inventoryCyclesCompleted
                };
            }
            catch (Exception ex)
            {
                raidGcController = new { error = ex.Message };
            }
        }

        return new
        {
            mode = gcMode.ToString(),
            is_incremental = isIncremental,
            incremental_slice_ms = incrementalSliceMs,
            gen0_collections = gen0Collections,
            raid_gc_controller = raidGcController
        };
    }

    private static object InspectAssetBundles(bool inRaid, int topN, List<string> anomalies)
    {
        int loadedCount = 0;
        int unnamedCount = 0;
        var names = new List<string>(64);

        try
        {
            IEnumerable<AssetBundle> bundles = AssetBundle.GetAllLoadedAssetBundles();
            if (bundles != null)
            {
                foreach (AssetBundle bundle in bundles)
                {
                    if (bundle == null) continue;
                    loadedCount++;
                    string name = bundle.name;
                    if (string.IsNullOrEmpty(name))
                    {
                        unnamedCount++;
                    }
                    else
                    {
                        names.Add(name);
                    }
                }
            }
        }
        catch
        {
        }

        int threshold = DiagHeuristics.GetAssetBundlesHighThreshold(inRaid);
        if (DiagHeuristics.IsAssetBundlesHigh(loadedCount, inRaid))
        {
            anomalies.Add("ASSET_BUNDLES_HIGH");
        }

        var topPrefixes = DiagHeuristics.SummarizeAssetBundlePrefixes(names, topN)
            .Select(p => new { prefix = p.Prefix, count = p.Count })
            .ToList();

        names.Sort(StringComparer.OrdinalIgnoreCase);

        return new
        {
            loaded_count = loadedCount,
            unnamed_count = unnamedCount,
            threshold,
            top_prefixes = topPrefixes,
            sample_names = names.Take(topN).ToList()
        };
    }

    private static object InspectEngineFixesHealth(List<string> anomalies)
    {
        var plugins = IL2CPPChainloader.Instance?.Plugins;
        if (plugins == null || !plugins.TryGetValue("com.odt.enginefixes", out var info) || info?.Instance == null)
        {
            return new { loaded = false };
        }

        try
        {
            Assembly asm = info.Instance.GetType().Assembly;
            Type gateType = asm.GetType("EngineFixes.Core.RuntimeGate");
            if (gateType == null)
            {
                // SPT 5.0 EngineFixes publishes its full snapshot via TelemetryBus ("enginefixes").
                // Mirror key counters here so memory.json consumers also see accurate 5.0 health.
                string v5Ver = info.Metadata?.Version?.ToString();
                bool masterEnabled = true;
                int? nativeActive = null;
                int? nativeTotal = null;
                int activeCaveCount = 0;
                int failedCount = 0;
                try
                {
                    MethodInfo snapMi = info.Instance.GetType().GetMethod("BuildStatusSnapshot", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    if (snapMi?.Invoke(info.Instance, null) is IDictionary snapDict)
                    {
                        if (snapDict["version"] is string sv && !string.IsNullOrEmpty(sv)) v5Ver = sv;
                        if (snapDict["master_enabled"] is bool me) masterEnabled = me;
                        if (snapDict["native"] is IDictionary natDict && natDict["counts"] is IDictionary countsDict)
                        {
                            if (countsDict["active"] is int a) nativeActive = a;
                            if (countsDict["total"] is int t) nativeTotal = t;
                            if (countsDict["caves"] is int c) activeCaveCount = c;
                            if (countsDict["failed"] is int f) failedCount += f;
                        }
                        if (snapDict["systems"] is IDictionary sysDict && sysDict["faulted"] is int sf)
                        {
                            failedCount += sf;
                        }
                    }
                }
                catch { }

                if (failedCount > 0)
                {
                    anomalies.Add($"ENGINEFIXES_FAILED_TOGGLES:{failedCount}");
                }

                return new
                {
                    loaded = true,
                    v5_telemetry_bus = true,
                    snapshot = "enginefixes",
                    version = v5Ver,
                    master_enabled = masterEnabled,
                    disabled_all = !masterEnabled,
                    native_active = nativeActive,
                    native_total = nativeTotal,
                    active_cave_count = activeCaveCount,
                    failed_count = failedCount
                };
            }

            Type patchEngineType = asm.GetType("EngineFixes.Core.NativePatchEngine");

            bool? inRaid = ReadStatic<bool?>(gateType, "InRaid");
            bool? inHideout = ReadStatic<bool?>(gateType, "InHideout");
            bool? disabledAll = ReadStatic<bool?>(gateType, "DisabledAll");
            bool? isFika = ReadStatic<bool?>(gateType, "IsFikaInstalled");
            bool? isHeadless = ReadStatic<bool?>(gateType, "IsHeadless");

            var activeCaves = new List<string>();
            try
            {
                MethodInfo getCaves = patchEngineType?.GetMethod("GetActiveCaves", BindingFlags.Public | BindingFlags.Static);
                object rawCaves = getCaves?.Invoke(null, null);
                if (rawCaves is IEnumerable<(string Name, ulong Start, ulong End)> typedCaves)
                {
                    foreach (var cave in typedCaves)
                    {
                        if (!string.IsNullOrEmpty(cave.Name))
                        {
                            activeCaves.Add(cave.Name);
                        }
                    }
                }
                else if (rawCaves is IEnumerable seq)
                {
                    const BindingFlags instFlags = BindingFlags.Instance | BindingFlags.Public;
                    foreach (object elem in seq)
                    {
                        if (elem == null) continue;
                        string name = elem.GetType().GetField("Item1", instFlags)?.GetValue(elem) as string;
                        if (!string.IsNullOrEmpty(name))
                        {
                            activeCaves.Add(name);
                        }
                    }
                }
            }
            catch
            {
            }

            var failedToggles = new List<object>();
            var unavailableToggles = new List<object>();
            try
            {
                const BindingFlags gateMethodFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                Type configEntryBaseType = typeof(ConfigEntryBase);
                MethodInfo isFailedMi = gateType?.GetMethod("IsFailed", gateMethodFlags, null, new[] { configEntryBaseType }, null);
                MethodInfo isUnavailableMi = gateType?.GetMethod("IsUnavailable", gateMethodFlags, null, new[] { configEntryBaseType }, null);
                bool hasExplicitUnavailableApi = isUnavailableMi != null;
                var seenEntries = new HashSet<ConfigEntryBase>();

                // Newer EngineFixes separates expected yields into UnavailableFeatures + IsUnavailable(ConfigEntryBase).
                FieldInfo unavailableField = gateType?.GetField("UnavailableFeatures", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (unavailableField?.GetValue(null) is IEnumerable<KeyValuePair<ConfigEntryBase, string>> unavailDict)
                {
                    foreach (var kv in unavailDict)
                    {
                        ConfigEntryBase entry = kv.Key;
                        if (entry != null) seenEntries.Add(entry);
                        unavailableToggles.Add(new
                        {
                            section = entry?.Definition?.Section,
                            key = entry?.Definition?.Key ?? "(unknown)",
                            reason = kv.Value ?? string.Empty
                        });
                    }
                }

                FieldInfo failedField = gateType?.GetField("FailedFeatures", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (failedField?.GetValue(null) is IEnumerable<KeyValuePair<ConfigEntryBase, string>> failedDict)
                {
                    foreach (var kv in failedDict)
                    {
                        ConfigEntryBase entry = kv.Key;
                        if (entry != null && !seenEntries.Add(entry))
                            continue;

                        string reason = kv.Value ?? string.Empty;
                        var toggleDto = new
                        {
                            section = entry?.Definition?.Section,
                            key = entry?.Definition?.Key ?? "(unknown)",
                            reason
                        };

                        bool? rawFailed = (entry != null && isFailedMi != null) ? (bool)isFailedMi.Invoke(null, new object[] { entry }) : (bool?)true;
                        bool? rawUnavailable = (entry != null && isUnavailableMi != null) ? (bool)isUnavailableMi.Invoke(null, new object[] { entry }) : (bool?)null;
                        bool legacyIsFailure = IsRuntimeFailureEntry(entry, reason);

                        RuntimeGateToggleState state = DiagHeuristics.ClassifyRuntimeGateToggle(
                            rawFailed,
                            rawUnavailable,
                            hasExplicitUnavailableApi,
                            legacyIsFailure);

                        if (state == RuntimeGateToggleState.Unavailable)
                        {
                            unavailableToggles.Add(toggleDto);
                        }
                        else if (state == RuntimeGateToggleState.Failed || legacyIsFailure)
                        {
                            failedToggles.Add(toggleDto);
                        }
                        else
                        {
                            unavailableToggles.Add(toggleDto);
                        }
                    }
                }

                FieldInfo nullCtxField = gateType?.GetField("FailedNullContexts", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (nullCtxField?.GetValue(null) is IEnumerable<KeyValuePair<string, byte>> nullCtxDict)
                {
                    foreach (var kv in nullCtxDict)
                    {
                        failedToggles.Add(new
                        {
                            section = (string)null,
                            key = kv.Key ?? "(null-context)",
                            reason = "RuntimeGate.Fail with null ConfigEntry"
                        });
                    }
                }
            }
            catch
            {
            }

            if (failedToggles.Count > 0)
            {
                anomalies.Add($"ENGINEFIXES_FAILED_TOGGLES:{failedToggles.Count}");
            }

            object systems = InspectEngineFixesSystems(asm);

            return new
            {
                loaded = true,
                version = info.Metadata?.Version?.ToString(),
                in_raid = inRaid,
                in_hideout = inHideout,
                disabled_all = disabledAll,
                is_fika = isFika,
                is_headless = isHeadless,
                active_cave_count = activeCaves.Count,
                active_caves = activeCaves,
                failed_toggles = failedToggles,
                unavailable_toggles = unavailableToggles,
                systems
            };
        }
        catch (Exception ex)
        {
            return new { loaded = true, error = ex.Message };
        }
    }

    private static object InspectEngineFixesSystems(Assembly asm)
    {
        if (asm == null) return null;
        try
        {
            Type loadingType = asm.GetType("EngineFixes.Systems.LoadingFixes");
            Type sceneLoadType = asm.GetType("EngineFixes.Systems.SceneLoadOpt");
            Type streamBundlesType = asm.GetType("EngineFixes.Systems.StreamableBundles");
            Type jitPrewarmType = asm.GetType("EngineFixes.Systems.JitPrewarmOpt");
            Type physicsGateType = asm.GetType("EngineFixes.Systems.PhysicsGateOpt");
            Type viewmodelType = asm.GetType("EngineFixes.Systems.ViewmodelInterpolation");
            Type assetPoolType = asm.GetType("EngineFixes.Systems.AssetPoolFixes");

            return new
            {
                loading_fixes = loadingType == null ? null : new
                {
                    initialized = ReadStatic<bool?>(loadingType, "_initialized"),
                    hooks_live = ReadStatic<bool?>(loadingType, "_hooksLive")
                },
                scene_load_opt = sceneLoadType == null ? null : new
                {
                    initialized = ReadStatic<bool?>(sceneLoadType, "_initialized"),
                    parallel_depth = ReadStatic<int?>(sceneLoadType, "_parallelDepth"),
                    pending_parallel_commits = ReadStatic<int?>(sceneLoadType, "_pendingParallelCommits")
                },
                streamable_bundles = streamBundlesType == null ? null : new
                {
                    armed = ReadStatic<bool?>(streamBundlesType, "_armed"),
                    bundles_total = ReadStatic<int?>(streamBundlesType, "_bundlesTotal"),
                    textures_total = ReadStatic<int?>(streamBundlesType, "_texturesTotal")
                },
                jit_prewarm_opt = jitPrewarmType == null ? null : new
                {
                    initialized = ReadStatic<bool?>(jitPrewarmType, "_initialized"),
                    armed = ReadStatic<bool?>(jitPrewarmType, "_armed"),
                    faulted = ReadStatic<bool?>(jitPrewarmType, "_faulted"),
                    recorded_stored = ReadStatic<int?>(jitPrewarmType, "_recordedStored"),
                    prewarm_compiled = ReadStatic<int?>(jitPrewarmType, "_prewarmCompiled"),
                    prewarm_skipped = ReadStatic<int?>(jitPrewarmType, "_prewarmSkipped"),
                    prewarm_quarantined = ReadStatic<int?>(jitPrewarmType, "_prewarmQuarantined")
                },
                physics_gate_opt = physicsGateType == null ? null : new
                {
                    initialized = ReadStatic<bool?>(physicsGateType, "_initialized"),
                    held_count = ReadStatic<int?>(physicsGateType, "_heldCount")
                },
                viewmodel_interpolation = viewmodelType == null ? null : new
                {
                    initialized = ReadStatic<bool?>(viewmodelType, "_initialized"),
                    swapped = ReadStatic<bool?>(viewmodelType, "_swapped"),
                    tracked_fixed_step = ReadStatic<float?>(viewmodelType, "_trackedFixedStep")
                },
                asset_pool_fixes = assetPoolType == null ? null : new
                {
                    initialized = ReadStatic<bool?>(assetPoolType, "_initialized"),
                    released_duplicate_tokens = ReadStatic<int?>(assetPoolType, "_releasedDuplicateTokens"),
                    destroyed_orphaned_pool_objects = ReadStatic<int?>(assetPoolType, "_destroyedOrphanedPoolObjects"),
                    cleaned_zombie_pools = ReadStatic<int?>(assetPoolType, "_cleanedZombiePools"),
                    evicted_dont_destroy_pools = ReadStatic<int?>(assetPoolType, "_evictedDontDestroyPools"),
                    disposed_zombie_player_pools = ReadStatic<int?>(assetPoolType, "_disposedZombiePlayerPools")
                }
            };
        }
        catch
        {
            return null;
        }
    }

    internal static bool IsRuntimeFailureEntry(ConfigEntryBase entry, string reason)
    {
        if (entry?.Description?.Tags != null)
        {
            foreach (object tag in entry.Description.Tags)
            {
                if (tag == null) continue;
                Type t = tag.GetType();
                string dispName = t.GetField("DispName", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(tag) as string
                    ?? t.GetProperty("DispName", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(tag) as string;
                if (!string.IsNullOrEmpty(dispName) && dispName.IndexOf("(failed:", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }
        }

        if (!string.IsNullOrEmpty(reason))
        {
            int colonIdx = reason.IndexOf(':');
            if (colonIdx > 0)
            {
                string prefix = reason.Substring(0, colonIdx).Trim();
                if (prefix.IndexOf(' ') < 0 && prefix.EndsWith("Exception", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool? InvokeStaticBoolMethod(Type type, string methodName)
    {
        if (type == null) return null;
        try
        {
            MethodInfo mi = type.GetMethod(
                methodName,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                null,
                Type.EmptyTypes,
                null);
            if (mi != null && mi.ReturnType == typeof(bool))
            {
                return (bool)mi.Invoke(null, null);
            }
        }
        catch
        {
        }
        return null;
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
}
