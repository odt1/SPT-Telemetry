using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Bootstrap;

namespace OdtTelemetry.Core;

/// <summary>
/// Optional zero-dependency reflection convention for internal/companion mods (such as ODT-EngineFixes
/// or DERP) that choose to expose a `public static object GetTelemetryState()` method on their plugin
/// class. Never assumed or required for third-party mods.
/// </summary>
internal static class ModContributors
{
    internal static Dictionary<string, object> CollectSnapshot()
    {
        var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var kv in Chainloader.PluginInfos)
            {
                var inst = kv.Value?.Instance;
                if (inst == null) continue;
                var m = inst.GetType().GetMethod(
                    "GetTelemetryState",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance,
                    null,
                    Type.EmptyTypes,
                    null);
                if (m == null) continue;
                try
                {
                    object val = m.IsStatic ? m.Invoke(null, null) : m.Invoke(inst, null);
                    if (val != null)
                        result[kv.Key] = val;
                }
                catch { }
            }
        }
        catch { }
        return result;
    }
}
