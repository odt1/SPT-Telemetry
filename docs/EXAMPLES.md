# Real-World Showcase & Examples (SPT-Telemetry v3.0 / SPT 5.0)

This showcase walks through 12 concrete, end-to-end scenarios showing what **SPT-Telemetry v3.0** (`ODT-Telemetry.dll` + `OdtHangWatch.dll` + standalone NativeAOT `telem.exe`) lets third-party SPT 5.0 mod developers and AI coding agents accomplish without guesswork, without restart loops, and without shipping debug builds to players.

Every scenario is based on real debugging, reverse-engineering, and optimization problems encountered across SPT 4.1 and SPT 5.0 (IL2CPP / Unity `6000.5.7f1` / CoreCLR `.NET 10` / `RenderStack`), generalized into copy-ready templates you can adapt directly to your own mod.

> **Windows PowerShell 5.1 quoting rule**: Every command below is PS 5.1 safe. Always quote `@` shorthands (`'@ue'`, `'@camera'`), bracketed expressions (`'[rcx+0x18]:u32'`), use `key=value` syntax on `telem action`, and pipe multiline JSON or C# via single-quoted here-strings (`@' ... '@ | .\telem.exe ...`).

---

## Quick Setup for All Live Examples

All control-plane switches default to `false` so players run 24/7 with zero open ports. When developing locally, press `~` in-game and run:

```text
telem.dev on
```

This enables HTTP (`127.0.0.1:7777`), Remote Control, Live C# Eval, and Native Probing strictly in memory (`DevSessionOverride`) without touching `com.odt.telemetry.cfg`; exiting the game (or running `telem.dev off`) restores safe defaults automatically. Only `--wpr` / `--wpr-profile` and `--presentmon` require an **Administrator PowerShell**; every other live and offline command runs in a normal shell.

---

## 1. Zero-Rebuild Live Discovery & Prototyping (`type --search` -> `inspect '@ue'` -> `eval`)

**The problem**: You want to tweak a game camera, lighting rig, UI panel, or player system under IL2CPP, but you do not know the exact class name, field offset, or whether the base game resets your property on the next frame. Traditional cycle: edit C#, build, close game, deploy, launch, load raid (3+ minutes per guess).

**What Telemetry does**: Discover live types directly from the running IL2CPP VM with zero prior knowledge, inspect live native byte offsets and method RVAs, grab whatever object you clicked in `F7` `UnityExplorerXDX`, and execute C# live on the Unity main thread in under a second.

```powershell
# 1. Confirm live connection and discover types without knowing exact namespaces
.\telem.exe doctor --json
.\telem.exe type --assemblies
.\telem.exe type --search CameraManager
.\telem.exe type --search Upscaler --assembly RenderStack

# 2. Dump live IL2CPP class layout: real native byte offsets (0x...), method RVAs, vtable slots
.\telem.exe type EFT.Player --filter Health --max-methods 25

# 3. Click any 3D object or UI panel with F7 UnityExplorerXDX Mouse Inspector, then dump it in terminal
.\telem.exe inspect '@ue' --summary
.\telem.exe type '@ue' --no-methods
.\telem.exe inspect '@ue[0].transform.position' '@camera.farClipPlane' '@player.Position'

# 4. Push any Telemetry-found object straight into an interactive UnityExplorer tab
.\telem.exe ue inspect '@camera'

# 5. Prototype a C# 5 snippet live on the Unity main thread (triple-gated; Mono.CSharp uses string.Format, not $"...")
@'
int touched = 0;
foreach (var tex in UnityEngine.Resources.FindObjectsOfTypeAll<UnityEngine.Texture2D>())
{
    if (tex != null && tex.width >= 512 && tex.mipmapCount > 1)
    {
        tex.mipMapBias = -0.75f;
        touched++;
    }
}
string.Format("Updated mipMapBias on {0} textures", touched)
'@ | .\telem.exe eval
```

**Why this matters**: You can verify visually on screen whether `-0.75f` sharpens textures and whether a frame callback overwrites it 2 seconds later, before you ever write a `ModulePatch` or restart `EscapeFromTushonka.exe`.

---

## 2. Catching a "Fine on Raid 1, Stutters by Raid 4" Memory & Wrapper Leak (`alloc` + `leaks` + `smoke`)

