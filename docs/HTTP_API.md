# HTTP Control Plane API (`127.0.0.1:7777`)

`ODT-Telemetry.dll` includes an opt-in, loopback-only HTTP/JSON server on `http://127.0.0.1:7777` (configurable via BepInEx `Control Plane -> Listen Port`). The host CLI (`telem.ps1` / `tools/telem/`) wraps every endpoint, and any external script or agent can also talk to the API directly.

## Opt-In Security Switches & CSRF Hardening

Both control-plane switches under BepInEx **`F12` -> Control Plane** default to **`false`** so regular end users run with zero open local ports and zero remote-control exposure, and both toggle live without restarting the game:

- **`Enable HTTP Control Plane`** (default `false`): Starts or stops the `127.0.0.1:<Listen Port>` listener and enables the `Shift+F10` host deep-capture hotkey. When enabled alone, only read-only/observation endpoints (`GET /status`, `GET /capabilities`, `GET /snapshot/*`, `GET /*/status`, `POST /capture/*`, `POST /jit/resolve`, `POST /etw/marker`, and safe stop endpoints `POST /bench/abort`, `POST /alloc/stop`) are active.
- **`Enable Remote Control`** (default `false`): Enables `POST /action/*`, `POST /bench/run`, `POST /probe/run`, `POST /alloc/run`, and the `Ctrl+F10` preset benchmark hotkey. Calling those routes while disabled returns HTTP `403 Forbidden` with `"code": "remote_control_disabled"`. Disabling it live immediately aborts any running benchmark/probe/alloc/UI capture and clears camera freeze, weather lock, and bot AI pause overrides.

When enabled, both `LoopbackServer` (`:7777`) and the host `watch` daemon (`:7778`) enforce loopback-only defense in depth against browser CSRF and DNS rebinding:

- Rejects non-loopback client IPs and non-loopback `Host` headers (`127.0.0.1`, `localhost`, or `[::1]` on the bound port only).
- Rejects any request carrying an `Origin` header, a `Sec-Fetch-Site` value other than `none`, a non-loopback `Referer`, or `OPTIONS` CORS preflights (`403 Forbidden`).
- Rejects `POST` requests carrying a non-`application/json` `Content-Type` or a non-empty body without `Content-Type: application/json` (`415 Unsupported Media Type`).
- Sets `X-Content-Type-Options: nosniff` and `Cache-Control: no-store` on all responses.

## Response Envelope

Every response returns `application/json; charset=utf-8` wrapped in a consistent envelope:

```json
{
  "ok": true,
  "qpc_ticks": 418923410023,
  "qpc_freq": 10000000,
  "data": { ... },
  "error": null
}
```

On HTTP `4xx` / `5xx` errors, `ok` is `false`, `data` is `null`, and `error` contains `{"error": "...", "exception": "..."}`. Request bodies are capped at 4 MB.

> **PowerShell 5.1 tip**: Always pipe JSON payloads via stdin (`@' {...} '@ | .\telem.ps1 action <domain> <verb> --file -`) or use `curl.exe -H "Content-Type: application/json" --data-binary "@-"` instead of inline double-quoted arguments, because Windows PowerShell 5.1 strips unescaped `"` passed to native binaries.

## Core Endpoints

