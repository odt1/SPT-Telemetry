# HTTP Control Plane API (`127.0.0.1:7777`, v3.0)

`ODT-Telemetry.dll` embeds an opt-in, loopback-only HTTP/JSON control plane on `http://127.0.0.1:7777` (configurable via BepInEx `Control Plane -> Listen Port`, or `--port` / `TELEM_PORT` on `telem.exe`). The standalone CLI `telem.exe` wraps every endpoint, and any external script or tool can call the API directly.

## Opt-In Security Switches, Triple-Gating, & CSRF Hardening

All three control-plane toggles under BepInEx **`F12` -> Control Plane** default to **`false`** so end users run with zero open local ports, zero remote control, and zero code-eval exposure. All three toggle live without restarting EFT:

- **`Enable HTTP Control Plane`** (default `false`): Starts/stops the `127.0.0.1:<Listen Port>` listener (with `-telem-port=<port>` CLI override, headless defaulting to `7779` so the game client keeps `7777`, and automatic port stepping skipping `7778`) and enables `Shift+F10`. Alone, it permits read/observation/capture endpoints (`GET /status`, `GET /capabilities`, `GET /snapshot/*`, `GET /*/status`, `POST /capture/*`, `POST /jit/resolve`, `POST /il2cpp/resolve`, `POST /etw/marker`, and safe stop endpoints `/bench/abort`, `/alloc/stop`, `/gpuprobe/stop`, `/nprobe/stop`).
- **`Enable Remote Control`** (default `false`): Enables `POST /action/*`, `POST /bench/run`, `POST /probe/run`, `POST /gpuprobe/run`, `POST /alloc/run`, `POST /nprobe/peek`, and `Ctrl+F10`. Requests while disabled return HTTP `403` (`"code": "remote_control_disabled"`). Turning it off live immediately aborts active runners and restores camera freeze, weather lock, and bot AI pause overrides.
- **`Enable Live C# Eval`** (default `false`, **triple-gated**): `POST /action/ue/eval` and `POST /nprobe/run` require **all three** gates (`Enable HTTP Control Plane` + `Enable Remote Control` + `Enable Live C# Eval`) or an active in-memory `telem.dev on` session, returning HTTP `403` otherwise. Read-only `POST /nprobe/peek` requires `Enable Remote Control` (or `telem.dev on`).
- **In-memory dev shortcut (`~` console `telem.dev on` / `telem.dev off`)**: Sets an isolated in-memory `DevSessionOverride` flag without modifying any `ConfigEntry<bool>.Value`, so saving unrelated `F12` settings can never persist dev flags to `com.odt.telemetry.cfg`.
- **CSRF & origin hardening**: Both `LoopbackServer` (`:7777`) and `telem.exe watch` (`:7778`) reject non-loopback `Host` headers, any `Origin` header, `Sec-Fetch-Site != none`, non-loopback `Referer`, `OPTIONS` preflights, and non-`application/json` `POST` bodies.

## Response Envelope

Every HTTP response returns `application/json; charset=utf-8` wrapped in a consistent envelope:

```json
{
  "ok": true,
  "qpc_ticks": 3415894503924,
  "qpc_freq": 10000000,
  "data": { ... },
  "error": null
}
```

> **PowerShell 5.1 tip**: Use `key=value` shorthand (`.\telem.exe action raid/pose save=spot1`) or pipe JSON via stdin (`@' {...} '@ | .\telem.exe action <domain>/<verb>`), because PS 5.1 strips unescaped `"` passed to native binaries.

## Core HTTP Endpoints

