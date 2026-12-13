using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Bootstrap;

namespace OdtTelemetry.Core;

// Safe, cached, zero-hard-reference reflection bridges to optional installed mods
// (EngineFixes, Smoothie, DERP, SAIN, BigBrain, ORBIT, ModProfiler). Never throws if a mod is absent.
internal static class ReflectionBridge
{
    private static bool _scanned;

    // EngineFixes
    private static PropertyInfo _engineFixesLodSkippedProp;
    private static FieldInfo _engineFixesLodSkippedField;

    // Smoothie
    private static FieldInfo _smoothieLodSkipped;
    private static FieldInfo _smoothieProfilesWaiting;

    // DERP
    private static FieldInfo _derpIsScoped;
    private static PropertyInfo _derpMainClampedProp;
    private static FieldInfo _derpMainClampedField;

    // SAIN
    private static Type _sainBotControllerType;
    private static PropertyInfo _sainInstanceProp;
    private static FieldInfo _sainBotDictField;
    private static PropertyInfo _sainBotDictProp;

    // BigBrain
    private static Type _bigBrainManagerType;
    private static PropertyInfo _bigBrainInstanceProp;
    private static FieldInfo _bigBrainInstanceField;
    private static FieldInfo _bigBrainCustomLayersField;
    private static PropertyInfo _bigBrainCustomLayersProp;
    private static FieldInfo _bigBrainActivatedBotsField;
    private static PropertyInfo _bigBrainActivatedBotsProp;

    // ORBIT
    private static Assembly _orbitAssembly;
    private static Func<string, bool> _orbitIsBotDormant;

