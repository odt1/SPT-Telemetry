---
name: spt-telemetry
description: >-
  Zero-context operational runbook for SPT-Telemetry v3.0 (`telem.exe`) on SPT 5.0 (EFT 1.3.5.1+ IL2CPP, Unity 6000.5.7f1, BepInXDX 6, CoreCLR .NET 10): offline player `.zip` and zero-PDB `GameAssembly.dll` crash forensics, all 17 diagnostic domains, all 27 live control actions, live IL2CPP type/RVA inspection, `UnityExplorerXDX` bridge and triple-gated C# REPL eval, `TelemetryBus`, D3D11 GPU/RenderStack profiling, surgical `ModulePatch` probes, native x64 `nprobe`, CoreCLR `EventListener` allocation profiling, and bracketed A/B benchmarking.
---

# SPT-Telemetry v3.0 - Zero-Context Mod Developer & Agent Skill

Use this skill whenever debugging, reverse-engineering, profiling, benchmarking, or triaging an **SPT 5.0** client (`EscapeFromTarkov.exe`, EFT `1.3.5.1+` IL2CPP, Unity `6000.5.7f1`, `BepInXDX` / BepInEx 6, CoreCLR `.NET 10`) or analyzing offline player `.zip` / `CrashReport-*.zip` bundles (including legacy SPT 4.1 bundles).

This runbook is completely self-contained: you need zero prior familiarity with SPT-Telemetry to run every offline and live workflow accurately.

## 1. Mental Model & Four Components

`SPT-Telemetry` v3.0 requires **zero Python, zero .NET runtime, zero DuckDB, and zero cooperation from other mods**. Everything shares one `net10.0` core (`Shared/Telemetry.Shared.csproj`):

- **`BepInEx/patchers/ODT-Telemetry.Preloader.dll`** (BepInEx 6 `BasePatcher`): Loads `OdtHangWatch.dll` before plugins initialize, arms the 64 KB mmap `blackbox.bin` flight recorder, and records early-boot plugin loads.
- **`BepInEx/plugins/ODT-Telemetry/ODT-Telemetry.dll` + `ODT-Telemetry.Shared.dll`**: In-game `BasePlugin` + `MonoBehaviour(IntPtr)` host running the 70-column frame ring (`36,000` frames), 19-column 1-hour `session_heartbeat.csv` ring (`coreclr_heap_mb`, `il2cpp_pool_live`), `Il2CppSymbolResolver` (`MethodAddressToToken.db`), 14 domains / 17 snapshots / 27 live actions, soft-coupled `UnityExplorerXDX` bridge (`ue` + triple-gated `ue/eval`), `TelemetryBus` extensibility API, `~` console commands (`telem.dev on`), privacy-scrubbed `F10` bundler (`SUMMARY.md` + `REPORT.html` + `tushonka.log`), and opt-in loopback HTTP server (`127.0.0.1:7777`, or `:7779` by default on `Fika.Headless`).
- **`OdtHangWatch.dll`**: Native Win32 UCRT64 C helper (zero `msvcrt.dll`) for freeze/hitch/low-FPS-burst sampling, chained `SetUnhandledExceptionFilter` crash dumps (never VEH/VCH), `OdtHang_CaptureBacktrace` caller unwind, DXGI/NVML telemetry, 4-frame non-stalling D3D11 GPU timestamp + `ID3D11DeviceContext` vtable profiling, and triple-gated native x64 counter/histogram probing + SEH-free `ReadProcessMemory` peek (`OdtNProbe_*`). Managed allocation profiling uses CoreCLR `.NET 10` `EventListener` directly (no native alloc DLL).
- **`telem.exe`**: Self-contained NativeAOT `win-x64` executable. Every offline command transparently reads `.zip` archives, extracted capture directories, `CrashReport-*.zip`, raw `crash_raw.json`, bare capture names inside `TELEM_CAPTURES_DIR`, or `latest` / `latest~N`.

## 2. Step Zero: Bootstrap & Turning On Live Dev Mode

Always run `doctor --json` and `caps --summary` first:

```powershell
.\telem.exe doctor --json
.\telem.exe caps --summary
```