**The problem**: Your gameplay, AI, or HUD mod feels crisp in a 2-minute solo test, but players report rising RAM and worsening stutters after 3-4 raids. On SPT 5.0's dual-runtime architecture (CoreCLR `.NET 10` plugins wrapping IL2CPP Boehm objects), retaining a single static reference to a raid `Player`, `BotOwner`, or `GameWorld` keeps both CoreCLR wrappers and `Il2CppObjectPool` entries alive across raids.

**What Telemetry does**: Profiles live CoreCLR allocations with zero native alloc DLL (`EventListener`), tracks Boehm GC and `Il2CppObjectPool` live wrapper deltas, scans every plugin's static fields after raid exit, and even automates multi-raid load/soak/unload loops hands-free.

```powershell
# 1. Measure live CoreCLR .NET 10 allocation storms (MB/s per type) + Boehm/Il2CppObjectPool deltas in raid
.\telem.exe alloc --duration 8

# 2. Inspect cross-raid memory, AssetBundles, ObjectsFactory pools, and IL2CPP wrapper counts
.\telem.exe snap memory,il2cpp,session_raids --summary

# 3. After returning to MainMenu, force Gen2 GC and scan all plugin static fields for leaked raid wrappers
.\telem.exe snap leaks --param now=true --param resources=true

# 4. Or automate a full unattended 3-raid soak test from MainMenu / HideoutGame
#    (If booting on CharacterSelection, run '.\telem.exe action menu/select_character' first)
.\telem.exe smoke --map factory4_day --raids 3 --raid-sec 15 --check-leaks
```

**What to look for in output**:
- `alloc`: Any type allocating `> 2 MB/s` in steady state (commonly per-frame LINQ closures, `string.Format`, or boxing structs across IL2CPP interop).
- `leaks`: Non-empty `retained_raid_objects` listing the exact `PluginType.StaticField` still holding a destroyed `UnityEngine.Object`, `Player`, `BotOwner`, or `GameWorld`, plus post-Gen2 `il2cpp_pool_live_delta`.
- `session_raids`: Comparing Raid 1 -> Raid 3 `private_mb`, `coreclr_heap_mb`, `boehm_used_mb`, `asset_bundles`, and `stale_cross_raid_pools`.

---

## 3. Turning a Vague Player Discord Bug Report Into Root Cause in 30 Seconds (`report` + `errors` + `harmony` + `configs`)

**The problem**: A player posts: *"Your mod broke raids and caused huge lag!"* With 40 mods installed, asking for logs, mod lists, and screenshots of F12 menus wastes hours.

**What Telemetry does**: Ask the player to press **`F10`** once and drop the privacy-scrubbed `.zip` from `BepInEx\plugins\ODT-Telemetry\captures\`. Everything below runs completely offline on your machine with no game running (or just drag-and-drop the `.zip` onto `telem.exe` to open `REPORT.html` in your browser).

```powershell
# 1. Generate canonical SUMMARY.md + interactive offline REPORT.html
.\telem.exe report player_bug.zip --html

# 2. Deduplicated real errors: prioritizes COROUTINE_KILLED and separates throwing patchers from innocent DMD ancestors
.\telem.exe errors player_bug.zip --exclude-noise --dedupe

# 3. Check multi-mod Harmony collisions, 18-subsystem Suspects, and SPT 5.0 IL2CPP patch health
.\telem.exe harmony player_bug.zip --collisions-only
.\telem.exe harmony player_bug.zip --subsystems

# 4. Inspect every non-default config setting across every installed mod (no F12 screenshots needed)
.\telem.exe configs player_bug.zip --changed-only

