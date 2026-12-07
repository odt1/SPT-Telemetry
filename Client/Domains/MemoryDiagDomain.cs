using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using Comfort.Common;
using EFT;
using OdtTelemetry.Core;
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
        bool inRaid = RaidControlDomain.IsGameWorldInRaid(gw);

        object managedAndNative = InspectManagedAndNative(anomalies);
        object gcInfo = InspectGc(inRaid, anomalies, infoNotes);
        object assetBundles = InspectAssetBundles(inRaid, topN, anomalies);
        object engineFixesHealth = InspectEngineFixesHealth(anomalies);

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
            enginefixes_health = engineFixesHealth
        };
    }

    private static object InspectManagedAndNative(List<string> anomalies)
    {
        double gcTotalMb = Math.Round(GC.GetTotalMemory(false) / BytesPerMb, 2);
        double monoUsedMb = Math.Round(Profiler.GetMonoUsedSizeLong() / BytesPerMb, 2);
        double monoHeapMb = Math.Round(Profiler.GetMonoHeapSizeLong() / BytesPerMb, 2);
        double unityAllocMb = Math.Round(Profiler.GetTotalAllocatedMemoryLong() / BytesPerMb, 2);
        double unityReservedMb = Math.Round(Profiler.GetTotalReservedMemoryLong() / BytesPerMb, 2);
        double unityUnusedReservedMb = Math.Round(Profiler.GetTotalUnusedReservedMemoryLong() / BytesPerMb, 2);
        double unityGfxDriverMb = 0.0;
        try
        {
            unityGfxDriverMb = Math.Round(Profiler.GetAllocatedMemoryForGraphicsDriver() / BytesPerMb, 2);
        }
        catch
        {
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
            gc_total_memory_mb = gcTotalMb,
            mono_used_mb = monoUsedMb,
            mono_heap_mb = monoHeapMb,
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
        if (Chainloader.PluginInfos.TryGetValue("com.odt.enginefixes", out var info) && info?.Instance != null)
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
        if (!Chainloader.PluginInfos.TryGetValue("com.odt.enginefixes", out var info) || info?.Instance == null)
        {
            return new { loaded = false };
        }

        try
        {
            Assembly asm = info.Instance.GetType().Assembly;
            Type gateType = asm.GetType("EngineFixes.Core.RuntimeGate");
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
                unavailable_toggles = unavailableToggles
            };
        }
        catch (Exception ex)
        {
            return new { loaded = true, error = ex.Message };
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
