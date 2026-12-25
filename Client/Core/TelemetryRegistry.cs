using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace OdtTelemetry.Core;

#pragma warning disable CS0649
internal struct WorldScalars
{
    // Player & pose
    public bool InRaid;
    public bool InHideout;
    public string MapId;
    public float PosX;
    public float PosY;
    public float PosZ;
    public float Yaw;
    public float Pitch;
    public bool IsScoped;
    public string OpticTpl;

    // Weather & sun shadows
    public float SunAltDeg;
    public float Clouds;
    public float Fog;
    public float Rain;
    public float SunIntensity;
    public int SunShadowsMode; // (int)LightShadows: 0=None, 1=Hard, 2=Soft, -1=unknown
    public int ShadowCascades;
    public float ShadowDist;
    public float LodBias;
    public int Indoor; // 1=indoor, 0=outdoor, -1=unknown

    // Bots
    public int BotsAlive;
    public int BotsActive;
    public int BotsCombat;
    public int BotsVisible;
    public int BotsWithin30m;
    public int BotsWithin80m;
    public int BotsLoading;
    public int BotsDelayed;
    public int RagdollsActive;
    public int AnimatorsActive;

    // Optional external mod counters (Smoothie / DERP) & DistantShadow progress
    public int SmoothieLodSkipped;
    public int DistantShadowRemaining;

    // 2 Hz DXGI 1.4 VRAM & optional NVML GPU telemetry (-1 = unavailable)
    public float VramLocalMb;
    public float VramNonlocalMb;
    public float VramBudgetMb;
    public short GpuUtilPct;
    public short GpuClockMhz;
    public short GpuTempC;
    public ulong GpuThrottleMask;

    // v2 2 Hz scalars (-1 = unavailable)
    public short PhysicsBodies;
    public sbyte PhysicsSimActive;
    public short BotsDormant;
    public int FirstChanceExcRate;

    public static WorldScalars CreateDefault() => new()
    {
        SunShadowsMode = -1,
        Indoor = -1,
        DistantShadowRemaining = -1,
        VramLocalMb = -1f,
        VramNonlocalMb = -1f,
        VramBudgetMb = -1f,
        GpuUtilPct = -1,
        GpuClockMhz = -1,
        GpuTempC = -1,
        PhysicsBodies = -1,
        PhysicsSimActive = -1,
        BotsDormant = -1,
        FirstChanceExcRate = 0
    };
}

internal interface ITelemetryDomain
{
    string Name { get; }
    void Register(TelemetryRegistry registry);
    void OnTick2Hz(ref WorldScalars scalars);
    void OnShutdown();
}

internal interface IMutatorHandler
{
    string Prefix { get; }
    string Description { get; }
    bool CanHandle(string target);
    object Get(string target);
    void Set(string target, JsonNode value);
    void Restore(string target, object savedState);
}

internal sealed class ProbeTargetSpec
{
    [JsonPropertyName("assembly")] public string Assembly { get; set; }
    [JsonPropertyName("type")] public string Type { get; set; }
    [JsonPropertyName("method")] public string Method { get; set; }
    [JsonPropertyName("label")] public string Label { get; set; }
    [JsonPropertyName("parameter_types")] public string[] ParameterTypes { get; set; }
}

internal sealed class ProbeSpec
{
    [JsonPropertyName("name")] public string Name { get; set; } = "custom";
    [JsonPropertyName("duration_sec")] public float DurationSec { get; set; } = 5.0f;
    [JsonPropertyName("capture_callers")] public bool CaptureCallers { get; set; }
    [JsonPropertyName("max_stack_walks")] public int MaxStackWalks { get; set; } = 4000;
    [JsonPropertyName("targets")] public List<ProbeTargetSpec> Targets { get; set; } = new();
}

internal sealed class TelemetryRegistry
{
    private readonly List<ITelemetryDomain> _domains = new();
    private readonly Dictionary<string, Func<Dictionary<string, string>, object>> _snapshots =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _builtInSnapshots =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string[]> _snapshotParams =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Func<JsonObject, object>> _actions =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _builtInActions =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string[]> _actionParams =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly List<IMutatorHandler> _mutators = new();
    private readonly Dictionary<string, Func<ProbeSpec>> _probePresets =
        new(StringComparer.OrdinalIgnoreCase);

    internal IReadOnlyList<ITelemetryDomain> Domains => _domains;

    internal void RegisterDomain(ITelemetryDomain domain)
    {
        if (domain == null) throw new ArgumentNullException(nameof(domain));
        _domains.Add(domain);
        domain.Register(this);
    }