# 5. Search embedded logs without unzipping (LogOutput, Player, Player-prev, tushonka, eft:errors, spt)
.\telem.exe logs player_bug.zip --file all --grep "NullReference|MissingMethod|COROUTINE"
```

**Real diagnostic tricks Telemetry automates here**:
- **Stopping false Harmony blame**: When Mod A wraps a method and Mod B's prefix/postfix throws inside it, `telem errors` splits `throwing_frame_patchers` (depth `<= 1`) from `ancestor_dmd_patchers` (depth `>= 2`) so you immediately see who actually threw.
- **Silent IL2CPP patch failures**: `telem harmony` surfaces `ModulePatch.Missing`, `SharedBodyGuard` skipped calls, and `[InlinedInto]` targets where a patch installed cleanly against an AOT-inlined method that never executes.
- **Subsystem collision matrix**: Even when two mods patch *different* methods in the same subsystem (for example, two death/ragdoll mods or two bot-brain mods fighting over state), `--subsystems` flags the shared subsystem immediately.

---

## 4. Pinpointing a 60 ms Micro-Stutter or Rhythmic 200 ms Hitch (`explain` + `timeline` + `waits` + `sql`)

**The problem**: Average FPS is 110, yet players feel a subtle rhythmic pulse every ~200 ms or sudden 60-300 ms freezes during firefights. Staring at an FPS overlay reveals nothing.

**What Telemetry does**: Automatically runs spectral/step-change detection (`SignalAnalyzer`), captures off-thread unwound call stacks on any hitch `>= 250 ms` via `OdtHangWatch.dll`, joins every spike frame to events/errors/GC/bots/physics, and lets you query the full 70-column frame timeline with DuckDB SQL.

```powershell
# 1. Cross-reference the 5 worst spike frames across frames.csv, events.jsonl, errors, hangs, and ETW
.\telem.exe explain latest --top 5 --min-ms 30

# 2. Print the chronological timeline around frame 4200 (GC deltas, bot deaths, physics spikes, hangs)
.\telem.exe timeline latest --window 4180:4220

# 3. If trace.etl is present, trace off-CPU OS thread waits and exact ReadyThread wakers on that spike frame
.\telem.exe waits latest --tid main --frame 4200 --min-gap-ms 5

# 4. Run arbitrary DuckDB SQL across the 70-column frame ring (requires optional duckdb on PATH)
.\telem.exe sql latest --schema
.\telem.exe sql latest "SELECT frame, ROUND(time_s, 2) AS t, ROUND(dt_ms, 2) AS dt, ROUND(stage_update_ms, 2) AS upd, ROUND(stage_present_wait_ms, 2) AS pw, bots_alive, physics_bodies, gc_gen0_delta FROM frames WHERE dt_ms > 25 ORDER BY dt_ms DESC LIMIT 15"
```

**What this catches in practice**:
- A background mod timer running an expensive scan every `200 ms` shows up automatically in `REPORT.html` under **Periodic Frametime Waves** (`period ~200 ms`, dominant stage `stage_update_ms`).
- A sudden `+2.8 ms` sustained baseline jump correlated with `physics_bodies 0 -> 1` or `bots_alive +4` shows up automatically under **Stage Step Changes**.
- A `350 ms` freeze on a deadlocked lock or synchronous file read shows up in `hangs` with the exact off-thread unwound native + IL2CPP stack captured while the main thread was frozen.

---

## 5. Finding Your Mod's Exact C# Hotspots & Accidental Raycast Storms (`probe`)

**The problem**: Your mod adds custom AI sensing, projectile checks, or world queries. During combat, main-thread time jumps by 2.5 ms, but you do not know which method (or which `UnityEngine.Physics.Raycast` overload) is responsible.

**What Telemetry does**: Attaches time-boxed `ModulePatch` profiling detours for a few seconds, deduplicates shared IL2CPP native RVAs, unwinds native/managed callers via `OdtHang_CaptureBacktrace`, and unpatches itself cleanly when the window expires (`0%` residue).

```powershell
# 1. Quick built-in presets (no JSON file needed)
.\telem.exe probe mods --duration 5
.\telem.exe probe bot_update --duration 5
.\telem.exe probe physics_casts --duration 5
.\telem.exe probe shadow_hooks --duration 5

