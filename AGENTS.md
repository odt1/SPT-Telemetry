# AGENTS.md - Zero-Context Complete Guide for AI Coding Agents

This document is designed for an AI coding agent arriving with **zero prior context** about `SPT-Telemetry` v3.0 (installed as `ODT-Telemetry`). Reading this file alone gives you the complete SPT 5.0 IL2CPP mental model, architecture, bundle anatomy, live discovery workflow, RE/debugging shortcuts, safety rules, and build commands.

## 1. What SPT-Telemetry v3.0 Is (SPT 5.0 IL2CPP + CoreCLR .NET 10)

`SPT-Telemetry` v3.0 is a universal diagnostics, crash forensics, IL2CPP/CoreCLR profiling, live RE/REPL prototyping, and A/B benchmarking platform for **Single Player Tarkov (SPT) 5.0.x** (EFT `1.3.5.1.48982+` IL2CPP, Unity `6000.5.7f1`, `BepInXDX` / BepInEx 6, CoreCLR `.NET 10`), with full backwards-compatible offline forensics for legacy SPT 4.1 bundles.

It consists of four binaries built around one shared `net10.0` analysis library (`Shared/Telemetry.Shared.csproj`):

1. **`BepInEx/patchers/ODT-Telemetry.Preloader.dll`** (BepInEx 6 `BasePatcher`): Loads before plugins initialize, loads `OdtHangWatch.dll`, arms the 64 KB mmap `blackbox.bin` flight recorder, and records early-boot plugin loads.
2. **`BepInEx/plugins/ODT-Telemetry/ODT-Telemetry.dll` + `ODT-Telemetry.Shared.dll`**: In-game `BasePlugin` + `MonoBehaviour(IntPtr)` host. Runs the zero-alloc 70-column frame flight recorder (`RingRecorder` with Unity 6 PlayerLoop stages + Boehm & CoreCLR GC tracking), 19-column 1-hour `SessionHeartbeatRing` (including `coreclr_heap_mb` and `il2cpp_pool_live`), `Il2CppSymbolResolver` (zero-PDB `GameAssembly.dll` resolution via `MethodAddressToToken.db`), soft-coupled `UnityExplorerXDX` bridge (`ue` domain + triple-gated `ue/eval` REPL), public `TelemetryBus` extensibility API for companion mods, `F10` privacy-scrubbed bundler (`SUMMARY.md` + `REPORT.html` + `tushonka.log`), `~` console commands (`telem.dev`, `telem.status`, `telem.ue`, `telem.flush`, `telem.bench`), and opt-in loopback HTTP control plane (`127.0.0.1:7777`).
3. **`BepInEx/plugins/ODT-Telemetry/OdtHangWatch.dll`** (Native Win32 UCRT64 C helper, zero `msvcrt.dll` imports): Off-thread freeze/hitch/low-FPS-burst sampler, chained `SetUnhandledExceptionFilter` crash handler (strictly never VEH or VCH), `blackbox.bin` mmap ring, `OdtHang_CaptureBacktrace` native caller unwind helper, DXGI VRAM + NVML GPU telemetry, and 4-frame non-stalling D3D11 GPU timestamp + `ID3D11DeviceContext` vtable profiler. Live managed allocation profiling uses CoreCLR `.NET 10` `EventListener` directly (no `OdtAllocProf.dll`).
4. **`telem.exe`** (Self-Contained NativeAOT `win-x64` CLI): Zero Python/.NET/DuckDB required. Works offline on any `.zip`, capture directory, raw logs, or `crash_raw.json` (including offline `MethodAddressToToken.db` + `System.Reflection.Metadata` symbolization of `GameAssembly.dll`) and live against `http://127.0.0.1:7777` (configurable via `--port` or `TELEM_PORT` / `TELEM_HOST`).

## 2. Cold-Start Bootstrap (Always Run First)

Always check environment + live mounted capabilities before calling any live endpoint so you never hit an unmounted domain:

```powershell
.\telem.exe doctor --json
.\telem.exe caps --summary
```

Read these fields from `doctor --json` and `caps --summary`:

- `control_plane.reachable`, `control_plane.version`, `control_plane.remote_control_enabled`: Whether `EscapeFromTarkov.exe` is running with `Enable HTTP Control Plane` (`:7777`) and `Enable Remote Control` turned on (all control-plane toggles default to `false` for 24/7 player safety). In-game `~` console shortcut `telem.dev on` enables HTTP + Remote + Live Eval in memory ONLY (`SaveOnConfigSet = false`, auto-reverts on next launch).
- `is_admin`: Only `--wpr` and `--presentmon` require Administrator PowerShell. All offline commands and all live snapshots, `inspect`, `type`, `rva`, `eval`, `ue`, `action`, `gpuprobe`, `probe`, `alloc`, `bench`, and frametime `capture` run non-elevated.
- `il2cpp_maps`: Auto-discovered `BepInEx\interop\MethodAddressToToken.db` and optional RE workspace `methods.tsv`.
- `caps --summary`: Exact list of currently mounted domains, snapshots, actions, mutators, probe presets, and `TelemetryBus` contributors.