| Method & Path | CLI Equivalent | Access | Purpose |
|---|---|---|---|
| `GET /status` | `.\telem.ps1 status` | HTTP | Live process PID, version, `control_plane` flags, `is_headless`, screen, `in_raid`, map, profile, rolling FPS/p50/p95, GC/heap, pose, weather/shadows, bot counts, `hang_watchdog`, active capture/bench/probe |
| `GET /capabilities` | `.\telem.ps1 caps` | HTTP | Lists `remote_control_enabled`, registered domains, snapshot names, `domain/verb` actions, mutator prefixes, and surgical probe presets |
| `GET /snapshot/<domain>` | `.\telem.ps1 snap <domain> [--param k=v]` | HTTP | Runs a main-thread diagnostic snapshot for `<domain>` |
| `POST /action/<domain>/<verb>` | `.\telem.ps1 action <domain>/<verb> --file -` | Remote Control | Executes a live control action with a JSON body (`403` when disabled; CLI accepts both `<domain> <verb>` and `<domain>/<verb>`) |
| `POST /capture/start` | `.\telem.ps1 capture` | HTTP | Starts an in-game capture (`{"tag": "name", "enable_player_loop": true}`) |
| `POST /capture/stop` | (internal) | HTTP | Stops active capture and writes `frames.csv` asynchronously (`409` if a benchmark is active) |
| `POST /capture/flush` | `.\telem.ps1 flush` | HTTP | Flushes trailing ring history plus live diagnostic snapshots, `SUMMARY.md`, head+tail debug logs, and optional privacy-scrubbed `.zip` archive (`{"seconds": 60, "tag": "replay", "include_diagnostics": true, "include_logs": true, "archive_zip": true, "scrub_zip": true}`) |
| `POST /bench/run` | `.\telem.ps1 bench [--tag name]` | Remote Control | Starts a benchmark from a preset (`{"preset": "sun_shadows.json", "tag": "optional"}`) or an inline `ExperimentSpec` JSON object (`403` when disabled) |
| `GET /bench/status` | (polled by CLI) | HTTP | Current phase index/name, settle vs. measure state, and `last_result` |
| `POST /bench/abort` | (`Ctrl+C` in CLI) | HTTP | Aborts active benchmark cleanly and restores all mutated state (`{"reason": "..."}`) |
| `POST /probe/run` | `.\telem.ps1 probe` | Remote Control | Attaches a time-boxed surgical Harmony probe from preset (`mods`, `bot_update`, `physics_casts`, `shadow_hooks`, e.g. `{"preset": "mods", "duration_sec": 5}`) or custom `ProbeSpec`, returning `methods` plus per-mod `by_mod` rollups (`403` when disabled) |
| `GET /probe/status` | (polled by CLI) | HTTP | Active probe progress or completed `last_result` |
| `POST /alloc/run` | `.\telem.ps1 alloc` | Remote Control | Attaches time-boxed native Mono BDWGC allocation profiler (`OdtAllocProf.dll`) with exact per-type/per-thread bytes and byte-weighted managed stacks (`403` when disabled) |
| `GET /alloc/status` | (polled by CLI) | HTTP | Active allocation profiler progress or completed `last_result` |
| `POST /alloc/stop` | (`Ctrl+C` in CLI) | HTTP | Detaches allocation callback immediately and returns partial report |
| `POST /jit/resolve` | (automatic in ETW) | HTTP | Resolves raw hex addresses while game is alive (`{"addresses": ["0x..."], "signature": false}`) into `MonoJIT`, `NativeCave`, or `DynamicCode` |
| `POST /etw/marker` | (internal) | HTTP | Emits a custom `ODT-SPT-Telemetry` ETW + `EventBus` marker (`{"kind": "...", "detail": "..."}`) |

## Snapshot Domains (`GET /snapshot/<domain>`)