# 2. Custom multi-target probe targeting your own mod AND hot engine APIs with exact caller attribution
@'
{
  "name": "ai_mod_hotspots",
  "duration_sec": 5.0,
  "capture_callers": true,
  "max_stack_walks": 4000,
  "targets": [
    { "assembly": "MyAiMod", "type": "MyAiMod.Core.SenseController", "method": "Tick", "label": "MyAiMod.SenseController.Tick" },
    { "assembly": "MyAiMod", "type": "MyAiMod.Core.CoverFinder", "method": "Evaluate", "label": "MyAiMod.CoverFinder.Evaluate" },
    {
      "type": "UnityEngine.Physics",
      "method": "Raycast",
      "label": "Physics.Raycast(Ray,out Hit,float,int)",
      "parameter_types": ["UnityEngine.Ray", "UnityEngine.RaycastHit&", "System.Single", "System.Int32"]
    }
  ]
}
'@ | .\telem.exe probe --file -
```

**Why this beats sprinkling `Stopwatch` calls**: You get exact inclusive ms/frame, self ms/frame, calls/frame, off-thread call counts, and caller attribution for *both* your own methods and base-game Unity methods without recompiling a single DLL.

---

## 6. Profiling Custom `RenderStack` Shaders, Post-FX & `ComputeBuffer` Passes (`snap scene` + `gpuprobe`)

**The problem**: You are writing a shader or graphics mod (custom AO, volumetric lighting, screen-space reflections, sharpening, or a `RenderStack` `IImageEffect` / `IFeatureRenderer`). Knowing "FPS dropped 8%" tells you nothing about *which* pass is slow, whether it is CPU RenderThread-bound or GPU-bound, whether a compute pass is stalling on a D3D11 UAV hazard, or whether a C# script is uploading a `ComputeBuffer` every frame.

**What Telemetry does**: Inspects the live Unity 6 `RenderStack` pipeline, then runs a time-boxed 4-frame non-stalling D3D11 hardware timestamp ring paired with temporary `ID3D11DeviceContext` vtable counters (`Dispatch` threadgroup dims, `Draw` calls, `Map`/`UpdateSubresource`/`Copy` bytes, UAV read-after-write hazards) and managed `ComputeBuffer` caller hooks.

```powershell
# 1. Inspect active cameras, RenderStack IFeatureRenderer/IImageEffect order, upscaler, and duplicate RenderTextures
.\telem.exe snap scene --summary

# 2. Time every [rs] pass (RT CPU ms + D3D11 GPU p50/p95 ms + Dispatch/Draw + Upload KB + UAV hazards + callers)
.\telem.exe gpuprobe --duration 4 --camera "FPS Camera"

# 3. Export machine-readable JSON for scripted before/after pass diffs
.\telem.exe gpuprobe --duration 4 --camera "FPS Camera" --json -o gpuprobe_after.json
```

**What this uncovers immediately**:
- A post-FX shader costing `0.15 ms` on the CPU RenderThread but `2.40 ms` on the GPU (or vice versa: tiny `0.08 ms` GPU pass causing `0.90 ms` of RenderThread submission overhead).
- Accidental `ComputeBuffer.SetData` uploads (`KB/frame`) or readbacks (`GetData` stalling the GPU pipeline) pinned to the exact C# caller.
- Duplicate `RenderTexture` allocations leaking VRAM across camera switches or optic scopes.

---

## 7. Eliminating Placebo Benchmarks: Weather, Bot, Clock, & UI Confound Guards (`bench` + `diff`)

**The problem**: You toggle your mod's optimization ON, look at an FPS counter, and see "+12 FPS". Half the time it is pure noise: cloud density drifted past `0.4` (flipping the sun shadow pass off mid-test), `UnityExplorerXDX`'s IMGUI overlay was open (`~1.5 ms` overhead), bots wandered out of frustum, or GPU boost clocks shifted 120 MHz.

**What Telemetry does**: Runs automated, interleaved flanking-baseline A/B sweeps (`Base_0 -> Test_A -> Base_1 -> Test_B -> Base_2`) comparing each test phase against the mean of its immediate flanking baselines, locks camera pose and clear weather, pans the camera for temporal effects, snaps paired QA screenshots, warns on 5 automatic confound detectors, and rolls back every mutated setting on finish or abort.

```powershell
# 1. Hide UnityExplorerXDX (avoids UNITY_EXPLORER_UI_OPEN confound) and save a repeatable test spot
.\telem.exe ue ui --hide
.\telem.exe action raid/pose save=sunlit_courtyard

# 2. Discover your mod's exact BepInEx config keys
.\telem.exe snap configs --guid com.example.mymod

# 3. Validate and run an interleaved A/B sweep with camera pan + paired QA screenshots
@'
{
  "name": "postfx_quality_ab",
  "settle_sec": 2.0,
  "measure_sec": 3.0,
  "interleave_baselines": true,
  "freeze_cam": true,
  "lock_weather": true,
  "weather": { "cloud_density": -1.0, "fog": 0.0, "rain": 0.0, "hour": 12.0 },
  "camera_pan": { "enabled": true, "yaw_deg": 45.0, "pitch_deg": 0.0, "ping_pong": true },
  "capture_screenshots": true,
  "phases": [
    {
      "name": "HalfRes_AO",
      "mutations": [
        { "target": "bepinex:com.example.postfx:Quality:Half Resolution", "value": true }
      ]
    },
    {
      "name": "Effect_Off",
      "mutations": [
        { "target": "bepinex:com.example.postfx:General:Enabled", "value": false }
      ]
    }
  ]
}
'@ | .\telem.exe bench --validate --file -

