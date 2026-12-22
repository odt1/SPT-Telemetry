using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Unity.IL2CPP;
using Newtonsoft.Json.Linq;
using OdtTelemetry.Core;

namespace OdtTelemetry;

/// <summary>
/// Public extensibility bus allowing companion SPT 5.0 mods (EngineFixes, DERP, Softcore, etc.)
/// to register custom diagnostic snapshots, control actions, benchmark mutators, native code caves,
/// and structured ETW/timeline events with ODT-Telemetry without coupling to Telemetry internals.
/// Also supports zero-dependency reflection discovery for mods that expose:
///   - `public static object GetTelemetryState()`
///   - `public static void RegisterTelemetrySnapshots(Action&lt;string, Func&lt;Dictionary&lt;string, string&gt;, object&gt;&gt; register)`
/// </summary>
public static class TelemetryBus
{
    private sealed class ExternalContributorRecord
    {
        public string Source { get; set; }
        public string Kind { get; set; } // "snapshot", "action", "mutator", "cave"
        public string Name { get; set; }
    }

    private sealed class DelegateMutatorHandler : IMutatorHandler
    {
        private readonly Func<string, object> _get;
        private readonly Action<string, object> _set;
        private readonly Action<string, object> _restore;

        public string Prefix { get; }
        public string Description { get; }

        public DelegateMutatorHandler(
            string prefix,
            string description,
            Func<string, object> get,
            Action<string, object> set,
            Action<string, object> restore)
        {
            Prefix = prefix;
            Description = description ?? $"External mutator ({prefix})";
            _get = get ?? throw new ArgumentNullException(nameof(get));
            _set = set ?? throw new ArgumentNullException(nameof(set));
            _restore = restore ?? throw new ArgumentNullException(nameof(restore));
        }

        public bool CanHandle(string target)
            => !string.IsNullOrEmpty(target) && target.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

        public object Get(string target) => _get(target);
        public void Set(string target, JToken value) => _set(target, UnwrapTokenToBcl(value));
        public void Restore(string target, object savedState) => _restore(target, savedState);
    }

    private static readonly object Sync = new();
    private static readonly List<Action<TelemetryRegistry>> PendingRegistrations = new();
    private static readonly List<ExternalContributorRecord> Records = new();
    private static TelemetryRegistry _registry;
    private static bool _reflectionDiscoveryRun;

    public static bool IsAttached => _registry != null;