| Domain | Query Parameters | Returned Data |
|---|---|---|
| `mods` | *(none)* | Loaded BepInEx plugins (`guid`, `name`, `assembly_name`, `version`, `product_version`, `file_version`, `location`, `config_count`, `has_instance`, `enabled`), plus `patchers`, `extra_plugin_dlls`, and `root_graphics_dlls` (DXGI/ReShade/SpecialK/DLSS proxy DLLs). Chainloader dependency errors are reported under `harmony`. |
| `configs` | `guid=<id>`, `section=<name>`, `changed_only=true` | Live BepInEx `ConfigEntry` values, defaults, types, and whether each setting differs from default |
| `shadows` | `fast=true`, `include_inactive_lights=true` | Active sun/moon `Light`, `QualitySettings` shadows/cascades/distance, `TOD_Sky` weather/sun altitude, `DistantShadow` state, and full 32-layer + bounding-size-bucket shadow caster census (`fast=true` skips the per-renderer census for low-stall `F10` snapshots) |
| `scene` | `fast=true` | Active Unity `Camera` list (depth, cullingMask, `use_occlusion_culling`, targetTexture, HDR/MSAA, plugin `owner_mod_guid` on mod-owned cameras), per-mod GPU hook/resource footprint (`mod_gpu_footprint`), culling diagnostics (`cam_to_player_dist_m`, `active_terrains`, `disabler_culling_objects`, and non-blocking O(1) `perfect_culling_*` / `screen_switchers_*` summaries including `perfect_culling_adaptive_grid_ready`, `perfect_culling_job_in_flight`, and `perfect_culling_lock_contended` gated on active raid + `AdaptiveGrid` readiness), post-processing layers/volumes, reflection probes, active `RenderTexture` census, and detected graphics/upscaler mods (`fast=true` skips full-scene `FindObjectsByType` scans for post-processing/reflection probes) |
| `culling` | `top=20`, `fast=false` | On-demand PerfectCulling cross-scene sampler/groups (`adaptive_grid_ready`, `job_in_flight`, non-blocking `cell_lock_contended` / `cross_groups_lock_contended` / per-group `lock_contended`), `ScreenDistanceSwitcher` baked proxy diagnostics (`nearest_showing_proxy`, active switchers only, excluding no-op `BakedLodContent`), active `LODGroup` / `GPUInstancer` LOD bias parity (`fast=true` skips active `LODGroup` scan), EngineFixes culling subsystem state (including `lod_loop_v2_applied`), informational `info_notes` (`ENGINEFIXES_MULTI_CAM_SUSPENDED`), and gated anomalies (`PERFECT_CULLING_ACTIVE_CELL_NULL`, `PERFECT_CULLING_ALL_SNAP_RAYS_BLOCKED`, `PERFECT_CULLING_LOD_BIAS_DESYNC` at `> 0.05` delta, `SCREEN_SWITCHER_MISSING_PROXY`, `GPU_INSTANCER_LOD_BIAS_DESYNC`) |
| `memory` | `top=25` | On-demand managed/native/Win32 process memory + DXGI VRAM breakdown (`VRAM_SPILLOVER_HIGH` when `local_usage >= 85%` of budget with `nonlocal >= 1024 MB`, or `nonlocal >= 4096 MB`), Unity GC & EngineFixes `RaidGcController` state (`pause_raid_gc_setting`, `has_sufficient_ram`, `external_enabled_unchanged_checks`, `external_enable_transient_wait`, suppressing `GC_MODE_ENABLED_WITH_PAUSE_RAID_GC` during transient wait via `info_notes`), loaded `AssetBundle` census with `top_prefixes` and calibrated `threshold` (`ASSET_BUNDLES_HIGH` at `>= 3500` in raid, `>= 1000` outside raid), and EngineFixes native cave & `IsFailed`/`IsUnavailable` toggle health |
| `mipstreaming` | `top=15`, `include_all_1p=true`, `fast=true` | Unity mipmap streaming budgets/VRAM (`in_raid`, `in_hideout`, `is_headless`, `is_loading`, `fast_mode`), `estimated_total_gpu_mb`, DXGI `dxgi_vram` usage vs. budget, EngineFixes state (`unavailable`, `enable_native_patches_setting`, `protect_1p_weapon_mips_setting`, `managed_gpu_driven_count`, `last_dxgi_local_budget_mb`, `is_low_headroom`, `last_bias_main_offset`, `last_bias_optic_offset`), offset-calibrated camera biases, active-renderer first-person weapon mips, GPU-driven renderer census (`blind_mip_threshold`, `managed_count`, `managed_by_min_mip`, `managed_by_requested_mip`, skips 0-instance prototypes and `TextureQuadTree` textures), world Texture2D census (`fast=true` skips the full Texture2D walk with `world_textures_skipped_fast: true` using O(1) counters), non-blocking `TextureQuadTree` audit (`lock_contended`), and calibrated anomalies (`VRAM_OVERSUBSCRIBED`, `LOW_STREAMING_HEADROOM`, `DESIRED_EXCEEDS_BUDGET`, bounded `0.25-30 s` same-scene `HIGH_UPLOAD_CHURN`, `!is_loading` `UPLOAD_BUFFER_LEAKED`, `FIRST_PERSON_WEAPON_BLURRED`, `GPU_DRIVEN_STREAMING_BLIND`, `ENGINEFIXES_MIPSTREAMING_FAILED`, `NATIVE_DISTSQ_PATCH_INACTIVE`, `QUADTREE_WORKER_DEAD`) |
| `bots` | *(none)* | Spawner queue counts (`bots_loading`, `bots_delayed`), active/alive/combat/visible counts, per-bot brain/layer/role/animator culling state, optional SAIN/BigBrain/ORBIT metadata, and automatic `fika_observed` fallback via `GameWorld.RegisteredPlayers` on FIKA peer clients |
| `harmony` | `collisions_only=true`, `all=true` | Multi-mod Harmony collisions, prefix short-circuits, stacked transpilers, Mono `gshared` generic patch hazards, `async_transpiler_hazards` (`IAsyncStateMachine.MoveNext` transpilers), small JIT-inline suspects (`<=48 B` IL), and patch owner breakdown |
| `leaks` | `now=true`, `resources=true` | Tracking state (`tracked_count`, `pending_post_raid_scan`), `last_scan` (per-assembly budgeted static + plugin-instance leak report with `plugins_scanned`, `total_assemblies`, `assemblies_truncated`, `truncated_assemblies`, `truncated_fields`, `leaks[]`), and Unity resource counts/deltas (`RenderTexture`, `Texture2D`, `Material`, `Mesh`, `AudioClip`). **Note**: Avoid calling `?now=true` after a `post_raid_auto` scan has already completed if you want to preserve its results; use `?resources=true` first. |
| `errors` | *(none)* | Deduplicated Unity + BepInEx + passive EFT NLog error/exception buckets (signature, top mod frame with `DMD<Decl::Method>` normalization, attributed assembly, `harmony_patchers`, counts, sample stack), deduplicated `GCMode` flips (`gc_flip_stacks`), and `PlayerLoop.SetPlayerLoop` replacements |
| `hangs` | *(none)* | Native Freeze & Hitch Watchdog (`OdtHangWatch.dll`) state, hitch/freeze/low-FPS-burst counters, suspend latency stats, recent stack histograms with live-resolved Mono JIT symbols, and per-mod sampled CPU attribution (`mod_cpu_summary`) |
| `session_raids` | *(none)* | Cross-raid session ledger tracking per-raid load time, exfil unload time, Mono heap, private/working-set RAM, non-streaming VRAM, Texture2D counts, and Harmony patch counts |
| `ui` | *(none)* | Root `Canvas` inventory (with `owner_mod_guid` and `mod_ui_canvases` rollup for mod-owned Canvases), `Canvas.willRenderCanvases` subscribers, and `last_capture` from `ui/capture` (`rect_transform_setters`, `ui_rebuild_hooks`, top callers) |