# Run it once validation passes (replace --validate with no flag, or save to my_ab.json)
.\telem.exe bench --file my_ab.json

# 4. Compare two separate full captures or builds side-by-side
.\telem.exe diff latest~1 latest
```

**Built-in confounding checks you get for free**: `UNITY_EXPLORER_UI_OPEN`, `GPU_CLOCK_CONFOUND`, `SCREEN_CHANGE_CONFOUND`, `BOT_DRIFT_CONFOUND`, and `PHYSICS_SIM_DRIFT`.

---

## 8. Exposing Hidden Scene Bloat: Invisible Lights, Distant Shadow Casters, & Texture Budgets (`snap shadows,culling,mipstreaming`)

**The problem**: A dense urban map runs poorly even with zero combat, or textures look blurred despite 8 GB of free VRAM. Guessing which subsystem owns the cost wastes days.

**What Telemetry does**: Takes an instant scene census across lights, shadow casters by distance and layer, culling systems, and texture memory, then lets you isolate sun shadows vs bot AI budgets in 60 seconds using built-in presets.

```powershell
# 1. Full lighting, 32-layer shadow caster distance census, culling, and texture memory audit
.\telem.exe snap shadows,culling,mipstreaming --summary

# 2. Measure exact ms/FPS cost of sun shadows, shadow distance, cascades, and overcast cutoff
.\telem.exe bench --preset sun_shadows.json

# 3. Measure exact ms/FPS cost of bot AI vs pure scene rendering
.\telem.exe bench --preset bots_pause_ab.json
```

**Real discoveries this workflow surfaces**:
- Thousands of `Light` components left active on a map even after a distance fader has set their `intensity` to `0.0`.
- Tens of thousands of distant `MeshRenderer` / `LODGroup` shadow casters sitting well past `QualitySettings.shadowDistance` yet still scanned every frame.
- Overcast weather rendering a full shadow map at near-zero sun intensity (`0.05`) just below the cloud cutoff threshold.
- Non-streaming textures occupying gigabytes of dormant VRAM or 1P weapon textures sitting at degraded mip levels.

---

## 9. Post-Mortem Forensics on Hard Native Crashes, Early-Boot CTDs & GPU TDRs (`crash` + `harvest` + `rva`)

**The problem**: The game crashes straight to desktop during plugin startup or mid-raid, leaving no C# exception in `LogOutput.log`. On IL2CPP, `GameAssembly.dll` has no public PDB, so normal crash logs only show raw hex offsets like `GameAssembly.dll+0x250FDB0`.

**What Telemetry does**:
- `BepInEx\patchers\ODT-Telemetry.Preloader.dll` loads `OdtHangWatch.dll` *before any plugin initializes*, continuously records boot and scene breadcrumbs in a 64 KB memory-mapped `blackbox.bin`, and chains `SetUnhandledExceptionFilter` (never VEH/VCH) to write `crash_raw.json` directly via native Win32 calls.
- On the next launch, Telemetry automatically bundles `CrashReport-<timestamp>.zip` (or run `.\telem.exe harvest` offline while the game is closed).
- `telem crash` resolves `GameAssembly.dll+0xRVA` frames **with zero PDBs** via `MethodAddressToToken.db` (or `methods.tsv`), symbolizes OS/CoreCLR/native DLLs via `dbghelp.dll`, disassembles the 64 bytes around faulting `RIP` via `Iced` x64, prints `blackbox_<pid>.bin` breadcrumbs, and checks Windows Event Log Display Event `4101` for GPU driver TDR resets within `+-10 min`.

```powershell
# 1. Symbolize a player's CrashReport.zip or crash_raw.json completely offline and render HTML
.\telem.exe crash CrashReport-20261223-091000.zip --html

# 2. Inspect loader-level native faults (tushonka.log / tushonka.fault.*.log) and previous Unity log
.\telem.exe logs CrashReport-20261223-091000.zip --file tushonka
.\telem.exe logs CrashReport-20261223-091000.zip --file Player-prev

# 3. Resolve any raw GameAssembly.dll RVA or VA offline in milliseconds
.\telem.exe rva 0x6C2000 0x25F0FA0 --offline