| Method & Path | CLI Equivalent | Gate | Purpose |
|---|---|---|---|
| `GET /status` | `.\telem.exe status` | HTTP | Live PID, `main_tid`, version, runtime (`IL2CPP + CoreCLR .NET 10`), `control_plane` (including `dev_session_override`), screen, `in_raid`, map, profile, rolling FPS/p50/p95, Boehm + CoreCLR GC & `Il2CppObjectPool`, pose, weather/shadows, bots, `hang_watchdog`, active runner states |
| `GET /capabilities` | `.\telem.exe caps [--summary]` | HTTP | Lists `remote_control_enabled`, all mounted domains, snapshots, actions, mutator prefixes, probe presets, and `TelemetryBus` registrations |
| `GET /snapshot/<domain>` | `.\telem.exe snap <d1,d2,...> [--summary] [--param k=v]` | HTTP | Runs main-thread diagnostic snapshot(s) (built-in + `TelemetryBus` external snapshots) |
| `POST /action/<domain>/<verb>` | `.\telem.exe action <domain>/<verb> [key=value]` | Remote Control | Executes a live control action (`403` when disabled; `ue/eval` requires triple-gate) |
| `POST /capture/start` / `stop` | `.\telem.exe capture` | HTTP | Starts/stops an in-game QPC-aligned capture and writes `frames.csv` asynchronously |
| `POST /capture/flush` | `.\telem.exe flush` | HTTP | Flushes trailing ring + `session_heartbeat.csv` + live snapshots + `SUMMARY.md` + `REPORT.html` + scrubbed logs + `.zip` |
| `POST /bench/run` / `GET /bench/status` / `POST /bench/abort` | `.\telem.exe bench` | Remote Control (`abort`: HTTP) | Runs, polls, or aborts a bracketed A/B sweep (`409` if `gpuprobe`/`probe`/`alloc`/`nprobe` is active) |
| `POST /probe/run` / `GET /probe/status` | `.\telem.exe probe` | Remote Control | Attaches time-boxed surgical `ModulePatch` method profiler |
| `POST /nprobe/peek` | `.\telem.exe nprobe peek` | Remote Control | SEH-free, read-only live memory peek via `ReadProcessMemory` with optional pointer-chain traversal and x64 prologue length preview |
| `POST /nprobe/run` / `GET /nprobe/status` / `POST /nprobe/stop` | `.\telem.exe nprobe` | Triple-gate (`stop`/`status`: HTTP) | Time-boxed (0.25-15 s) native x64 counter/histogram probe (up to 8 concurrent sites, stop-the-world RX trampolines, per-TID splits, 24-bucket signed/exact/log2 histograms, top-16 exact values or auto-symbolized `retaddr` callers) |
| `POST /gpuprobe/run` / `GET /gpuprobe/status` / `POST /gpuprobe/stop` | `.\telem.exe gpuprobe` | Remote Control (`stop`: HTTP) | Time-boxed 4-frame D3D11 GPU timestamp + RenderThread QPC + `ID3D11DeviceContext` vtable + `ComputeBuffer` caller probe |
| `POST /alloc/run` / `GET /alloc/status` / `POST /alloc/stop` | `.\telem.exe alloc` | Remote Control (`stop`: HTTP) | Time-boxed CoreCLR `.NET 10` `EventListener` + Boehm GC & `Il2CppObjectPool` allocation profiler |
| `POST /jit/resolve` / `POST /il2cpp/resolve` | (automatic in ETW) | HTTP | Resolves raw hex or integer addresses live into `IL2CPP` (`MethodAddressToToken.db`), `NativeCave!`, or `DynamicCode!` |
| `POST /etw/marker` | (internal) | HTTP | Emits a custom `ODT-SPT-Telemetry` ETW + `EventBus` marker |

## All 17 Built-In Snapshot Domains (`GET /snapshot/<domain>`)

