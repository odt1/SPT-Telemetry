# AGENTS.md - Zero-Context Complete Guide for AI Coding Agents

This document is designed for an AI coding agent or mod developer arriving with **zero prior context** about `SPT-Telemetry` v3.0 (installed as `ODT-Telemetry`). Reading this file alone gives you the complete SPT 5.0 IL2CPP mental model, architecture, bundle anatomy, live discovery workflow, all 17 snapshots, all 27 actions, RE/debugging shortcuts, safety rules, and build commands.

## 1. What SPT-Telemetry v3.0 Is (SPT 5.0 IL2CPP + CoreCLR .NET 10)

`SPT-Telemetry` v3.0 is a universal diagnostics, crash forensics, IL2CPP/CoreCLR profiling, live RE/REPL prototyping, and A/B benchmarking platform for **Single Player Tarkov (SPT) 5.0.x** (EFT `1.3.5.1.48982+` IL2CPP, Unity `6000.5.7f1`, `BepInXDX` / BepInEx 6, CoreCLR `.NET 10`), with full backwards-compatible offline forensics for legacy SPT 4.1 bundles.

It consists of four binaries built around one shared `net10.0` analysis library (`Shared/Telemetry.Shared.csproj`):

1. **`BepInEx/patchers/ODT-Telemetry.Preloader.dll`** (BepInEx 6 `BasePatcher`): Loads before plugins initialize, loads `OdtHangWatch.dll`, arms the 64 KB mmap `blackbox.bin` flight recorder, and records early-boot plugin loads via BepInEx `ILogListener`.
2. **`BepInEx/plugins/ODT-Telemetry/ODT-Telemetry.dll` + `ODT-Telemetry.Shared.dll`**: In-game `BasePlugin` + `MonoBehaviour(IntPtr)` host. Runs the zero-alloc 70-column frame flight recorder (`RingRecorder` with Unity 6 `PlayerLoop` stages + Boehm & CoreCLR GC tracking), 19-column 1-hour `SessionHeartbeatRing` (including `coreclr_heap_mb` and `il2cpp_pool_live`), `Il2CppSymbolResolver` (zero-PDB `GameAssembly.dll` resolution via `MethodAddressToToken.db`), soft-coupled `UnityExplorerXDX` bridge (`ue` domain + triple-gated `ue/eval` REPL), public `TelemetryBus` extensibility API for companion mods, `F10` privacy-scrubbed bundler (`SUMMARY.md` + `REPORT.html` + `tushonka.log`), `~` console commands (`telem.dev`, `telem.status`, `telem.ue`, `telem.flush`, `telem.bench`), and opt-in loopback HTTP control plane (`127.0.0.1:7777`).
3. **`BepInEx/plugins/ODT-Telemetry/OdtHangWatch.dll`** (Native Win32 UCRT64 C helper, zero `msvcrt.dll` imports): Off-thread freeze/hitch/low-FPS-burst sampler, chained `SetUnhandledExceptionFilter` crash handler (strictly never VEH or VCH), `blackbox.bin` mmap ring, `OdtHang_CaptureBacktrace` native caller unwind helper, DXGI VRAM + NVML GPU telemetry, 4-frame non-stalling D3D11 GPU timestamp + `ID3D11DeviceContext` vtable profiler, and triple-gated native x64 counter/histogram probe + SEH-free `ReadProcessMemory` memory peek (`OdtNProbe_*`). Live managed allocation profiling uses CoreCLR `.NET 10` `EventListener` directly (no `OdtAllocProf.dll`).
4. **`telem.exe`** (Self-Contained NativeAOT `win-x64` CLI): Zero Python/.NET/DuckDB required. Works offline on any `.zip`, capture directory, raw logs, or `crash_raw.json` (including offline `MethodAddressToToken.db` + `System.Reflection.Metadata` symbolization of `GameAssembly.dll`) and live against `http://127.0.0.1:7777` (headless defaults to `:7779`; configurable via `--port` or `TELEM_PORT` / `TELEM_HOST`).

## 2. Cold-Start Bootstrap (Always Run First)

Always check environment and live mounted capabilities before calling any live endpoint so you never guess paths, admin state, or toggle flags:

```powershell
.\telem.exe doctor --json
.\telem.exe caps --summary
```

Read these fields from `doctor --json` and `caps --summary`:

- `control_plane.reachable`, `control_plane.version`, `control_plane.remote_control_enabled`: Whether `EscapeFromTarkov.exe` is running with `Enable HTTP Control Plane` (`:7777` on normal clients, `:7779` by default on `Fika.Headless`) and `Enable Remote Control` turned on (all control-plane toggles default to `false` for 24/7 player safety). In-game `~` console shortcut `telem.dev on` sets an in-memory-only override (`DevSessionOverride`, never mutating `ConfigEntry` values or writing to `.cfg`).
- `is_admin`: Only `--wpr` and `--presentmon` require Administrator PowerShell. All offline commands and all live snapshots, `inspect`, `type`, `rva`, `eval`, `ue`, `action`, `gpuprobe`, `probe`, `nprobe`, `alloc`, `bench`, `smoke`, and frametime `capture` run non-elevated.
- `il2cpp`: Auto-discovered `BepInEx\interop\MethodAddressToToken.db` and optional RE workspace `methods.tsv`.
- `caps --summary`: Exact list of mounted snapshots (17 built-in + any `TelemetryBus` external snapshots), actions (27 built-in + external), mutators, probe presets, and `TelemetryBus` contributors.

### Built-In On-Demand CLI Help & SPT 5.0 RE Shortcuts

```powershell
.\telem.exe --help                          # Overview of all offline & live commands
.\telem.exe help <command>                  # Detailed usage, flags, and PS 5.1 examples
.\telem.exe help domains                    # All 17 snapshot domains, params, and anomalies
.\telem.exe help actions                    # All 27 live actions with payloads
.\telem.exe type --assemblies               # List all loaded live IL2CPP assemblies + class counts
.\telem.exe type --search HealthController  # Zero-knowledge live IL2CPP class search
.\telem.exe type EFT.Player --filter Update # Live IL2CPP field offsets (0x...), method RVAs & vtable slots
.\telem.exe type '@ue' --no-methods         # Dump IL2CPP layout of the object selected in F7 UnityExplorer
.\telem.exe rva 0x6C2000 0x25F0FA0          # Resolve GameAssembly.dll RVAs (live, with offline fallback)
.\telem.exe inspect '@ue' --summary         # Compact GameObject/Component/Transform summary of F7 selection
.\telem.exe action menu/select_character    # Enter MainMenu from EFT 1.3.5.1 CharacterSelection boot screen
.\telem.exe action il2cpp/dump_type type=EFT.Player method_filter=Update  # Zero-quote key=value syntax
@'
UnityEngine.Time.frameCount
'@ | .\telem.exe eval                       # Auto-reads piped stdin (exit code 2 on compile/runtime error)
```

## 3. Hard Operational Rules & Safety Guardrails

1. **Windows PowerShell 5.1 quoting**: PS 5.1 strips unescaped `"` passed to native `.exe` arguments and treats bare `@` as splatting. Quote `@` shorthands (`'@ue'`, `'@camera'`), use `key=value` syntax on `telem action`, or pipe stdin directly (`@' {...} '@ | .\telem.exe action ...` - stdin is read automatically via Win32 `PeekNamedPipe` without hanging idle pipes).
2. **Never run `xperf` without `-quiet`**: `telem.exe` enforces `-quiet` and offline `_NT_SYMBOL_PATH` automatically; `tools/eft_cpu.wprp` includes CoreCLR `Microsoft-Windows-DotNETRuntime` (`0x19` = GC + Loader + JIT) and `DotNETRuntimeRundown` (`0x58` start / `0x98` end-enumeration) events.
3. **Never kill a running game or server you did not start**: Pass `-p:SptDeploy=false` when building `Client/` while EFT is running.
4. **Never permanently mutate user configs**: `core/set_config` defaults to `"persist": false`, `telem.dev on` never writes to disk (even if the user later edits another F12 setting), and `BenchRunner` restores all mutated state automatically on finish, abort, or disconnect.
5. **Control confounds in A/B benchmarks**: Check `UNITY_EXPLORER_UI_OPEN` (hide UnityExplorer via `F7` or `telem ue ui --hide` before measuring), `GPU_CLOCK_CONFOUND` (>8% clock drift), `SCREEN_CHANGE_CONFOUND`, `BOT_DRIFT_CONFOUND`, and `PHYSICS_SIM_DRIFT`. Run `.\telem.exe bench --validate <preset>` first (`unity_shadows_ab.json` works with zero mod dependencies).
6. **24/7 player-safe defaults & privacy**: `Enable HTTP Control Plane`, `Enable Remote Control`, `Enable Live C# Eval`, `Auto Save Freeze Dumps`, and `Enable Post-Raid Static Leak Scan` all default to `false`. `PrivacyScrubber` redacts PII, paths, `user/profiles/<24-hex>.json`, tokens, and remote hosts across every `.zip` artifact while preserving loopback and `sp-tushonka.com`.
7. **SPT 5.0 patching discipline**: All dynamic patches use `SPTushonka.Reflection.Patching.ModulePatch` (`0` `SPT0014` warnings) and guard against `[SharedBodyAttribute]` and zero-direct-call `[InlinedIntoAttribute]` methods.