# 4. Harvest all local logs, tushonka fault logs, and crash_raw.json even when the game will not boot
.\telem.exe harvest
```

---

## 10. Deep Native & RenderThread Engineering: Pairing ETW & Static Decompilers With Live `nprobe` (`butterfly --tid render` + `nprobe`)

**The problem**: You are writing an advanced native or engine optimization mod (or investigating why `PresentWait` is stalling your MainThread for 4+ ms). Elevated WPR traces tell you `UnityPlayer.dll` or `GameAssembly.dll` is hot on the RenderThread, and your static disassembler/decompiler (Ghidra, Binary Ninja, IDA Pro, etc.) shows the machine code, *but* static code cannot tell you runtime value distributions: Is that loop processing `count = 3` or `count = 300`? Does `slot < 0` fire 2% or 90% of the time? Which callers actually invoke this native helper 50,000 times per second?

**What Telemetry does**:
1. Captures QPC-aligned WPR ETW + Intel PresentMon traces (Administrator PowerShell) and streams a **~2-second per-frame-normalized RenderThread breakdown** via `telem butterfly --tid render` (automatically symbolizing registered `NativeCaves`, `UnityPlayer.dll` 256B RVA buckets, and offline `GameAssembly.dll` IL2CPP methods).
2. Lets you safely peek live native globals, struct pointer chains, and exact prologue instruction boundaries via **SEH-free `ReadProcessMemory`** (`telem nprobe peek`) without touching executable code.
3. Attaches a **time-boxed (0.25-15 s), triple-gated, stop-the-world W^X RX trampoline** (`telem nprobe`) to up to **8 native sites at once**, preserving all 15 GPRs + `RSP` + `RFLAGS` + `XMM0..5`, collecting calls/frame, per-thread TID splits, min/mean/max, 24-bucket signed/exact/log2 histograms, and top-16 exact values or auto-symbolized `retaddr` callers, then cleanly reverting every byte and draining/freeing caves automatically.

```powershell
# 1. Capture an elevated WPR + PresentMon trace (Administrator PowerShell; 3 s delay keeps game focused)
Start-Sleep -Seconds 3; .\telem.exe capture --duration 12 --tag rt_audit --wpr --presentmon

# 2. Instant ~2 s per-frame RenderThread breakdown (no custom xperf scripts needed)
.\telem.exe butterfly latest --tid render --top 25
.\telem.exe butterfly latest --module IL2CPP --top 20

# 3. Safely inspect live native bytes, pointer chains, and x64 prologue auto-patch length (read-only)
.\telem.exe nprobe peek UnityPlayer.dll!0x0F94950 --bytes 24
.\telem.exe nprobe peek UnityPlayer.dll!0x14DF88C --chain 0x8,0x10 --bytes 32

# 4. Measure live runtime distributions at native function entry (requires telem.dev on)
#    Sample a struct field [rcx+0x18]:u32 (e.g., container size), a signed 32-bit arg edx:i32, or callers (retaddr)
.\telem.exe nprobe UnityPlayer.dll!0x0F94950 --sample '[rcx+0x18]:u32' --duration 3
.\telem.exe nprobe UnityPlayer.dll!0x00881D0 --sample 'edx:i32' --duration 3
.\telem.exe nprobe UnityPlayer.dll!0x112D1B0 --sample retaddr --duration 3

# 5. Probe multiple native sites simultaneously in one 3-second run via piped JSON spec
@'
{
  "duration_sec": 3.0,
  "sites": [
    { "label": "cb_size",   "target": "UnityPlayer.dll!0x0F94950", "sample": "[rcx+0x18]:u32" },
    { "label": "prop_cnt",  "target": "UnityPlayer.dll!0x00881D0", "sample": "edx:i32" },
    { "label": "geom_call", "target": "UnityPlayer.dll!0x112D1B0", "sample": "retaddr" }
  ]
}
'@ | .\telem.exe nprobe --file -
```

**Fail-closed safety guarantees**: `nprobe` refuses to patch if stolen bytes split an x64 instruction, contain `CALL`/`RET`/short-branches, fail `--expected '<hex>'`, or hit an already-hooked `E9`/`EB`/`CC` site (unless `--allow-jmp` is passed explicitly for `E9`), and reverts all bytes automatically on expiry, early stop (`telem nprobe stop`), or game exit.

---

## 11. Batch-Triaging 15 Player Reports & Automated CI Perf Gates (`triage` + `parse_report.py`)

**The problem**: After a major mod release, a dozen users upload bug reports (a mix of Telemetry `.zip`s and plain `LogOutput.log` zips), or you want a scripted pass/fail gate before shipping a new release zip.

**What Telemetry does**: Batch-analyzes entire folders chronologically into one trend report + HTML dashboard, and exposes structured JSON (`telem report <cap> --json`) for automated pass/fail scripts.

```powershell
# 1. Batch-triage a folder of player .zips (works even on plain LogOutput.log/Player.log zips!)
.\telem.exe triage .\support_zips\ --html