## Control Actions (`POST /action/<domain>/<verb>`)

### `core`

- **`core/set_config`**: Live-set any loaded plugin's `ConfigEntry`.
  ```json
  {"guid": "com.example.mod", "section": "General", "key": "EnableFix", "value": true, "persist": false}
  ```
  Defaults to `"persist": false` (mutates in memory with `SaveOnConfigSet = false`, leaving `.cfg` untouched).
- **`core/inspect`**: Safe runtime Unity object and member inspector (`op`: `"find_objects"`, `"get_member"`, or `"set_member"`).
  ```json
  {"op": "find_objects", "type": "UnityEngine.Light", "name_contains": "Sun", "include_inactive": false, "max_results": 50}
  ```
  ```json
  {"op": "get_member", "type": "EFT.GameWorld", "member": "MainPlayer.Location"}
  ```
- **`core/screenshot`**: Captures a PNG screenshot to the captures folder (`{"path": "..."}` optional).
- **`core/modprofiler`**: Queries or toggles `com.maschine.ModProfiler`'s `[Capture] Headless` setting in memory without writing `.cfg` (`{"headless": true | false}`, or `{}` to query current state).

### `weather`

- **`weather/set`**: Sets `WeatherDebug` parameters immediately (and enables `WeatherDebug`).
  ```json
  {"cloud_density": -1.0, "fog": 0.0, "rain": 0.0, "wind_magnitude": 0.0, "hour": 12.0}
  ```