### Built-In On-Demand CLI Help & SPT 5.0 RE Shortcuts

```powershell
.\telem.exe --help                          # Overview of all offline & live commands
.\telem.exe help <command>                  # Detailed usage, flags, and PS 5.1 examples
.\telem.exe type EFT.Player --filter Update # Live IL2CPP field offsets (0x...), method RVAs & vtable slots
.\telem.exe type '@ue' --no-methods         # Dump IL2CPP layout of the object selected in F7 UnityExplorer
.\telem.exe rva 0x6C2000 0x25F0FA0          # Resolve GameAssembly.dll RVAs (live, with offline fallback)
.\telem.exe inspect '@ue' --summary         # Compact GameObject/Component/Transform summary of F7 selection
.\telem.exe action il2cpp/dump_type type=EFT.Player method_filter=Update  # Zero-quote key=value action syntax
@'
UnityEngine.Time.frameCount
'@ | .\telem.exe eval                       # Auto-reads piped stdin (exit code 2 on compile/runtime error)
```

## 3. Hard Operational Rules & Safety Guardrails

1. **Windows PowerShell 5.1 quoting**: PS 5.1 strips unescaped `"` passed to native `.exe` arguments and treats bare `@` as splatting. Quote `@` shorthands (`'@ue'`, `'@camera'`), use `key=value` syntax on `telem action`, or pipe stdin directly (`@' {...} '@ | .\telem.exe action ...` - stdin is read automatically without needing `--file -`).
2. **Never run `xperf` without `-quiet`**: `telem.exe` enforces `-quiet` and offline `_NT_SYMBOL_PATH` automatically; `tools/eft_cpu.wprp` includes CoreCLR `Microsoft-Windows-DotNETRuntime` JIT/Loader rundown events.
3. **Never kill a running game or server you did not start**: Pass `-p:SptDeploy=false` when building `Client/` while EFT is running.
4. **Never permanently mutate user configs**: `core/set_config` defaults to `"persist": false`, `telem.dev on` never writes to disk, and `BenchRunner` restores all mutated state automatically on finish, abort, or disconnect.
5. **Control confounds in A/B benchmarks**: Check `UNITY_EXPLORER_UI_OPEN` (hide UnityExplorer via `F7` or `telem ue ui --hide` before measuring), `GPU_CLOCK_CONFOUND` (>8% clock drift), `SCREEN_CHANGE_CONFOUND`, and `BOT_DRIFT_CONFOUND`. Run `.\telem.exe bench --validate <preset>` first (`unity_shadows_ab.json` works with zero mod dependencies).
6. **24/7 player-safe defaults & privacy**: `Enable HTTP Control Plane`, `Enable Remote Control`, `Enable Live C# Eval`, `Auto Save Freeze Dumps`, and `Enable Post-Raid Static Leak Scan` all default to `false`. `PrivacyScrubber` redacts PII, paths, tokens, and remote hosts across every `.zip` artifact.
7. **SPT 5.0 patching discipline**: All dynamic patches use `SPTushonka.Reflection.Patching.ModulePatch` (`0` `SPT0014` warnings) and skip `[SharedBodyAttribute]` and zero-direct-call `[InlinedIntoAttribute]` methods.

## 4. What Lives Inside Every Capture / Replay `.zip`

Every `F10` replay `.zip`, `telem capture`, `CrashReport-*.zip`, or `telem harvest` folder uses one unified layout (`CaptureHandle` reads directories, `.zip` archives, raw logs, bare names, and `latest[~N]` seamlessly):