## 4. What Lives Inside Every Capture / Replay `.zip`

Every `F10` replay `.zip`, `telem capture`, `CrashReport-*.zip`, or `telem harvest` folder uses one unified layout (`CaptureHandle` reads directories, `.zip` archives, raw logs, bare names, and `latest[~N]` seamlessly):

- **`SUMMARY.md`** & **`REPORT.html`**: Self-contained offline summary and interactive HTML dashboard including `IL2CPP Runtime / Patch Health` (`ModulePatch.Missing`, `SharedBodyGuard` skips, `[InlinedInto]` targets, `Boehm` vs `CoreCLR` heap, `Il2CppObjectPool`, `ClassInjector`), Unity 6 `SetPass` fallback when `DrawCalls == -1`, Findings, Session Delta, Subsystem Suspects, and Top Real Errors.
- **`frames.csv`**: 70-column QPC-aligned per-frame table (Unity 6 `PlayerLoop` stages, Boehm + CoreCLR GC tracking, `SetPass`/`ShadowCasters`/`SkinnedMeshes`, per-camera timings, DXGI VRAM, NVML GPU clock/util/temp/throttle).
- **`session_heartbeat.csv`**: 19-column, 1-hour 10-second rolling session log (360 rows, ~32 KB) including SPT 5.0 additive `coreclr_heap_mb` and `il2cpp_pool_live` (backwards-compatible with legacy 17-column 4.1 CSVs).
- **`events.jsonl`** & **`status.json`**: QPC-stamped discrete events, hardware/OS/EFT/SPT 5.0 state, and `SessionDeltaSummary`.
- **`snapshots/*.json`**: All 17 built-in domains (`mods`, `configs`, `player_state`, `il2cpp`, `ue`, `shadows`, `scene`, `mipstreaming`, `culling`, `memory`, `bots`, `harmony`, `leaks`, `errors`, `hangs`, `session_raids`, `ui`) plus `ext_<name>.json` for every `TelemetryBus`-registered external snapshot.
- **`logs/`**: Head+tail spam-collapsed `LogOutput.log`, `Player.log`, `Player-prev.log`, SPT 5.0 **`tushonka.log` & `tushonka.fault.*.log`** (queryable via `telem logs <cap> --file tushonka`), `logs/eft/log_*/*`, and `logs/server/spt*.log`.
- **`crash_raw.json`**: Native crash dump from `OdtHangWatch.dll` (symbolized offline via `MethodAddressToToken.db` + `System.Reflection.Metadata` / `methods.tsv` + `dbghelp.dll` + `Iced` x64 disasm + Display Event `4101` TDR).

## 5. All 17 Snapshot Domains Explained In Depth

Read any domain live (`telem snap <domain> [--param k=v]`) or offline (`telem snap <domain> --from <cap> [--summary]`). Multiple comma-separated domains can be queried in one call (`telem snap mods,il2cpp,errors,memory,scene --summary`).