# 2. Enforce automated frametime and error budgets in a release test script
python examples\scripts\parse_report.py latest --max-p95-ms 12.0 --fail-on-high

# 3. Run the ready-made end-to-end A/B test script template
pwsh -NoProfile -File examples\scripts\quick_ab_test.ps1 -Preset unity_shadows_ab.json
```

---

## 12. Making Your Own Mod a First-Class Telemetry Citizen With Zero Hard Dependencies (`TelemetryBus`)

**The problem**: You want every player's `F10` report to capture your mod's live cache hit rates, active systems, or custom diagnostics, and you want `telem bench` to toggle your internal feature flags without editing `.cfg` files - *without* adding a compile-time dependency on `ODT-Telemetry.dll` or forcing players to install Telemetry.

**What Telemetry does**: Supports both 5-line reflection auto-discovery and full zero-dependency soft-bridging via [examples/TelemetryBusBridge.cs](../examples/TelemetryBusBridge.cs).

### Option A: 5-Line Zero-Dependency Auto-Discovery

Add one method anywhere on your `BasePlugin` class. Telemetry detects it automatically, mounts `telem snap mymod`, and embeds `snapshots/ext_mymod.json` into every `F10` `.zip`:

```csharp
public static object GetTelemetryState() => new
{
    version = ModInfo.Version,
    active_cache_entries = MyCache.Count,
    hit_rate_pct = Math.Round(MyCache.HitRate * 100.0, 2),
    disabled_objects = MyCuller.DisabledCount
};
```

### Option B: Full `TelemetryBus` Integration (Snapshots, Actions, Bench Mutators, ETW Markers, & Native Code Caves)

Drop [examples/TelemetryBusBridge.cs](../examples/TelemetryBusBridge.cs) into your mod project (no DLL reference required; cleanly no-ops when Telemetry is absent):

```csharp
// Expose live state to `telem snap mymod` and F10 zips
TelemetryBusBridge.RegisterSnapshot("mymod", _ => BuildDiagnostics(), "com.example.mymod");

// Expose a live remote action callable via `telem action mymod/reset_cache`
TelemetryBusBridge.RegisterAction("mymod", "reset_cache", _ => { MyCache.Clear(); return new { cleared = true }; }, "com.example.mymod");

// Expose a live A/B benchmark mutator usable inside `telem bench` presets ("target": "mymod:fast_path")
TelemetryBusBridge.RegisterMutator(
    prefix: "mymod:",
    description: "Toggle MyMod runtime modes without touching BepInEx.cfg",
    get: key => key == "mymod:fast_path" ? (object)MyFeature.Enabled : null,
    set: (key, val) => { if (key == "mymod:fast_path") MyFeature.SetEnabled(Convert.ToBoolean(val)); },
    restore: (key, saved) => { if (key == "mymod:fast_path" && saved is bool b) MyFeature.SetEnabled(b); },
    sourceMod: "com.example.mymod");

// Register custom native x64 code-cave address ranges so WPR ETW & `telem butterfly` symbolize your caves by name!
TelemetryBusBridge.RegisterCaveRange("mymod_fast_scan_avx2", caveStart, caveEnd, "MyMod", "com.example.mymod");

// Emit correlated markers into both frames/events.jsonl and Windows ETW (`ODT-SPT-Telemetry`)
TelemetryBusBridge.EmitEvent("cache_rebuild", "mymod", new { entries = 1024 });
```

See [docs/MOD_INTEGRATION.md](MOD_INTEGRATION.md) for the complete `TelemetryBus` API contract, [docs/HTTP_API.md](HTTP_API.md) for all 17 snapshots and 27 actions, and [docs/WORKFLOWS.md](WORKFLOWS.md) for step-by-step operational playbooks.