| Domain | Query Params | Returned Data |
|---|---|---|
| `mods` | *(none)* | Loaded BepInEx 6 plugins (`guid`, `name`, `assembly_name`, `version`, `product_version`, `file_version`, `location`, `config_count`, `has_instance`, `enabled`), `patchers`, extra plugin DLLs, root graphics DLLs, `native_hooks`, and `install_hygiene` |
| `configs` | `guid`, `section`, `changed_only=true` | Full BepInEx `ConfigEntry` dump (`entries[]` with `guid`, `plugin_name`, `section`, `key`, `value`, `default_value`, `is_default`) |
| `player_state` | *(none)* | Live player posture, movement, active weapon/optic/ADS, health/hydration, indoor flag, and world coordinates |
| `il2cpp` | *(none)* | Boehm GC vs CoreCLR `.NET 10` GC heaps/collections, `Il2CppObjectPool` live/displaced wrapper counts, `ClassInjector` count, `MethodAddressToToken.db` symbolizer status, loaded interop assembly count, `UnityExplorerXDX` version, `TelemetryBus` caves, and `tushonka.log` / `tushonka.fault.*.log` |
| `ue` | *(none)* | `UnityExplorerXDX` availability, overlay visibility (`show_menu`), open Inspector tabs, `MouseInspector` mode, `HookList`, `ConsoleController` REPL readiness, and `eval_triple_gate` flags |
| `shadows` | `fast=true`, `include_inactive_lights=true` | Active sun/moon `Light` (`PbrSky` preferred, `TOD_Sky` fallback), `QualitySettings` shadows/cascades/distance, `RenderStack.DistantShadows` + legacy `DistantShadow`, weather cloud density, and 32-layer shadow caster census |
| `scene` | `fast=true` | Active Unity `Camera` list (`owner_mod_guid`, `temporal_state`), EFT 1.3.5.1 **`RenderStack`** pipelines (`CameraRenderer`, `IFeatureRenderer`, `IImageEffect`, `IAntialiasing`, `IUpscaler`, `RenderStackVolumeSystem`), `HiZGpuCulling` summary, reflection probes, and `RenderTexture` duplicate-group census |
| `mipstreaming` | `top=15`, `include_all_1p=true`, `fast=true` | Unity 6 mipmap streaming budget/VRAM, DXGI VRAM, 120-slot 2 Hz upload ring (`upload_rate_10s_per_sec`, `upload_rate_60s_per_sec`), `dormant_nonstream_mb`, `budget_minus_desired_mb`, 1P weapon/hands mip audit, world `Texture2D` census, and `TextureQuadTree` |
| `culling` | `top=20`, `fast=false` | `PerfectCullingCrossSceneSampler` (non-blocking `Monitor.TryEnter`), `ScreenDistanceSwitcher`, `LODGroup`/`GPUInstancer` LOD bias parity, `DisablerCullingObject` indoor/lock audit, and **`HiZGpuCulling`** state |
| `memory` | `top=25` | Win32 private/working-set/commit RAM, Boehm + CoreCLR GC, DXGI local/non-local VRAM spillover, `AssetBundle` top prefixes, `ObjectsFactory` pools + `DependencyGraph` (stale/zombie), `PhysicsExtensions` rigidbodies/simulation + active `Cloth`, `EnvironmentManagerBase`, and `ModContributors` |
| `bots` | *(none)* | Spawner queue, `BotsList._internalStorage` bot counts, per-bot brain/layer/animator/frustum visibility, `active_ragdolls`, `recent_deaths` (`OnPlayerDeadStatic`), `LookSensor.HeadPoint` staleness, and `ObservedPlayerView` fallback |
| `harmony` | `collisions_only=true`, `all=true`, `include_targets=true` | Multi-mod collisions, `all_targets`, `same_type_overlaps`, 18-subsystem Suspects matrix, native `GameAssembly.dll+0xRVA`, `ModulePatch.Missing`, live `SharedBodyGuard` guards & skipped calls, `[InlinedInto]` warnings, and `IL2CPPChainloader` dependency errors |
| `leaks` | `now=true`, `resources=true` | CoreCLR plugin static-field scan for retained `Il2CppObjectBase` raid wrappers (`Player`, `BotOwner`, `GameWorld`, destroyed `UnityEngine.Object`), post-Gen2-GC `Il2CppObjectPool` live delta, and Unity resource counts |
| `errors` | *(none)* | Deduplicated Unity and BepInEx errors with `ModOwnership` attribution, depth <= 1 `throwing_frame_patchers` vs depth >= 2 `ancestor_dmd_patchers`, `COROUTINE_KILLED`, `is_noise`, `FirstChanceException` total/rate/samples, `UnobservedTaskException`, and passive `GCMode` flips |
| `hangs` | *(none)* | Native `OdtHangWatch.dll` freeze/hitch/low-FPS-burst stacks with live IL2CPP + native symbol resolution, `mod_cpu_summary`, and `blackbox.bin` status |
| `session_raids` | *(none)* | Cross-raid ledger (`load_sec`, `exfil_unload_sec`, private RAM, Boehm/CoreCLR heaps, DXGI VRAM, AssetBundles, `ObjectsFactory` pools, mip uploads) |
| `ui` | *(none)* | Passive zero-hook root `Canvas` inventory (`owner_mod_guid`, child `Graphic` count) and `Canvas.willRenderCanvasesField` subscriber count |

## Batched IL2CPP `core/inspect` (`LiveInspector.cs`)

`POST /action/core/inspect` (wrapped by `.\telem.exe inspect`) supports single-query mode and batched `queries[]` (up to 64 in one main-thread round-trip):

