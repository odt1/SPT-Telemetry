using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Unity.IL2CPP;
using Comfort.Common;
using EFT;
using Il2CppInterop.Runtime.InteropTypes;
using OdtTelemetry.Config;
using OdtTelemetry.Core;
using UnityEngine;

namespace OdtTelemetry.Domains;

/// <summary>
/// Slim SPT 5.0 IL2CPP + CoreCLR post-raid leak scanner ("leaks").
/// Scans loaded CoreCLR third-party plugin static fields for retained Il2CppObjectBase raid wrappers
/// (Player, BotOwner, GameWorld, destroyed UnityEngine.Object handles) and tracks post-raid
/// Il2CppObjectPool / AssetBundle / RenderTexture / Unity resource deltas.
/// Off by default on raid exit (TelemetryConfig.EnablePostRaidLeakScan); always available via /snapshot/leaks?now=true.
/// </summary>
internal sealed class LeakWatchdogDomain : ITelemetryDomain
{
    private const double BytesPerMb = 1048576.0;
    private const int MaxCollectionEntries = 128;
    private const int MaxFindings = 100;

    private bool _wasInRaid;
    private int _pendingRaidExitTicks;
    private ResourceSnapshot _baselineResources;
    private object _lastScanResult;
    private string _lastScanUtc;

    public string Name => "leaks";

    public void Register(TelemetryRegistry registry)
    {
        registry.RegisterSnapshot("leaks", SnapshotLeaks, "now", "resources");
    }

    public void OnTick2Hz(ref WorldScalars scalars)
    {
        if (scalars.InRaid && !_wasInRaid)
        {
            _baselineResources ??= CaptureResourceSnapshot(includeHeavyUnityScan: false);
            _pendingRaidExitTicks = 0;
        }
        else if (!scalars.InRaid && _wasInRaid)
        {
            if (TelemetryConfig.EnablePostRaidLeakScan != null && TelemetryConfig.EnablePostRaidLeakScan.Value)
            {
                // Wait ~3 seconds (6 ticks at 2 Hz) after raid exit so EFT finishes scene unload.
                _pendingRaidExitTicks = 6;
            }
        }
        _wasInRaid = scalars.InRaid;

        if (_pendingRaidExitTicks > 0)
        {
            _pendingRaidExitTicks--;
            if (_pendingRaidExitTicks == 0 && !scalars.InRaid)
            {
                try
                {
                    _lastScanResult = RunScan(inRaid: false, includeResources: true, trigger: "post_raid_auto");
                    _lastScanUtc = DateTime.UtcNow.ToString("O");
                }
                catch (Exception ex)
                {
                    Plugin.Log?.LogWarning($"[ODT-Telemetry] Post-raid leak scan failed: {ex.Message}");
                }
            }
        }
    }

    public void OnShutdown()
    {
        _wasInRaid = false;
        _pendingRaidExitTicks = 0;
    }

    private object SnapshotLeaks(Dictionary<string, string> query)
    {
        bool runNow = IsTruthy(query, "now");
        bool includeResources = IsTruthy(query, "resources");

        GameWorld gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        bool inRaid = RaidControlDomain.IsGameWorldInRaid(gw);

        if (runNow)
        {
            _lastScanResult = RunScan(inRaid, includeResources, trigger: "on_demand");
            _lastScanUtc = DateTime.UtcNow.ToString("O");
        }

        return new
        {
            auto_post_raid_scan_enabled = TelemetryConfig.EnablePostRaidLeakScan != null && TelemetryConfig.EnablePostRaidLeakScan.Value,
            in_raid = inRaid,
            last_scan_utc = _lastScanUtc,
            last_scan = _lastScanResult,
            current_resources = includeResources && !runNow ? BuildResourcePayload(CaptureResourceSnapshot(true), _baselineResources) : null
        };
    }

    private object RunScan(bool inRaid, bool includeResources, string trigger)
    {
        var anomalies = new List<string>();
        var findings = new List<object>();
        int pluginsScanned = 0;
        int typesScanned = 0;
        int fieldsScanned = 0;