- **`SUMMARY.md`** & **`REPORT.html`**: Self-contained offline summary and interactive HTML dashboard including `IL2CPP Runtime / Patch Health` (`ModulePatch.Missing`, `SharedBodyGuard` skips, `[InlinedInto]` targets, `CoreCLR` heap, `Il2CppObjectPool`, `ClassInjector`), Unity 6 `SetPass` fallback when `DrawCalls == -1`, Findings, Session Delta, Subsystem Suspects, and Top Real Errors.
- **`frames.csv`**: 70-column QPC-aligned per-frame table (Unity 6 PlayerLoop stages, Boehm + CoreCLR GC tracking, SetPass/ShadowCasters/SkinnedMeshes, per-camera timings, DXGI VRAM, NVML GPU clock/util/temp/throttle).
- **`session_heartbeat.csv`**: 19-column, 1-hour 10-second rolling session log (360 rows, ~32 KB) including SPT 5.0 additive `coreclr_heap_mb` and `il2cpp_pool_live` (backwards-compatible with legacy 17-column 4.1 CSVs).
- **`events.jsonl`** & **`status.json`**: QPC-stamped discrete events, hardware/OS/EFT/SPT 5.0 state, and `SessionDeltaSummary`.
- **`snapshots/*.json`**: Dynamically captured mounted domains (`mods`, `configs`, `player_state`, `memory`, `harmony`, `errors`, `hangs`, `il2cpp`, `ue`, `session_raids`, `ext_<mod>.json` from `TelemetryBus.RegisterSnapshot`, plus Phase 3 gameplay/RenderStack domains when mounted).
- **`logs/`**: Head+tail spam-collapsed `LogOutput.log`, `Player.log`, `Player-prev.log`, SPT 5.0 **`tushonka.log` & `tushonka.fault.*.log`** (queryable via `telem logs <cap> --file tushonka`), `logs/eft/log_*/*`, and `logs/server/spt*.log`.
- **`crash_raw.json`**: Native crash dump from `OdtHangWatch.dll` (symbolized offline via `MethodAddressToToken.db` + `System.Reflection.Metadata` / `methods.tsv` + `dbghelp.dll` + Iced x64 disasm + Display Event 4101 TDR).

## 5. All 15 Snapshot Domains Explained In Depth

Read any domain live (`telem snap <domain> [--param k=v]`) or offline (`telem snap <domain> --from <cap> [--summary]`). Multiple comma-separated domains can be queried in one call (`telem snap mods,errors,memory,mipstreaming --summary`).

### Domain 1: `mods` (`CoreDomain`)
- **Query params**: *(none)*
- **What it captures**: Complete inventory of loaded BepInEx plugins (`guid`, `name`, `assembly_name`, `version`, `product_version`, `file_version`, `location`, `config_count`, `has_instance`, `enabled`), `BepInEx/patchers` DLLs, extra unindexed plugin DLLs, root graphics proxy DLLs, **`native_hooks`** (root proxy DLLs + injected overlays detected in loaded process modules such as ReShade, RTSS, Discord Overlay, SpecialK, OBS), and **`install_hygiene`** checks (OneDrive sync folder, Program Files permissions, non-ASCII install path, duplicate plugin DLLs, low free disk space).
- **When to use**: First step in any mod-conflict or crash triage to see exact versions, hidden overlays/proxies, and install hazards.
- **Key anomalies**: `DUPLICATE_PLUGIN_DLL`, `INSTALL_HYGIENE_*`.

### Domain 2: `configs` (`CoreDomain`)
- **Query params**: `guid=<substr>`, `section=<substr>`, `changed_only=true`
- **What it captures**: Every BepInEx `ConfigEntry` across all loaded plugins (`guid`, `plugin_name`, `section`, `key`, `value`, `default_value`, `is_default`).
- **When to use**: Discovering exact `bepinex:<guid>:<section>:<key>` mutator targets before running A/B benchmarks, checking which settings a player modified from defaults (`telem configs <cap> --changed-only`), or diffing configs between two sessions (`telem diff A B --only configs`).

### Domain 3: `player_state` (`CoreDomain` / `ReplaySnapshotBundler`)
- **Query params**: *(none)*
- **What it captures**: Live player posture, movement state, active weapon and optic/ADS state, indoor flag, health/hydration/energy, and world coordinates (`x`, `y`, `z`, `yaw`, `pitch`).
- **When to use**: Correlating location/indoors/ADS state with culling, shadow, or scope-in regressions.

### Domain 4: `shadows` (`RenderShadowsDomain`)
- **Query params**: `fast=true` (skips full caster census), `include_inactive_lights=true`
- **What it captures**: Active sun/moon `Light` properties (`shadows`, `shadowResolution`, `intensity`), Unity `QualitySettings` (`shadows`, `shadowCascades`, `shadowDistance`, `shadowResolution`), `TOD_Sky` cloud density and overcast cutoff (`cloud_density >= 0.4` disables sun shadows in EFT!), `DistantShadow` state, and 32-layer shadow caster census with `by_distance` buckets and `top_shaders`.
- **When to use**: Diagnosing outdoor CPU/GPU draw-call bottlenecks, checking whether clouds disabled sun shadows during a test, or measuring `DistantShadow` and SpeedTree caster counts.

