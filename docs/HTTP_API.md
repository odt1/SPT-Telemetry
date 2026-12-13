# HTTP Control Plane API (`127.0.0.1:7777`)

`ODT-Telemetry.dll` includes an opt-in, loopback-only HTTP/JSON server on `http://127.0.0.1:7777` (configurable via BepInEx `Control Plane -> Listen Port`). The self-contained host CLI (`telem.exe` / `telem.ps1`) wraps every endpoint, and any script or agent can also talk to the API directly.

## Opt-In Security Switches & CSRF Hardening

Both control-plane switches under BepInEx **`F12` -> Control Plane** default to **`false`** so regular end users run with zero open local ports and zero remote-control exposure, and both toggle live without restarting the game:

- **`Enable HTTP Control Plane`** (default `false`): Starts or stops the `127.0.0.1:<Listen Port>` listener and enables the `Shift+F10` host deep-capture hotkey. When enabled alone, only read-only/observation endpoints (`GET /status`, `GET /capabilities`, `GET /snapshot/*`, `GET /*/status`, `POST /capture/*`, `POST /jit/resolve`, `POST /etw/marker`, and safe stop endpoints `POST /bench/abort`, `POST /alloc/stop`, `POST /gpuprobe/stop`) are active.
- **`Enable Remote Control`** (default `false`): Enables `POST /action/*`, `POST /bench/run`, `POST /probe/run`, `POST /gpuprobe/run`, `POST /alloc/run`, and the `Ctrl+F10` preset benchmark hotkey. Calling those routes while disabled returns HTTP `403 Forbidden` with `"code": "remote_control_disabled"`. Disabling it live immediately aborts any running benchmark/probe/gpuprobe/alloc/UI capture and restores camera freeze, weather lock, and bot AI pause overrides.

When enabled, both `LoopbackServer` (`:7777`) and `telem.exe watch` (`:7778`) reject non-loopback `Host` headers, any `Origin` header, `Sec-Fetch-Site != none`, non-loopback `Referer`, `OPTIONS` preflights, and non-`application/json` `POST` requests.

## Response Envelope

Every HTTP response returns `application/json; charset=utf-8` wrapped in a consistent envelope (`telem.exe` unwraps `data` automatically):

```json
{
  "ok": true,
  "qpc_ticks": 418923410023,
  "qpc_freq": 10000000,
  "data": { ... },
  "error": null
}
```

> **PowerShell 5.1 tip**: Always pipe JSON payloads via stdin (`@' {...} '@ | .\telem.exe action <domain>/<verb> --file -`) or `--file body.json`, because Windows PowerShell 5.1 strips unescaped `"` passed to native binaries.

## Core Endpoints

| Method & Path | CLI Equivalent | Access | Purpose |
|---|---|---|---|
| `GET /status` | `.\telem.exe status` | HTTP | Live PID, version, `control_plane`, `is_headless`, screen, `in_raid`, map, profile, rolling FPS/p50/p95, GC/heap, pose, weather/shadows, bots, `hang_watchdog`, active capture/bench/probe/gpuprobe |
| `GET /capabilities` | `.\telem.exe caps` | HTTP | Lists `remote_control_enabled`, domains, snapshots, `domain/verb` actions, mutator prefixes, and probe presets |
| `GET /snapshot/<domain>` | `.\telem.exe snap <d1,d2,...> [--summary] [--param k=v]` | HTTP | Runs main-thread diagnostic snapshot(s) |
| `POST /action/<domain>/<verb>` | `.\telem.exe action <domain>/<verb> --file -` | Remote Control | Executes a live control action with a JSON body (`403` when disabled) |
| `POST /capture/start` | `.\telem.exe capture` | HTTP | Starts an in-game capture (`{"tag": "name", "enable_player_loop": true}`) |
| `POST /capture/stop` | (internal) | HTTP | Stops active capture and writes `frames.csv` asynchronously |
| `POST /capture/flush` | `.\telem.exe flush` | HTTP | Flushes trailing ring + `session_heartbeat.csv` + live snapshots + `SUMMARY.md` + `REPORT.html` + debug logs + privacy-scrubbed `.zip` |
| `POST /bench/run` | `.\telem.exe bench --preset <name> \| --file spec.json` | Remote Control | Starts a bracketed A/B benchmark (with optional `camera_pan` and `capture_screenshots`) |
| `GET /bench/status` | (polled by CLI) | HTTP | Current phase index/name, settle vs. measure state, and `last_result` |
| `POST /bench/abort` | (`Ctrl+C` in CLI) | HTTP | Aborts active benchmark cleanly and restores all mutated state |
| `POST /probe/run` | `.\telem.exe probe <preset> --duration 5` | Remote Control | Attaches time-boxed surgical Harmony probe (`mods`, `bot_update`, `physics_casts`, `shadow_hooks`, or custom `ProbeSpec`) |
| `GET /probe/status` | (polled by CLI) | HTTP | Active probe progress or completed `last_result` |
| `POST /gpuprobe/run` | `.\telem.exe gpuprobe --duration 3 [--camera FPS]` | Remote Control | Starts time-boxed per-stage D3D11 GPU timestamp + RenderThread QPC + `ID3D11DeviceContext` vtable + managed `ComputeBuffer` caller probe (`{"duration_sec": 3.0, "track_compute_buffers": true, "hook_d3d_context": true, "camera": "FPS Camera"}`) |
| `GET /gpuprobe/status` | (polled by CLI) | HTTP | Active GPU probe status or completed `last_result` (`GpuProbeResultDto`: `passes[]`, `managed_buffer_callers[]`, `findings[]`, `gpu_clock_median_mhz`) |
| `POST /gpuprobe/stop` | (safe stop) | HTTP | Stops GPU probe immediately, detaches D3D11 vtable hooks and Harmony buffer hooks, and frees query objects |
| `POST /alloc/run` | `.\telem.exe alloc --duration 5` | Remote Control | Attaches time-boxed native Mono BDWGC allocation profiler (`OdtAllocProf.dll`) |
| `GET /alloc/status` / `POST /alloc/stop` | (polled by CLI) | HTTP | Allocation profiler status / clean detach |
| `POST /jit/resolve` | (automatic in ETW) | HTTP | Resolves raw hex addresses while game is alive into `MonoJIT`, `NativeCave`, or `DynamicCode` |
| `POST /etw/marker` | (internal) | HTTP | Emits a custom `ODT-SPT-Telemetry` ETW + `EventBus` marker |