1. **`mods`** (`CoreDomain` | params: none): Loaded BepInEx 6 plugins (`guid`, `name`, `assembly_name`, `version`, `product_version`, `file_version`, `location`, `config_count`, `has_instance`, `enabled`), `patchers`, extra plugin DLLs, root graphics DLLs, `native_hooks` (root proxy DLLs + loaded overlays like ReShade/RTSS/Discord/SpecialK/OBS), and `install_hygiene` (OneDrive, Program Files, non-ASCII path, duplicate DLLs, low free disk). Anomalies: `DUPLICATE_PLUGIN_DLL`, `INSTALL_HYGIENE_*`.
2. **`configs`** (`CoreDomain` | params: `guid`, `section`, `changed_only=true`): Full BepInEx `ConfigEntry` dump across all loaded plugins. Use to discover exact `bepinex:<guid>:<section>:<key>` mutators or audit player overrides (`telem configs <cap> --changed-only`).
3. **`player_state`** (`CoreDomain` / `ReplaySnapshotBundler` | params: none): Live player posture, movement state, active weapon/optic/ADS state, indoor flag, health/hydration/energy, and world coordinates.
4. **`il2cpp`** (`Il2CppDiagDomain` | params: none): SPT 5.0 runtime health covering Boehm GC vs CoreCLR `.NET 10` GC heaps/collections, `Il2CppObjectPool` (`s_cache` & `s_displaced` live counts), `ClassInjector` registered type count, `MethodAddressToToken.db` symbolizer status, loaded interop assembly count, `UnityExplorerXDX` detection, registered `TelemetryBus` native code caves, and `tushonka.log` / `tushonka.fault.*.log` inventory.
5. **`ue`** (`UnityExplorerBridgeDomain` | params: none): Soft-coupled `UnityExplorerXDX` state (`available`, overlay `show_menu`, open `inspector_tabs[]`, `active_inspector_index`, `MouseInspector` state, `HookList` entries, `ConsoleController` REPL readiness, and `eval_triple_gate` flags).
6. **`shadows`** (`RenderStackDomain` | params: `fast=true`, `include_inactive_lights=true`): Active sun/moon `Light` (`RenderStack` `PbrSky` preferred, `TOD_Sky` fallback), Unity `QualitySettings` shadows/cascades/distance, `RenderStack.DistantShadows` + legacy `DistantShadow`, `WeatherControllerRs`/`Mono` cloud density (`>= 0.4` disables sun shadows), and 32-layer shadow caster census with distance buckets and top shaders.
7. **`scene`** (`RenderStackDomain` | params: `fast=true`): Active Unity `Camera` inventory (`owner_mod_guid`, depth, cullingMask, farClipPlane, `temporal_state`), EFT 1.3.5.1 **`RenderStackStructure.Core.RenderStack`** pipelines (`CameraRenderer` passes, `IFeatureRenderer`, `IImageEffect`, `IAntialiasing`, `IUpscaler` including DLSS/FSR, `RenderStackVolumeSystem` volumes/errors), O(1) culling + `HiZGpuCulling` summary, reflection probes, and `RenderTexture` duplicate-group census. Anomalies: `DUPLICATE_RENDER_TEXTURES`, `RENDERSTACK_VOLUME_ERRORS`.
8. **`mipstreaming`** (`MipStreamingDomain` | params: `top`, `include_all_1p=true`, `fast=true`): Unity 6 streaming budget/VRAM, DXGI VRAM, 120-slot 2 Hz rolling upload ring (`upload_rate_10s_per_sec`, `upload_rate_60s_per_sec`), `dormant_nonstream_mb`, `budget_minus_desired_mb`, 1P weapon/hands mip sharpness audit (using `Material.GetTexturePropertyNameIDs(Il2CppSystem.Collections.Generic.List<int>)`), world `Texture2D` census, `GraphicsSettingsController.IsMipStreamingEnabled`, and `TextureQuadTree` bounds/worker health.
9. **`culling`** (`CullingDiagDomain` | params: `top`, `fast=true`): `PerfectCullingCrossSceneSampler` active cell/groups/snap rays (via non-blocking `Il2CppSystem.Threading.Monitor.TryEnter`), `ScreenDistanceSwitcher` proxy audit, `LODGroup` + `GPUInstancer` LOD bias parity, `DisablerCullingObject` indoor/lock audit, and EFT 1.3.5.1 **`HiZGpuCulling`** state.
10. **`memory`** (`MemoryDiagDomain` | params: `top`): Win32 private/working-set/commit RAM, Boehm & CoreCLR heaps + GC mode, DXGI local/budget/non-local VRAM spillover, `AssetBundle` top prefix census, EFT `ObjectsFactory` pools + `DependencyGraph` (`stale_cross_raid_total`, `zombie_total`), `PhysicsExtensions` + active `Cloth` census, `EnvironmentManagerBase` trigger groups, and `ModContributors`.
11. **`bots`** (`BotsDomain` | params: none): Active bot count (`BotsList._internalStorage`), spawner queue, per-bot brain/layer/animator/frustum visibility, active ragdolls (spinning ragdoll / floating weapon detection), recent deaths ring (`OnPlayerDeadStatic`), `LookSensor.HeadPoint` staleness, and `ObservedPlayerView` fallback.
12. **`harmony`** (`HarmonyAuditDomain` | params: `collisions_only=true`, `all=true`, `include_targets=true`): Multi-mod same-method collisions, `all_targets`, `same_type_overlaps`, 18-subsystem Suspects matrix, native `GameAssembly.dll+0xRVA` per patched method, live `ModulePatch.Missing`, live `SharedBodyGuard` active guards and skipped calls, `[InlinedInto]` warnings, and `IL2CPPChainloader` dependency errors.
13. **`leaks`** (`LeakWatchdogDomain` | params: `now=true`, `resources=true`): Slim SPT 5.0 static leak scanner inspecting CoreCLR plugin static fields for retained `Il2CppObjectBase` raid wrappers (`Player`, `BotOwner`, `GameWorld`, destroyed `UnityEngine.Object` handles) plus post-Gen2-GC `Il2CppObjectPool` live wrapper growth, `AssetBundle`, `RenderTexture`, and Unity resource deltas. Off by default on raid exit; trigger on demand with `--param now=true --param resources=true`.
14. **`errors`** (`ErrorWatchdogDomain` | params: none): Deduplicated Unity and BepInEx exceptions with `ModOwnership` attribution, depth <= 1 `throwing_frame_patchers` vs depth >= 2 `ancestor_dmd_patchers`, `COROUTINE_KILLED` detection, `is_noise` tagging, `FirstChanceException` rate/samples, `UnobservedTaskException`, and passive `GarbageCollector.GCMode` flip polling.
15. **`hangs`** (`Plugin` / `HangWatchdog` | params: none): Native `OdtHangWatch.dll` recovered hitches (`>= 250 ms`), gameplay freezes (`>= 2,000 ms`), loading stalls, and low-FPS bursts (`>= 50 ms` for `>= 3 s`) with live IL2CPP + native stack resolution, `mod_cpu_summary`, and `blackbox.bin` status.
16. **`session_raids`** (`Plugin` / `SessionRaidLedger` | params: none): Cross-raid progression table (`load_sec`, `exfil_unload_sec`, private RAM, Boehm/CoreCLR heaps, non-streaming textures, AssetBundles, `ObjectsFactory` pools, DXGI VRAM, mip uploads).
17. **`ui`** (`UiDiagDomain` | params: none): Passive zero-hook root Unity `Canvas` inventory (`owner_mod_guid`, child `Graphic` count) and `Canvas.willRenderCanvasesField` subscriber count.