### Domain 5: `scene` (`RenderShadowsDomain`)
- **Query params**: `fast=true`
- **What it captures**: Active Unity `Camera` inventory (`name`, `enabled`, `depth`, `renderingPath`, `cullingMask`, `farClipPlane`, `owner_mod_guid`, and **`temporal_state`** tracking jitter, depth/motion-vector modes, SSAA, DLSS, FSR, TAA flags), `mod_gpu_footprint`, O(1) culling summary, post-processing layers, reflection probes, and `RenderTexture` census with duplicate-RT grouping (`duplicate_groups`).
- **When to use**: Debugging PiP scope / optic cameras, verifying `temporal_state` for shader mods (`XeGTAO` / `NRD` / TAA / DLSS), or catching RenderTexture leaks across raids.
- **Key anomalies**: `DUPLICATE_RENDER_TEXTURES`.

### Domain 6: `mipstreaming` (`MipStreamingDomain`)
- **Query params**: `top=<N>`, `include_all_1p=true`, `fast=true`
- **What it captures**: Unity `QualitySettings.streamingMipmapsActive` budget, desired/current texture VRAM, DXGI VRAM, a **120-slot 2 Hz rolling mip upload ring** (`upload_rate_10s_per_sec`, `upload_rate_60s_per_sec` so brief spikes are separated from continuous upload churn), `dormant_nonstream_mb`, `budget_minus_desired_mb`, EngineFixes adaptive headroom fields, first-person weapon mip sharpness, GPU-driven streaming census, and `TextureQuadTree` bounds/worker status.
- **When to use**: Diagnosing blurry weapons/textures, mip upload stutter churn, VRAM oversubscription, or non-streaming textures starving the Unity mip budget.
- **Key anomalies**: `DESIRED_EXCEEDS_BUDGET`, `BUDGET_STARVED_BY_NON_STREAMING`, `HIGH_UPLOAD_CHURN`, `LOW_STREAMING_HEADROOM`, `DISCARD_UNUSED_MIPS_ON`, `FIRST_PERSON_WEAPON_BLURRED`, `MAIN_CAMERA_UPSCALER_BIAS_MISSING`, `OPTIC_CAMERA_OVERBIASED`, `VRAM_OVERSUBSCRIBED`, `SDMODE_GLOBAL_MIP_LIMIT_STUCK`, `UPLOAD_BUFFER_LEAKED`, `GPU_DRIVEN_STREAMING_BLIND`, `QUADTREE_WORKER_DEAD`, `QUADTREE_INVALID_BOUNDS`, `NATIVE_DISTSQ_PATCH_INACTIVE`.

### Domain 7: `culling` (`CullingDiagDomain`)
- **Query params**: `top=<N>`, `fast=true`
- **What it captures**: PerfectCulling active cell, groups, and snap rays (read strictly via non-blocking locks so it never stalls worker threads), `ScreenDistanceSwitcher` proxy integrity, `LODGroup` and `GPUInstancer` LOD bias parity, EngineFixes culling status, and **`disabler_culling_audit`** comparing `DisablerCullingObject` indoor/lock state against camera position.
- **When to use**: Diagnosing invisible geometry, sudden indoor/outdoor pop-in, LOD bias desyncs, or excessive unculled draw calls.
- **Key anomalies**: `DISABLER_CULLING_LOCKED_MISMATCH`, `PERFECT_CULLING_ACTIVE_CELL_NULL`, `PERFECT_CULLING_ALL_SNAP_RAYS_BLOCKED`, `PERFECT_CULLING_LOD_BIAS_DESYNC`, `GPU_INSTANCER_LOD_BIAS_DESYNC`, `SCREEN_SWITCHER_MISSING_PROXY`.

### Domain 8: `memory` (`MemoryDiagDomain`)
- **Query params**: `top=<N>`
- **What it captures**: Win32 private bytes / working set / commit charge & limit, Mono heap & GC mode (`GarbageCollector.GCMode`) + `RaidGcController`, DXGI local VRAM / budget / non-local system-RAM spillover, loaded `AssetBundle` total & top path prefixes, EFT `ObjectsFactory` pools + `DependencyGraph` (`total_pools`, `stale_cross_raid_total`, `zombie_total`), `PhysicsExtensions` live simulation + active `Cloth` count, `EnvironmentManagerBase` trigger groups, optional `mod_contributors`, and `EngineFixes` health (`loaded`, `version`, `active_cave_count`, `failed_toggles`, `disabled_all`).
- **When to use**: Investigating multi-raid RAM growth, VRAM spillover into system RAM, stale/zombie asset pools, leaked cloth/physics simulation, GC mode conflicts, or checking whether EngineFixes failed any native toggle.
- **Key anomalies**: `VRAM_SPILLOVER_HIGH`, `ASSET_BUNDLES_HIGH`, `OBJECTSFACTORY_STALE_CROSS_RAID_POOLS`, `OBJECTSFACTORY_ZOMBIE_POOLS`, `PLAYER_ZOMBIE_POOL_LEAKED`, `POOLED_PREFAB_LIVE_PHYSICS`, `PHYSICS_SIMULATE_ACTIVE_NO_RAGDOLLS`, `ZOMBIE_ENVIRONMENT_TRIGGER_GROUP`, `GC_MODE_ENABLED_WITH_PAUSE_RAID_GC`, `ENGINEFIXES_FAILED_TOGGLES`.