- **SPT 5.0 root shorthands**: `@ue` (active `UnityExplorerXDX` Inspector tab), `@ue[N]` (tab index `N`), `@camera` (main gameplay camera), `@optic` (PiP optic camera), `@player` (`GameWorld.MainPlayer`), `@gameworld`, and `@host`.
- **IL2CPP collection & wrapper awareness**: Automatically unwraps `Il2CppObjectBase` to its most-derived runtime wrapper, indexes into both BCL and `Il2CppSystem.Collections.Generic.*` (`List<T>`, `Dictionary<K,V>`, `HashSet<T>`, `Il2CppArrayBase<T>`), distinguishes Unity fake-null (`<destroyed Type>`) from `null`, supports `--summary` / `--filter`, and returns fuzzy `suggestions[]` on typos.

```json
{
  "queries": [
    { "op": "get_member", "type": "@ue", "member": "transform.position" },
    { "op": "get_member", "type": "EFT.GameWorld", "member": "MainPlayer.Location", "include_non_public": true, "max_items": 20 }
  ]
}
```

## All 27 Built-In Control Actions (`POST /action/<domain>/<verb>`)

- **Core**: `core/set_config` (`guid`, `section`, `key`, `value`, `persist=false`), `core/mutator` (`target`, `op`: `get`|`set`, `value`), `core/inspect`, `core/screenshot` (`path`, `super_size`), `core/modprofiler` (`headless`).
- **Weather & Render**: `weather/set` (`cloud_density`, `fog`, `rain`, `wind_magnitude`, `hour`), `weather/lock` (`locked`).
- **Raid Control**: `raid/pose` (`save` | `load` | `action:list`), `raid/freeze_cam` (`enabled`), `raid/ads` (`aiming`, `aim_index`).
- **Menu Automation**: `menu/state` (`{}`), `menu/select_character` (`mode`: `"Pve"` default or `"Regular"`), `menu/start_raid` (`location`, `bot_amount`, `difficulty`, `side`, `time`, `bosses`, `allow_locked`, `fika_host`), `menu/leave_raid` (`exit_status`, `confirm_gear_loss`, `force_disconnect_peers`).
- **Bots**: `bots/pause_ai` (`paused`), `bots/clear` (`force_desync`), `bots/spawn` (`count`, `role`, `difficulty`).
- **Watchdogs & Debug**: `watchdogs/clear_errors` (`{}`), `debug/hang` (`ms`, `mode`), `debug/burst` (`samples`, `interval_ms`).
- **IL2CPP RE**:
  - `il2cpp/resolve_rva`: `{"rva": "0x6C2000", "signature": true}` or `{"addresses": ["0x..."]}`.
  - `il2cpp/dump_type`: `{"type": "EFT.Player", "include_inherited": true, "include_methods": true, "method_filter": "Update", "max_methods": 80}` (also accepts `@ue`, `@camera`, `@player`; includes `enum_values` on enum types).
  - `il2cpp/list_types`: `{"assemblies_only": true}` or `{"query": "HealthController", "assembly": "Assembly-CSharp", "namespace": "EFT", "limit": 80, "refresh": false}`.
- **`UnityExplorerXDX` Bridge**:
  - `ue/eval` (**triple-gated**): `{"code": "UnityEngine.Time.frameCount", "reset": false, "inspect": false, "add_usings": ["EFT"], "max_items": 20}`.
  - `ue/inspect`: `{"type": "@camera", "show_ui": true}` or `{"close_all": true}`.
  - `ue/hooks`: `{"op": "list"}` | `{"op": "toggle", "index": 0}` | `{"op": "delete", "index": 0}`.
  - `ue/ui`: `{"show": false, "mouse_inspect": "world"|"ui"|"stop"}`.

## `ExperimentSpec` (`POST /bench/run`)

Supports `interleave_baselines`, `freeze_cam`, `lock_weather`, `weather`, per-phase `settle_sec`/`measure_sec`, `camera_pan` (`{"enabled": true, "yaw_deg": 45.0, "pitch_deg": 0.0, "ping_pong": true}`), `capture_screenshots`, and mutators (`bepinex:<guid>:<section>:<key>`, `unity:QualitySettings.<prop>`, `eft:SunLight.<prop>`, `eft:DistantShadow.enabled`, `eft:Weather.<prop>`, `eft:Bots.PauseAI`, plus any `TelemetryBus.RegisterMutator` prefix). Always checks `UNITY_EXPLORER_UI_OPEN`, `SCREEN_CHANGE_CONFOUND`, `BOT_DRIFT_CONFOUND`, `PHYSICS_SIM_DRIFT`, and `GPU_CLOCK_CONFOUND`.