## 6. All 27 Live Actions, Mutators & 5 Time-Boxed Runners

All live actions require `Enable HTTP Control Plane` + `Enable Remote Control` (or `telem.dev on` in `~` console). Use `telem action <domain>/<verb> key=value ...` or pipe JSON stdin (`@' {...} '@ | telem action <domain>/<verb>`).

| Action | Example Payload / Args | Purpose |
|---|---|---|
| `core/set_config` | `guid=... section=... key=... value=true persist=false` | Update any BepInEx `ConfigEntry` live (default `persist=false`) |
| `core/mutator` | `target=eft:Bots.PauseAI` / `target=mymod:fast_path value=false` | Read or update any registered mutator live (`bepinex:*`, `unity:*`, `eft:*`, or `TelemetryBus`) |
| `core/inspect` | `{"op":"find_objects"\|"get_member"\|"set_member"}` or `{"queries":[...]}` | Live Unity/C# inspector (up to 64 batched queries; CLI shortcut: `telem inspect`) |
| `core/screenshot` | `path=shot.png super_size=1` | Capture viewport PNG (confined to `captures/`) |
| `core/modprofiler` | `headless=true` | Toggle ModProfiler headless mode if present |
| `weather/set` | `cloud_density=-1.0 fog=0 rain=0 hour=12` | Override EFT weather immediately (`WeatherControllerRs` or `Mono`) |
| `weather/lock` | `locked=true` | Lock/unlock weather against dynamic drift |
| `raid/pose` | `save=spot1` / `load=spot1` / `action=list` | Save, load, or list deterministic player position & camera poses |
| `raid/freeze_cam` | `enabled=true` | Freeze/unfreeze player input (`ModulePatch` on `InputManager`) |
| `raid/ads` | `aiming=true aim_index=0` | Toggle ADS / optic aiming state |
| `menu/state` | `{}` | Query current screen, raid state, Hideout state, and profile |
| `menu/select_character` | `mode=Pve` | Select character slot on EFT 1.3.5.1 `CharacterSelection` screen to enter `MainMenu` |
| `menu/start_raid` | `location=factory4_day bot_amount=Low fika_host=false` | Start offline raid from `MainMenu` or `HideoutGame` (pass `fika_host=true` under FIKA) |
| `menu/leave_raid` | `exit_status=Survived force_disconnect_peers=false` | Exit current raid cleanly (`Survived`, `Killed`, `Runner`, `MissingInAction`, `Left`) |
| `bots/pause_ai` | `paused=true` | Pause/resume bot AI ticks via `ModulePatch` without despawning bots |
| `bots/clear` | `force_desync=false` | Despawn active bots in raid (guarded while FIKA peers are connected unless `force_desync=true`) |
| `bots/spawn` | `count=5 role=assault difficulty=normal` | Request additional bot spawns in raid |
| `watchdogs/clear_errors` | `{}` | Reset accumulated error buckets in `ErrorWatchdogDomain` |
| `debug/hang` | `ms=2500 mode=managed` | Inject synthetic main-thread stall to verify `OdtHangWatch` |
| `debug/burst` | `samples=20 interval_ms=30` | Trigger on-demand `OdtHangWatch` stack-sampling burst |
| `il2cpp/resolve_rva` | `rva=0x6C2000 signature=true` | Resolve `GameAssembly.dll` RVAs/VAs live (CLI shortcut: `telem rva`) |
| `il2cpp/dump_type` | `type=EFT.Player method_filter=Update` | Dump live `Il2CppClass*`, instance size, enum values, field offsets `0x...`, method RVAs & vtable slots (`telem type`) |
| `il2cpp/list_types` | `query=HealthController assembly=Assembly-CSharp` | Browse or search all loaded live IL2CPP assemblies and classes (`telem type --assemblies` / `--search` / `--list`) |
| `ue/eval` | `code="UnityEngine.Time.frameCount"` | **[TRIPLE-GATED]** Run C# 5 expression/statement via `UnityExplorerXDX` REPL (`telem eval`) |
| `ue/inspect` | `type=@camera show_ui=true` | Open live object or shorthand in `UnityExplorerXDX` Inspector (`telem ue inspect`) |
| `ue/hooks` | `op=list` / `op=toggle index=0` / `op=delete index=0` | Manage `UnityExplorerXDX` `HookList` entries (`telem ue hooks`) |
| `ue/ui` | `show=false mouse_inspect=stop` | Show/hide `UnityExplorerXDX` overlay or toggle `MouseInspector` (`telem ue ui`) |