        var plugins = IL2CPPChainloader.Instance?.Plugins;
        var visitedAsms = new HashSet<Assembly>();
        if (plugins != null)
        {
            foreach (var kv in plugins)
            {
                var info = kv.Value;
                object inst = info?.Instance;
                if (inst == null) continue;
                Assembly asm = inst.GetType().Assembly;
                if (asm == null || !visitedAsms.Add(asm)) continue;

                string guid = info.Metadata?.GUID ?? kv.Key ?? asm.GetName().Name;
                if (string.Equals(guid, ModInfo.Guid, StringComparison.OrdinalIgnoreCase)) continue;
                var owner = ModOwnership.ResolveAssembly(asm);
                if (!owner.IsPlugin) continue;

                pluginsScanned++;
                ScanPluginAssembly(asm, guid, info.Metadata?.Name ?? guid, inRaid, findings, ref typesScanned, ref fieldsScanned);
                if (findings.Count >= MaxFindings) break;
            }
        }

        if (findings.Count > 0)
        {
            anomalies.Add($"RETAINED_IL2CPP_RAID_WRAPPERS:{findings.Count}");
        }

        ResourceSnapshot current = CaptureResourceSnapshot(includeHeavyUnityScan: includeResources);
        _baselineResources ??= current;

        if (!inRaid && current.PoolLiveCachedCount > 0 && _baselineResources.PoolLiveCachedCount > 0)
        {
            int liveDelta = current.PoolLiveCachedCount - _baselineResources.PoolLiveCachedCount;
            if (liveDelta > 25000)
            {
                // Reclaim short-lived wrappers from in-raid diagnostic walks (FindObjectsByType/FindObjectsOfTypeAll)
                // before flagging a genuine strongly-rooted Il2CppObjectPool leak.
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
                current.CoreClrMb = Math.Round(GC.GetTotalMemory(false) / BytesPerMb, 2);
                if (Il2CppSymbolResolver.TryReadObjectPoolStats(out int postCached, out int postLive, out _, out _))
                {
                    current.PoolCachedCount = postCached;
                    current.PoolLiveCachedCount = postLive;
                    liveDelta = current.PoolLiveCachedCount - _baselineResources.PoolLiveCachedCount;
                }
                if (liveDelta > 25000)
                {
                    anomalies.Add($"IL2CPP_OBJECT_POOL_GROWTH:+{liveDelta}");
                }
            }
        }

        return new
        {
            trigger,
            in_raid = inRaid,
            plugins_scanned = pluginsScanned,
            types_scanned = typesScanned,
            static_fields_scanned = fieldsScanned,
            finding_count = findings.Count,
            findings_capped = findings.Count >= MaxFindings,
            anomaly_count = anomalies.Count,
            anomalies,
            findings,
            resources = BuildResourcePayload(current, _baselineResources)
        };
    }

    private static void ScanPluginAssembly(
        Assembly asm,
        string modGuid,
        string modName,
        bool inRaid,
        List<object> findings,
        ref int typesScanned,
        ref int fieldsScanned)
    {
        Type[] types;
        try { types = asm.GetTypes(); }
        catch (ReflectionTypeLoadException rtle) { types = rtle.Types; }
        catch { return; }
        if (types == null) return;

        const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        for (int ti = 0; ti < types.Length && findings.Count < MaxFindings; ti++)
        {
            Type t = types[ti];
            if (t == null || t.ContainsGenericParameters) continue;
            typesScanned++;

            FieldInfo[] fields;
            try { fields = t.GetFields(flags); }
            catch { continue; }

            for (int fi = 0; fi < fields.Length && findings.Count < MaxFindings; fi++)
            {
                FieldInfo f = fields[fi];
                if (f.IsLiteral) continue;
                Type ft = f.FieldType;
                if (ft.IsPrimitive || ft == typeof(string) || ft.IsEnum) continue;

                fieldsScanned++;
                object val;
                try { val = f.GetValue(null); }
                catch { continue; }
                if (val == null) continue;

                InspectCandidateValue(val, modGuid, modName, t.FullName, f.Name, inRaid, findings, depth: 0);
            }
        }
    }