## Snapshot Domains (`GET /snapshot/<domain>`)

| Domain | Query Parameters | Returned Data |
|---|---|---|
| `mods` | *(none)* | Loaded BepInEx plugins (`guid`, `name`, `assembly_name`, `version`, `product_version`, `file_version`, `location`, `config_count`, `has_instance`, `enabled`), `patchers`, `extra_plugin_dlls`, `root_graphics_dlls`, **`native_hooks`** (root proxy DLLs + loaded overlay/hook DLLs in process modules), and **`install_hygiene`** (OneDrive, Program Files, non-ASCII path, duplicate DLLs, low free disk space) |
| `configs` | `guid=<id>`, `section=<name>`, `changed_only=true` | Full BepInEx `ConfigEntry` dump (`entries[]` with `guid`, `plugin_name`, `section`, `key`, `value`, `default_value`, `is_default`) |
| `player_state` | *(none)* | Live player posture, movement state, active weapon/optic, health/hydration, indoor flag, and current world coordinates |
| `shadows` | `fast=true`, `include_inactive_lights=true` | Active sun/moon `Light`, `QualitySettings` shadows/cascades/distance, `TOD_Sky`, `DistantShadow`, and 32-layer shadow caster census |
| `scene` | `fast=true` | Active `Camera` list (with `owner_mod_guid`, **`temporal_state`** jitter/motion-vector/SSAA/DLSS/FSR/TAA flags), `mod_gpu_footprint`, culling summary, post-processing, reflection probes, `RenderTexture` census with **`duplicate_render_textures`** anomaly detection |
| `culling` | `top=20`, `fast=false` | PerfectCulling sampler/groups (non-blocking locks), `ScreenDistanceSwitcher`, `LODGroup`/`GPUInstancer` LOD bias parity, EngineFixes culling state, and **`disabler_culling_audit`** (indoor/lock vs camera position mismatch) |
| `memory` | `top=25` | Managed/native/Win32 memory, DXGI local/non-local VRAM spillover, GC + `RaidGcController`, `AssetBundle` census, **`objects_factory`** pools + **`dependency_graph`** (`stale_cross_raid_total`, `zombie_total`), **`physics_extensions`** + active **`cloth`** census, **`environment_manager`**, **`mod_contributors`**, and EngineFixes 0.30.0 health |
| `mipstreaming` | `top=15`, `include_all_1p=true`, `fast=true` | Unity mipmap streaming budgets/VRAM, DXGI VRAM, **120-slot 2 Hz rolling upload ring** (`upload_rate_10s_per_sec`, `upload_rate_60s_per_sec`), **`dormant_nonstream_mb`**, **`budget_minus_desired_mb`**, EngineFixes adaptive headroom fields, 1P weapon mips, GPU-driven census, and `TextureQuadTree` |
| `bots` | *(none)* | Spawner queue, per-bot brain/layer/animator state, ORBIT **`dormant`** status (cached delegate), **`active_ragdolls`** (spinning/floating weapon checks), **`recent_deaths`** (`OnPlayerDeadStatic` ring), **`LookSensor.HeadPoint`** staleness (`SAIN_VISION_COROUTINE_DEAD`), and FIKA `ObservedPlayerView` fallback |
| `harmony` | `collisions_only=true`, `all=true` | Multi-mod collisions, **`all_targets`** full target->owners map, **`same_type_overlaps`**, **`subsystem_suspects`** (18 named engine subsystems + cached IL API touch scanning), `gshared` hazards, async transpilers, and Chainloader dependency errors |
| `leaks` | `now=true`, `resources=true` | Tracking state, **`high_risk_prepass`** (uncapped Phase 0 scan for `ServerAirDrop` / singletons -> `UNION_CRASH_HAZARD_SERVER_AIRDROP`), budgeted Phase 1/2 plugin scan (`LEAK_SCAN_TRUNCATED`), and Unity resource deltas |
| `errors` | *(none)* | Deduplicated Unity + BepInEx + multiline-deduped EFT NLog errors splitting depth<=1 **`throwing_frame_patchers`** from depth>=2 **`ancestor_dmd_patchers`**, head-10/tail-6 stack truncation, `UnityEngine (native)` attribution, `is_noise`, `kills_coroutine`, **`first_chance_exception_total`** / rate / attributed samples, `UnobservedTaskException`, `GCMode` flips, and `PlayerLoop` replacements |
| `hangs` | *(none)* | Native `OdtHangWatch.dll` freeze/hitch/low-FPS-burst stacks with live JIT symbols, `mod_cpu_summary`, and `blackbox.bin` crash watchdog status |
| `session_raids` | *(none)* | Cross-raid ledger (load/unload time, Mono heap, private RAM, DXGI VRAM, bundles, `ObjectsFactory` pools, mip uploads) |
| `ui` | *(none)* | Root `Canvas` inventory (`owner_mod_guid`, `mod_ui_canvases`), `willRenderCanvases` subscribers, and `ui/capture` rebuild hotspots |

