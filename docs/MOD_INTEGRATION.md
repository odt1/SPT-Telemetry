# Integrating Your SPT 5.0 Mod With SPT-Telemetry (`TelemetryBus`)

This guide shows any SPT 5.0 mod developer how to expose custom diagnostic snapshots, live control actions, A/B benchmark mutators, native code caves, and timeline/ETW markers to `SPT-Telemetry` v3.0.

You can integrate at two levels depending on how much you need:

1. **Level 1 - Zero-dependency convention (10 lines, zero references)**: Add one method to your `BasePlugin` class. Telemetry discovers it automatically at startup, exposes it at `telem snap <yourmod>`, and bundles it into `snapshots/ext_<yourmod>.json` on every `F10` player report.
2. **Level 2 - Full `TelemetryBus` API (soft reflection or direct reference)**: Register custom snapshots with query parameters, live `domain/verb` actions, benchmark mutators with guaranteed rollback, native code-cave address ranges for crash/ETW symbolization, and QPC-aligned timeline/ETW markers.

---

## Level 1: Zero-Dependency Auto-Discovery (Recommended First Step)

You do **not** need to reference `ODT-Telemetry.dll` or add a `[BepInDependency]`. When `ODT-Telemetry` runs its first discovery pass, it checks every loaded `IL2CPPChainloader` plugin instance for either of these two methods (public or non-public, static or instance):

### Option A: Single State Snapshot (`GetTelemetryState`)

Add `GetTelemetryState()` to your `BasePlugin` subclass returning any plain C# object or anonymous type (serialized to JSON automatically):

```csharp
using BepInEx;
using BepInEx.Unity.IL2CPP;

namespace MyMod;

[BepInPlugin("com.example.mymod", "MyMod", "1.0.0")]
public sealed class Plugin : BasePlugin
{
    private int _processedItems;
    private double _lastUpdateMs;

    public override void Load()
    {
        // Normal plugin initialization...
    }

    // Automatically discovered by ODT-Telemetry (zero compile-time dependency!).
    // Accessible live via `telem snap mymod` and bundled into `snapshots/ext_mymod.json` on F10.
    public object GetTelemetryState() => new
    {
        enabled = true,
        processed_items = _processedItems,
        last_update_ms = _lastUpdateMs
    };
}
```

### Option B: Multiple Named Snapshots With Query Params (`RegisterTelemetrySnapshots`)

If your mod wants to register multiple named snapshots or accept query parameters (`telem snap mymod_cache --param top=20`):

```csharp
using System;
using System.Collections.Generic;

// Signature matched automatically by TelemetryBus.RunReflectionDiscoveryOnce():
public void RegisterTelemetrySnapshots(Action<string, Func<Dictionary<string, string>, object>> register)
{
    register("mymod_cache", query =>
    {
        int top = query != null && query.TryGetValue("top", out string s) && int.TryParse(s, out int n) ? n : 10;
        return new { cache_size = _cache.Count, top_requested = top };
    });
}
```

> **Note**: External snapshot names cannot overwrite built-in domains (`mods`, `configs`, `scene`, `memory`, etc.); pick a short mod-prefixed name like `mymod` or `mymod_cache`.

---

## Level 2: Full `TelemetryBus` API

`OdtTelemetry.TelemetryBus` (in `ODT-Telemetry.dll`) exposes six static methods. Registrations called before Telemetry finishes loading are automatically queued and applied once the registry attaches (`TelemetryBus.IsAttached`).

| Method | Signature | What It Unlocks |
|---|---|---|
| `RegisterSnapshot` | `(string name, Func<Dictionary<string, string>, object> handler, string sourceMod = "external", params string[] paramNames)` | Mounts `GET /snapshot/<name>`, `telem snap <name>`, and auto-exports `snapshots/ext_<name>.json` on `F10` |
| `RegisterAction` | `(string domain, string verb, Func<Dictionary<string, object>, object> handler, string sourceMod = "external", params string[] paramNames)` | Mounts `POST /action/<domain>/<verb>` and `telem action <domain>/<verb> key=value` (inherits Remote Control gating; JSON arguments arrive pre-unwrapped as plain BCL `Dictionary<string, object>`/`List<object>`/primitives, so your mod does not need `Newtonsoft.Json`) |
| `RegisterMutator` | `(string prefix, string description, Func<string, object> get, Action<string, object> set, Action<string, object> restore, string sourceMod = "external")` | Adds custom mutator keys (e.g. `mymod:feature_mode`) usable in `telem bench` A/B sweeps with guaranteed rollback on finish, abort, or disconnect |
| `RegisterCaveRange` | `(string name, ulong startAddress, ulong endAddress, string assemblyName = null, string sourceMod = "external")` | Registers runtime native x64 code-cave address ranges so `OdtHangWatch.dll` hangs, `telem crash`, `telem probe` callers, and `telem butterfly` symbolize your caves as `NativeCave:<assembly>!<name>` |
| `EmitEvent` | `(string type, string source, object data = null, bool mirrorEtw = false)` | Writes a QPC- and frame-stamped event to `events.jsonl` (visible in `telem timeline`, `telem explain`, and `REPORT.html`), optionally mirrored to the `ODT-SPT-Telemetry` ETW provider |
| `EmitEtwMarker` | `(string kind, string detail = "")` | Emits a lightweight ETW string marker into `trace.etl` for WPA / `xperf` correlation |