- **`weather/lock`**: Locks or unlocks weather/time drift (`{"locked": true}` or `{"locked": false}`). Unlocking restores the previously snapshotted weather state.

### `raid`

- **`raid/pose`**: Saves, loads (teleports + sets camera yaw/pitch, with optional `"force": true` on map mismatch), directly sets `x`/`y`/`z` and/or `yaw`/`pitch`, or lists saved raid poses in `BepInEx/plugins/ODT-Telemetry/presets/poses.json` (empty body `{}` returns current pose and all `saved_poses`).
  ```json
  {"save": "streets_lexos_sun"}
  {"load": "streets_lexos_sun"}
  {}
  ```
- **`raid/freeze_cam`**: Freezes or unfreezes camera/player input via a lazy `InputManager` delivery prefix (`{"enabled": true | false}`, or `{}` to toggle).
- **`raid/ads`**: Enters or exits Aim Down Sights (`{"aiming": true}` - also accepts `"aim"` or `"enabled"`).

### `menu`

- **`menu/state`**: Returns current `EEftScreenType`, `screen_controller`, `in_raid`, `in_hideout`, `map`, active profile ID/name, `raid_elapsed_s`, `game_status`, and `game_type`.
- **`menu/start_raid`**: Launches an offline raid directly from `MainMenu` (must currently be on `MainMenu` with no active raid).
  ```json
  {"location": "tarkovstreets", "bot_amount": "AsOnline", "difficulty": "AsOnline", "bosses": true}
  ```
  Common `location` IDs: `tarkovstreets`, `bigmap` (Customs), `factory4_day`, `woods`, `shoreline`, `interchange`, `rezervbase`, `lighthouse`, `laboratory`, `sandbox`.
- **`menu/leave_raid`**: Exits an active raid cleanly (`{"exit_status": "Survived"}` or `"Runner"`).

### `bots`

- **`bots/pause_ai`**: Pauses or resumes bot AI ticks without despawning bots (`{"paused": true}` - also accepts `"enabled"`).
- **`bots/clear`**: Despawns active bots in the raid (`{}`).
- **`bots/spawn`**: Triggers bot spawns (`{"count": 5, "role": "assault", "difficulty": "normal"}`, `count` clamped `1..30`).

### `ui` and `watchdogs`

- **`ui/capture`**: Attaches temporary Harmony hooks to `RectTransform` setters and `LayoutRebuilder.MarkLayoutForRebuild` for `duration_sec` (`0.1..30.0`, default `1.0`), then auto-unpatches. Read results from `GET /snapshot/ui`.
  ```json
  {"duration_sec": 2.0}
  ```
- **`watchdogs/clear_errors`**: Clears accumulated error buckets, `GCMode` flips, and `PlayerLoop` replacement logs (`{}`).
- **`debug/hang`**: Intentionally stalls the Unity main thread for `ms` (`50..10000`, default `2500`, `mode`: `"managed"` or `"spin"`) to validate `OdtHangWatch.dll` hitch/freeze capture end-to-end on `DEV1` (`{"ms": 2500, "mode": "managed"}`).
- **`debug/burst`**: Triggers an on-demand multi-thread `low_fps_burst` stack sampling run via `OdtHang_TriggerBurst` (`{"samples": 16, "interval_ms": 40}`) without stalling the main thread.

## Declarative Mutators (Used in `ExperimentSpec`)