### Domain 9: `bots` (`BotsDomain`)
- **Query params**: *(none)*
- **What it captures**: Active bot count and spawner queue, per-bot brain/layer/animator status, ORBIT dormancy count (`bots_dormant` via cached delegate), **`active_ragdolls`** (detecting spinning ragdolls and floating weapons via velocity/angular velocity heuristics), **`recent_deaths`** (`OnPlayerDeadStatic` ring), SAIN `LookSensor.HeadPoint` staleness check (detecting dead SAIN vision coroutines), and FIKA `ObservedPlayerView` fallback when running headless/co-op.
- **When to use**: Diagnosing bot CPU drops, frozen/blind SAIN bots, ORBIT dormancy behavior, or spinning ragdoll / physics-wake bugs (e.g., `HollywoodFX` vs `RagdollKinetics`).
- **Key anomalies**: `ANOMALY_SPINNING_RAGDOLL_OR_FLOATING_WEAPON`, `SAIN_VISION_COROUTINE_DEAD`.

### Domain 10: `harmony` (`HarmonyAuditDomain`)
- **Query params**: `collisions_only=true`, `all=true`, `include_targets=true`
- **What it captures**: Every active Harmony patch in the process: same-method multi-mod collisions (prefixes, postfixes, transpilers, finalizers, IL manipulators, resolved friendly mod names, and risk flags like prefix short-circuiting or stacked transpilers), full `all_targets` map, `same_type_overlaps`, **18-subsystem Suspects matrix** (Audio, Backend/Network/Sync, Bot AI/Vision/Aim, Camera/Shaders/Shadows, Culling/LOD, Health/Damage/Stamina, Hideout, Input/Controls, Inventory/Items/Traders, Physics/Colliders, Player/Hands/Weapons, Quests/Profile/Skills, Ragdoll/Corpse/Death, Raid Lifecycle/Pools/Loading, Settings/Config, Textures/MipStreaming, UI/Menus, World/Doors/Exfils/Airdrops, plus `Other`) with cached IL API-touch scanning, Mono `gshared` closed-generic hazards, async-method transpilers, and BepInEx Chainloader dependency errors.
- **When to use**: Narrowing a bug across 200+ mods down to the exact 2-5 mods touching the affected engine subsystem, or spotting incompatible Harmony patch stacks.

### Domain 11: `leaks` (`LeakWatchdogDomain`)
- **Query params**: `now=true` (trigger on-demand scan), `resources=true` (include Unity resource deltas), `include_uninitialized=true`
- **What it captures**: Post-raid static-reference leak scan. Phase 0 runs an **uncapped targeted pre-pass** specifically scanning for high-risk crash singletons (such as `ServerAirDrop` static references that cause BDWGC union-type crashes on the next raid); Phases 1-2 walk loaded plugin static fields under per-assembly node budgets to catch retained `Player`, `BotOwner`, `GameWorld`, or raid objects. Auto-scan on raid exit is **off by default** (`Enable Post-Raid Static Leak Scan = false`) for zero post-raid stutter; invoke on demand ~10 seconds after returning to `MainMenu` with `telem snap leaks --param now=true --param resources=true`.
- **Key anomalies**: `UNION_CRASH_HAZARD_SERVER_AIRDROP`, `LEAK_SCAN_TRUNCATED`.

### Domain 12: `errors` (`LeakWatchdogDomain`)
- **Query params**: *(none)*
- **What it captures**: Deduplicated Unity, BepInEx, and multiline-deduped EFT NLog exceptions. Crucially separates depth <= 1 **`throwing_frame_patchers`** (mods directly inside the throwing frame) from depth >= 2 **`ancestor_dmd_patchers`** (mods that merely wrapped an outer caller in a Harmony DMD trampoline, avoiding false blame!), truncates huge stacks head-10/tail-6 so messages never hide root frames, flags **`COROUTINE_KILLED`** errors (with exact `coroutine_method`), tags `is_noise` vs real errors, and tracks `FirstChanceException` rate/samples, `UnobservedTaskException`, `GCMode` flips, and `PlayerLoop` replacements.
- **When to use**: Every bug report or broken mod investigation; offline query via `telem errors <cap> --exclude-noise --dedupe`.