    private static object UnwrapTokenToBcl(JToken token)
    {
        if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Undefined) return null;
        if (token is JValue jv) return jv.Value;
        if (token is JObject jo)
        {
            var dict = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in jo.Properties())
                dict[prop.Name] = UnwrapTokenToBcl(prop.Value);
            return dict;
        }
        if (token is JArray ja)
        {
            var list = new List<object>(ja.Count);
            for (int i = 0; i < ja.Count; i++)
                list.Add(UnwrapTokenToBcl(ja[i]));
            return list;
        }
        return token.ToString();
    }

    internal static void Attach(TelemetryRegistry registry)
    {
        lock (Sync)
        {
            _registry = registry;
            if (registry != null && PendingRegistrations.Count > 0)
            {
                for (int i = 0; i < PendingRegistrations.Count; i++)
                {
                    try { PendingRegistrations[i](registry); }
                    catch (Exception ex) { Plugin.Log?.LogWarning($"[ODT-Telemetry] Deferred TelemetryBus registration failed: {ex.Message}"); }
                }
                PendingRegistrations.Clear();
            }
        }
    }

    internal static void Detach()
    {
        lock (Sync)
        {
            _registry = null;
            _reflectionDiscoveryRun = false;
            PendingRegistrations.Clear();
            Records.Clear();
        }
    }

    internal static void RunReflectionDiscoveryOnce()
    {
        if (_reflectionDiscoveryRun || _registry == null) return;
        _reflectionDiscoveryRun = true;

        try
        {
            var plugins = IL2CPPChainloader.Instance?.Plugins;
            if (plugins == null) return;

            foreach (var kv in plugins)
            {
                if (string.Equals(kv.Key, ModInfo.Guid, StringComparison.OrdinalIgnoreCase)) continue;
                object inst = kv.Value?.Instance;
                if (inst == null) continue;
                Type t = inst.GetType();
                string modGuid = kv.Value?.Metadata?.GUID ?? kv.Key;

                bool registeredSnapshots = false;
                try
                {
                    var m = t.GetMethod(
                        "RegisterTelemetrySnapshots",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance);
                    if (m != null)
                    {
                        var ps = m.GetParameters();
                        if (ps.Length == 1 && ps[0].ParameterType == typeof(Action<string, Func<Dictionary<string, string>, object>>))
                        {
                            Action<string, Func<Dictionary<string, string>, object>> regCb =
                                (snapName, handler) => RegisterSnapshot(snapName, handler, modGuid);
                            m.Invoke(m.IsStatic ? null : inst, new object[] { regCb });
                            registeredSnapshots = true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Log?.LogWarning($"[ODT-Telemetry] TelemetryBus discovery on '{modGuid}' failed: {ex.Message}");
                }

                if (!registeredSnapshots)
                {
                    try
                    {
                        var gm = t.GetMethod(
                            "GetTelemetryState",
                            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance,
                            null,
                            Type.EmptyTypes,
                            null);
                        if (gm != null && gm.ReturnType != typeof(void))
                        {
                            string snapName = RingRecorder.SanitizeToken(kv.Value?.Metadata?.Name ?? modGuid).ToLowerInvariant();
                            if (!string.IsNullOrEmpty(snapName))
                            {
                                object targetInst = gm.IsStatic ? null : inst;
                                RegisterSnapshot(snapName, _ => gm.Invoke(targetInst, null), modGuid);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Plugin.Log?.LogWarning($"[ODT-Telemetry] TelemetryBus GetTelemetryState discovery on '{modGuid}' failed: {ex.Message}");
                    }
                }
            }
        }
        catch { }
    }

    public static void RegisterSnapshot(
        string name,
        Func<Dictionary<string, string>, object> handler,
        string sourceMod = "external",
        params string[] paramNames)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Snapshot name must not be empty.", nameof(name));
        if (handler == null) throw new ArgumentNullException(nameof(handler));

        string cleanName = name.Trim();
        string src = string.IsNullOrWhiteSpace(sourceMod) ? "external" : sourceMod.Trim();
        ApplyOrQueue(r =>
        {
            r.RegisterExternalSnapshot(cleanName, handler, paramNames);
            RecordContributor(src, "snapshot", cleanName);
        });
    }

    public static void RegisterAction(
        string domain,
        string verb,
        Func<Dictionary<string, object>, object> handler,
        string sourceMod = "external",
        params string[] paramNames)
    {
        if (string.IsNullOrWhiteSpace(domain)) throw new ArgumentException("Domain must not be empty.", nameof(domain));
        if (string.IsNullOrWhiteSpace(verb)) throw new ArgumentException("Verb must not be empty.", nameof(verb));
        if (handler == null) throw new ArgumentNullException(nameof(handler));

        string d = domain.Trim();
        string v = verb.Trim();
        string src = string.IsNullOrWhiteSpace(sourceMod) ? "external" : sourceMod.Trim();
        ApplyOrQueue(r =>
        {
            r.RegisterExternalAction(
                d,
                v,
                body =>
                {
                    var dict = UnwrapTokenToBcl(body) as Dictionary<string, object>
                        ?? new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                    return handler(dict);
                },
                paramNames);
            RecordContributor(src, "action", $"{d}/{v}");
        });
    }

    public static void RegisterMutator(
        string prefix,
        string description,
        Func<string, object> get,
        Action<string, object> set,
        Action<string, object> restore,
        string sourceMod = "external")
    {
        if (string.IsNullOrWhiteSpace(prefix)) throw new ArgumentException("Mutator prefix must not be empty.", nameof(prefix));
        string src = string.IsNullOrWhiteSpace(sourceMod) ? "external" : sourceMod.Trim();
        var mutator = new DelegateMutatorHandler(prefix.Trim(), description, get, set, restore);
        ApplyOrQueue(r =>
        {
            r.RegisterMutator(mutator);
            RecordContributor(src, "mutator", mutator.Prefix);
        });
    }

    public static void RegisterCaveRange(string name, ulong startAddress, ulong endAddress, string assemblyName = null, string sourceMod = "external")
    {
        if (string.IsNullOrWhiteSpace(name) || endAddress <= startAddress) return;
        string src = string.IsNullOrWhiteSpace(sourceMod) ? "external" : sourceMod.Trim();
        RecordContributor(src, "cave", $"{name} (0x{startAddress:X}-0x{endAddress:X})");
        Il2CppSymbolResolver.RegisterCaveRange(name, startAddress, endAddress, assemblyName);
    }

    public static void EmitEvent(string type, string source, object data = null, bool mirrorEtw = false)
    {
        if (string.IsNullOrWhiteSpace(type)) return;
        EventBus.Emit(type.Trim(), string.IsNullOrWhiteSpace(source) ? "external" : source.Trim(), data, mirrorEtw: mirrorEtw);
    }

    public static void EmitEtwMarker(string kind, string detail = "")
    {
        if (string.IsNullOrWhiteSpace(kind)) return;
        EtwEmitter.Emit(kind.Trim(), detail ?? string.Empty);
    }

    private static void RecordContributor(string source, string kind, string name)
    {
        lock (Sync)
        {
            for (int i = 0; i < Records.Count; i++)
            {
                if (string.Equals(Records[i].Kind, kind, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(Records[i].Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    Records[i].Source = source;
                    return;
                }
            }
            Records.Add(new ExternalContributorRecord { Source = source, Kind = kind, Name = name });
        }
    }

    internal static string[] GetRegisteredExternalSnapshotNames()
    {
        lock (Sync)
        {
            return Records
                .Where(r => string.Equals(r.Kind, "snapshot", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(r.Name))
                .Select(r => r.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    internal static object GetSummary()
    {
        object[] items;
        bool attached;
        lock (Sync)
        {
            attached = _registry != null;
            items = Records
                .OrderBy(r => r.Source, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Kind, StringComparer.OrdinalIgnoreCase)
                .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .Select(r => (object)new { source = r.Source, kind = r.Kind, name = r.Name })
                .ToArray();
        }

        return new
        {
            attached,
            registered_count = items.Length,
            registrations = items
        };
    }

    private static void ApplyOrQueue(Action<TelemetryRegistry> action)
    {
        lock (Sync)
        {
            if (_registry != null)
            {
                action(_registry);
            }
            else
            {
                PendingRegistrations.Add(action);
            }
        }
    }
}