### Mutator Namespaces & Time-Boxed Profilers

- **Mutators**: `bepinex:<guid>:<section>:<key>`, `unity:QualitySettings.<prop>`, `eft:SunLight.<prop>`, `eft:DistantShadow.enabled`, `eft:Weather.<CloudDensity|Fog|Rain|WindMagnitude|Hour>`, `eft:Bots.PauseAI`, plus any `TelemetryBus.RegisterMutator(...)` external prefix.
- **`GpuProbeRunner` (`telem gpuprobe`)**: 4-frame non-stalling D3D11 GPU timestamp ring + RenderThread QPC timing + `ID3D11DeviceContext` vtable counters + `ComputeBuffer`/`CommandBuffer.DispatchCompute` caller attribution (breaks down every `[rs]` `RenderStack` pass).
- **`SurgicalProbeRunner` (`telem probe`)**: Time-boxed `ModulePatch` method profiler with `SharedBody`/`[InlinedInto]` (`DirectCalls == 0`) guards, native RVA deduplication, and `OdtHang_CaptureBacktrace` native caller unwind. Presets: `mods`, `bot_update`, `physics_casts`, `shadow_hooks`.
- **`NativeProbeRunner` (`telem nprobe`)**: Triple-gated time-boxed (0.25-15 s) native x64 counter/histogram probe (up to 8 concurrent sites, stop-the-world W^X RX trampolines, per-TID splits, 24-bucket signed/exact/log2 histograms, top-16 values or auto-symbolized `retaddr` callers) plus read-only SEH-free `nprobe peek` via `ReadProcessMemory`.
- **`AllocProfilerRunner` (`telem alloc`)**: Time-boxed zero-native-DLL CoreCLR `.NET 10` `EventListener` (`GCAllocationTick`/`GCStart`/`ExceptionThrown`) + Boehm GC & `Il2CppObjectPool` delta profiler.
- **`BenchRunner` (`telem bench`)**: Flanking-baseline interleaved A/B sweeps (`Base_0 -> Test_0 -> Base_1`), `camera_pan`, paired `capture_screenshots`, `UNITY_EXPLORER_UI_OPEN` & `GPU_CLOCK_CONFOUND` guards, guaranteed rollback. Built-in presets: `unity_shadows_ab.json`, `sun_shadows.json`, `bots_pause_ab.json`.