### Domain 13: `hangs` (`Plugin` / `HangWatchdog`)
- **Query params**: *(none)*
- **What it captures**: Native `OdtHangWatch.dll` watchdog events: hitches (`>= 250 ms`), gameplay freezes (`>= 2,000 ms`), loading/menu transition stalls (separated cleanly from gameplay freezes), and sustained low-FPS bursts (`>= 50 ms` for `>= 3 s`), each with live-resolved Mono JIT + native stacks, per-mod CPU attribution (`mod_cpu_summary`), and `blackbox.bin` crash watchdog status.
- **When to use**: Identifying which native C++ function or managed mod froze or hitched the main thread without needing WPR ETW.

### Domain 14: `session_raids` (`Plugin` / `SessionRaidLedger`)
- **Query params**: *(none)*
- **What it captures**: Cross-raid progression table for the current game session: `raid_index`, `map`, `duration_sec`, `load_sec`, `exfil_unload_sec`, `end_private_mb`, `end_mono_heap_mb`, `end_non_streaming_mb`, `end_bundle_count`, `end_pools_count`, `end_dont_destroy_pools_count`, `end_dxgi_local_mb`, `end_dxgi_nonlocal_mb`, and `mip_uploads_delta`.
- **When to use**: Proving cross-raid memory/bundle/pool/VRAM leaks over 2+ raids.

### Domain 15: `ui` (`UiDiagDomain`)
- **Query params**: *(none)*
- **What it captures**: Root Unity `Canvas` inventory (with `owner_mod_guid` attribution), `Canvas.willRenderCanvases` subscribers, and results of the latest time-boxed `ui/capture` action (`rect_transform_setters.redundant_pct` and top `LayoutRebuilder.MarkLayoutForRebuild` callers).
- **When to use**: Hunting Main Menu, Inventory, Hideout, or HUD layout-rebuild stutters.

## 6. All 19 Live Actions, Batched `inspect`, Mutators & 4 Time-Boxed Runners

All live actions require `Enable HTTP Control Plane` + `Enable Remote Control` in BepInEx `F12` and are invoked via `telem action <domain>/<verb> --file -` (piping JSON via stdin in PowerShell 5.1).

| Action | JSON Payload | Purpose |
|---|---|---|
| `core/set_config` | `{"guid":"...","section":"...","key":"...","value":true,"persist":false}` | Edit any BepInEx `ConfigEntry` live (default `persist: false`) |
| `core/inspect` | `{"op":"find_objects"\|"get_member"\|"set_member", ...}` or `{"queries":[...]}` | Live Unity/C# runtime object & member inspection (up to 64 batched queries; shortcut CLI: `telem inspect`) |
| `core/screenshot` | `{"path":"C:\\Temp\\shot.png","super_size":1}` | Capture viewport PNG |
| `core/modprofiler` | `{"headless":true}` | Toggle ModProfiler headless mode if installed |
| `weather/set` | `{"cloud_density":-1.0,"fog":0.0,"rain":0.0,"wind_magnitude":0.0,"hour":12.0}` | Override EFT weather immediately |
| `weather/lock` | `{"locked":true}` | Lock/unlock weather against dynamic drift |
| `raid/pose` | `{"save":"spot1"}` / `{"load":"spot1"}` / `{"action":"list"}` / `{"action":"delete","name":"spot1"}` | Save/load deterministic player camera & world pose |
| `raid/freeze_cam` | `{"enabled":true}` | Freeze/unfreeze camera movement and rotation |
| `raid/ads` | `{"aiming":true,"aim_index":0}` | Toggle ADS / optic aiming state |
| `menu/state` | `{}` | Query current menu/raid/Hideout screen state |
| `menu/start_raid` | `{"location":"factory4_day","bot_amount":"AsOnline","difficulty":"AsOnline","side":"Pmc","time":"CURR","bosses":true,"allow_locked":false}` | Start offline raid from MainMenu OR HideoutGame (unloads Hideout safely) |
| `menu/leave_raid` | `{"exit_status":"Left"}` | Cleanly exit raid back to MainMenu |
| `bots/pause_ai` | `{"paused":true}` | Pause/resume bot AI ticks without despawning bots |
| `bots/clear` | `{}` | Despawn active bots |
| `bots/spawn` | `{"count":5,"role":"assault","difficulty":"normal"}` | Spawn bots in active raid |
| `watchdogs/clear_errors` | `{}` | Reset accumulated error buckets |
| `ui/capture` | `{"duration_sec":2.0}` | Time-boxed UI layout rebuild & redundant RectTransform setter capture (read via `snap ui`) |
| `debug/hang` | `{"ms":2500,"mode":"managed"}` | Inject synthetic main-thread stall to verify hang watchdog |
| `debug/burst` | `{"samples":20,"interval_ms":30}` | Trigger on-demand OdtHangWatch stack-sampling burst |

