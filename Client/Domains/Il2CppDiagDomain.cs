using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx.Unity.IL2CPP;
using Newtonsoft.Json.Linq;
using OdtTelemetry.Core;

namespace OdtTelemetry.Domains;

// SPT 5.0 IL2CPP + CoreCLR .NET 10 runtime diagnostics domain ("il2cpp").
// Surfaces Boehm vs CoreCLR heaps, Il2CppObjectPool wrapper pressure, MethodAddressToToken.db symbolizer
// status, live RVA resolution action (`il2cpp/resolve_rva`), UnityExplorerXDX detection, and tushonka.log health.
internal sealed class Il2CppDiagDomain : ITelemetryDomain
{
    private const double BytesPerMb = 1048576.0;

    public string Name => "il2cpp";

    public void Register(TelemetryRegistry registry)
    {
        registry.RegisterSnapshot("il2cpp", SnapshotIl2Cpp);
        registry.RegisterAction("il2cpp", "resolve_rva", ActionResolveRva, "rva", "addresses", "signature");
    }

    public void OnTick2Hz(ref WorldScalars scalars)
    {
    }

    public void OnShutdown()
    {
    }

    internal static bool DetectUnityExplorer(out string guid, out string version)
    {
        guid = null;
        version = null;
        try
        {
            var plugins = IL2CPPChainloader.Instance?.Plugins;
            if (plugins == null) return false;
            foreach (var kv in plugins)
            {
                string g = kv.Key ?? string.Empty;
                string name = kv.Value?.Metadata?.Name ?? string.Empty;
                if (g.IndexOf("unityexplorer", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("UnityExplorer", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    guid = g;
                    version = kv.Value?.Metadata?.Version?.ToString() ?? "unknown";
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    private static object SnapshotIl2Cpp(Dictionary<string, string> query)
    {
        Il2CppSymbolResolver.EnsureInitialized();

        bool hasBoehm = Il2CppSymbolResolver.TryReadBoehmGcBytes(out long boehmUsed, out long boehmHeap, out bool boehmDisabled);
        bool hasPool = Il2CppSymbolResolver.TryReadObjectPoolStats(
            out int poolCached, out int poolLiveCached, out int poolDisplaced, out int poolLiveDisplaced);
        var gcInfo = GC.GetGCMemoryInfo();
        bool hasUe = DetectUnityExplorer(out string ueGuid, out string ueVersion);

        int interopLoaded = 0;
        int totalLoaded = 0;
        string interopDir = null;
        try
        {
            interopDir = Path.Combine(BepInEx.Paths.BepInExRootPath, "interop");
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                totalLoaded++;
                try
                {
                    if (!asm.IsDynamic && !string.IsNullOrEmpty(asm.Location) &&
                        !string.IsNullOrEmpty(interopDir) &&
                        asm.Location.StartsWith(interopDir, StringComparison.OrdinalIgnoreCase))
                    {
                        interopLoaded++;
                    }
                }
                catch { }
            }
        }
        catch { }

        object tushonkaLogs = InspectTushonkaLogs();

        return new
        {
            runtime = "IL2CPP + CoreCLR .NET 10",
            clr_version = Environment.Version.ToString(),
            boehm_gc = new
            {
                available = hasBoehm,
                used_mb = Math.Round(boehmUsed / BytesPerMb, 2),
                heap_mb = Math.Round(boehmHeap / BytesPerMb, 2),
                disabled = boehmDisabled
            },
            coreclr_gc = new
            {
                total_memory_mb = Math.Round(GC.GetTotalMemory(false) / BytesPerMb, 2),
                heap_size_mb = Math.Round(gcInfo.HeapSizeBytes / BytesPerMb, 2),
                committed_mb = Math.Round(gcInfo.TotalCommittedBytes / BytesPerMb, 2),
                fragmented_mb = Math.Round(gcInfo.FragmentedBytes / BytesPerMb, 2),
                pause_time_pct = Math.Round(gcInfo.PauseTimePercentage, 2),
                gen0 = GC.CollectionCount(0),
                gen1 = GC.CollectionCount(1),
                gen2 = GC.CollectionCount(2)
            },
            object_pool = new
            {
                available = hasPool,
                cached_entries = poolCached,
                live_cached_entries = poolLiveCached,
                displaced_entries = poolDisplaced,
                live_displaced_entries = poolLiveDisplaced
            },
            symbol_resolver = new
            {
                ready = Il2CppSymbolResolver.IsReady,
                error = Il2CppSymbolResolver.LoadError,
                map_path = Il2CppSymbolResolver.MapPath,
                method_count = Il2CppSymbolResolver.MethodCount,
                assembly_count = Il2CppSymbolResolver.AssemblyCount,
                game_assembly_base = Il2CppSymbolResolver.GameAssemblyBase != 0 ? $"0x{Il2CppSymbolResolver.GameAssemblyBase:X}" : null,
                game_assembly_size_bytes = Il2CppSymbolResolver.GameAssemblySize
            },
            assemblies = new
            {
                total_loaded = totalLoaded,
                interop_loaded = interopLoaded
            },
            unity_explorer = new
            {
                detected = hasUe,
                guid = ueGuid,
                version = ueVersion,
                bridge_phase = "active (domain: ue)"
            },
            tushonka_logs = tushonkaLogs
        };
    }

    private static object ActionResolveRva(JObject body)
    {
        var list = new List<string>();
        string single = body?.Value<string>("rva") ?? body?.Value<string>("address");
        if (!string.IsNullOrWhiteSpace(single)) list.Add(single.Trim());

        if (body?["addresses"] is JArray arr)
        {
            for (int i = 0; i < arr.Count && list.Count < 1024; i++)
            {
                string s = arr[i]?.ToString();
                if (!string.IsNullOrWhiteSpace(s)) list.Add(s.Trim());
            }
        }

        if (list.Count == 0)
        {
            throw new ArgumentException("il2cpp/resolve_rva requires 'rva', 'address', or 'addresses' array.");
        }

        bool sig = body?.Value<bool?>("signature") ?? true;
        return Il2CppSymbolResolver.ResolveBatch(list, sig);
    }

    private static object InspectTushonkaLogs()
    {
        var dirs = new List<string>(2);
        try { if (!string.IsNullOrEmpty(BepInEx.Paths.BepInExRootPath)) dirs.Add(BepInEx.Paths.BepInExRootPath); } catch { }
        try { if (!string.IsNullOrEmpty(BepInEx.Paths.GameRootPath)) dirs.Add(BepInEx.Paths.GameRootPath); } catch { }

        string mainPath = null;
        long mainBytes = 0;
        var tailLines = new List<string>();
        var faultFiles = new List<object>();

        for (int i = 0; i < dirs.Count; i++)
        {
            string d = dirs[i];
            if (!Directory.Exists(d)) continue;
            if (mainPath == null)
            {
                string candidate = Path.Combine(d, "tushonka.log");
                if (File.Exists(candidate))
                {
                    mainPath = candidate;
                    try
                    {
                        var fi = new FileInfo(candidate);
                        mainBytes = fi.Length;
                        using var fs = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        using var sr = new StreamReader(fs);
                        var ring = new Queue<string>(12);
                        string line;
                        while ((line = sr.ReadLine()) != null)
                        {
                            if (ring.Count >= 10) ring.Dequeue();
                            ring.Enqueue(line);
                        }
                        tailLines.AddRange(ring);
                    }
                    catch { }
                }
            }

            try
            {
                foreach (var f in new DirectoryInfo(d).GetFiles("tushonka.fault.*.log").OrderByDescending(x => x.LastWriteTimeUtc).Take(5))
                {
                    faultFiles.Add(new
                    {
                        name = f.Name,
                        size_bytes = f.Length,
                        mtime_utc = f.LastWriteTimeUtc.ToString("O")
                    });
                }
            }
            catch { }
        }

        return new
        {
            found = mainPath != null,
            path = mainPath,
            size_bytes = mainBytes,
            tail = tailLines,
            fault_logs = faultFiles
        };
    }
}