    private static void InspectCandidateValue(
        object val,
        string modGuid,
        string modName,
        string typeName,
        string fieldName,
        bool inRaid,
        List<object> findings,
        int depth)
    {
        if (val == null || findings.Count >= MaxFindings) return;

        if (val is Il2CppObjectBase ilObj)
        {
            if (ClassifyRetainedIl2CppWrapper(ilObj, inRaid, out string reason, out string runtimeType))
            {
                findings.Add(new
                {
                    mod_guid = modGuid,
                    mod_name = modName,
                    holder_type = typeName,
                    field = fieldName,
                    wrapper_type = ilObj.GetType().Name,
                    runtime_type = runtimeType,
                    reason
                });
                return;
            }
            if (depth >= 1) return;
            // Fall through for Il2CppSystem.Collections.Generic.* (List/HashSet/Dictionary) so retained wrappers
            // stored inside IL2CPP collections held on plugin statics are still inspected.
            string fullName = ilObj.GetType().FullName ?? string.Empty;
            if (!fullName.StartsWith("Il2CppSystem.Collections.", StringComparison.Ordinal))
            {
                return;
            }
        }

        if (depth >= 1) return;

        if (val is IDictionary dict)
        {
            int count = 0;
            try
            {
                foreach (DictionaryEntry de in dict)
                {
                    if (++count > MaxCollectionEntries || findings.Count >= MaxFindings) break;
                    if (de.Key is Il2CppObjectBase)
                        InspectCandidateValue(de.Key, modGuid, modName, typeName, $"{fieldName}[key]", inRaid, findings, 1);
                    if (de.Value is Il2CppObjectBase)
                        InspectCandidateValue(de.Value, modGuid, modName, typeName, $"{fieldName}[val]", inRaid, findings, 1);
                }
            }
            catch { }
        }
        else if (val is IEnumerable seq && val is not string)
        {
            int count = 0;
            try
            {
                foreach (object item in seq)
                {
                    if (++count > MaxCollectionEntries || findings.Count >= MaxFindings) break;
                    if (item is Il2CppObjectBase)
                        InspectCandidateValue(item, modGuid, modName, typeName, $"{fieldName}[]", inRaid, findings, 1);
                }
            }
            catch { }
        }
        else if (val is Il2CppObjectBase ilCol)
        {
            // Il2CppSystem.Collections.Generic.* wrappers implement Il2CppSystem.Collections.IEnumerable
            // (or expose duck-typed GetEnumerator/MoveNext/Current), NOT BCL System.Collections.IEnumerable.
            string colFullName = ilCol.GetType().FullName ?? string.Empty;
            if (colFullName.StartsWith("Il2CppSystem.Collections.Generic.Dictionary`", StringComparison.Ordinal))
            {
                try
                {
                    var t = ilCol.GetType();
                    var keysObj = t.GetProperty("Keys", BindingFlags.Public | BindingFlags.Instance)?.GetValue(ilCol);
                    var valsObj = t.GetProperty("Values", BindingFlags.Public | BindingFlags.Instance)?.GetValue(ilCol);
                    InspectIl2CppCollection(keysObj, modGuid, modName, typeName, $"{fieldName}[key]", inRaid, findings);
                    InspectIl2CppCollection(valsObj, modGuid, modName, typeName, $"{fieldName}[val]", inRaid, findings);
                }
                catch { }
            }
            else if (colFullName.StartsWith("Il2CppSystem.Collections.", StringComparison.Ordinal))
            {
                InspectIl2CppCollection(ilCol, modGuid, modName, typeName, $"{fieldName}[]", inRaid, findings);
            }
        }
    }