### Hardened `LiveInspector` (`telem inspect` / `core/inspect`)
- Supports `find_objects` (`type`, `name_contains`, `include_inactive`, `scene`, `max_results`), `get_member` (`type`, `member`, `include_non_public`, `max_items`, `instance_id`, `scene`), `set_member`, and batched `queries[]` (up to 64 per request with independent `{ ok, result, error, suggestions }`).
- Handles nested chains and bracket indexing (`Enemies[0].Name`, `Pools["key"].Count`), distinguishes Unity fake-null (`<destroyed Type>`) from true `null`, and returns fuzzy member-name `suggestions` on typos.

### Mutator Namespaces (for `BenchRunner` Phases)
- `bepinex:<guid>:<section>:<key>` (any loaded BepInEx plugin config; validate live with `telem bench --validate`)
- `unity:QualitySettings.<prop>` (`shadowCascades`, `shadowDistance`, `shadowResolution`, `shadows`, `lodBias`, `maximumLODLevel`, `pixelLightCount`, `vSyncCount`)
- `eft:SunLight.<prop>` (`shadows`, `shadowResolution`, `intensity`)
- `eft:DistantShadow.enabled` (`bool`)
- `eft:Weather.CloudDensity` / `Fog` / `Rain` / `WindMagnitude` / `Hour`
- `eft:Bots.PauseAI` (`bool`)

### Four Time-Boxed Active Profilers / Runners (Zero Idle Overhead)
1. **`GpuProbeRunner` (`telem gpuprobe`)**: 4-frame non-stalling D3D11 GPU timestamp ring (`D3D11_QUERY_TIMESTAMP` + disjoint check) + RenderThread QPC timing + optional `ID3D11DeviceContext` vtable counters (`Dispatch`, `DispatchIndirect`, `Draw*`, `Map`, `UpdateSubresource`, `CopyResource`, `CopySubresourceRegion`, UAV read-after-write hazards) + managed `ComputeBuffer` Harmony caller attribution (`SetData`/`GetData`/`DispatchCompute`). Built specifically for shader & post-FX work (`XeGTAO`, temporal `NRD`, TAA, volumetrics, custom `CommandBuffer`s). Mutually exclusive with active benchmarks and surgical probes.
2. **`SurgicalProbeRunner` (`telem probe`)**: Time-boxed Harmony prefix/finalizer timers with Mono `gshared` closed-generic collision guards and automatic unpatch on finish. Ships 4 built-in presets (`mods`, `bot_update`, `physics_casts`, `shadow_hooks`) plus custom `ProbeSpec` JSON (`--file`).
3. **`AllocProfilerRunner` (`telem alloc`)**: Time-boxed native Mono BDWGC allocation profiler (`OdtAllocProf.dll`) measuring exact live `MB/s` by managed type and stack, completely detaching its hooks on finish.
4. **`BenchRunner` (`telem bench`)**: Flanking-baseline interleaved A/B sweeps (`Base_0 -> Test_0 -> Base_1`), supporting `camera_pan`, paired per-phase `capture_screenshots`, `lock_weather`, `freeze_cam`, GPU clock-drift confound detection, and guaranteed rollback. Built-in presets: `sun_shadows.json`, `enginefixes_ab.json`, `derp_scoped.json`, `bots_pause_ab.json`, `mipstreaming_ab.json`, `smoothie_odt.json`.

## 7. Built-In Universal Detectors & Diagnostic Decision Tree

Every `telem report`, `telem triage`, and `F10` bundle automatically runs:
- **`SignalAnalyzer`**: Continuous periodic frametime wave detection (`PERIODIC_FRAMETIME_WAVE_*`, e.g., catching a ~203 ms / 4.9 Hz oscillation), sustained regime step-change detection (`STAGE_REGIME_STEP_CHANGE`, >= 2 s shifts), periodic micro-stutter chains, top-5 spike attribution, and unscoped single-camera draw-call-matched covariate comparison (`telem diff`).
- **`KnownIssuesEngine` + `known_issues.json`**: Declarative version/config-aware conflict rules (`CONFLICT_SMOOTHIE_ENGINEFIXES`, `CONFLICT_ENGINEFIXES_MEMORY_OVERLAP`, `CONFLICT_HOLLYWOODFX_RAGDOLLKINETICS_RAGDOLL`, `CONFLICT_HOLLYWOODFX_RAGDOLLKINETICS_GORE`, `CONFLICT_BRIGHTER_INTERIORS_FRAME_ALLOCS`, `HAZARD_PROFILER_ACTIVE`, `CONFLICT_F10_REALSOUNDSIMULATION`, `HAZARD_SVM_SERVER_MOD`) plus universal hardware/error/Harmony rules (`HAZARD_LOW_CORE_AFFINITY`, `ADVISORY_AUTOMATIC_RAM_CLEANER`, `ENGINEFIXES_DISABLED_ALL`, `COROUTINE_KILLED_*`, `D3D11_SHADER_OR_DEVICE_ERROR`, `MOD_INTEROP_PATCH_FAILED`, `CONFLICT_F10_HOTKEY`, `HARMONY_SUBSYSTEM_CONTESTED`).

