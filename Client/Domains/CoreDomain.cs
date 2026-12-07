using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OdtTelemetry.Config;
using OdtTelemetry.Core;
using UnityEngine;
using UnityEngine.Rendering.PostProcessing;
using UnityEngine.SceneManagement;

namespace OdtTelemetry.Domains;

internal sealed class CoreDomain : ITelemetryDomain
{
    private const string ModProfilerGuid = "com.maschine.ModProfiler";
    private static readonly ConcurrentDictionary<string, (string ProductVersion, string FileVersion)> VersionInfoCache =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, bool> PluginEnabledCache =
        new(StringComparer.OrdinalIgnoreCase);
    private static int _mainThreadId;

    private static readonly string[] RootGraphicsDllPatterns =
    {
        "dxgi.dll", "d3d11.dll", "d3d12.dll", "dinput8.dll", "opengl32.dll",
        "winhttp.dll", "version.dll", "ReShade*.dll", "SpecialK*.dll",
        "nvngx_dlss*.dll", "sl.*.dll"
    };

    private static readonly (string Name, Type[] ParamTypes)[] ModProbeLifecycleMethods =
    {
        ("Update", Type.EmptyTypes),
        ("LateUpdate", Type.EmptyTypes),
        ("FixedUpdate", Type.EmptyTypes),
        ("OnGUI", Type.EmptyTypes),
        ("OnPreCull", Type.EmptyTypes),
        ("OnPreRender", Type.EmptyTypes),
        ("OnPostRender", Type.EmptyTypes),
        ("OnRenderImage", new[] { typeof(RenderTexture), typeof(RenderTexture) }),
        ("OnRenderObject", Type.EmptyTypes)
    };

    public string Name => "core";

    public void Register(TelemetryRegistry registry)
    {
        _mainThreadId = Environment.CurrentManagedThreadId;
        registry.RegisterMutator(new BepInExConfigMutator());

        registry.RegisterSnapshot("mods", SnapshotMods);
        registry.RegisterSnapshot("configs", SnapshotConfigs);

        registry.RegisterAction("core", "set_config", ActionSetConfig);
        registry.RegisterAction("core", "inspect", ActionInspect);
        registry.RegisterAction("core", "screenshot", ActionScreenshot);
        registry.RegisterAction("core", "modprofiler", ActionModProfiler);

        registry.RegisterProbePreset("mods", BuildModsProbe);
    }

    public void OnTick2Hz(ref WorldScalars scalars)
    {
        // 2 Hz DXGI 1.4 local/non-local VRAM & optional NVML GPU telemetry (~15 us, zero admin).
        if (HangWatchdog.TryQueryVramInfo(out double localMb, out double budgetMb, out double nonlocalMb, out _))
        {
            scalars.VramLocalMb = (float)localMb;
            scalars.VramNonlocalMb = (float)nonlocalMb;
            scalars.VramBudgetMb = (float)budgetMb;
        }
        else
        {
            scalars.VramLocalMb = -1f;
            scalars.VramNonlocalMb = -1f;
            scalars.VramBudgetMb = -1f;
        }

        if (HangWatchdog.TryQueryGpuInfo(out var gpu))
        {
            scalars.GpuUtilPct = (short)gpu.GpuUtilPct;
            scalars.GpuClockMhz = (short)gpu.GpuClockMhz;
            scalars.GpuTempC = (short)gpu.TempC;
            scalars.GpuThrottleMask = gpu.ThrottleReasons;
        }
        else
        {
            scalars.GpuUtilPct = -1;
            scalars.GpuClockMhz = -1;
            scalars.GpuTempC = -1;
            scalars.GpuThrottleMask = 0UL;
        }
    }

