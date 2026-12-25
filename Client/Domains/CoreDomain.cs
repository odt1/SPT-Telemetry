using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Unity.IL2CPP;
using Comfort.Common;
using EFT;
using HarmonyLib;
using Il2CppInterop.Runtime;
using OdtTelemetry.Config;
using OdtTelemetry.Core;
using UnityEngine;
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

    private static readonly string[] OverlayModulePatterns =
    {
        "RTSSHooks", "EOSOVH", "DiscordHook", "GameOverlayRenderer", "nvspcap",
        "SpecialK", "ReShade", "Overwolf", "Medal", "Fraps", "graphics-hook",
        "obs-vulkan", "mangohud", "vkbasalt", "dxvk", "winevulkan", "d3d11_vk",
        "RivaTuner", "Nahimic", "SonicStudio", "A-Volute", "PresentMon"
    };

    private static string _cachedAssemblyCSharpHash;
    private TelemetryRegistry _registry;
    private readonly List<(ConfigFile Config, EventHandler<SettingChangedEventArgs> Handler)> _globalConfigHooks = new();
    private bool _globalConfigHooksInstalled;
    private float? _shadowDistOverride;
    private Camera.CameraCallback _shadowDistPreCullCallback;
    private bool _shadowDistPreCullHooked;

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
        _registry = registry;
        _mainThreadId = Environment.CurrentManagedThreadId;
        registry.RegisterMutator(new BepInExConfigMutator());
        registry.RegisterMutator(new UnityQualityMutator(this));

        registry.RegisterSnapshot("mods", SnapshotMods);
        registry.RegisterSnapshot("configs", SnapshotConfigs);
        registry.RegisterSnapshot("player_state", _ => ReplaySnapshotBundler.BuildPlayerStateSnapshot());

        registry.RegisterAction("core", "set_config", ActionSetConfig);
        registry.RegisterAction("core", "mutator", ActionMutator, "target", "op", "value");
        registry.RegisterAction("core", "inspect", ActionInspect);
        registry.RegisterAction("core", "screenshot", ActionScreenshot);
        registry.RegisterAction("core", "modprofiler", ActionModProfiler);

        registry.RegisterProbePreset("mods", BuildModsProbe);
    }

    public void OnTick2Hz(ref WorldScalars scalars)
    {
        if (!_globalConfigHooksInstalled)
        {
            InstallGlobalConfigWatchers();
        }

        // Skip 2 Hz DXGI/NVML GPU polling on headless servers (no real D3D11 display adapter).
        if (Il2CppSymbolResolver.IsHeadlessRuntime())
        {
            scalars.VramLocalMb = -1f;
            scalars.VramNonlocalMb = -1f;
            scalars.VramBudgetMb = -1f;
            scalars.GpuUtilPct = -1;
            scalars.GpuClockMhz = -1;
            scalars.GpuTempC = -1;
            scalars.GpuThrottleMask = 0UL;
            return;
        }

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
        var plugins = IL2CPPChainloader.Instance?.Plugins;
        if (plugins == null) return;
        var activeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in plugins)
        {
            object inst = kv.Value?.Instance;
            if (inst == null)
            {
                PluginEnabledCache.TryRemove(kv.Key, out _);
                continue;
            }
            PluginEnabledCache[kv.Key] = true;
            activeKeys.Add(kv.Key);
        }
        foreach (var staleKey in PluginEnabledCache.Keys)
        {
            if (!activeKeys.Contains(staleKey))
            {
                PluginEnabledCache.TryRemove(staleKey, out _);
            }
        }
    }

    private static ConfigFile GetPluginConfig(PluginInfo info)
        => (info?.Instance as BasePlugin)?.Config;

    public void OnShutdown()
    {
        ClearShadowDistanceOverride();
        UninstallGlobalConfigWatchers();
    }

    private void SetShadowDistanceOverride(float? value)
    {
        if (value.HasValue)
        {
            _shadowDistOverride = value;
            if (!_shadowDistPreCullHooked)
            {
                _shadowDistPreCullCallback ??= DelegateSupport.ConvertDelegate<Camera.CameraCallback>(
                    new Action<Camera>(OnPreCullApplyShadowDistance));
                Camera.onPreCull += _shadowDistPreCullCallback;
                _shadowDistPreCullHooked = true;
            }
            QualitySettings.shadowDistance = value.Value;
        }
        else
        {
            ClearShadowDistanceOverride();
        }
    }

    private void ClearShadowDistanceOverride()
    {
        _shadowDistOverride = null;
        if (_shadowDistPreCullHooked && _shadowDistPreCullCallback != null)
        {
            try { Camera.onPreCull -= _shadowDistPreCullCallback; } catch { }
            _shadowDistPreCullHooked = false;
        }
    }

    private void OnPreCullApplyShadowDistance(Camera cam)
    {
        if (_shadowDistOverride.HasValue)
        {
            QualitySettings.shadowDistance = _shadowDistOverride.Value;
        }
    }

    private void InstallGlobalConfigWatchers()
    {
        _globalConfigHooksInstalled = true;
        try
        {
            var plugins = IL2CPPChainloader.Instance?.Plugins;
            if (plugins == null) return;
            foreach (var kv in plugins)
            {
                string guid = kv.Key;
                var cfg = GetPluginConfig(kv.Value);
                if (cfg == null) continue;
                EventHandler<SettingChangedEventArgs> handler = (_, e) =>
                {
                    try
                    {
                        var entry = e?.ChangedSetting;
                        if (entry == null) return;
                        string sec = entry.Definition?.Section ?? string.Empty;
                        string key = entry.Definition?.Key ?? string.Empty;
                        object val = ToJsonSafeValue(entry.BoxedValue, entry.SettingType);
                        bool scrub = TelemetryConfig.ScrubPersonalInfo != null && TelemetryConfig.ScrubPersonalInfo.Value;
                        if (scrub)
                        {
                            bool sensitive = PrivacyScrubber.IsSensitiveConfigKey(sec, key);
                            val = ScrubJsonSafeConfigValue(sec, key, sensitive, val);
                        }
                        EventBus.Emit("config_changed", "core", new
                        {
                            guid,
                            section = sec,
                            key,
                            value = val
                        });
                    }
                    catch { }
                };
                cfg.SettingChanged += handler;
                _globalConfigHooks.Add((cfg, handler));
            }
        }
        catch { }
    }

    private void UninstallGlobalConfigWatchers()
    {
        for (int i = 0; i < _globalConfigHooks.Count; i++)
        {
            try { _globalConfigHooks[i].Config.SettingChanged -= _globalConfigHooks[i].Handler; } catch { }
        }
        _globalConfigHooks.Clear();
        _globalConfigHooksInstalled = false;
    }

    private sealed class UnityQualityMutator : IMutatorHandler
    {
        private readonly CoreDomain _owner;

        public UnityQualityMutator(CoreDomain owner) => _owner = owner;

        public string Prefix => "unity:QualitySettings.";
        public string Description => "Live Unity QualitySettings mutator (shadowCascades, shadowDistance, shadowResolution, shadows, lodBias, maximumLODLevel, pixelLightCount, vSyncCount).";

        public bool CanHandle(string target)
            => !string.IsNullOrEmpty(target) && target.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

        public object Get(string target)
        {
            string prop = target.Substring(Prefix.Length).Trim();
            return prop.ToLowerInvariant() switch
            {
                "shadowcascades" => QualitySettings.shadowCascades,
                "shadowdistance" => QualitySettings.shadowDistance,
                "shadowresolution" => QualitySettings.shadowResolution,
                "shadows" => QualitySettings.shadows,
                "lodbias" => QualitySettings.lodBias,
                "maximumlodlevel" => QualitySettings.maximumLODLevel,
                "pixellightcount" => QualitySettings.pixelLightCount,
                "vsynccount" => QualitySettings.vSyncCount,
                _ => throw new ArgumentException($"Unsupported QualitySettings property '{prop}'.")
            };
        }

        public void Set(string target, JsonNode value)
        {
            string prop = target.Substring(Prefix.Length).Trim();
            switch (prop.ToLowerInvariant())
            {
                case "shadowcascades": QualitySettings.shadowCascades = (int)ConvertTokenToType(value, typeof(int)); break;
                case "shadowdistance": _owner.SetShadowDistanceOverride((float)ConvertTokenToType(value, typeof(float))); break;
                case "shadowresolution": QualitySettings.shadowResolution = (ShadowResolution)ConvertTokenToType(value, typeof(ShadowResolution)); break;
                case "shadows": QualitySettings.shadows = (ShadowQuality)ConvertTokenToType(value, typeof(ShadowQuality)); break;
                case "lodbias": QualitySettings.lodBias = (float)ConvertTokenToType(value, typeof(float)); break;
                case "maximumlodlevel": QualitySettings.maximumLODLevel = (int)ConvertTokenToType(value, typeof(int)); break;
                case "pixellightcount": QualitySettings.pixelLightCount = (int)ConvertTokenToType(value, typeof(int)); break;
                case "vsynccount": QualitySettings.vSyncCount = (int)ConvertTokenToType(value, typeof(int)); break;
                default: throw new ArgumentException($"Unsupported QualitySettings property '{prop}'.");
            }
        }

        public void Restore(string target, object savedState)
        {
            string prop = target.Substring(Prefix.Length).Trim();
            switch (prop.ToLowerInvariant())
            {
                case "shadowcascades": QualitySettings.shadowCascades = (int)savedState; break;
                case "shadowdistance":
                    _owner.ClearShadowDistanceOverride();
                    QualitySettings.shadowDistance = (float)savedState;
                    break;
                case "shadowresolution": QualitySettings.shadowResolution = (ShadowResolution)savedState; break;
                case "shadows": QualitySettings.shadows = (ShadowQuality)savedState; break;
                case "lodbias": QualitySettings.lodBias = (float)savedState; break;
                case "maximumlodlevel": QualitySettings.maximumLODLevel = (int)savedState; break;
                case "pixellightcount": QualitySettings.pixelLightCount = (int)savedState; break;
                case "vsynccount": QualitySettings.vSyncCount = (int)savedState; break;
            }
        }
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

        public void Set(string target, JsonNode value)
        {
            ResolveConfigTarget(target, out var config, out var entry);
            EnsureConfigMutationAllowed(config, entry);
            if (value == null)
            {
                throw new ArgumentException($"Config entry '[{entry.Definition.Section}] {entry.Definition.Key}' requires a non-null value.");
            }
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

    internal static bool IsProtectedControlPlaneConfig(string guid, string section)
    {
        return string.Equals((guid ?? string.Empty).Trim(), ModInfo.Guid, StringComparison.OrdinalIgnoreCase)
            && string.Equals((section ?? string.Empty).Trim(), "Control Plane", StringComparison.OrdinalIgnoreCase);
    }

    internal static void EnsureConfigMutationAllowed(ConfigFile config, ConfigEntryBase entry, string requestedGuid = null, string requestedSection = null)
    {
        bool isTelemetryConfig = (config != null && ReferenceEquals(config, Plugin.Instance?.Config))
            || string.Equals((requestedGuid ?? string.Empty).Trim(), ModInfo.Guid, StringComparison.OrdinalIgnoreCase);
        if (!isTelemetryConfig) return;

        string sec = entry?.Definition?.Section ?? requestedSection ?? string.Empty;
        if (string.Equals(sec.Trim(), "Control Plane", StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException(
                "Modifying ODT-Telemetry's 'Control Plane' security settings over HTTP is forbidden (prevents triple-gate self-escalation). Use F12 ConfigurationManager or 'telem.dev on' in the ~ console.");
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

        config = GetPluginConfig(pluginInfo)
            ?? throw new InvalidOperationException($"Plugin '{guid}' has no instantiated BasePlugin/Config.");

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
        var plugins = IL2CPPChainloader.Instance?.Plugins;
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

    internal static object ConvertTokenToType(JsonNode token, Type targetType)
    {
        if (targetType == null) throw new ArgumentNullException(nameof(targetType));

        Type underlying = Nullable.GetUnderlyingType(targetType);
        if (token == null)
        {
            if (underlying != null || !targetType.IsValueType) return null;
            throw new ArgumentException($"Value cannot be null for non-nullable type '{targetType.Name}'.");
        }

        Type t = underlying ?? targetType;

        if (t == typeof(string))
        {
            return token.IsStringNode(out string strVal) ? strVal : token.ToJsonString(TelemetryJson.DefaultOptions);
        }

        if (t == typeof(bool))
        {
            if (token.IsBooleanNode(out bool bVal)) return bVal;
            if (token.IsIntegerNode(out long iVal)) return iVal != 0;
            string s = (token.AsString() ?? string.Empty).Trim();
            if (bool.TryParse(s, out bool b)) return b;
            if (s == "1") return true;
            if (s == "0") return false;
            throw new FormatException($"Cannot convert '{s}' to Boolean.");
        }

        if (t.IsEnum)
        {
            if (token.IsIntegerNode(out long enumNum))
            {
                return Enum.ToObject(t, enumNum);
            }
            return Enum.Parse(t, (token.AsString() ?? string.Empty).Trim(), ignoreCase: true);
        }

        if (t == typeof(Vector2))
        {
            if (token is JsonObject o)
                return new Vector2(o.GetFloat("x") ?? 0f, o.GetFloat("y") ?? 0f);
            if (token is JsonArray a && a.Count >= 2)
                return new Vector2(a[0].AsFloat() ?? 0f, a[1].AsFloat() ?? 0f);
        }
        else if (t == typeof(Vector3))
        {
            if (token is JsonObject o)
                return new Vector3(o.GetFloat("x") ?? 0f, o.GetFloat("y") ?? 0f, o.GetFloat("z") ?? 0f);
            if (token is JsonArray a && a.Count >= 3)
                return new Vector3(a[0].AsFloat() ?? 0f, a[1].AsFloat() ?? 0f, a[2].AsFloat() ?? 0f);
        }
        else if (t == typeof(Vector4))
        {
            if (token is JsonObject o)
                return new Vector4(o.GetFloat("x") ?? 0f, o.GetFloat("y") ?? 0f, o.GetFloat("z") ?? 0f, o.GetFloat("w") ?? 0f);
            if (token is JsonArray a && a.Count >= 4)
                return new Vector4(a[0].AsFloat() ?? 0f, a[1].AsFloat() ?? 0f, a[2].AsFloat() ?? 0f, a[3].AsFloat() ?? 0f);
        }
        else if (t == typeof(Color))
        {
            if (token is JsonObject o)
                return new Color(o.GetFloat("r") ?? 0f, o.GetFloat("g") ?? 0f, o.GetFloat("b") ?? 0f, o.GetFloat("a") ?? 1f);
            if (token is JsonArray a && a.Count >= 3)
                return new Color(a[0].AsFloat() ?? 0f, a[1].AsFloat() ?? 0f, a[2].AsFloat() ?? 0f, a.Count >= 4 ? (a[3].AsFloat() ?? 1f) : 1f);
        }

        if (t.IsPrimitive || t == typeof(decimal))
        {
            if (token is not JsonValue)
            {
                throw new FormatException($"Expected scalar value for '{t.Name}', got {token.GetType().Name}.");
            }
            object raw = token.IsStringNode(out string strRaw) ? strRaw : token.GetRawPrimitive();
            return Convert.ChangeType(raw, t, CultureInfo.InvariantCulture);
        }

        if (TomlTypeConverter.CanConvert(t))
        {
            string str = token.IsStringNode(out string strVal) ? strVal : token.ToJsonString(TelemetryJson.DefaultOptions);
            return TomlTypeConverter.ConvertToValue(str, t);
        }

        try
        {
            return token.ToObject(t);
        }
        catch
        {
            if (token is not JsonValue)
            {
                throw new FormatException($"Cannot convert {token.GetType().Name} to '{t.Name}'.");
            }
            object raw = token.IsStringNode(out string strRaw) ? strRaw : token.GetRawPrimitive();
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
        var plugins = IL2CPPChainloader.Instance?.Plugins;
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
                object rawInst = info?.Instance;
                bool hasInstance = rawInst != null;
                string asmName = null;
                try
                {
                    if (hasInstance)
                    {
                        asmName = rawInst.GetType().Assembly.GetName().Name;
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
                    config_count = GetPluginConfig(info)?.Count ?? 0,
                    has_instance = hasInstance,
                    enabled
                });
            }
        }

        // Background-safe inventory of BepInEx preloader patchers, non-plugin/native DLLs under plugins/,
        // graphics hook DLLs in the game root (ReShade, SpecialK, DXGI proxies, DLSS overrides),
        // injected overlay modules, and install hygiene checks.
        var patchers = ScanDllDirectory(BepInEx.Paths.PatcherPluginPath, excludePaths: null);
        var extraPluginDlls = ScanDllDirectory(BepInEx.Paths.PluginPath, excludePaths: knownPluginPaths);
        var rootGraphicsDlls = ScanRootGraphicsDlls(BepInEx.Paths.GameRootPath);
        var nativeHooks = ScanNativeHooksAndOverlays(BepInEx.Paths.GameRootPath, rootGraphicsDlls);
        var installHygiene = AuditInstallHygiene(BepInEx.Paths.GameRootPath, BepInEx.Paths.PluginPath);

        return new
        {
            count = list.Count,
            mods = list,
            patcher_count = patchers.Count,
            patchers,
            extra_plugin_dll_count = extraPluginDlls.Count,
            extra_plugin_dlls = extraPluginDlls,
            root_graphics_dlls = rootGraphicsDlls,
            native_hooks = nativeHooks,
            install_hygiene = installHygiene
        };
    }

    private static object ScanNativeHooksAndOverlays(string gameRoot, List<object> rootGraphicsDlls)
    {
        string reshadePreset = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(gameRoot))
            {
                string iniPath = Path.Combine(gameRoot, "ReShade.ini");
                if (File.Exists(iniPath))
                {
                    foreach (string line in File.ReadLines(iniPath))
                    {
                        if (line.StartsWith("CurrentPresetPath=", StringComparison.OrdinalIgnoreCase))
                        {
                            reshadePreset = line.Substring("CurrentPresetPath=".Length).Trim();
                            break;
                        }
                    }
                }
            }
        }
        catch { }

        var injectedOverlays = new List<string>();
        try
        {
            using var proc = Process.GetCurrentProcess();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (ProcessModule m in proc.Modules)
            {
                string mn = m?.ModuleName;
                if (string.IsNullOrEmpty(mn)) continue;
                for (int i = 0; i < OverlayModulePatterns.Length; i++)
                {
                    if (mn.IndexOf(OverlayModulePatterns[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (seen.Add(mn)) injectedOverlays.Add(mn);
                        break;
                    }
                }
            }
        }
        catch { }

        return new
        {
            root_proxy_dlls = rootGraphicsDlls,
            reshade_preset = reshadePreset,
            injected_overlays = injectedOverlays
        };
    }

    private static object AuditInstallHygiene(string gameRoot, string pluginPath)
    {
        var duplicateDlls = new List<object>();
        var warnings = new List<string>();
        double? freeDiskGb = null;
        bool inOneDrive = false;
        bool inProgramFiles = false;

        try
        {
            if (!string.IsNullOrWhiteSpace(gameRoot))
            {
                inOneDrive = gameRoot.IndexOf("OneDrive", StringComparison.OrdinalIgnoreCase) >= 0;
                inProgramFiles = gameRoot.IndexOf("Program Files", StringComparison.OrdinalIgnoreCase) >= 0;
                if (inOneDrive) warnings.Add("INSTALL_IN_ONEDRIVE");
                if (inProgramFiles) warnings.Add("INSTALL_IN_PROGRAM_FILES");

                string root = Path.GetPathRoot(gameRoot);
                if (!string.IsNullOrEmpty(root))
                {
                    var di = new DriveInfo(root);
                    freeDiskGb = Math.Round(di.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0), 2);
                    if (freeDiskGb < 5.0) warnings.Add($"LOW_DISK_SPACE:{freeDiskGb:F1}GB");
                }
            }
        }
        catch { }

        try
        {
            if (!string.IsNullOrWhiteSpace(pluginPath) && Directory.Exists(pluginPath))
            {
                string interopNewtonsoft = !string.IsNullOrWhiteSpace(BepInEx.Paths.BepInExRootPath)
                    ? Path.Combine(BepInEx.Paths.BepInExRootPath, "interop", "Newtonsoft.Json.dll")
                    : null;
                bool hasInteropNewtonsoft = !string.IsNullOrEmpty(interopNewtonsoft) && File.Exists(interopNewtonsoft);
                var byName = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (string file in Directory.EnumerateFiles(pluginPath, "*.dll", SearchOption.AllDirectories))
                {
                    string fn = Path.GetFileName(file);
                    if (string.IsNullOrEmpty(fn)) continue;
                    // On SPT 5.0 IL2CPP, a managed Newtonsoft.Json.dll inside plugins/ shadows BepInEx\interop\Newtonsoft.Json.dll
                    // and breaks Fika.Core and Harmony patches touching EFT's interop Newtonsoft types.
                    if (hasInteropNewtonsoft && fn.Equals("Newtonsoft.Json.dll", StringComparison.OrdinalIgnoreCase))
                    {
                        string folder = Path.GetFileName(Path.GetDirectoryName(file)) ?? "plugins";
                        warnings.Add($"INTEROP_SHADOW_DLL:Newtonsoft.Json.dll({folder})");
                        continue;
                    }
                    // Ignore well-known shared runtime helper DLLs bundled by multiple mods
                    if (fn.Equals("0Harmony.dll", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!byName.TryGetValue(fn, out var list))
                    {
                        list = new List<string>();
                        byName[fn] = list;
                    }
                    list.Add(file);
                }
                foreach (var kv in byName)
                {
                    if (kv.Value.Count > 1)
                    {
                        duplicateDlls.Add(new { name = kv.Key, count = kv.Value.Count, paths = kv.Value.Take(4).ToArray() });
                        warnings.Add($"DUPLICATE_PLUGIN_DLL:{kv.Key}x{kv.Value.Count}");
                    }
                }
            }
        }
        catch { }

        if (_cachedAssemblyCSharpHash == null && !string.IsNullOrWhiteSpace(gameRoot))
        {
            try
            {
                // SPT 5.0 IL2CPP: hash first 4 MB + file length of GameAssembly.dll (fast, ~3 ms, uniquely identifies EFT build)
                string gaPath = Path.Combine(gameRoot, "GameAssembly.dll");
                if (File.Exists(gaPath))
                {
                    using var sha = SHA256.Create();
                    using var fs = new FileStream(gaPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    byte[] prefix = new byte[Math.Min(4 * 1024 * 1024, fs.Length)];
                    int read = fs.Read(prefix, 0, prefix.Length);
                    sha.TransformBlock(prefix, 0, read, null, 0);
                    byte[] lenBytes = BitConverter.GetBytes(fs.Length);
                    sha.TransformFinalBlock(lenBytes, 0, lenBytes.Length);
                    _cachedAssemblyCSharpHash = BitConverter.ToString(sha.Hash, 0, 8).Replace("-", "").ToLowerInvariant();
                }
                else
                {
                    string acPath = Path.Combine(gameRoot, "EscapeFromTarkov_Data", "Managed", "Assembly-CSharp.dll");
                    if (File.Exists(acPath))
                    {
                        using var sha = SHA256.Create();
                        using var fs = new FileStream(acPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        byte[] h = sha.ComputeHash(fs);
                        _cachedAssemblyCSharpHash = BitConverter.ToString(h, 0, 8).Replace("-", "").ToLowerInvariant();
                    }
                }
            }
            catch { _cachedAssemblyCSharpHash = string.Empty; }
        }

        return new
        {
            in_onedrive = inOneDrive,
            in_program_files = inProgramFiles,
            free_disk_gb = freeDiskGb,
            game_assembly_sha256_prefix = string.IsNullOrEmpty(_cachedAssemblyCSharpHash) ? null : _cachedAssemblyCSharpHash,
            assembly_csharp_sha256_prefix = string.IsNullOrEmpty(_cachedAssemblyCSharpHash) ? null : _cachedAssemblyCSharpHash,
            duplicate_dlls = duplicateDlls,
            warnings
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
        var plugins = IL2CPPChainloader.Instance?.Plugins;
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
        var plugins = IL2CPPChainloader.Instance?.Plugins;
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

            var cfg = GetPluginConfig(kv.Value);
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
                    bool sensitive = PrivacyScrubber.IsSensitiveConfigKey(def.Section, def.Key);
                    safeVal = ScrubJsonSafeConfigValue(def.Section, def.Key, sensitive, safeVal);
                    safeDefVal = ScrubJsonSafeConfigValue(def.Section, def.Key, sensitive, safeDefVal);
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
                    is_default = !changed,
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

    private static object ScrubJsonSafeConfigValue(string section, string key, bool forceSensitive, object safeVal)
    {
        if (safeVal == null || safeVal is bool) return safeVal;
        string str = safeVal as string;
        if (forceSensitive)
        {
            string raw = str ?? safeVal.ToString();
            if (string.IsNullOrEmpty(raw)) return safeVal;
            return PrivacyScrubber.ScrubConfigValue(section, key, raw);
        }
        return str != null ? PrivacyScrubber.ScrubConfigValue(section, key, str) : safeVal;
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

    private object ActionSetConfig(JsonObject body)
    {
        string guid = body.GetString("guid");
        string section = body.GetString("section");
        string key = body.GetString("key");
        bool hasValue = body.TryGetNode("value", out JsonNode valueToken);
        bool persist = body.GetBool("persist") ?? false;

        if (string.IsNullOrWhiteSpace(guid) || string.IsNullOrWhiteSpace(section) || string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("core/set_config requires 'guid', 'section', and 'key'.");
        }
        if (!hasValue || valueToken == null)
        {
            throw new ArgumentException("core/set_config requires a non-null 'value'.");
        }

        if (IsProtectedControlPlaneConfig(guid, section))
        {
            EnsureConfigMutationAllowed(null, null, guid, section);
        }

        var pluginInfo = FindPluginInfo(guid)
            ?? throw new KeyNotFoundException($"BepInEx plugin '{guid}' is not loaded.");
        var config = GetPluginConfig(pluginInfo)
            ?? throw new InvalidOperationException($"Plugin '{guid}' has no active Config.");

        if (!TryFindConfigEntry(config, section, key, out var entry))
        {
            throw new KeyNotFoundException($"Config entry '[{section}] {key}' not found on plugin '{guid}'.");
        }

        EnsureConfigMutationAllowed(config, entry, pluginInfo.Metadata?.GUID ?? guid, entry.Definition?.Section);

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
        object oldDisplay = ToJsonSafeValue(oldValue, entry.SettingType);
        object newDisplay = ToJsonSafeValue(actualNew, entry.SettingType);
        bool scrubEvents = TelemetryConfig.ScrubPersonalInfo == null || TelemetryConfig.ScrubPersonalInfo.Value;
        if (scrubEvents)
        {
            bool sens = PrivacyScrubber.IsSensitiveConfigKey(entry.Definition.Section, entry.Definition.Key);
            oldDisplay = ScrubJsonSafeConfigValue(entry.Definition.Section, entry.Definition.Key, sens, oldDisplay);
            newDisplay = ScrubJsonSafeConfigValue(entry.Definition.Section, entry.Definition.Key, sens, newDisplay);
        }
        EventBus.Emit("config_set", "core", new
        {
            guid,
            section = entry.Definition.Section,
            key = entry.Definition.Key,
            value = newDisplay,
            persist
        });

        return new
        {
            guid,
            section = entry.Definition.Section,
            key = entry.Definition.Key,
            old_value = oldDisplay,
            new_value = newDisplay,
            persisted = persist
        };
    }

    private object ActionMutator(JsonObject body)
    {
        string target = body.GetString("target")?.Trim();
        if (string.IsNullOrWhiteSpace(target))
        {
            throw new ArgumentException("core/mutator requires 'target' (e.g. 'bepinex:<guid>:<section>:<key>', 'unity:QualitySettings.shadowDistance', 'eft:Bots.PauseAI', or a TelemetryBus mutator key).");
        }

        var handler = _registry?.FindMutator(target)
            ?? throw new KeyNotFoundException($"No registered mutator handles target '{target}'.");

        bool hasValue = body.TryGetNode("value", out JsonNode valueToken);
        string opRaw = body.GetString("op")?.Trim();
        string op = string.IsNullOrEmpty(opRaw) ? (hasValue ? "set" : "get") : opRaw.ToLowerInvariant();
        bool scrub = TelemetryConfig.ScrubPersonalInfo == null || TelemetryConfig.ScrubPersonalInfo.Value;

        if (op == "get")
        {
            object rawVal = handler.GetDisplayValue(target);
            object displayVal = UnwrapMutatorDisplayValue(target, rawVal, scrub);
            return new
            {
                target,
                mutator = handler.Prefix,
                op = "get",
                value = displayVal
            };
        }

        if (op == "set")
        {
            if (!hasValue)
            {
                throw new ArgumentException("core/mutator with op='set' requires 'value'.");
            }

            object oldRaw = handler.GetDisplayValue(target);
            handler.Set(target, valueToken);
            object newRaw = null;
            try { newRaw = handler.GetDisplayValue(target); } catch { }

            object oldDisplay = UnwrapMutatorDisplayValue(target, oldRaw, scrub);
            object newDisplay = UnwrapMutatorDisplayValue(target, newRaw, scrub);

            EventBus.Emit("mutator_set", "core", new
            {
                target,
                mutator = handler.Prefix,
                old_value = oldDisplay,
                new_value = newDisplay
            });

            return new
            {
                target,
                mutator = handler.Prefix,
                op = "set",
                old_value = oldDisplay,
                new_value = newDisplay
            };
        }

        throw new ArgumentException($"Unsupported core/mutator op '{opRaw}'. Expected 'get' or 'set'.");
    }

    private static object UnwrapMutatorDisplayValue(string target, object raw, bool scrub)
    {
        if (raw is SavedConfigState scs)
        {
            object safe = ToJsonSafeValue(scs.OriginalValue, scs.Entry?.SettingType);
            if (scrub && scs.Entry?.Definition != null)
            {
                bool sens = PrivacyScrubber.IsSensitiveConfigKey(scs.Entry.Definition.Section, scs.Entry.Definition.Key);
                safe = ScrubJsonSafeConfigValue(scs.Entry.Definition.Section, scs.Entry.Definition.Key, sens, safe);
            }
            return safe;
        }
        object display = raw == null ? null : ToJsonSafeValue(raw, raw.GetType());
        if (scrub && display != null)
        {
            bool sens = !string.IsNullOrEmpty(target) && PrivacyScrubber.IsSensitiveConfigKey(null, target);
            display = ScrubJsonSafeConfigValue(null, target, sens, display);
        }
        return display;
    }

    private object ActionInspect(JsonObject body) => LiveInspector.Execute(body);

    private object ActionScreenshot(JsonObject body)
    {
        string requestedPath = body.GetString("path");
        int superSize = Math.Clamp(body.GetInt("super_size") ?? 1, 1, 4);

        string capturesRoot = Path.GetFullPath(Plugin.CapturesDir)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string capturesPrefix = capturesRoot + Path.DirectorySeparatorChar;
        string fullPath;
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            string dir = Path.Combine(capturesRoot, "screenshots");
            Directory.CreateDirectory(dir);
            fullPath = Path.GetFullPath(Path.Combine(dir, $"shot_{DateTime.Now:yyyyMMdd-HHmmss-fff}.png"));
        }
        else
        {
            string combined = Path.IsPathRooted(requestedPath)
                ? requestedPath
                : Path.Combine(capturesRoot, requestedPath);
            fullPath = Path.GetFullPath(combined);
            if (!fullPath.StartsWith(capturesPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Screenshot path must stay inside '{capturesRoot}'.");
            }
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

    private object ActionModProfiler(JsonObject body)
    {
        bool? headless = body.GetBool("headless");
        var pluginInfo = FindPluginInfo(ModProfilerGuid);
        var config = GetPluginConfig(pluginInfo);
        if (config == null)
        {
            return new
            {
                installed = false,
                guid = ModProfilerGuid,
                error = "com.maschine.ModProfiler is not installed or has no active Config."
            };
        }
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
    // Reflection / Unity Helpers (shared with LiveInspector)
    // -------------------------------------------------------------------------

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

        try
        {
            return val.ToString();
        }
        catch
        {
            return t.Name;
        }
    }
}
