// Copy-paste zero-dependency soft bridge to ODT-Telemetry v3.0 (SPT 5.0).
// Drop this single file into any SPT 5.0 BepInEx 6 client mod project.
// No NuGet package or DLL reference is required. Optionally add
// [BepInDependency("com.odt.telemetry", BepInDependency.DependencyFlags.SoftDependency)]
// on your BasePlugin so ODT-Telemetry loads before your plugin; even without it, this bridge
// automatically re-checks whenever new assemblies load and cleanly no-ops if ODT-Telemetry is absent.

using System;
using System.Collections.Generic;
using System.Reflection;

namespace MyMod.Diagnostics;

internal static class TelemetryBusBridge
{
    private static bool _resolved;
    private static int _lastAssemblyCount = -1;
    private static Type _busType;
    private static MethodInfo _regSnapshot;
    private static MethodInfo _regAction;
    private static MethodInfo _regMutator;
    private static MethodInfo _regCave;
    private static MethodInfo _emitEvent;
    private static MethodInfo _emitEtw;

    internal static bool IsAvailable => EnsureResolved();

    private static bool EnsureResolved()
    {
        if (_resolved) return true;

        try
        {
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            if (assemblies.Length == _lastAssemblyCount) return false;
            _lastAssemblyCount = assemblies.Length;

            foreach (Assembly asm in assemblies)
            {
                if (asm == null || asm.IsDynamic) continue;
                string name = asm.GetName()?.Name;
                if (!string.Equals(name, "ODT-Telemetry", StringComparison.OrdinalIgnoreCase)) continue;

                _busType = asm.GetType("OdtTelemetry.TelemetryBus", throwOnError: false);
                if (_busType == null) break;

                const BindingFlags pubStatic = BindingFlags.Public | BindingFlags.Static;
                _regSnapshot = _busType.GetMethod("RegisterSnapshot", pubStatic);
                _regAction = _busType.GetMethod("RegisterAction", pubStatic);
                _regMutator = _busType.GetMethod("RegisterMutator", pubStatic);
                _regCave = _busType.GetMethod("RegisterCaveRange", pubStatic);
                _emitEvent = _busType.GetMethod("EmitEvent", pubStatic);
                _emitEtw = _busType.GetMethod("EmitEtwMarker", pubStatic);
                _resolved = true;
                break;
            }
        }
        catch
        {
            _busType = null;
        }

        return _resolved;
    }

    internal static bool RegisterSnapshot(
        string name,
        Func<Dictionary<string, string>, object> handler,
        string sourceMod = "external",
        params string[] paramNames)
    {
        if (!EnsureResolved() || _regSnapshot == null) return false;
        try
        {
            _regSnapshot.Invoke(null, new object[] { name, handler, sourceMod, paramNames ?? Array.Empty<string>() });
            return true;
        }
        catch { return false; }
    }

    internal static bool RegisterAction(
        string domain,
        string verb,
        Func<Dictionary<string, object>, object> handler,
        string sourceMod = "external",
        params string[] paramNames)
    {
        if (!EnsureResolved() || _regAction == null) return false;
        try
        {
            _regAction.Invoke(null, new object[] { domain, verb, handler, sourceMod, paramNames ?? Array.Empty<string>() });
            return true;
        }
        catch { return false; }
    }

    internal static bool RegisterMutator(
        string prefix,
        string description,
        Func<string, object> get,
        Action<string, object> set,
        Action<string, object> restore = null,
        string sourceMod = "external")
    {
        if (!EnsureResolved() || _regMutator == null) return false;
        try
        {
            _regMutator.Invoke(null, new object[] { prefix, description, get, set, restore ?? set, sourceMod });
            return true;
        }
        catch { return false; }
    }

    internal static bool RegisterCaveRange(
        string name,
        ulong startAddress,
        ulong endAddress,
        string assemblyName = null,
        string sourceMod = "external")
    {
        if (!EnsureResolved() || _regCave == null) return false;
        try
        {
            _regCave.Invoke(null, new object[] { name, startAddress, endAddress, assemblyName, sourceMod });
            return true;
        }
        catch { return false; }
    }

    internal static void EmitEvent(string type, string source, object data = null, bool mirrorEtw = false)
    {
        if (!EnsureResolved() || _emitEvent == null) return;
        try { _emitEvent.Invoke(null, new object[] { type, source, data, mirrorEtw }); }
        catch { }
    }

    internal static void EmitEtwMarker(string kind, string detail = "")
    {
        if (!EnsureResolved() || _emitEtw == null) return;
        try { _emitEtw.Invoke(null, new object[] { kind, detail }); }
        catch { }
    }
}