    internal void RegisterSnapshot(string name, Func<Dictionary<string, string>, object> handler, params string[] paramNames)
    {
        _snapshots[name] = handler ?? throw new ArgumentNullException(nameof(handler));
        _builtInSnapshots.Add(name);
        if (paramNames != null && paramNames.Length > 0)
            _snapshotParams[name] = paramNames;
    }

    internal void RegisterExternalSnapshot(string name, Func<Dictionary<string, string>, object> handler, params string[] paramNames)
    {
        if (_builtInSnapshots.Contains(name))
            throw new InvalidOperationException($"Cannot overwrite built-in Telemetry snapshot '{name}' from TelemetryBus.");
        _snapshots[name] = handler ?? throw new ArgumentNullException(nameof(handler));
        if (paramNames != null && paramNames.Length > 0)
            _snapshotParams[name] = paramNames;
    }

    internal void RegisterAction(string domain, string verb, Func<JsonObject, object> handler, params string[] paramNames)
    {
        string key = $"{domain}/{verb}";
        _actions[key] = handler ?? throw new ArgumentNullException(nameof(handler));
        _builtInActions.Add(key);
        if (paramNames != null && paramNames.Length > 0)
            _actionParams[key] = paramNames;
    }

    internal void RegisterExternalAction(string domain, string verb, Func<JsonObject, object> handler, params string[] paramNames)
    {
        string key = $"{domain}/{verb}";
        if (_builtInActions.Contains(key))
            throw new InvalidOperationException($"Cannot overwrite built-in Telemetry action '{key}' from TelemetryBus.");
        _actions[key] = handler ?? throw new ArgumentNullException(nameof(handler));
        if (paramNames != null && paramNames.Length > 0)
            _actionParams[key] = paramNames;
    }

    internal static void PruneEphemeralModulePatchMissing(string patchClassName)
    {
        if (string.IsNullOrEmpty(patchClassName)) return;
        try
        {
            var f = typeof(SPTushonka.Reflection.Patching.ModulePatch).GetField(
                "Missing",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            if (f?.GetValue(null) is List<string> missing)
            {
                lock (missing)
                {
                    for (int i = missing.Count - 1; i >= 0; i--)
                    {
                        if (string.Equals(missing[i], patchClassName, StringComparison.Ordinal))
                        {
                            missing.RemoveAt(i);
                            break;
                        }
                    }
                }
            }
        }
        catch { }
    }

    internal void RegisterMutator(IMutatorHandler handler)
    {
        if (handler == null) throw new ArgumentNullException(nameof(handler));
        _mutators.Add(handler);
    }

    internal void RegisterProbePreset(string name, Func<ProbeSpec> factory)
    {
        _probePresets[name] = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    internal bool TryGetSnapshot(string name, out Func<Dictionary<string, string>, object> handler)
        => _snapshots.TryGetValue(name, out handler);

    internal bool TryGetAction(string domain, string verb, out Func<JsonObject, object> handler)
        => _actions.TryGetValue($"{domain}/{verb}", out handler);

    internal IMutatorHandler FindMutator(string target)
    {
        for (int i = 0; i < _mutators.Count; i++)
        {
            if (_mutators[i].CanHandle(target)) return _mutators[i];
        }
        return null;
    }

    internal bool TryCreateProbePreset(string name, out ProbeSpec spec)
    {
        if (_probePresets.TryGetValue(name, out var factory))
        {
            spec = factory();
            return spec != null;
        }
        spec = null;
        return false;
    }

    internal void Tick2Hz(ref WorldScalars scalars)
    {
        for (int i = 0; i < _domains.Count; i++)
        {
            try
            {
                _domains[i].OnTick2Hz(ref scalars);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[ODT-Telemetry] Domain '{_domains[i].Name}' OnTick2Hz error: {ex.Message}");
            }
        }
    }

    internal void ShutdownAll()
    {
        for (int i = _domains.Count - 1; i >= 0; i--)
        {
            try
            {
                _domains[i].OnShutdown();
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[ODT-Telemetry] Domain '{_domains[i].Name}' OnShutdown error: {ex.Message}");
            }
        }
    }

    internal object GetCapabilities(bool remoteControlEnabled = false)
    {
        return new
        {
            version = ModInfo.DisplayVersion,
            guid = ModInfo.Guid,
            remote_control_enabled = remoteControlEnabled,
            domains = _domains.Select(d => d.Name).ToArray(),
            snapshots = _snapshots.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToArray(),
            snapshot_params = _snapshotParams.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(kv => kv.Key, kv => kv.Value),
            actions = _actions.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToArray(),
            action_params = _actionParams.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(kv => kv.Key, kv => kv.Value),
            mutators = _mutators.Select(m => new { prefix = m.Prefix, description = m.Description }).ToArray(),
            probe_presets = _probePresets.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToArray(),
            bus = TelemetryBus.GetSummary()
        };
    }
}