    internal static void EnsureScanned()
    {
        if (_scanned) return;
        _scanned = true;

        try
        {
            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            foreach (var asm in assemblies)
            {
                string name = asm.GetName().Name;
                if (string.Equals(name, "ODT-EngineFixes", StringComparison.OrdinalIgnoreCase))
                {
                    var lodType = asm.GetType("EngineFixes.Systems.StaticLodCuller");
                    _engineFixesLodSkippedProp = lodType?.GetProperty("ForcedGroups", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    _engineFixesLodSkippedField = lodType?.GetField("_forcedCount", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                }
                else if (string.Equals(name, "Smoothie", StringComparison.OrdinalIgnoreCase))
                {
                    var lodType = asm.GetType("Smoothie.LodCulling");
                    _smoothieLodSkipped = lodType?.GetField("Forced", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                        ?? lodType?.GetField("SkippedLastFrame", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                        ?? lodType?.GetField("Skipped", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    var pbType = asm.GetType("Smoothie.ProfileBudget");
                    _smoothieProfilesWaiting = pbType?.GetField("Waiting", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                }
                else if (string.Equals(name, "DynamicExternalResolution", StringComparison.OrdinalIgnoreCase))
                {
                    var stateType = asm.GetType("DynamicExternalResolution.ScopedCpuState");
                    _derpIsScoped = stateType?.GetField("IsScoped", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    _derpMainClampedProp = stateType?.GetProperty("IsMainCullDistanceClamped", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    _derpMainClampedField = stateType?.GetField("_savedCullDistancesValid", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                        ?? stateType?.GetField("IsMainCullDistanceClamped", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                }
                else if (string.Equals(name, "SAIN", StringComparison.OrdinalIgnoreCase))
                {
                    _sainBotControllerType = asm.GetType("SAIN.Components.BotManagerComponent")
                        ?? asm.GetType("SAIN.Components.SAINBotController");
                    if (_sainBotControllerType != null)
                    {
                        _sainInstanceProp = _sainBotControllerType.GetProperty("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                        _sainBotDictField = _sainBotControllerType.GetField("Bots", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        _sainBotDictProp = _sainBotControllerType.GetProperty("Bots", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    }
                }
                else if (name.IndexOf("BigBrain", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    _bigBrainManagerType = asm.GetType("DrakiaXYZ.BigBrain.Brains.BrainManager");
                    if (_bigBrainManagerType != null)
                    {
                        const BindingFlags staticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                        const BindingFlags instFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                        _bigBrainInstanceProp = _bigBrainManagerType.GetProperty("Instance", staticFlags);
                        _bigBrainInstanceField = _bigBrainManagerType.GetField("Instance", staticFlags);
                        _bigBrainCustomLayersField = _bigBrainManagerType.GetField("CustomLayers", instFlags)
                            ?? _bigBrainManagerType.GetField("CustomLayers", staticFlags);
                        _bigBrainCustomLayersProp = _bigBrainManagerType.GetProperty("CustomLayers", instFlags)
                            ?? _bigBrainManagerType.GetProperty("CustomLayers", staticFlags);
                        _bigBrainActivatedBotsField = _bigBrainManagerType.GetField("ActivatedBots", instFlags)
                            ?? _bigBrainManagerType.GetField("ActivatedBots", staticFlags)
                            ?? _bigBrainManagerType.GetField("ActiveLayers", staticFlags);
                        _bigBrainActivatedBotsProp = _bigBrainManagerType.GetProperty("ActivatedBots", instFlags)
                            ?? _bigBrainManagerType.GetProperty("ActivatedBots", staticFlags);
                    }
                }
                else if (string.Equals(name, "ORBIT", StringComparison.OrdinalIgnoreCase) ||
                         name.IndexOf("Orbit", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    _orbitAssembly ??= asm;
                    if (_orbitIsBotDormant == null)
                    {
                        try
                        {
                            var otType = asm.GetType("Orbit.Api.OrbitTelemetry");
                            var mi = otType?.GetMethod("IsBotDormant", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, new[] { typeof(string) }, null);
                            if (mi != null && mi.ReturnType == typeof(bool))
                                _orbitIsBotDormant = (Func<string, bool>)Delegate.CreateDelegate(typeof(Func<string, bool>), mi);
                        }
                        catch { }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogDebug($"[ODT-Telemetry] ReflectionBridge scan note: {ex.Message}");
        }
    }

    internal static bool HasOrbitLoaded
    {
        get { EnsureScanned(); return _orbitIsBotDormant != null || _orbitAssembly != null; }
    }

    internal static bool HasSainLoaded
    {
        get { EnsureScanned(); return _sainBotControllerType != null; }
    }

    internal static bool IsOrbitBotDormant(string profileId)
    {
        EnsureScanned();
        if (_orbitIsBotDormant == null || string.IsNullOrEmpty(profileId)) return false;
        try { return _orbitIsBotDormant(profileId); }
        catch { return false; }
    }

    internal static int GetEngineFixesLodSkipped()
    {
        EnsureScanned();
        try
        {
            if (_engineFixesLodSkippedProp?.GetValue(null) is int pv) return pv;
            if (_engineFixesLodSkippedField?.GetValue(null) is int fv) return fv;
        }
        catch { }
        return -1;
    }

    internal static int GetSmoothieLodSkipped()
    {
        EnsureScanned();
        try
        {
            if (_smoothieLodSkipped?.GetValue(null) is int v) return v;
        }
        catch { }
        return GetEngineFixesLodSkipped();
    }

    internal static int GetSmoothieProfilesWaiting()
    {
        EnsureScanned();
        try
        {
            if (_smoothieProfilesWaiting?.GetValue(null) is int v) return v;
        }
        catch { }
        return -1;
    }

    internal static bool? GetDerpIsScoped()
    {
        EnsureScanned();
        try
        {
            if (_derpIsScoped?.GetValue(null) is bool b) return b;
        }
        catch { }
        return null;
    }

    internal static bool? GetDerpMainClamped()
    {
        EnsureScanned();
        try
        {
            if (_derpMainClampedProp?.GetValue(null) is bool bp) return bp;
            if (_derpMainClampedField?.GetValue(null) is bool bf) return bf;
        }
        catch { }
        return null;
    }

    internal static object GetSainBotInfo(string profileId)
    {
        EnsureScanned();
        if (_sainBotControllerType == null || string.IsNullOrEmpty(profileId)) return null;
        try
        {
            object controller = _sainInstanceProp?.GetValue(null);
            if (controller == null) return null;
            object dictObj = _sainBotDictProp?.GetValue(controller) ?? _sainBotDictField?.GetValue(controller);
            if (dictObj is not IDictionary dict || !dict.Contains(profileId)) return null;
            object botComp = dict[profileId];
            if (botComp == null) return null;

            string personality = ReadNestedString(botComp, "Info", "Personality");
            string currentLayer = ReadNestedString(botComp, "ActiveLayer");
            string goalEnemy = ReadNestedString(botComp, "GoalEnemy", "EnemyName")
                ?? ReadNestedString(botComp, "Enemy", "EnemyName");
            bool? botActive = ReadMemberBool(botComp, "BotActive");
            bool? isSleeping = ReadMemberBool(botComp, "BotInStandBy")
                ?? ReadMemberBool(botComp, "Sleeping");
            return new
            {
                personality,
                active_layer = currentLayer,
                goal_enemy = goalEnemy,
                bot_active = botActive,
                sleeping = isSleeping
            };
        }
        catch
        {
            return null;
        }
    }

    internal static string GetBigBrainSummary()
    {
        EnsureScanned();
        if (_bigBrainManagerType == null) return null;
        try
        {
            object inst = _bigBrainInstanceProp?.GetValue(null) ?? _bigBrainInstanceField?.GetValue(null);
            object customObj = ReadStaticOrInstance(_bigBrainCustomLayersField, _bigBrainCustomLayersProp, inst);
            object activatedObj = ReadStaticOrInstance(_bigBrainActivatedBotsField, _bigBrainActivatedBotsProp, inst);
            int customCount = GetCollectionCount(customObj);
            int activatedCount = GetCollectionCount(activatedObj);
            return $"BigBrain loaded (customLayers={customCount}, activatedBots={activatedCount})";
        }
        catch
        {
            return "BigBrain loaded";
        }
    }

    private static object ReadStaticOrInstance(FieldInfo field, PropertyInfo prop, object instance)
    {
        if (field != null)
        {
            return field.IsStatic ? field.GetValue(null) : (instance != null ? field.GetValue(instance) : null);
        }
        if (prop != null && prop.GetIndexParameters().Length == 0)
        {
            bool isStatic = prop.GetGetMethod(true)?.IsStatic == true;
            return isStatic ? prop.GetValue(null) : (instance != null ? prop.GetValue(instance) : null);
        }
        return null;
    }

    private static int GetCollectionCount(object obj)
    {
        if (obj == null) return -1;
        if (obj is ICollection col) return col.Count;
        var prop = obj.GetType().GetProperty("Count", BindingFlags.Instance | BindingFlags.Public);
        if (prop != null && prop.GetIndexParameters().Length == 0 && prop.GetValue(obj) is int c) return c;
        return -1;
    }

    internal static bool HasPlugin(string guidOrSubstring)
    {
        if (Chainloader.PluginInfos == null) return false;
        foreach (var kv in Chainloader.PluginInfos)
        {
            if (string.Equals(kv.Key, guidOrSubstring, StringComparison.OrdinalIgnoreCase) ||
                kv.Key.IndexOf(guidOrSubstring, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
        }
        return false;
    }

    internal static Dictionary<string, object> GetGraphicsModStates()
    {
        var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        string[] watchPrefixes =
        {
            "EngineFixes", "Smoothie", "DynamicExternalResolution", "FogSix", "CloudSix", "AOSix",
            "POMSix", "ShadowFlickerFix", "HollywoodGraphics", "HollywoodFX", "SAIN", "BigBrain", "ORBIT"
        };

        if (Chainloader.PluginInfos == null) return result;
        foreach (var kv in Chainloader.PluginInfos)
        {
            string guid = kv.Key;
            string name = kv.Value?.Metadata?.Name ?? guid;
            bool match = false;
            for (int i = 0; i < watchPrefixes.Length; i++)
            {
                if (guid.IndexOf(watchPrefixes[i], StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf(watchPrefixes[i], StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    match = true;
                    break;
                }
            }
            if (!match) continue;
            result[guid] = new
            {
                name,
                version = kv.Value?.Metadata?.Version?.ToString()
            };
        }

        var derpScoped = GetDerpIsScoped();
        if (derpScoped.HasValue) result["_derp_is_scoped"] = derpScoped.Value;
        var derpClamped = GetDerpMainClamped();
        if (derpClamped.HasValue) result["_derp_main_clamped"] = derpClamped.Value;
        int efLodSkipped = GetEngineFixesLodSkipped();
        if (efLodSkipped >= 0) result["_enginefixes_lod_skipped"] = efLodSkipped;
        int lodSkipped = GetSmoothieLodSkipped();
        if (lodSkipped >= 0) result["_smoothie_lod_skipped"] = lodSkipped;
        int profWait = GetSmoothieProfilesWaiting();
        if (profWait >= 0) result["_smoothie_profiles_waiting"] = profWait;

        return result;
    }

    internal static List<MethodBase> FindMethodsByTypePattern(string assemblySubstring, string typeSubstring, string methodName)
    {
        var list = new List<MethodBase>();
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            string asmName = asm.GetName().Name;
            if (!string.IsNullOrEmpty(assemblySubstring) &&
                asmName.IndexOf(assemblySubstring, StringComparison.OrdinalIgnoreCase) < 0)
            {
                continue;
            }

            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException rtle) { types = rtle.Types; }
            catch { continue; }

            if (types == null) continue;
            for (int i = 0; i < types.Length; i++)
            {
                var t = types[i];
                if (t == null || t.ContainsGenericParameters) continue;
                string full = t.FullName ?? t.Name;
                if (!string.IsNullOrEmpty(typeSubstring) &&
                    full.IndexOf(typeSubstring, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                const BindingFlags methodFlags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                var methods = t.GetMethods(methodFlags);
                for (int j = 0; j < methods.Length; j++)
                {
                    var m = methods[j];
                    if (string.Equals(m.Name, methodName, StringComparison.Ordinal) &&
                        !m.IsAbstract &&
                        !m.ContainsGenericParameters)
                    {
                        list.Add(m);
                    }
                }
            }
        }
        return list;
    }

    private static string ReadNestedString(object root, params string[] path)
    {
        object cur = root;
        for (int i = 0; i < path.Length && cur != null; i++)
        {
            var t = cur.GetType();
            var p = t.GetProperty(path[i], BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (p != null && p.GetIndexParameters().Length == 0)
            {
                cur = p.GetValue(cur);
                continue;
            }
            var f = t.GetField(path[i], BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (f != null)
            {
                cur = f.GetValue(cur);
                continue;
            }
            return null;
        }
        return cur?.ToString();
    }

    private static bool? ReadMemberBool(object obj, string name)
    {
        if (obj == null) return null;
        var t = obj.GetType();
        var p = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (p != null && p.GetIndexParameters().Length == 0 && p.GetValue(obj) is bool pb) return pb;
        var f = t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (f != null && f.GetValue(obj) is bool fb) return fb;
        return null;
    }
}