- **Turning on live dev tools cleanly**: All control-plane switches default to `false` for 24/7 player safety. In-game, press `~` and run **`telem.dev on`** to enable HTTP (`:7777` on normal clients, `:7779` by default on `Fika.Headless`), Remote Control, and Live C# Eval strictly in memory (never written to `com.odt.telemetry.cfg`, auto-reverts on restart; run `telem.dev off` to clear). Alternatively toggle individual switches live in BepInEx `F12` -> `Control Plane`. Target a specific instance with `.\telem.exe --port 7779 <command>` (or `TELEM_PORT=7779`).
- **Elevation**: Only `--wpr` / `--wpr-profile` and `--presentmon` require an **Administrator PowerShell**. Every offline command and every live read, `inspect`, `type`, `rva`, `eval`, `ue`, `action`, `gpuprobe`, `probe`, `alloc`, `bench`, `smoke`, and frametime-only `capture` runs in a normal non-elevated shell.
- **Built-in embedded CLI help**: `.\telem.exe --help`, `.\telem.exe help <command>`, `.\telem.exe help domains`, `.\telem.exe help actions`, `.\telem.exe help mutators`, `.\telem.exe help env`.

### Mandatory Operational Rules (Windows PowerShell 5.1)

- **Quoting**: PS 5.1 strips unescaped `"` passed to native `.exe` tools and treats bare `@` as splatting. Always quote `@` shorthands (`'@ue'`, `'@camera'`), use `key=value` syntax on `telem action` (`.\telem.exe action raid/pose save=spot1`), or pipe JSON/C# via a single-quoted here-string (`@' ... '@ | .\telem.exe eval`). Piped stdin is detected automatically via Win32 `PeekNamedPipe` without blocking on idle pipes.
- **Never invoke `xperf` without `-quiet`**: `telem.exe` enforces `-quiet` and offline `_NT_SYMBOL_PATH` automatically.
- **Never kill EFT or SPT.Server** you did not start, and always build `Client` with `-p:SptDeploy=false` while EFT is running.
- **Hide `UnityExplorerXDX` before benchmarking**: Run `.\telem.exe ue ui --hide` before `bench` or `capture` to avoid `UNITY_EXPLORER_UI_OPEN` IMGUI overhead confounds.

## 3. Complete CLI Command Reference

### Offline Forensics (No Game Needed, No Admin Needed)

| Command | Key Flags | Purpose |
|---|---|---|
| `list` | `[--limit 15] [--json]` | Inventory of captures and `.zip`s in `TELEM_CAPTURES_DIR` |
| `report` | `[<cap>] [--window t1:t2] [--filter <mod>] [--html] [--json] [-o file]` | Canonical `SUMMARY.md` / JSON + optional offline `REPORT.html` |
| `triage` | `<cap_or_dir...> [--html] [--json] [-o file]` | Chronological multi-zip trend table, deduplicated findings, `TRIAGE_REPORT.html` |
| `diff` (`compare`) | `[<A>] [<B>] [--only perf,memory,mipstreaming,scene,configs,errors,hangs,harmony] [--guid g]` | Covariate-matched perf diff, Boehm/CoreCLR/pool/VRAM/config/error/Harmony diff |
| `explain` (`spikes`) | `[<cap>] [--top 5] [--min-ms 30] [--frame N]` | Cross-references worst spikes across `frames.csv`, `events.jsonl`, `errors.json`, `hangs.json`, ETW, and CSwitch waits |
| `waits` | `[<cap>] [--tid main\|render\|<id>] [--min-gap-ms 5] [--window-sec 5] [--frame N]` | Off-CPU ETW `CSwitch` + `ReadyThread` waker analysis from `trace.etl` (optional `xperf`) |
| `butterfly` | `[<cap>] [--tid main\|render\|workers\|all\|<TID>[,<TID>...]] [--symbol re] [--module sub] [--callers] [--callees]` | ETW CPU hotspot rollup from `etw_butterfly.json` (with resolved native/IL2CPP caller/callee chains), or `--tid render` / `workers` / `all` / `<TID>` fast per-frame thread & multi-worker breakdowns directly from `trace.etl` |
| `logs` | `[<cap>] [--file all\|LogOutput\|Player\|Player-prev\|tushonka\|eft:*\|spt] [--grep re] [--around-frame N]` | Search logs inside `.zip`/dir without extraction |
| `timeline` | `[<cap>] [--window f1:f2] [--last-sec N] [--limit 120]` | Merged event + bot/ragdoll/physics/GC/spike timeline |
| `errors` | `[<cap>] [--filter re] [--exclude-noise] [--dedupe] [--since-frame F]` | Deduplicated errors prioritizing `COROUTINE_KILLED` and splitting throwing vs ancestor `DMD` patchers |
| `harmony` | `[<cap>] [--target re] [--owner re] [--collisions-only] [--subsystems]` | Harmony collisions, same-type overlaps, 18-subsystem Suspects, IL2CPP patch health |
| `configs` | `[<cap>] [--guid sub] [--grep re] [--changed-only]` | Search full `configs.json` |
| `snap` | `<d1,d2,...> --from <cap> [--summary]` | Read offline snapshots cleanly |
| `sql` | `<cap> "<SQL>" [--json]` or `<cap> --schema` | Read-only DuckDB SQL over `frames`, `events`, `session_heartbeat` (optional `duckdb.exe`) |
| `crash` | `<crash_raw.json\|zip\|dir> [--symbols srv*C:\symbols] [--html] [--json]` | Zero-PDB `GameAssembly.dll` (`MethodAddressToToken.db`/`methods.tsv`) + `dbghelp.dll` + `Iced` x64 disasm + Event `4101` TDR |
| `rva` | `<0xRVA...> [--offline] [--no-sig] [--json]` | Resolve `GameAssembly.dll` RVAs/VAs live or offline |
| `harvest` | `[--out <dir>]` | Offline log + `tushonka.log` + `crash_raw.json` harvester (works with EFT closed) |