    private static void InspectIl2CppCollection(
        object col,
        string modGuid,
        string modName,
        string typeName,
        string label,
        bool inRaid,
        List<object> findings)
    {
        if (col == null || findings.Count >= MaxFindings) return;
        if (col is IEnumerable bclSeq && col is not string)
        {
            int count = 0;
            try
            {
                foreach (object item in bclSeq)
                {
                    if (++count > MaxCollectionEntries || findings.Count >= MaxFindings) break;
                    if (item is Il2CppObjectBase)
                        InspectCandidateValue(item, modGuid, modName, typeName, label, inRaid, findings, 1);
                }
            }
            catch { }
            return;
        }

        // Duck-typed GetEnumerator() / MoveNext() / Current works across Il2CppSystem.Collections.Generic
        // List<T>, HashSet<T>, Queue<T>, Stack<T>, Dictionary.KeyCollection, and Dictionary.ValueCollection.
        object enumerator = null;
        try
        {
            var getEnum = col.GetType().GetMethod("GetEnumerator", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            if (getEnum != null)
            {
                enumerator = getEnum.Invoke(col, null);
            }
            else if (col is Il2CppObjectBase ilBase)
            {
                var ilEnum = ilBase.TryCast<Il2CppSystem.Collections.IEnumerable>();
                if (ilEnum != null) enumerator = ilEnum.GetEnumerator();
            }
            if (enumerator == null) return;

            var et = enumerator.GetType();
            var moveNext = et.GetMethod("MoveNext", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            var currentProp = et.GetProperty("Current", BindingFlags.Public | BindingFlags.Instance);
            if (moveNext == null || currentProp == null) return;

            int count = 0;
            while (count < MaxCollectionEntries && findings.Count < MaxFindings)
            {
                if (moveNext.Invoke(enumerator, null) is not bool hasNext || !hasNext) break;
                count++;
                object item = currentProp.GetValue(enumerator);
                if (item == null) continue;
                if (item is Il2CppObjectBase ilItem)
                {
                    string itemFull = ilItem.GetType().FullName ?? string.Empty;
                    if (itemFull.StartsWith("Il2CppSystem.Collections.Generic.KeyValuePair`", StringComparison.Ordinal))
                    {
                        var kvType = ilItem.GetType();
                        object k = kvType.GetProperty("Key", BindingFlags.Public | BindingFlags.Instance)?.GetValue(ilItem);
                        object v = kvType.GetProperty("Value", BindingFlags.Public | BindingFlags.Instance)?.GetValue(ilItem);
                        if (k is Il2CppObjectBase)
                            InspectCandidateValue(k, modGuid, modName, typeName, $"{label}[key]", inRaid, findings, 1);
                        if (v is Il2CppObjectBase)
                            InspectCandidateValue(v, modGuid, modName, typeName, $"{label}[val]", inRaid, findings, 1);
                    }
                    else
                    {
                        InspectCandidateValue(ilItem, modGuid, modName, typeName, label, inRaid, findings, 1);
                    }
                }
            }
        }
        catch { }
        finally
        {
            if (enumerator is IDisposable disp)
            {
                try { disp.Dispose(); } catch { }
            }
        }
    }

    private static bool ClassifyRetainedIl2CppWrapper(Il2CppObjectBase obj, bool inRaid, out string reason, out string runtimeType)
    {
        reason = null;
        runtimeType = RenderStackDomain.GetIl2CppRuntimeClassName(obj) ?? obj.GetType().Name;

        if (obj.Pointer == IntPtr.Zero) return false;

        var uo = obj.TryCast<UnityEngine.Object>();
        if (uo != null && !uo)
        {
            reason = "destroyed_unity_object_wrapper";
            return true;
        }

        if (!inRaid)
        {
            if (obj.TryCast<Player>() != null) { reason = "raid_player_retained_in_menu"; return true; }
            if (obj.TryCast<BotOwner>() != null) { reason = "raid_bot_retained_in_menu"; return true; }
            if (obj.TryCast<GameWorld>() != null && obj.TryCast<HideoutGameWorld>() == null)
            {
                reason = "raid_gameworld_retained_in_menu";
                return true;
            }
        }

        return false;
    }

    private sealed class ResourceSnapshot
    {
        public double CoreClrMb;
        public double BoehmUsedMb;
        public int PoolCachedCount;
        public int PoolLiveCachedCount;
        public int AssetBundleCount;
        public int RenderTextureCount;
        public double RenderTextureMb;
        public int? Texture2DCount;
        public int? MeshCount;
        public int? MaterialCount;
        public int? AudioClipCount;
    }

    private static ResourceSnapshot CaptureResourceSnapshot(bool includeHeavyUnityScan)
    {
        var snap = new ResourceSnapshot
        {
            CoreClrMb = Math.Round(GC.GetTotalMemory(false) / BytesPerMb, 2),
            BoehmUsedMb = Math.Round(Il2CppSymbolResolver.GetBoehmUsedMb(), 2)
        };

        if (Il2CppSymbolResolver.TryReadObjectPoolStats(out int cached, out int liveCached, out _, out _))
        {
            snap.PoolCachedCount = cached;
            snap.PoolLiveCachedCount = liveCached;
        }

        try
        {
            var bundles = AssetBundle.GetAllLoadedAssetBundles();
            if (bundles != null)
            {
                int count = 0;
                foreach (var b in bundles) if (b != null) count++;
                snap.AssetBundleCount = count;
            }
        }
        catch { }

        try
        {
            var rts = ReplaySnapshotBundler.SharedRenderTexturesForBundle ?? Resources.FindObjectsOfTypeAll<RenderTexture>();
            long bytes = 0;
            int created = 0;
            for (int i = 0; i < rts.Length; i++)
            {
                var rt = rts[i];
                if (rt == null || !rt.IsCreated()) continue;
                created++;
                bytes += UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(rt);
            }
            snap.RenderTextureCount = created;
            snap.RenderTextureMb = Math.Round(bytes / BytesPerMb, 2);
        }
        catch { }

        if (includeHeavyUnityScan)
        {
            try { snap.Texture2DCount = Resources.FindObjectsOfTypeAll<Texture2D>().Length; } catch { }
            try { snap.MeshCount = Resources.FindObjectsOfTypeAll<Mesh>().Length; } catch { }
            try { snap.MaterialCount = Resources.FindObjectsOfTypeAll<Material>().Length; } catch { }
            try { snap.AudioClipCount = Resources.FindObjectsOfTypeAll<AudioClip>().Length; } catch { }
        }

        return snap;
    }

    private static object BuildResourcePayload(ResourceSnapshot cur, ResourceSnapshot baseline)
    {
        return new
        {
            coreclr_mb = cur.CoreClrMb,
            boehm_used_mb = cur.BoehmUsedMb,
            il2cpp_pool_cached = cur.PoolCachedCount,
            il2cpp_pool_live_cached = cur.PoolLiveCachedCount,
            il2cpp_pool_delta_from_baseline = baseline != null ? cur.PoolCachedCount - baseline.PoolCachedCount : 0,
            il2cpp_pool_live_delta_from_baseline = baseline != null ? cur.PoolLiveCachedCount - baseline.PoolLiveCachedCount : 0,
            asset_bundles_loaded = cur.AssetBundleCount,
            asset_bundles_delta = baseline != null ? cur.AssetBundleCount - baseline.AssetBundleCount : 0,
            render_textures_created = cur.RenderTextureCount,
            render_textures_mb = cur.RenderTextureMb,
            texture2d_count = cur.Texture2DCount,
            mesh_count = cur.MeshCount,
            material_count = cur.MaterialCount,
            audio_clip_count = cur.AudioClipCount
        };
    }

    private static bool IsTruthy(Dictionary<string, string> query, string key)
        => query != null && query.TryGetValue(key, out string v) &&
           (v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase));
}