### Soft-Coupled Drop-In Wrapper (Zero Hard Dependency)

If you want to use `TelemetryBus` without requiring players to install `ODT-Telemetry`, copy [examples/TelemetryBusBridge.cs](../examples/TelemetryBusBridge.cs) straight into your mod project and add `[BepInDependency("com.odt.telemetry", BepInDependency.DependencyFlags.SoftDependency)]` to your `BasePlugin` so `ODT-Telemetry` loads first when installed. The bridge resolves `OdtTelemetry.TelemetryBus` dynamically via `AppDomain.CurrentDomain.GetAssemblies()` (automatically re-checking whenever new assemblies load) and silently no-ops when `ODT-Telemetry` is not installed.

Example usage in your `BasePlugin.Load()`:

```csharp
TelemetryBusBridge.RegisterSnapshot(
    name: "mymod_perf",
    handler: query => new { active_jobs = MySystem.ActiveJobs, cache_hits = MySystem.CacheHits },
    sourceMod: "com.example.mymod");

TelemetryBusBridge.RegisterMutator(
    prefix: "mymod:",
    description: "Toggle MyMod runtime modes without touching BepInEx.cfg",
    get: target => target == "mymod:fast_path" ? (object)MySystem.UseFastPath : null,
    set: (target, val) => { if (target == "mymod:fast_path") MySystem.UseFastPath = Convert.ToBoolean(val); },
    restore: (target, saved) => { if (target == "mymod:fast_path" && saved is bool b) MySystem.UseFastPath = b; },
    sourceMod: "com.example.mymod");

TelemetryBusBridge.RegisterAction(
    domain: "mymod",
    verb: "clear_cache",
    handler: args => { int cleared = MySystem.ClearCache(); return new { cleared }; },
    sourceMod: "com.example.mymod");
```

Then verify your registration live in 2 seconds:

```powershell
.\telem.exe caps --summary                  # Confirms your snapshot, action, and mutator are mounted
.\telem.exe snap mymod_perf                 # Calls your live snapshot on the Unity main thread
.\telem.exe action mymod/clear_cache        # Invokes your live action
```

---

## Benchmarking & Profiling Your Mod Without Writing Any Integration Code

Even without `TelemetryBus`, Telemetry works out of the box on any SPT 5.0 mod:

1. **Toggle any BepInEx `ConfigEntry` in an A/B sweep**: Discover your exact keys via `.\telem.exe snap configs --guid com.example.mymod`, copy [examples/presets/ab_config_toggle.json](../examples/presets/ab_config_toggle.json), validate with `.\telem.exe bench --validate my_ab.json`, and run `.\telem.exe bench --file my_ab.json`.
2. **Time specific C# methods in your assembly**: Copy [examples/presets/probe_custom_mod.json](../examples/presets/probe_custom_mod.json), replace `assembly`/`type`/`method`, and run `.\telem.exe probe --file my_probe.json`.
3. **Measure your mod's managed allocations**: Run `.\telem.exe alloc --duration 8` while exercising your feature to see exact `MB/s` by allocated .NET type plus Boehm GC and `Il2CppObjectPool` deltas.
4. **Check for post-raid `Il2CppObjectBase` wrapper leaks**: After exiting a raid, run `.\telem.exe snap leaks --param now=true --param resources=true`. Telemetry scans every plugin's static fields for retained `Player`, `BotOwner`, `GameWorld`, or destroyed `UnityEngine.Object` wrappers.
5. **Verify your `ModulePatch` health**: Run `.\telem.exe snap harmony` (or `F10` -> `SUMMARY.md`) to confirm `ModulePatch.Missing == 0`, zero unexpected `SharedBodyGuard` skips, and zero inlined target warnings.