### Live Control Plane, IL2CPP RE & Profiling

- **Read / Flush** (`Enable HTTP Control Plane` or `telem.dev on`): `doctor [--json]`, `status`, `caps [--summary]`, `snap <d1,d2,...> [--summary] [--guid g] [--changed-only] [--param k=v]`, `flush [--seconds 60] [--tag name]`, `watch [--port 7778] [--duration 10] [--wpr] [--wpr-profile cpu|deep] [--presentmon]`.
- **Live IL2CPP RE & `UnityExplorerXDX`** (also requires `Enable Remote Control`; `eval` requires triple-gate `Enable Live C# Eval` or `telem.dev on`):
  - `type <TypeName|'@ue'|'@camera'|'@player'> [--filter sub] [--static] [--no-methods] [--declared-only] [--max-methods 80] [--json]` or `type --assemblies` / `type --search <substr> [--assembly <name>] [--namespace <prefix>] [--limit 80]` / `type --list`
  - `inspect <Type.Member|@ue|@ue[N]|@camera|@optic|@player|@gameworld> [...] [--summary] [--filter rx] [--non-public] [--max-items 20]`
  - `ue [status | inspect <target> | hooks [list|toggle <N>|delete <N>] | ui [--show|--hide] [--mouse world|ui|stop]]`
  - `eval "<code>"` or `@' ... '@ | telem eval [--reset] [--inspect] [--using ns1,ns2]`
  - `action <domain>/<verb> [key=value ... | --file path|-]`
- **Five Time-Boxed Profilers & Benchmarks** (`Enable Remote Control` or `telem.dev on`; `nprobe` hooks require triple-gate `telem.dev on` / `Enable Live C# Eval`):
  - `gpuprobe [--duration 3] [--camera <name>] [--no-buffers] [--no-d3d-hook] [--json]`
  - `probe [<preset>] [--duration 5] [--no-callers] [--file spec.json|-] [--last]` (presets: `mods`, `bot_update`, `physics_casts`, `shadow_hooks`)
  - `nprobe peek <Module!0xRVA|0xAddr> [--chain 0x8,0x10] [--bytes 64]` and `nprobe <Module!0xRVA> [--sample <expr>] [--duration 3] [--expected <hex>] [--patch-len N] [--allow-jmp] [--file spec.json|-]` (native x64 call counts/frame, per-TID splits, 24-bucket signed/exact/log2 histograms, top-16 exact values or auto-symbolized `retaddr` callers; auto-reverts cleanly)
  - `alloc [--duration 5]` (CoreCLR `.NET 10` `EventListener` + Boehm GC + `Il2CppObjectPool` deltas)
  - `bench [--list | --validate [preset] | --preset <name> | --file spec.json|-] [--allow-ui] [--no-wait] [--json-out]` (built-in: `unity_shadows_ab.json`, `sun_shadows.json`, `bots_pause_ab.json`)
  - `capture [--duration 10] [--tag name] [--wpr] [--wpr-profile cpu|deep] [--presentmon] [--probe <preset>] [--gpuprobe]` (Admin PowerShell only for `--wpr`/`--presentmon`)
  - `smoke [--map factory4_day] [--raids 2] [--raid-sec 15] [--check-leaks]`

## 4. All 17 Snapshot Domains & All 27 Live Actions