### Quick Decision Tree ("User Reports X -> Run Y")

| Symptom / Task | First Commands to Run |
|---|---|
| Player sent a `.zip` or folder of `.zip`s | `telem report <zip> --html` (or `telem triage <dir> --html`), then inspect Findings, Session Delta, Subsystem Suspects, and Top Real Errors |
| Hard crash, early-boot crash, or Wine/Proton crash | `telem crash <CrashReport.zip\|crash_raw.json> --symbols srv*C:\symbols --html` + `telem logs <zip> --file Player-prev --grep "Crash\|Violation\|mono_"` |
| Stutters, hitches, or periodic waves | `telem explain <cap> --top 5` -> `telem timeline <cap> --last-sec 20` -> if ETW present: `telem waits <cap> --tid main` and `telem butterfly <cap>` |
| 200+ mod conflict / broken gameplay feature | `telem harmony <cap> --subsystems` -> `telem harmony <cap> --collisions-only` -> `telem errors <cap> --exclude-noise --dedupe` -> `telem configs <cap> --changed-only` |
| Shader / post-FX / `ComputeBuffer` perf (`XeGTAO`, `NRD`, TAA) | Live: `telem gpuprobe --duration 4 --camera "FPS Camera"` + `telem snap scene` (`temporal_state` & duplicate RTs) + `bench` with `camera_pan` & `capture_screenshots` |
| Slow multi-raid RAM, VRAM, pool, or texture degradation | `telem snap memory,mipstreaming,session_raids --from <cap> --summary` + `telem sql <cap> "SELECT * FROM session_heartbeat"` + live post-raid `telem snap leaks --param now=true --param resources=true` |
| Bot AI CPU lag, frozen SAIN bots, spinning ragdolls | `telem snap bots --from <cap>` -> live `telem bench --preset bots_pause_ab.json` -> `telem probe bot_update --duration 5` -> `telem probe physics_casts --duration 5` |
| Main Menu / Inventory / HUD stutter | Live: `@' {"duration_sec":2.0} '@ \| telem action ui/capture --file -`, wait 2.5 s, then `telem snap ui` |
| Before/after mod optimization proof | `telem bench --validate <preset>` -> `telem bench --preset <preset>` (or `--file spec.json`) -> `telem diff latest~1 latest` |

## 8. Building & Testing SPT-Telemetry From Source (Contributors Only)

```powershell
# Build Preloader and Client plugin (ALWAYS pass -p:SptDeploy=false while EFT is running!)
dotnet build Preloader\Telemetry.Preloader.csproj -c Debug -p:SptDeploy=false
dotnet build Client\Telemetry.Client.csproj -c Debug -p:SptDeploy=false

# Publish self-contained NativeAOT telem.exe (requires MSVC linker via VS devshell; auto-copies to root)
devshell; dotnet publish Host\Telem.Cli.csproj -c Release -r win-x64

# Rebuild native DLL (OdtHangWatch.dll) via MSYS2 UCRT64 gcc
# Enforces -O2 -Wall -Wextra -Werror and verifies zero msvcrt.dll imports
& 'C:\Program Files\Git\bin\bash.exe' Native/build.sh

# Static IL2CPP port/safety audit (zero ConfirmedTrap / warnings)
just port-scan Client\bin\Debug\net10.0\ODT-Telemetry.dll --fail-on warn

# Run full offline C# + Shared + Host + PrivacyScrubber + NativeAOT golden-zip test suite
dotnet run --project Tests\Telemetry.Tests\Telemetry.Tests.csproj

# Package release ZIP -> dist/SPT-Telemetry-<version>.zip
devshell; pwsh -NoProfile -File tools\package.ps1
```

Additional deep references inside this repo: [`skills/spt-telemetry/SKILL.md`](skills/spt-telemetry/SKILL.md), [`docs/HTTP_API.md`](docs/HTTP_API.md), [`docs/DATA_SCHEMA.md`](docs/DATA_SCHEMA.md), [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md), and [`docs/WORKFLOWS.md`](docs/WORKFLOWS.md).