## 7. Quick Decision Tree ("Symptom / Task -> First Commands")

| Symptom / Task | First Commands to Run |
|---|---|
| Player sent a `.zip` or folder of `.zip`s | `telem report <zip> --html` (or `telem triage <dir> --html`), then inspect Findings, IL2CPP Patch Health, Session Delta, Subsystem Suspects, and Top Real Errors |
| Hard crash, early-boot crash, or GPU TDR | `telem crash <CrashReport.zip\|crash_raw.json> --html` + `telem logs <zip> --file tushonka` + `telem logs <zip> --file Player-prev` |
| Stutters, hitches, or periodic waves | `telem explain <cap> --top 5` -> `telem timeline <cap> --last-sec 20` -> if ETW present: `telem waits <cap> --tid main` and `telem butterfly <cap>` |
| Live IL2CPP field offset, RVA, or object check | `telem type EFT.Player --filter <name>`, `telem rva 0x...`, `telem inspect '@ue' --summary`, or `@' ... '@ \| telem eval` |
| `RenderStack` / shader / `ComputeBuffer` perf | `telem gpuprobe --duration 4 --camera "FPS Camera"` + `telem snap scene` + `telem bench` with `camera_pan` & `capture_screenshots` |
| Multi-raid RAM, Boehm/CoreCLR, pool, or mip leak | `telem snap memory,il2cpp,mipstreaming,session_raids --from <cap> --summary` + `telem alloc --duration 8` + post-raid `telem snap leaks --param now=true --param resources=true` |
| Bot AI CPU lag or ragdoll bugs | `telem snap bots` -> `telem bench --preset bots_pause_ab.json` -> `telem probe bot_update --duration 5` -> `telem probe physics_casts --duration 5` |
| Before/after mod optimization proof | `telem ue ui --hide` -> `telem bench --validate <preset>` -> `telem bench --preset <preset>` -> `telem diff latest~1 latest` |

## 8. Building & Testing SPT-Telemetry From Source

```powershell
# Build Preloader and Client plugin (pass -p:SptDeploy=false while EFT is running!)
dotnet build Preloader\Telemetry.Preloader.csproj -c Debug -p:SptDeploy=false
dotnet build Client\Telemetry.Client.csproj -c Debug -p:SptDeploy=false

# Publish self-contained NativeAOT telem.exe (requires VS devshell; auto-copies to repo & workspace roots)
devshell; dotnet publish Host\Telem.Cli.csproj -c Release -r win-x64

# Rebuild native DLL (OdtHangWatch.dll) via MSYS2 UCRT64 gcc (-O2 -Wall -Wextra -Werror, zero msvcrt.dll)
& 'C:\Program Files\Git\bin\bash.exe' Native/build.sh

# Static IL2CPP safety audit (0 errors, 0 warnings, 0 ConfirmedTrap; requires spt-il2cpp-doctor)
spt-il2cpp-doctor scan Client\bin\Debug\net10.0\ODT-Telemetry.dll --spt-dir C:\Games\SPT5 --fail-on warn

# Run full offline C# + Shared + Host + PrivacyScrubber + NativeAOT test suite
dotnet run --project Tests\Telemetry.Tests\Telemetry.Tests.csproj

# Package release ZIP -> dist/SPT-Telemetry-<version>.zip
devshell; pwsh -NoProfile -File tools\package.ps1
```

Additional references: [skills/spt-telemetry/SKILL.md](skills/spt-telemetry/SKILL.md), [docs/WORKFLOWS.md](docs/WORKFLOWS.md), [docs/MOD_INTEGRATION.md](docs/MOD_INTEGRATION.md), [docs/HTTP_API.md](docs/HTTP_API.md), [docs/DATA_SCHEMA.md](docs/DATA_SCHEMA.md), [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md), and [docs/PLAYER_BUG_REPORT_MODE.md](docs/PLAYER_BUG_REPORT_MODE.md).