### 17 Snapshots (`telem snap <name>`)
1. `mods` - BepInEx 6 plugins, patchers, `native_hooks` (root proxy DLLs + injected overlays), `install_hygiene`.
2. `configs` (`guid`, `section`, `changed_only=true`) - Full `ConfigEntry` dump across every loaded plugin.
3. `player_state` - Live player posture, weapon/optic/ADS, indoor flag, health, and world coordinates.
4. `il2cpp` - Boehm GC vs CoreCLR `.NET 10` GC heaps, `Il2CppObjectPool` live/displaced wrappers, `ClassInjector` count, `MethodAddressToToken.db` status, interop assembly count, `UnityExplorerXDX` version, `TelemetryBus` caves, `tushonka.log` / `tushonka.fault.*.log`.
5. `ue` - `UnityExplorerXDX` UI visibility, open Inspector tabs, `MouseInspector`, `HookList`, REPL readiness, triple-gate state.
6. `shadows` (`fast=true`, `include_inactive_lights=true`) - Sun/moon `Light` (`PbrSky` / `TOD_Sky`), `QualitySettings` shadows, `RenderStack.DistantShadows`, clouds (`>= 0.4` disables sun shadows), 32-layer shadow caster census.
7. `scene` (`fast=true`) - Cameras (`owner_mod_guid`, `temporal_state`), EFT 1.3.5.1 `RenderStack` pipelines (`CameraRenderer`, `IFeatureRenderer`, `IImageEffect`, `IAntialiasing`, `IUpscaler`, `RenderStackVolumeSystem`), `HiZGpuCulling` summary, reflection probes, `RenderTexture` duplicate groups.
8. `mipstreaming` (`top`, `include_all_1p=true`, `fast=true`) - Unity 6 streaming budget/VRAM, DXGI VRAM, 120-slot 2 Hz upload ring (`10s`/`60s`), `dormant_nonstream_mb`, 1P weapon/hands mip audit, world `Texture2D` census, `TextureQuadTree`.
9. `culling` (`top`, `fast=true`) - `PerfectCullingCrossSceneSampler` (non-blocking `Monitor.TryEnter`), `ScreenDistanceSwitcher`, `LODGroup`/`GPUInstancer` LOD bias parity, `DisablerCullingObject` indoor/lock audit, `HiZGpuCulling`.
10. `memory` (`top`) - Win32 private/working-set/commit RAM, Boehm & CoreCLR GC, DXGI local/non-local VRAM, `AssetBundle` top prefixes, `ObjectsFactory` pools + `DependencyGraph` (stale/zombie), `PhysicsExtensions` + `Cloth`, `EnvironmentManagerBase`, `ModContributors`.
11. `bots` - Bot counts (`BotsList._internalStorage`), spawner queue, brain/layer/animator/frustum visibility, active ragdolls, recent deaths (`OnPlayerDeadStatic`), `LookSensor.HeadPoint` staleness, `ObservedPlayerView` fallback.
12. `harmony` (`collisions_only=true`, `all=true`) - Multi-mod collisions, `all_targets`, `same_type_overlaps`, 18-subsystem Suspects, native `GameAssembly.dll+0xRVA`, `ModulePatch.Missing`, `SharedBodyGuard` guards/skips, `[InlinedInto]` warnings.
13. `leaks` (`now=true`, `resources=true`) - CoreCLR plugin static-field scan for retained `Il2CppObjectBase` raid wrappers (`Player`, `BotOwner`, `GameWorld`, destroyed `UnityEngine.Object`) + post-Gen2-GC `Il2CppObjectPool` live delta + Unity resource counts.
14. `errors` - Deduplicated Unity/BepInEx exceptions with `ModOwnership` attribution, depth <= 1 `throwing_frame_patchers` vs depth >= 2 `ancestor_dmd_patchers`, `COROUTINE_KILLED`, `FirstChanceException`, `UnobservedTaskException`, passive `GCMode` polling.
15. `hangs` - Native `OdtHangWatch.dll` hitches, gameplay freezes, loading stalls, low-FPS bursts with live IL2CPP + native stacks, `mod_cpu_summary`, `blackbox.bin`.
16. `session_raids` - Cross-raid ledger (`load_sec`, `exfil_unload_sec`, RAM, Boehm/CoreCLR, bundles, pools, VRAM, mip uploads).
17. `ui` - Passive zero-hook root `Canvas` inventory (`owner_mod_guid`, child `Graphic` count) and `Canvas.willRenderCanvasesField` subscribers.