    internal static void CapturePluginEnabledMapOnMainThread()
    {
        var plugins = Chainloader.PluginInfos;
        if (plugins == null) return;
        var activeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in plugins)
        {
            var inst = kv.Value?.Instance;
            if (inst == null)
            {
                PluginEnabledCache.TryRemove(kv.Key, out _);
                continue;
            }
            try
            {
                PluginEnabledCache[kv.Key] = inst.enabled;
                activeKeys.Add(kv.Key);
            }
            catch
            {
                PluginEnabledCache.TryRemove(kv.Key, out _);
            }
        }
        foreach (var staleKey in PluginEnabledCache.Keys)
        {
            if (!activeKeys.Contains(staleKey))
            {
                PluginEnabledCache.TryRemove(staleKey, out _);
            }
        }
    }

    public void OnShutdown()
    {
    }

    // -------------------------------------------------------------------------
    // Mutator: bepinex:<guid>:<section>:<key>
    // -------------------------------------------------------------------------

    private sealed class SavedConfigState
    {
        public ConfigFile Config;
        public ConfigEntryBase Entry;
        public object OriginalValue;
    }

    private sealed class BepInExConfigMutator : IMutatorHandler
    {
        public string Prefix => "bepinex:";
        public string Description => "Live BepInEx ConfigEntry mutator (bepinex:<guid>:<section>:<key>) with scoped SaveOnConfigSet=false and exact restore.";

        public bool CanHandle(string target)
            => !string.IsNullOrEmpty(target) && target.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

        public object Get(string target)
        {
            ResolveConfigTarget(target, out var config, out var entry);
            return new SavedConfigState
            {
                Config = config,
                Entry = entry,
                OriginalValue = entry.BoxedValue
            };
        }

        public void Set(string target, JToken value)
        {
            ResolveConfigTarget(target, out var config, out var entry);
            object converted = ConvertTokenToType(value, entry.SettingType);
            bool prevSave = config.SaveOnConfigSet;
            config.SaveOnConfigSet = false;
            try
            {
                entry.BoxedValue = converted;
            }
            finally
            {
                config.SaveOnConfigSet = prevSave;
            }
        }

        public void Restore(string target, object savedState)
        {
            if (savedState is SavedConfigState s)
            {
                bool prevSave = s.Config.SaveOnConfigSet;
                s.Config.SaveOnConfigSet = false;
                try
                {
                    s.Entry.BoxedValue = s.OriginalValue;
                }
                finally
                {
                    s.Config.SaveOnConfigSet = prevSave;
                }
                return;
            }

            ResolveConfigTarget(target, out var config, out var entry);
            bool prev = config.SaveOnConfigSet;
            config.SaveOnConfigSet = false;
            try
            {
                entry.BoxedValue = savedState;
            }
            finally
            {
                config.SaveOnConfigSet = prev;
            }
        }
    }

    internal static void ResolveConfigTarget(string target, out ConfigFile config, out ConfigEntryBase entry)
    {
        if (string.IsNullOrWhiteSpace(target) || !target.StartsWith("bepinex:", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"Invalid BepInEx config target '{target}'. Expected 'bepinex:<guid>:<section>:<key>'.");
        }

        string remainder = target.Substring("bepinex:".Length);
        int firstColon = remainder.IndexOf(':');
        if (firstColon <= 0 || firstColon >= remainder.Length - 1)
        {
            throw new ArgumentException($"Invalid BepInEx config target '{target}'. Missing guid/section/key delimiters.");
        }

        string guid = remainder.Substring(0, firstColon);
        string sectionAndKey = remainder.Substring(firstColon + 1);

        var pluginInfo = FindPluginInfo(guid)
            ?? throw new KeyNotFoundException($"BepInEx plugin '{guid}' is not loaded.");

        config = pluginInfo.Instance?.Config
            ?? throw new InvalidOperationException($"Plugin '{guid}' has no instantiated BaseUnityPlugin/Config.");

        int secondColon = sectionAndKey.IndexOf(':');
        if (secondColon > 0 && secondColon < sectionAndKey.Length - 1)
        {
            string section = sectionAndKey.Substring(0, secondColon);
            string key = sectionAndKey.Substring(secondColon + 1);
            if (TryFindConfigEntry(config, section, key, out entry))
            {
                return;
            }
        }

        // Fallback for sections or keys that themselves contain ':'
        var configDict = (IDictionary<ConfigDefinition, ConfigEntryBase>)config;
        foreach (var def in config.Keys)
        {
            string combined = $"{def.Section}:{def.Key}";
            if (string.Equals(combined, sectionAndKey, StringComparison.Ordinal) ||
                string.Equals(combined, sectionAndKey, StringComparison.OrdinalIgnoreCase))
            {
                if (configDict.TryGetValue(def, out entry) && entry != null)
                {
                    return;
                }
            }
        }

        throw new KeyNotFoundException($"Config entry '{sectionAndKey}' not found on plugin '{guid}'.");
    }

    private static PluginInfo FindPluginInfo(string guid)
    {
        var plugins = Chainloader.PluginInfos;
        if (plugins == null || string.IsNullOrWhiteSpace(guid)) return null;

        if (plugins.TryGetValue(guid, out var exact)) return exact;

        foreach (var kv in plugins)
        {
            if (string.Equals(kv.Key, guid, StringComparison.OrdinalIgnoreCase))
            {
                return kv.Value;
            }
        }
        return null;
    }

    private static bool TryFindConfigEntry(ConfigFile config, string section, string key, out ConfigEntryBase entry)
    {
        entry = null;
        if (config == null) return false;

        var configDict = (IDictionary<ConfigDefinition, ConfigEntryBase>)config;
        var def = new ConfigDefinition(section, key);
        if (configDict.TryGetValue(def, out entry))
        {
            return true;
        }

        foreach (var candidateDef in config.Keys)
        {
            if (string.Equals(candidateDef.Section, section, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(candidateDef.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                if (configDict.TryGetValue(candidateDef, out entry) && entry != null)
                {
                    return true;
                }
            }
        }
        return false;
    }

    internal static object ConvertTokenToType(JToken token, Type targetType)
    {
        if (targetType == null) throw new ArgumentNullException(nameof(targetType));

        Type underlying = Nullable.GetUnderlyingType(targetType);
        if (token == null || token.Type == JTokenType.Null)
        {
            if (underlying != null || !targetType.IsValueType) return null;
            return Activator.CreateInstance(targetType);
        }

        Type t = underlying ?? targetType;

        if (t == typeof(string))
        {
            return token.Type == JTokenType.String ? token.Value<string>() : token.ToString(Formatting.None);
        }

        if (t == typeof(bool))
        {
            if (token.Type == JTokenType.Boolean) return token.Value<bool>();
            if (token.Type == JTokenType.Integer) return token.Value<long>() != 0;
            string s = token.ToString().Trim();
            if (bool.TryParse(s, out bool b)) return b;
            if (s == "1") return true;
            if (s == "0") return false;
            throw new FormatException($"Cannot convert '{s}' to Boolean.");
        }

        if (t.IsEnum)
        {
            if (token.Type == JTokenType.Integer)
            {
                return Enum.ToObject(t, token.Value<long>());
            }
            return Enum.Parse(t, token.ToString().Trim(), ignoreCase: true);
        }

        if (t == typeof(Vector2))
        {
            if (token is JObject o)
                return new Vector2(o.Value<float?>("x") ?? 0f, o.Value<float?>("y") ?? 0f);
            if (token is JArray a && a.Count >= 2)
                return new Vector2(a[0].Value<float>(), a[1].Value<float>());
        }
        else if (t == typeof(Vector3))
        {
            if (token is JObject o)
                return new Vector3(o.Value<float?>("x") ?? 0f, o.Value<float?>("y") ?? 0f, o.Value<float?>("z") ?? 0f);
            if (token is JArray a && a.Count >= 3)
                return new Vector3(a[0].Value<float>(), a[1].Value<float>(), a[2].Value<float>());
        }
        else if (t == typeof(Vector4))
        {
            if (token is JObject o)
                return new Vector4(o.Value<float?>("x") ?? 0f, o.Value<float?>("y") ?? 0f, o.Value<float?>("z") ?? 0f, o.Value<float?>("w") ?? 0f);
            if (token is JArray a && a.Count >= 4)
                return new Vector4(a[0].Value<float>(), a[1].Value<float>(), a[2].Value<float>(), a[3].Value<float>());
        }
        else if (t == typeof(Color))
        {
            if (token is JObject o)
                return new Color(o.Value<float?>("r") ?? 0f, o.Value<float?>("g") ?? 0f, o.Value<float?>("b") ?? 0f, o.Value<float?>("a") ?? 1f);
            if (token is JArray a && a.Count >= 3)
                return new Color(a[0].Value<float>(), a[1].Value<float>(), a[2].Value<float>(), a.Count >= 4 ? a[3].Value<float>() : 1f);
        }

        if (t.IsPrimitive || t == typeof(decimal))
        {
            object raw = token.Type == JTokenType.String ? token.Value<string>() : token.ToObject<object>();
            return Convert.ChangeType(raw, t, CultureInfo.InvariantCulture);
        }

        if (TomlTypeConverter.CanConvert(t))
        {
            string str = token.Type == JTokenType.String ? token.Value<string>() : token.ToString(Formatting.None);
            return TomlTypeConverter.ConvertToValue(str, t);
        }

        try
        {
            return token.ToObject(t);
        }
        catch
        {
            object raw = token.Type == JTokenType.String ? token.Value<string>() : token.ToObject<object>();
            return Convert.ChangeType(raw, t, CultureInfo.InvariantCulture);
        }
    }

    // -------------------------------------------------------------------------
    // Snapshots: mods, configs
    // -------------------------------------------------------------------------

    private static (string ProductVersion, string FileVersion) ReadCachedVersionInfo(string path)
    {
        if (string.IsNullOrEmpty(path)) return (null, null);
        if (VersionInfoCache.TryGetValue(path, out var cached)) return cached;
        if (!File.Exists(path)) return (null, null);
        try
        {
            var fvi = FileVersionInfo.GetVersionInfo(path);
            var tup = (fvi.ProductVersion, fvi.FileVersion);
            VersionInfoCache[path] = tup;
            return tup;
        }
        catch
        {
            return (null, null);
        }
    }

    private object SnapshotMods(Dictionary<string, string> query)
    {
        var plugins = Chainloader.PluginInfos;
        var list = new List<object>(plugins?.Count ?? 0);
        var knownPluginPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (_mainThreadId != 0 && Environment.CurrentManagedThreadId == _mainThreadId)
        {
            CapturePluginEnabledMapOnMainThread();
        }

        if (plugins != null)
        {
            foreach (var kv in plugins.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                var info = kv.Value;
                string location = info?.Location;
                if (!string.IsNullOrEmpty(location))
                {
                    try { knownPluginPaths.Add(Path.GetFullPath(location)); } catch { }
                }

                var (productVersion, fileVersion) = ReadCachedVersionInfo(location);
                string asmName = null;
                try
                {
                    if (info?.Instance != null)
                    {
                        asmName = info.Instance.GetType().Assembly.GetName().Name;
                    }
                }
                catch { }
                if (string.IsNullOrEmpty(asmName) && !string.IsNullOrEmpty(location))
                {
                    try { asmName = Path.GetFileNameWithoutExtension(location); } catch { }
                }

                bool? enabled = PluginEnabledCache.TryGetValue(kv.Key, out bool en) ? en : (bool?)null;

                list.Add(new
                {
                    guid = info?.Metadata?.GUID ?? kv.Key,
                    name = info?.Metadata?.Name ?? kv.Key,
                    assembly_name = asmName,
                    version = info?.Metadata?.Version?.ToString(),
                    product_version = productVersion,
                    file_version = fileVersion,
                    location,
                    config_count = info?.Instance?.Config?.Count ?? 0,
                    has_instance = info?.Instance != null,
                    enabled
                });
            }
        }

        // Background-safe inventory of BepInEx preloader patchers, non-plugin/native DLLs under plugins/,
        // and graphics hook DLLs in the game root (ReShade, SpecialK, DXGI proxies, DLSS overrides).
        var patchers = ScanDllDirectory(BepInEx.Paths.PatcherPluginPath, excludePaths: null);
        var extraPluginDlls = ScanDllDirectory(BepInEx.Paths.PluginPath, excludePaths: knownPluginPaths);
        var rootGraphicsDlls = ScanRootGraphicsDlls(BepInEx.Paths.GameRootPath);

        return new
        {
            count = list.Count,
            mods = list,
            patcher_count = patchers.Count,
            patchers,
            extra_plugin_dll_count = extraPluginDlls.Count,
            extra_plugin_dlls = extraPluginDlls,
            root_graphics_dlls = rootGraphicsDlls
        };
    }

    private static List<object> ScanDllDirectory(string rootDir, HashSet<string> excludePaths)
    {
        var items = new List<object>();
        if (string.IsNullOrWhiteSpace(rootDir) || !Directory.Exists(rootDir)) return items;
        try
        {
            foreach (string file in Directory.EnumerateFiles(rootDir, "*.dll", SearchOption.AllDirectories))
            {
                if (items.Count >= 256) break;
                string full;
                try { full = Path.GetFullPath(file); } catch { continue; }
                if (excludePaths != null && excludePaths.Contains(full)) continue;
                var (pv, fv) = ReadCachedVersionInfo(full);
                long size = 0;
                try { size = new FileInfo(full).Length; } catch { }
                items.Add(new
                {
                    name = Path.GetFileName(full),
                    location = full,
                    size_bytes = size,
                    product_version = pv,
                    file_version = fv
                });
            }
        }
        catch { }
        return items;
    }

    private static List<object> ScanRootGraphicsDlls(string gameRoot)
    {
        var items = new List<object>();
        if (string.IsNullOrWhiteSpace(gameRoot) || !Directory.Exists(gameRoot)) return items;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            for (int i = 0; i < RootGraphicsDllPatterns.Length; i++)
            {
                foreach (string file in Directory.EnumerateFiles(gameRoot, RootGraphicsDllPatterns[i], SearchOption.TopDirectoryOnly))
                {
                    string fname = Path.GetFileName(file);
                    if (string.IsNullOrEmpty(fname) || !seen.Add(fname)) continue;
                    var (pv, fv) = ReadCachedVersionInfo(file);
                    long size = 0;
                    try { size = new FileInfo(file).Length; } catch { }
                    items.Add(new
                    {
                        name = fname,
                        location = file,
                        size_bytes = size,
                        product_version = pv,
                        file_version = fv
                    });
                }
            }
        }
        catch { }
        return items;
    }

    // On-demand opt-in Harmony micro-profiler preset ("mods"): instruments third-party plugin Unity
    // lifecycle callbacks (Update/LateUpdate/FixedUpdate/OnGUI/render hooks) + active Harmony patch
    // methods for a few seconds and unpatches cleanly with zero permanent overhead.
    private static ProbeSpec BuildModsProbe()
    {
        const int MaxTargets = 180;
        const int LifecycleReserve = 120;
        const int MinIlBytes = 12;
        var targets = new List<ProbeTargetSpec>(MaxTargets);
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);

        bool TryBuildTarget(MethodInfo mi, string guid, out ProbeTargetSpec spec)
        {
            spec = null;
            if (mi == null) return false;
            if (mi.IsAbstract || mi.IsGenericMethod || mi.ContainsGenericParameters) return false;
            var dt = mi.DeclaringType;
            if (dt == null || dt.IsGenericType || dt.ContainsGenericParameters) return false;

            int ilLen = 0;
            try { ilLen = mi.GetMethodBody()?.GetILAsByteArray()?.Length ?? 0; } catch { return false; }
            if (ilLen < MinIlBytes) return false;

            string asmName = dt.Assembly?.GetName()?.Name;
            if (string.IsNullOrEmpty(asmName)) return false;

            ParameterInfo[] pars;
            try { pars = mi.GetParameters(); } catch { return false; }
            string[] paramTypes = pars.Length == 0
                ? Array.Empty<string>()
                : pars.Select(p => p.ParameterType.AssemblyQualifiedName ?? p.ParameterType.FullName ?? p.ParameterType.Name).ToArray();
            string dedup = $"{asmName}|{dt.FullName}|{mi.Name}({string.Join(",", paramTypes)})";
            if (!seenKeys.Add(dedup)) return false;

            spec = new ProbeTargetSpec
            {
                Assembly = asmName,
                Type = dt.FullName,
                Method = mi.Name,
                ParameterTypes = paramTypes,
                Label = $"[{guid}] {dt.Name}.{mi.Name}"
            };
            return true;
        }

        // Collect candidate lifecycle methods grouped by plugin GUID so round-robin selection prevents
        // large early-alphabet plugins from starving late-alphabet mods (SAIN, ORBIT, Waypoints) or Harmony patches.
        var lifecycleByMod = new List<Queue<ProbeTargetSpec>>();
        var plugins = Chainloader.PluginInfos;
        if (plugins != null)
        {
            var scannedAsms = new HashSet<Assembly>();
            foreach (var kv in plugins.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
            {
                string guid = kv.Value?.Metadata?.GUID ?? kv.Key;
                if (string.Equals(guid, ModInfo.Guid, StringComparison.OrdinalIgnoreCase)) continue;
                object rawInst = kv.Value?.Instance;
                if (rawInst == null) continue;
                Assembly asm = rawInst.GetType().Assembly;
                if (asm == null || !scannedAsms.Add(asm)) continue;

                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException rtle) { types = rtle.Types; }
                catch { continue; }
                if (types == null) continue;

                var q = new Queue<ProbeTargetSpec>();
                for (int i = 0; i < types.Length; i++)
                {
                    Type t = types[i];
                    if (t == null || t.IsAbstract || t.IsInterface || t.IsGenericType || t.ContainsGenericParameters) continue;
                    if (!typeof(MonoBehaviour).IsAssignableFrom(t)) continue;

                    for (int m = 0; m < ModProbeLifecycleMethods.Length; m++)
                    {
                        MethodInfo mi = null;
                        try
                        {
                            mi = t.GetMethod(
                                ModProbeLifecycleMethods[m].Name,
                                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                                null,
                                ModProbeLifecycleMethods[m].ParamTypes,
                                null);
                        }
                        catch
                        {
                            continue;
                        }
                        if (TryBuildTarget(mi, guid, out var spec))
                        {
                            q.Enqueue(spec);
                        }
                    }
                }
                if (q.Count > 0) lifecycleByMod.Add(q);
            }
        }

        // Also collect third-party Harmony prefix/postfix patch methods grouped by plugin GUID.
        var patchesByModMap = new Dictionary<string, Queue<ProbeTargetSpec>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var patched in Harmony.GetAllPatchedMethods())
            {
                if (patched == null) continue;
                var info = Harmony.GetPatchInfo(patched);
                if (info == null) continue;

                void CollectPatches(IEnumerable<Patch> list)
                {
                    if (list == null) return;
                    foreach (var p in list)
                    {
                        if (p?.PatchMethod == null) continue;
                        if (!string.IsNullOrEmpty(p.owner) &&
                            p.owner.StartsWith(ModInfo.Guid, StringComparison.OrdinalIgnoreCase)) continue;
                        var owner = ModOwnership.ResolveType(p.PatchMethod.DeclaringType);
                        if (!owner.IsPlugin || string.Equals(owner.ModGuid, ModInfo.Guid, StringComparison.OrdinalIgnoreCase)) continue;
                        if (TryBuildTarget(p.PatchMethod, owner.ModGuid, out var spec))
                        {
                            if (!patchesByModMap.TryGetValue(owner.ModGuid, out var pq))
                            {
                                pq = new Queue<ProbeTargetSpec>();
                                patchesByModMap[owner.ModGuid] = pq;
                            }
                            pq.Enqueue(spec);
                        }
                    }
                }

                CollectPatches(info.Prefixes);
                CollectPatches(info.Postfixes);
            }
        }
        catch { }

        void DrainRoundRobin(List<Queue<ProbeTargetSpec>> queues, int limit)
        {
            bool progressed = true;
            while (progressed && targets.Count < limit)
            {
                progressed = false;
                for (int i = 0; i < queues.Count && targets.Count < limit; i++)
                {
                    if (queues[i].Count > 0)
                    {
                        targets.Add(queues[i].Dequeue());
                        progressed = true;
                    }
                }
            }
        }

        var patchQueues = patchesByModMap
            .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => kv.Value)
            .ToList();

        // Phase 1: fair round-robin lifecycle methods up to LifecycleReserve (leaving room for Harmony patches).
        DrainRoundRobin(lifecycleByMod, patchQueues.Count > 0 ? LifecycleReserve : MaxTargets);
        // Phase 2: fair round-robin Harmony patch methods up to MaxTargets.
        DrainRoundRobin(patchQueues, MaxTargets);
        // Phase 3: backfill any leftover capacity with remaining lifecycle methods.
        DrainRoundRobin(lifecycleByMod, MaxTargets);

        return new ProbeSpec
        {
            Name = "mods",
            DurationSec = 5.0f,
            CaptureCallers = false,
            Targets = targets
        };
    }

    private object SnapshotConfigs(Dictionary<string, string> query)
    {
        var plugins = Chainloader.PluginInfos;
        if (plugins == null)
        {
            return new { count = 0, entries = Array.Empty<object>() };
        }

        string guidFilter = null;
        string sectionFilter = null;
        bool changedOnly = false;
        if (query != null)
        {
            query.TryGetValue("guid", out guidFilter);
            query.TryGetValue("section", out sectionFilter);
            if (query.TryGetValue("changed_only", out string co))
            {
                changedOnly = string.Equals(co, "true", StringComparison.OrdinalIgnoreCase) || co == "1";
            }
        }

        bool scrub = TelemetryConfig.ScrubPersonalInfo != null && TelemetryConfig.ScrubPersonalInfo.Value;
        var entries = new List<object>();
        foreach (var kv in plugins.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            string guid = kv.Key;
            if (!string.IsNullOrEmpty(guidFilter) &&
                guid.IndexOf(guidFilter, StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }

            var cfg = kv.Value?.Instance?.Config;
            if (cfg == null) continue;

            var cfgDict = (IDictionary<ConfigDefinition, ConfigEntryBase>)cfg;
            string pluginName = kv.Value?.Metadata?.Name ?? guid;
            foreach (var def in cfg.Keys)
            {
                if (!cfgDict.TryGetValue(def, out var entry) || entry == null) continue;

                if (!string.IsNullOrEmpty(sectionFilter) &&
                    def.Section.IndexOf(sectionFilter, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                object val = entry.BoxedValue;
                object defVal = entry.DefaultValue;
                bool changed = !AreConfigValuesEqual(val, defVal, entry.SettingType);
                if (changedOnly && !changed) continue;

                object safeVal = ToJsonSafeValue(val, entry.SettingType);
                object safeDefVal = ToJsonSafeValue(defVal, entry.SettingType);
                if (scrub)
                {
                    bool sensitive = PrivacyScrubber.IsSensitiveConfigKey(def.Key)
                        || IsSensitiveConfigSection(def.Section);
                    string keyOrSection = PrivacyScrubber.IsSensitiveConfigKey(def.Key) ? def.Key : def.Section;
                    safeVal = ScrubJsonSafeConfigValue(keyOrSection, sensitive, safeVal);
                    safeDefVal = ScrubJsonSafeConfigValue(keyOrSection, sensitive, safeDefVal);
                }

                entries.Add(new
                {
                    guid,
                    plugin_name = pluginName,
                    section = def.Section,
                    key = def.Key,
                    type = entry.SettingType?.Name,
                    value = safeVal,
                    default_value = safeDefVal,
                    changed,
                    target = $"bepinex:{guid}:{def.Section}:{def.Key}"
                });
            }
        }

        return new
        {
            count = entries.Count,
            filters = new { guid = guidFilter, section = sectionFilter, changed_only = changedOnly },
            entries
        };
    }

    private static bool IsSensitiveConfigSection(string section)
    {
        if (string.IsNullOrWhiteSpace(section)) return false;
        if (PrivacyScrubber.IsSensitiveConfigKey(section)) return true;
        string normalized = section.Replace(" ", string.Empty).Replace("-", string.Empty).Replace("_", string.Empty);
        return normalized.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0
            || normalized.IndexOf("secret", StringComparison.OrdinalIgnoreCase) >= 0
            || normalized.IndexOf("token", StringComparison.OrdinalIgnoreCase) >= 0
            || normalized.IndexOf("apikey", StringComparison.OrdinalIgnoreCase) >= 0
            || normalized.IndexOf("webhook", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static object ScrubJsonSafeConfigValue(string keyOrSection, bool forceSensitive, object safeVal)
    {
        if (safeVal == null || safeVal is bool) return safeVal;
        string str = safeVal as string;
        if (forceSensitive)
        {
            string raw = str ?? safeVal.ToString();
            if (string.IsNullOrEmpty(raw)) return safeVal;
            string scrubKey = PrivacyScrubber.IsSensitiveConfigKey(keyOrSection) ? keyOrSection : "secret";
            return PrivacyScrubber.ScrubConfigValue(scrubKey, raw);
        }
        return str != null ? PrivacyScrubber.ScrubConfigValue(keyOrSection, str) : safeVal;
    }

    private static bool AreConfigValuesEqual(object a, object b, Type type)
    {
        if (Equals(a, b)) return true;
        if (a == null || b == null) return false;
        try
        {
            if (type != null && TomlTypeConverter.CanConvert(type))
            {
                string sa = TomlTypeConverter.ConvertToString(a, type);
                string sb = TomlTypeConverter.ConvertToString(b, type);
                return string.Equals(sa, sb, StringComparison.Ordinal);
            }
        }
        catch { }
        return string.Equals(a.ToString(), b.ToString(), StringComparison.Ordinal);
    }

    // -------------------------------------------------------------------------
    // Actions: core/set_config, core/inspect, core/screenshot, core/modprofiler
    // -------------------------------------------------------------------------

    private object ActionSetConfig(JObject body)
    {
        string guid = body?.Value<string>("guid");
        string section = body?.Value<string>("section");
        string key = body?.Value<string>("key");
        JToken valueToken = body?["value"];
        bool persist = body?.Value<bool?>("persist") ?? false;

        if (string.IsNullOrWhiteSpace(guid) || string.IsNullOrWhiteSpace(section) || string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("core/set_config requires 'guid', 'section', and 'key'.");
        }
        if (valueToken == null)
        {
            throw new ArgumentException("core/set_config requires 'value'.");
        }

        var pluginInfo = FindPluginInfo(guid)
            ?? throw new KeyNotFoundException($"BepInEx plugin '{guid}' is not loaded.");
        var config = pluginInfo.Instance?.Config
            ?? throw new InvalidOperationException($"Plugin '{guid}' has no active Config.");

        if (!TryFindConfigEntry(config, section, key, out var entry))
        {
            throw new KeyNotFoundException($"Config entry '[{section}] {key}' not found on plugin '{guid}'.");
        }

        object oldValue = entry.BoxedValue;
        object newValue = ConvertTokenToType(valueToken, entry.SettingType);

        if (persist)
        {
            entry.BoxedValue = newValue;
            if (!config.SaveOnConfigSet)
            {
                config.Save();
            }
        }
        else
        {
            bool prevSave = config.SaveOnConfigSet;
            config.SaveOnConfigSet = false;
            try
            {
                entry.BoxedValue = newValue;
            }
            finally
            {
                config.SaveOnConfigSet = prevSave;
            }
        }

        object actualNew = entry.BoxedValue;
        EventBus.Emit("config_set", "core", new
        {
            guid,
            section = entry.Definition.Section,
            key = entry.Definition.Key,
            value = ToJsonSafeValue(actualNew, entry.SettingType),
            persist
        });

        return new
        {
            guid,
            section = entry.Definition.Section,
            key = entry.Definition.Key,
            old_value = ToJsonSafeValue(oldValue, entry.SettingType),
            new_value = ToJsonSafeValue(actualNew, entry.SettingType),
            persisted = persist
        };
    }

    private object ActionInspect(JObject body)
    {
        string op = (body?.Value<string>("op") ?? "find_objects").Trim().ToLowerInvariant();
        return op switch
        {
            "find_objects" => InspectFindObjects(body),
            "get_member" => InspectGetMember(body),
            "set_member" => InspectSetMember(body),
            _ => throw new ArgumentException($"Unsupported core/inspect op '{op}'. Expected 'find_objects', 'get_member', or 'set_member'.")
        };
    }

    private object InspectFindObjects(JObject body)
    {
        string typeName = body?.Value<string>("type");
        string nameContains = body?.Value<string>("name_contains");
        bool includeInactive = body?.Value<bool?>("include_inactive") ?? false;
        int maxResults = Math.Clamp(body?.Value<int?>("max_results") ?? 100, 1, 500);

        Type targetType = string.IsNullOrWhiteSpace(typeName)
            ? typeof(GameObject)
            : ResolveType(typeName) ?? throw new TypeLoadException($"Type '{typeName}' could not be resolved.");

        if (!typeof(UnityEngine.Object).IsAssignableFrom(targetType))
        {
            throw new ArgumentException($"Type '{targetType.FullName}' is not a UnityEngine.Object.");
        }

        UnityEngine.Object[] found = UnityEngine.Object.FindObjectsByType(
            targetType,
            includeInactive ? FindObjectsInactive.Include : FindObjectsInactive.Exclude,
            FindObjectsSortMode.None);
        var results = new List<object>(Math.Min(found.Length, maxResults));
        int totalMatched = 0;

        for (int i = 0; i < found.Length; i++)
        {
            var obj = found[i];
            if (obj == null) continue;

            string objName = obj.name ?? string.Empty;
            if (!string.IsNullOrEmpty(nameContains) &&
                objName.IndexOf(nameContains, StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }

            totalMatched++;
            if (results.Count >= maxResults) continue;

            GameObject go = obj as GameObject ?? (obj as Component)?.gameObject;
            Behaviour beh = obj as Behaviour;
            Renderer rend = obj as Renderer;

            results.Add(new
            {
                name = objName,
                type = obj.GetType().FullName,
                path = go != null ? GetTransformPath(go.transform) : objName,
                active = go != null && go.activeInHierarchy,
                enabled = beh != null ? (bool?)beh.enabled : (rend != null ? (bool?)rend.enabled : null),
                layer = go != null ? (int?)go.layer : null,
                layer_name = go != null ? LayerMask.LayerToName(go.layer) : null,
                scene = go != null && go.scene.IsValid() ? go.scene.name : null,
                instance_id = obj.GetInstanceID()
            });
        }

        return new
        {
            op = "find_objects",
            type = targetType.FullName,
            total_found = found.Length,
            total_matched = totalMatched,
            returned = results.Count,
            objects = results
        };
    }

    private object InspectGetMember(JObject body)
    {
        string typeName = body?.Value<string>("type");
        string path = body?.Value<string>("path");
        string memberPath = body?.Value<string>("member");

        ResolveInspectRoot(typeName, path, out object rootInstance, out Type rootType, out string targetLabel);

        if (string.IsNullOrWhiteSpace(memberPath))
        {
            return new
            {
                op = "get_member",
                target = targetLabel,
                target_type = rootType.FullName,
                members = SummarizeObjectMembers(rootInstance, rootType)
            };
        }

        object current = rootInstance;
        Type currentType = rootType;
        string[] parts = memberPath.Split(new[] { '.' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            if (!TryReadMember(current, currentType, parts[i], out object next, out Type nextType, out _, out _))
            {
                throw new MissingMemberException($"Member '{parts[i]}' not found on '{currentType.FullName}' (path '{memberPath}').");
            }
            current = next;
            if (IsUnityNull(current))
            {
                if (i < parts.Length - 1)
                {
                    return new
                    {
                        op = "get_member",
                        target = targetLabel,
                        member = memberPath,
                        stopped_at = parts[i],
                        value_type = nextType?.FullName,
                        value = (object)null
                    };
                }
                current = null;
                currentType = nextType;
                break;
            }
            currentType = current.GetType();
        }

        return new
        {
            op = "get_member",
            target = targetLabel,
            member = memberPath,
            value_type = currentType?.FullName,
            value = ToJsonSafeValue(current, currentType)
        };
    }

    private struct MemberHop
    {
        public string Name;
        public object Parent;
        public PropertyInfo Property;
        public FieldInfo Field;
        public object Value;
    }

    private object InspectSetMember(JObject body)
    {
        string typeName = body?.Value<string>("type");
        string path = body?.Value<string>("path");
        string memberPath = body?.Value<string>("member");
        JToken valueToken = body?["value"];

        if (string.IsNullOrWhiteSpace(memberPath))
        {
            throw new ArgumentException("core/inspect set_member requires 'member'.");
        }
        if (valueToken == null)
        {
            throw new ArgumentException("core/inspect set_member requires 'value'.");
        }

        ResolveInspectRoot(typeName, path, out object rootInstance, out Type rootType, out string targetLabel);

        string[] parts = memberPath.Split(new[] { '.' }, StringSplitOptions.RemoveEmptyEntries);
        object current = rootInstance;
        Type currentType = rootType;
        var chain = new List<MemberHop>(Math.Max(0, parts.Length - 1));

        for (int i = 0; i < parts.Length - 1; i++)
        {
            if (!TryReadMember(current, currentType, parts[i], out object next, out _, out PropertyInfo hopProp, out FieldInfo hopField))
            {
                throw new MissingMemberException($"Member '{parts[i]}' not found on '{currentType.FullName}'.");
            }
            if (IsUnityNull(next))
            {
                throw new NullReferenceException($"Intermediate member '{parts[i]}' in '{memberPath}' is null.");
            }
            chain.Add(new MemberHop
            {
                Name = parts[i],
                Parent = current,
                Property = hopProp,
                Field = hopField,
                Value = next
            });
            current = next;
            currentType = next.GetType();
        }

        string leaf = parts[parts.Length - 1];
        bool isTargetValueType = current != null && currentType.IsValueType;
        if (isTargetValueType)
        {
            ValidateValueTypeWriteBackChain(chain, currentType, leaf);
        }

        BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
            (current == null ? BindingFlags.Static : BindingFlags.Instance | BindingFlags.Static);

        var prop = FindPropertyInHierarchy(currentType, leaf, flags);
        if (prop != null && prop.CanWrite && prop.GetIndexParameters().Length == 0)
        {
            object oldVal = prop.CanRead ? prop.GetValue(current) : null;
            object converted = ConvertTokenToType(valueToken, prop.PropertyType);
            prop.SetValue(current, converted);
            if (isTargetValueType)
            {
                WriteBackValueTypeChain(chain, current);
            }
            object newVal = prop.CanRead ? prop.GetValue(current) : converted;
            EventBus.Emit("inspect_set_member", "core", new { target = targetLabel, member = memberPath });
            return new
            {
                op = "set_member",
                target = targetLabel,
                member = memberPath,
                member_type = prop.PropertyType.FullName,
                old_value = ToJsonSafeValue(oldVal, prop.PropertyType),
                new_value = ToJsonSafeValue(newVal, prop.PropertyType)
            };
        }

        var field = FindFieldInHierarchy(currentType, leaf, flags);
        if (field != null && !field.IsInitOnly && !field.IsLiteral)
        {
            object oldVal = field.GetValue(current);
            object converted = ConvertTokenToType(valueToken, field.FieldType);
            field.SetValue(current, converted);
            if (isTargetValueType)
            {
                WriteBackValueTypeChain(chain, current);
            }
            object newVal = field.GetValue(current);
            EventBus.Emit("inspect_set_member", "core", new { target = targetLabel, member = memberPath });
            return new
            {
                op = "set_member",
                target = targetLabel,
                member = memberPath,
                member_type = field.FieldType.FullName,
                old_value = ToJsonSafeValue(oldVal, field.FieldType),
                new_value = ToJsonSafeValue(newVal, field.FieldType)
            };
        }

        throw new MissingMemberException($"Writable field or property '{leaf}' not found on '{currentType.FullName}'.");
    }

    private static void ValidateValueTypeWriteBackChain(List<MemberHop> chain, Type leafOwnerType, string leafName)
    {
        if (chain.Count == 0)
        {
            throw new InvalidOperationException($"Cannot set '{leafName}' on value type '{leafOwnerType.FullName}' without a writable parent container.");
        }

        for (int k = chain.Count - 1; k >= 0; k--)
        {
            var hop = chain[k];
            bool canWrite = (hop.Property != null && hop.Property.CanWrite && hop.Property.GetIndexParameters().Length == 0)
                || (hop.Field != null && !hop.Field.IsInitOnly && !hop.Field.IsLiteral);
            if (!canWrite)
            {
                throw new InvalidOperationException(
                    $"Cannot set '{leafName}' on nested value type '{leafOwnerType.FullName}' because parent member '{hop.Name}' is read-only. Set the parent struct member directly if writable.");
            }
            if (hop.Parent == null || !hop.Parent.GetType().IsValueType)
            {
                return;
            }
        }

        throw new InvalidOperationException($"Cannot propagate value-type mutation for '{leafName}' because the root target is a value type.");
    }

    private static void WriteBackValueTypeChain(List<MemberHop> chain, object mutatedLeafOwner)
    {
        object valToWrite = mutatedLeafOwner;
        for (int k = chain.Count - 1; k >= 0; k--)
        {
            var hop = chain[k];
            if (hop.Property != null)
            {
                hop.Property.SetValue(hop.Parent, valToWrite);
            }
            else if (hop.Field != null)
            {
                hop.Field.SetValue(hop.Parent, valToWrite);
            }

            if (hop.Parent == null || !hop.Parent.GetType().IsValueType)
            {
                break;
            }
            valToWrite = hop.Parent;
        }
    }

    private object ActionScreenshot(JObject body)
    {
        string requestedPath = body?.Value<string>("path");
        int superSize = Math.Clamp(body?.Value<int?>("super_size") ?? 1, 1, 4);

        string fullPath;
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            string dir = Path.Combine(Plugin.PluginDir, "captures", "screenshots");
            Directory.CreateDirectory(dir);
            fullPath = Path.GetFullPath(Path.Combine(dir, $"shot_{DateTime.Now:yyyyMMdd-HHmmss-fff}.png"));
        }
        else
        {
            string combined = Path.IsPathRooted(requestedPath)
                ? requestedPath
                : Path.Combine(Plugin.PluginDir, "captures", requestedPath);
            fullPath = Path.GetFullPath(combined);
            string ext = Path.GetExtension(fullPath);
            if (string.IsNullOrEmpty(ext))
            {
                fullPath += ".png";
            }
            else if (!string.Equals(ext, ".png", StringComparison.OrdinalIgnoreCase))
            {
                fullPath = Path.ChangeExtension(fullPath, ".png");
            }
            string parent = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }
        }

        ScreenCapture.CaptureScreenshot(fullPath, superSize);
        EventBus.Emit("screenshot", "core", new { path = fullPath, super_size = superSize });

        return new
        {
            queued = true,
            async = true,
            path = fullPath,
            super_size = superSize
        };
    }

    private object ActionModProfiler(JObject body)
    {
        bool? headless = body?.Value<bool?>("headless");
        var pluginInfo = FindPluginInfo(ModProfilerGuid);
        if (pluginInfo?.Instance?.Config == null)
        {
            return new
            {
                installed = false,
                guid = ModProfilerGuid,
                error = "com.maschine.ModProfiler is not installed or has no active Config."
            };
        }

        var config = pluginInfo.Instance.Config;
        if (!TryFindConfigEntry(config, "Capture", "Headless", out var entry))
        {
            return new
            {
                installed = true,
                guid = ModProfilerGuid,
                error = "Config entry [Capture] Headless not found on ModProfiler."
            };
        }

        bool previous = entry.BoxedValue is bool pb && pb;
        if (headless.HasValue)
        {
            bool prevSave = config.SaveOnConfigSet;
            config.SaveOnConfigSet = false;
            try
            {
                entry.BoxedValue = headless.Value;
            }
            finally
            {
                config.SaveOnConfigSet = prevSave;
            }
            EventBus.Emit("modprofiler_headless", "core", new { previous, headless = headless.Value });
        }

        bool current = entry.BoxedValue is bool cb && cb;
        return new
        {
            installed = true,
            guid = ModProfilerGuid,
            previous,
            headless = current,
            target = $"bepinex:{ModProfilerGuid}:Capture:Headless"
        };
    }

    // -------------------------------------------------------------------------
    // Reflection / Unity Helpers
    // -------------------------------------------------------------------------

    private static void ResolveInspectRoot(string typeName, string path, out object instance, out Type type, out string label)
    {
        Type resolvedType = !string.IsNullOrWhiteSpace(typeName) ? ResolveType(typeName) : null;
        if (!string.IsNullOrWhiteSpace(typeName) && resolvedType == null)
        {
            throw new TypeLoadException($"Type '{typeName}' could not be resolved.");
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            if (resolvedType == null)
            {
                throw new ArgumentException("core/inspect requires 'type' and/or 'path'.");
            }
            // Static type inspection
            instance = null;
            type = resolvedType;
            label = resolvedType.FullName;
            return;
        }

        GameObject go = FindGameObjectByPath(path);
        if (go == null)
        {
            throw new KeyNotFoundException($"GameObject at path '{path}' not found.");
        }

        if (resolvedType == null || resolvedType == typeof(GameObject))
        {
            instance = go;
            type = typeof(GameObject);
            label = GetTransformPath(go.transform);
            return;
        }

        if (typeof(Component).IsAssignableFrom(resolvedType))
        {
            var comp = go.GetComponent(resolvedType);
            if (comp == null)
            {
                throw new KeyNotFoundException($"Component '{resolvedType.FullName}' not found on GameObject '{path}'.");
            }
            instance = comp;
            type = comp.GetType();
            label = $"{GetTransformPath(go.transform)}::{type.Name}";
            return;
        }

        throw new ArgumentException($"Type '{resolvedType.FullName}' is not a Component or GameObject (cannot look up on path '{path}').");
    }

    private static bool IsUnityNull(object o) => o == null || (o is UnityEngine.Object uo && uo == null);

    internal static Type ResolveType(string typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName)) return null;

        Type t = AccessTools.TypeByName(typeName);
        if (t != null) return t;

        string[] prefixes = { "UnityEngine.", "EFT.", "EFT.Weather.", "EFT.CameraControl.", "EFT.UI.", "EFT.UI.Screens." };
        for (int i = 0; i < prefixes.Length; i++)
        {
            t = AccessTools.TypeByName(prefixes[i] + typeName);
            if (t != null) return t;
        }

        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            try
            {
                t = asm.GetType(typeName, throwOnError: false, ignoreCase: true);
                if (t != null) return t;
            }
            catch { }
        }
        return null;
    }

    private static GameObject FindGameObjectByPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;

        var direct = GameObject.Find(path);
        if (direct != null) return direct;

        string normalized = path.Trim('/');
        if (normalized.Length == 0) return null;

        int slashIdx = normalized.IndexOf('/');
        string rootName = slashIdx >= 0 ? normalized.Substring(0, slashIdx) : normalized;
        string childPath = slashIdx >= 0 ? normalized.Substring(slashIdx + 1) : null;

        var roots = new List<GameObject>(64);
        int sceneCount = SceneManager.sceneCount;
        for (int i = 0; i < sceneCount; i++)
        {
            Scene scene = SceneManager.GetSceneAt(i);
            var hit = FindInSceneByPath(scene, rootName, childPath, roots);
            if (hit != null) return hit;
        }

        var mgr = Chainloader.ManagerObject;
        if (mgr != null && mgr.scene.IsValid())
        {
            var ddolHit = FindInSceneByPath(mgr.scene, rootName, childPath, roots);
            if (ddolHit != null) return ddolHit;
        }

        return null;
    }

    private static GameObject FindInSceneByPath(Scene scene, string rootName, string childPath, List<GameObject> rootsBuffer)
    {
        if (!scene.IsValid() || !scene.isLoaded) return null;

        rootsBuffer.Clear();
        scene.GetRootGameObjects(rootsBuffer);

        // Pass 1: exact root name + Transform.Find (O(depth), works on inactive children)
        for (int i = 0; i < rootsBuffer.Count; i++)
        {
            var root = rootsBuffer[i];
            if (root == null || !string.Equals(root.name, rootName, StringComparison.Ordinal)) continue;
            if (childPath == null) return root;
            Transform child = root.transform.Find(childPath);
            if (child != null) return child.gameObject;
        }

        // Pass 2: case-insensitive fallback
        string[] segments = childPath != null ? childPath.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries) : null;
        for (int i = 0; i < rootsBuffer.Count; i++)
        {
            var root = rootsBuffer[i];
            if (root == null || !string.Equals(root.name, rootName, StringComparison.OrdinalIgnoreCase)) continue;
            if (segments == null || segments.Length == 0) return root;

            Transform cur = root.transform;
            for (int s = 0; s < segments.Length && cur != null; s++)
            {
                Transform next = cur.Find(segments[s]);
                if (next == null)
                {
                    int childCount = cur.childCount;
                    for (int c = 0; c < childCount; c++)
                    {
                        var candidate = cur.GetChild(c);
                        if (string.Equals(candidate.name, segments[s], StringComparison.OrdinalIgnoreCase))
                        {
                            next = candidate;
                            break;
                        }
                    }
                }
                cur = next;
            }
            if (cur != null) return cur.gameObject;
        }

        return null;
    }

    internal static string GetTransformPath(Transform tr)
    {
        if (tr == null) return string.Empty;
        var stack = new Stack<string>();
        var cur = tr;
        int guard = 0;
        while (cur != null && guard++ < 64)
        {
            stack.Push(cur.name);
            cur = cur.parent;
        }
        return string.Join("/", stack);
    }

    private static bool TryReadMember(
        object instance,
        Type type,
        string name,
        out object value,
        out Type valueType,
        out PropertyInfo matchedProperty,
        out FieldInfo matchedField)
    {
        value = null;
        valueType = null;
        matchedProperty = null;
        matchedField = null;
        if (type == null || string.IsNullOrEmpty(name)) return false;

        BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
            (instance == null ? BindingFlags.Static : BindingFlags.Instance | BindingFlags.Static);

        var prop = FindPropertyInHierarchy(type, name, flags);
        if (prop != null && prop.CanRead && prop.GetIndexParameters().Length == 0)
        {
            matchedProperty = prop;
            valueType = prop.PropertyType;
            value = prop.GetValue(instance);
            return true;
        }

        var field = FindFieldInHierarchy(type, name, flags);
        if (field != null)
        {
            matchedField = field;
            valueType = field.FieldType;
            value = field.GetValue(instance);
            return true;
        }

        return false;
    }

    private static PropertyInfo FindPropertyInHierarchy(Type type, string name, BindingFlags flags)
    {
        for (Type cur = type; cur != null; cur = cur.BaseType)
        {
            var props = cur.GetProperties(flags | BindingFlags.DeclaredOnly);
            for (int i = 0; i < props.Length; i++)
            {
                var p = props[i];
                if (p.Name == name && p.GetIndexParameters().Length == 0)
                {
                    return p;
                }
            }
        }
        return null;
    }

    private static FieldInfo FindFieldInHierarchy(Type type, string name, BindingFlags flags)
    {
        for (Type cur = type; cur != null; cur = cur.BaseType)
        {
            var field = cur.GetField(name, flags | BindingFlags.DeclaredOnly);
            if (field != null) return field;
        }
        return null;
    }

    private static bool IsCloningUnityAssetProperty(object instance, string propName)
    {
        if (instance == null) return false;
        if (instance is Renderer &&
            (string.Equals(propName, "material", StringComparison.Ordinal) ||
             string.Equals(propName, "materials", StringComparison.Ordinal)))
        {
            return true;
        }
        if (instance is MeshFilter &&
            string.Equals(propName, "mesh", StringComparison.Ordinal))
        {
            return true;
        }
        if (instance is PostProcessVolume &&
            string.Equals(propName, "profile", StringComparison.Ordinal))
        {
            return true;
        }
        return false;
    }

    private static Dictionary<string, object> SummarizeObjectMembers(object instance, Type type)
    {
        var dict = new Dictionary<string, object>(StringComparer.Ordinal);
        BindingFlags flags = BindingFlags.Public | (instance == null ? BindingFlags.Static : BindingFlags.Instance);

        foreach (var f in type.GetFields(flags))
        {
            if (dict.Count >= 64) break;
            try { dict[f.Name] = ToJsonSafeValue(f.GetValue(instance), f.FieldType); }
            catch (Exception ex) { dict[f.Name] = $"<error: {ex.Message}>"; }
        }

        foreach (var p in type.GetProperties(flags))
        {
            if (dict.Count >= 96) break;
            if (!p.CanRead || p.GetIndexParameters().Length != 0) continue;
            if (dict.ContainsKey(p.Name)) continue;
            if (IsCloningUnityAssetProperty(instance, p.Name))
            {
                dict[p.Name] = "<skipped: clones asset; inspect shared*>";
                continue;
            }
            try { dict[p.Name] = ToJsonSafeValue(p.GetValue(instance), p.PropertyType); }
            catch (Exception ex) { dict[p.Name] = $"<error: {ex.Message}>"; }
        }
        return dict;
    }

    internal static object ToJsonSafeValue(object val, Type declaredType = null)
    {
        if (val == null) return null;
        if (val is UnityEngine.Object uo && uo == null) return null;

        Type t = val.GetType();
        if (t.IsPrimitive || val is string || val is decimal) return val;
        if (t.IsEnum) return val.ToString();
        if (val is Vector2 v2) return new { x = v2.x, y = v2.y };
        if (val is Vector3 v3) return new { x = v3.x, y = v3.y, z = v3.z };
        if (val is Vector4 v4) return new { x = v4.x, y = v4.y, z = v4.z, w = v4.w };
        if (val is Quaternion q) return new { x = q.x, y = q.y, z = q.z, w = q.w };
        if (val is Color c) return new { r = c.r, g = c.g, b = c.b, a = c.a };
        if (val is Bounds b) return new { center = ToJsonSafeValue(b.center), size = ToJsonSafeValue(b.size) };
        if (val is LayerMask lm) return lm.value;
        if (val is UnityEngine.Object uobj) return $"{uobj.GetType().Name}({uobj.name})";

        try
        {
            Type convType = declaredType ?? t;
            if (TomlTypeConverter.CanConvert(convType))
            {
                return TomlTypeConverter.ConvertToString(val, convType);
            }
        }
        catch { }

        if (val is ICollection coll)
        {
            return $"{t.Name}[count={coll.Count}]";
        }

        return val.ToString();
    }
}