Any phase in a benchmark JSON can mutate one or more targets. All mutators record the exact original value before applying and restore it when the phase or benchmark ends.

| Prefix | Target Syntax | Notes |
|---|---|---|
| `bepinex:` | `bepinex:<guid>:<section>:<key>` | Sets any loaded plugin's `ConfigEntry` with `SaveOnConfigSet = false`. Keys containing colons are supported cleanly (split on the first two colons after `bepinex:`). |
| `unity:QualitySettings.` | `unity:QualitySettings.<prop>` | Supports `shadowCascades` (with cascade split/shader keyword safety), `shadowDistance` (with `EnvironmentManager` guard), `shadowResolution`, `shadows`, `lodBias`, `maximumLODLevel`, `pixelLightCount`, `vSyncCount`. |
| `eft:SunLight.` | `eft:SunLight.intensity`, `eft:SunLight.shadows` (`"None"` / `"Hard"` / `"Soft"` or `bool`), `eft:SunLight.shadowResolution` (`"FromQualitySettings"` / `"Low"` / `"Medium"` / `"High"` / `"VeryHigh"`) | Mutates the active `TOD_Sky` sun light safely. |
| `eft:DistantShadow.` | `eft:DistantShadow.enabled` (`true` / `false`) | Toggles the distant shadow system. |
| `eft:Weather.` | `eft:Weather.CloudDensity`, `eft:Weather.Fog`, `eft:Weather.Rain`, `eft:Weather.WindMagnitude`, `eft:Weather.Hour` | Mutates `WeatherDebug` live during a sweep. |
| `eft:Bots.` | `eft:Bots.PauseAI` (`true` / `false`) | Pauses/resumes bot AI while keeping bot models/animators alive. |

## `ExperimentSpec` JSON Schema (`POST /bench/run`)

```json
{
  "name": "my_mod_ab",
  "settle_sec": 1.5,
  "measure_sec": 2.5,
  "interleave_baselines": true,
  "freeze_cam": true,
  "lock_weather": true,
  "weather": { "cloud_density": -1.0, "fog": 0.0, "rain": 0.0, "hour": 12.0 },
  "enable_player_loop": true,
  "wait_distant_shadow_idle": false,
  "phases": [
    {
      "name": "Feature_Off",
      "settle_sec": 3.0,
      "measure_sec": 3.0,
      "mutations": [
        { "target": "bepinex:com.example.mymod:General:EnableFeature", "value": false }
      ]
    }
  ]
}
```

- `interleave_baselines: true` expands $K$ test phases into `Base_0 -> T0 -> Base_1 -> ... -> Base_K`.
- Optional per-phase `settle_sec` and `measure_sec` override the top-level defaults for slow-converging mutations.
- Optional `"weather"` applies a deterministic weather pre-condition once at benchmark start and restores original weather afterward.

## `ProbeSpec` JSON Schema (`POST /probe/run`)

Built-in presets: `bot_update`, `physics_casts`, `shadow_hooks`. Custom spec format:

```json
{
  "name": "custom_mod_probe",
  "duration_sec": 5.0,
  "capture_callers": true,
  "max_stack_walks": 4000,
  "targets": [
    {
      "assembly": "MyMod",
      "type": "MyMod.HotManager",
      "method": "UpdateAll",
      "label": "MyMod.HotManager.UpdateAll",
      "parameter_types": []
    }
  ]
}
```

`assembly` and `parameter_types` are optional when `type` + `method` are unambiguous. Every target is validated before patching; methods with `IL <= 48 B` are flagged `maybe_inlined: true`, and open generic targets are skipped safely.

## Host Watch Daemon (`127.0.0.1:7778`)

When `.\telem.ps1 watch` is running, it exposes:

- `GET http://127.0.0.1:7778/health` - returns `{"ok": true, "busy": false}`.
- `POST http://127.0.0.1:7778/trigger` - called automatically when pressing `Shift+F10` in-game (`{"map": "...", "tag": "hotkey", "qpc_ticks": ...}`), kicking off a full coordinated capture without Alt-Tabbing.