### 27 Live Actions (`telem action <domain>/<verb> [key=value]`)
- **Core**: `core/set_config`, `core/mutator`, `core/inspect`, `core/screenshot`, `core/modprofiler`
- **Weather**: `weather/set`, `weather/lock`
- **Raid**: `raid/pose`, `raid/freeze_cam`, `raid/ads`
- **Menu**: `menu/state`, `menu/select_character` (for EFT 1.3.5.1 `CharacterSelection` boot screen), `menu/start_raid`, `menu/leave_raid`
- **Bots**: `bots/pause_ai`, `bots/clear`, `bots/spawn`
- **Watchdogs / Debug**: `watchdogs/clear_errors`, `debug/hang`, `debug/burst`
- **IL2CPP / UnityExplorer**: `il2cpp/resolve_rva`, `il2cpp/dump_type`, `il2cpp/list_types`, `ue/eval`, `ue/inspect`, `ue/hooks`, `ue/ui`

## 5. High-Leverage Workflows

### A. Live IL2CPP Inspection & Prototyping (Zero-Rebuild Feedback Loop)
1. In-game press `~` -> `telem.dev on`.
2. Discover and inspect exact live field offsets and native RVAs: `.\telem.exe type --search Player` -> `.\telem.exe type EFT.Player --filter Health`.
3. Click any object or UI panel in `F7 UnityExplorer` Mouse Inspector, then dump it from terminal: `.\telem.exe inspect '@ue' --summary` or `.\telem.exe type '@ue' --no-methods`.
4. Prototype managed/Unity-API changes live without rebuilding (note: `Mono.CSharp` uses C# 5 syntax, so avoid `$""` and `?.`): `@' var cm = EFT.CameraControl.CameraManager.Instance; (cm != null && cm.Camera != null) ? cm.Camera.name : "none" '@ | .\telem.exe eval`.
5. For native `UnityPlayer.dll` / `GameAssembly.dll` hotspots found via `telem butterfly latest --tid render`, pair static disassembler/decompiler analysis (Ghidra, Binary Ninja, IDA Pro, etc.) with live `telem nprobe peek` and `telem nprobe <Module!0xRVA> --sample '[rcx+0x18]:u32'` (or `--sample retaddr`) to confirm exact runtime distributions before designing a native code cave.

### B. `RenderStack` & Shader / `ComputeBuffer` Optimization
1. Run `.\telem.exe gpuprobe --duration 4 --camera "FPS Camera"` to break down every `[rs]` `RenderStack` pass (RT CPU ms, GPU p50/p95 ms, `Dispatch`/`Draw`, upload KB, UAV read-after-write hazards, managed `ComputeBuffer`/`CommandBuffer.DispatchCompute` callers).
2. Inspect `.\telem.exe snap scene` for `RenderStack` `IFeatureRenderer` / `IImageEffect` order, `DlssUpscaler`, and duplicate `RenderTexture` groups.
3. Hide UnityExplorer (`.\telem.exe ue ui --hide`) and run a bracketed A/B sweep (`.\telem.exe bench --file my_ab.json`) with locked clear weather (`"cloud_density": -1.0`), `camera_pan` for temporal effects, and `capture_screenshots: true`.

### C. Triaging Player `.zip`s & Hard Crashes
1. `.\telem.exe report <zip> --html` (or `triage <dir> --html` for multiple zips). Check **Key Findings**, **IL2CPP Runtime / Patch Health** (`ModulePatch.Missing`, `SharedBodyGuard` skips, `[InlinedInto]`), **Session Delta**, **Subsystem Suspects**, and **Top Real Errors**.
2. For crashes: `.\telem.exe crash <CrashReport.zip|crash_raw.json> --html` + `.\telem.exe logs <zip> --file tushonka` + `.\telem.exe logs <zip> --file Player-prev`.

### D. Post-Raid Memory, CoreCLR & `Il2CppObjectPool` Leak Hunting
1. During raid: `.\telem.exe alloc --duration 8` to find CoreCLR `.NET 10` per-type allocation hotspots (`MB/s`), plus `.\telem.exe snap memory,il2cpp --summary`.
2. After exiting raid: `.\telem.exe snap leaks --param now=true --param resources=true` (checks CoreCLR static fields for retained `Il2CppObjectBase` raid wrappers and post-Gen2-GC `Il2CppObjectPool` live growth). Or automate multi-raid soak: `.\telem.exe smoke --map factory4_day --raids 2 --raid-sec 15 --check-leaks`.