## Hardened Batched `core/inspect` (`LiveInspector.cs`)

`POST /action/core/inspect` (and `.\telem.exe inspect <Type.Member ...>`) supports single-query mode OR batched `queries[]` mode:

```json
{
  "queries": [
    {
      "op": "get_member",
      "type": "EFT.GameWorld",
      "member": "MainPlayer.Location",
      "include_non_public": true,
      "max_items": 20
    },
    {
      "op": "get_member",
      "type": "UnityEngine.Camera",
      "member": "farClipPlane",
      "instance_id": 12345,
      "scene": "Lighthouse"
    }
  ]
}
```

Supports bracket indexing (`Items[0].Name`, `Dict[key]`), explicit `<destroyed Type>` reporting for destroyed `UnityEngine.Object` wrappers, `instance_id` / `scene` targeting, `max_items` bounds, and fuzzy `suggestions[]` when a member name does not exist.

## Other Control Actions (`POST /action/<domain>/<verb>`)

- **`core/set_config`**: `{"guid": "...", "section": "...", "key": "...", "value": true, "persist": false}`.
- **`core/screenshot`**: Captures a PNG screenshot (`{"path": "..."}` optional).
- **`core/modprofiler`**: Queries or toggles `com.maschine.ModProfiler` `[Capture] Headless` in memory.
- **`weather/set`** & **`weather/lock`**: Sets or locks `WeatherDebug` parameters (`cloud_density`, `fog`, `rain`, `wind_magnitude`, `hour`).
- **`raid/pose`**, **`raid/freeze_cam`**, **`raid/ads`**: Pose save/load/teleport, input freeze, ADS toggle.
- **`menu/state`**, **`menu/start_raid`** (works from `MainMenu` **and** after visiting Hideout, as `TarkovApplication.LoadMapAndData` unloads `HideoutGame` automatically), **`menu/leave_raid`**.
- **`bots/pause_ai`**, **`bots/clear`**, **`bots/spawn`**.
- **`ui/capture`**, **`watchdogs/clear_errors`**, **`debug/hang`**, **`debug/burst`**.

## `ExperimentSpec` Additions in v2.0 (`POST /bench/run`)

In addition to `interleave_baselines`, `freeze_cam`, `lock_weather`, `weather`, per-phase `settle_sec`/`measure_sec`, and declarative mutators (`bepinex:`, `unity:QualitySettings.`, `eft:SunLight.`, `eft:DistantShadow.`, `eft:Weather.`, `eft:Bots.`):

- **`camera_pan`**: Deterministic camera pan trajectory (`{"yaw_deg": 45.0, "pitch_deg": 0.0, "speed_deg_per_sec": 15.0, "ping_pong": true}`) that starts from the exact same anchor orientation on every measured phase and restores the anchor cleanly afterward (essential for temporal shaders such as `XeGTAO + NRD`, TAA, and DLSS).
- **`capture_screenshots`**: `true` saves paired per-phase PNG screenshots into `<capture_dir>/screenshots/` for side-by-side visual QA.
