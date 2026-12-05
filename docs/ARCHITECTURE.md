# Architecture

`SPT-Telemetry` splits responsibilities cleanly between a lightweight **in-game BepInEx client plugin** (`Client/`, compiled to `ODT-Telemetry.dll`) and a **zero-dependency Python + DuckDB host pipeline** (`tools/telem/`). Keeping heavy I/O, ETW post-processing, symbol resolution, Parquet encoding, and statistical analysis out-of-process guarantees that profiling never blocks Unity's main thread or inflates Mono heap pressure during measurement windows.

```mermaid
flowchart LR
    subgraph Game["EscapeFromTarkov.exe (Unity 2022.3.43f1 / Mono)"]
        QPC["QpcClock (kernel32 QPC)"]
        RR["RingRecorder (36k prealloc struct ring)"]
        DOM["8x ITelemetryDomain (2 Hz scalars + snapshots/actions)"]
        BR["BenchRunner (flanking-baseline A/B)"]
        SP["SurgicalProbeRunner (time-boxed Harmony)"]
        JIT["JitResolver (mono_jit_info_table_find)"]
        ETW["EtwEmitter (advapi32 EventWriteString)"]
        HTTP["LoopbackServer (127.0.0.1:7777)"]
        QPC --> RR
        QPC --> ETW
        DOM --> RR
        BR --> RR
        BR --> ETW
        HTTP --> DOM
        HTTP --> BR
        HTTP --> SP
        HTTP --> JIT
    end

    subgraph OS["Windows Kernel & GPU"]
        WPR["WPR (eft_cpu.wprp, 1 kHz SampledProfile + CSwitch + ODT ETW)"]
        PM["Intel PresentMon 2.x (--qpc_time --v2_metrics)"]
        ETW --> WPR
    end

    subgraph Host["Host CLI (tools/telem/ + DuckDB CLI)"]
        CLI["cli.py / telem.ps1"]
        XPERF["xperf -quiet (offline C:\symbols PDBs)"]
        BUN["bundle.py -> Parquet + capture.duckdb"]
        REP["report.py -> report.md + report.json"]
        CLI <--> HTTP
        WPR --> XPERF
        XPERF --> CLI
        PM --> BUN
        RR --> BUN
        CLI --> BUN
        BUN --> REP
    end
```

## 1. Shared Hardware QPC Clock

A subtle pitfall in Unity/Mono on Windows is that `System.Diagnostics.Stopwatch.GetTimestamp()` does **not** return raw hardware `QueryPerformanceCounter` ticks — Mono returns process-relative 100 ns ticks (`DateTime`-style monotonic offset), which cannot be joined directly against Windows ETW (`wpr`/`xperf`) or PresentMon (`--qpc_time`).

`SPT-Telemetry` solves this at the root in `Client/Core/QpcClock.cs`:

- Every timestamp in `frames.csv`, `events.jsonl`, `phases.json`, and HTTP response envelopes (`qpc_ticks`, `qpc_freq`) calls `kernel32.dll!QueryPerformanceCounter` directly via P/Invoke.
- `Client/Core/EtwEmitter.cs` registers ETW provider `{6B7E4F12-9C3A-4D88-B21E-0D77E1E00001}` (`ODT-SPT-Telemetry`) via `advapi32.dll!EventRegister` and emits UTF-16 `ODT_ETW|kind=...|qpc=...|frame=...|phase=...|settle=...|detail=...` records via `EventWriteString` so phase transitions and hitch events appear inside `.etl` traces on the exact kernel QPC timeline.
- `tools/telem/etw.py` still detects and auto-aligns legacy Mono-tick captures if an older file is ever re-bundled.

## 2. Zero-Alloc Flight Recorder (`RingRecorder`)

`Client/Core/RingRecorder.cs` maintains a preallocated circular array of `FrameSample` value-type structs (`36,000` slots by default, ~5 minutes at 120 FPS, ~6.5 MB total). During normal frames:

- **Zero managed heap allocations** on the hot per-frame path (`CommitPendingFrame` / `BeginNextFrame`).
- **1-frame render counter alignment**: Unity's `ProfilerRecorder` (`Main Thread`, `Draw Calls Count`, `SetPass Calls Count`, `Shadow Casters Count`, `Batches Count`, `Skinned Mesh Renderers Count`) reports counters for the *previously* completed frame. `RingRecorder` stores them onto the pending prior-frame record so `shadow_casters` and `draw_calls` match the exact frame's `dt_ms` and camera timings.
- **Nested camera stack tracking**: Subscribes to `Camera.onPreCull`, `Camera.onPreRender`, and `Camera.onPostRender` with a fixed-size stack so nested cameras (such as `FPS Camera`, `BaseOpticCamera` during PiP scoping, and nested shadow/icon cameras) are timed cleanly without overwriting parent spans.
- **On-demand 5-stage `PlayerLoop` timing**: Injects lightweight QPC boundary markers around `EarlyUpdate`, `FixedUpdate`, `Update`, `PreLateUpdate`, and `PostLateUpdate` only while a capture or benchmark is active (unless `EnablePlayerLoopTiming` is explicitly turned on in config), restoring the original `PlayerLoop` on stop.
- **2 Hz world scalars**: Expensive scene/bot/weather queries run on a 2 Hz cadence via registered `ITelemetryDomain.OnTick2Hz` callbacks and stamp the latest `WorldScalars` struct onto every frame sample.
- **Background replay, CSV flush & `.zip` archiving**: When a capture stops or `F10` / `POST /capture/flush` flushes instant replay, `RingRecorder` copies the ring slice and `ReplaySnapshotBundler` captures live domain snapshots on the main thread, then writes `frames.csv`, `status.json`, `snapshots/*.json`, `logs/` (`Player.log`, `LogOutput.log`, latest EFT `Logs/log_*/*.log`), `replay_manifest.json`, and (when `Flight Recorder -> Archive Replay As Zip` is enabled, default `true`) a shareable `<capture_id>.zip` archive in `captures/` on a background thread pool worker so the game does not stall on disk I/O.

## 3. Pluggable Domain Registry (`ITelemetryDomain`)

`Client/Core/TelemetryRegistry.cs` decouples domain features from the HTTP transport. Eight built-in domains register snapshots, actions, mutators, and surgical probe presets at startup:

1. **`CoreDomain`** (`mods`, `configs`, `core/*`, `bepinex:*` mutator)
2. **`RenderShadowsDomain`** (`shadows`, `scene`, `weather/*`, `unity:QualitySettings.*` and `eft:*` mutators, `shadow_hooks` probe)
3. **`RaidControlDomain`** (`raid/pose`, `raid/freeze_cam`, `raid/ads`, `menu/state`, `menu/leave_raid`)
4. **`MenuAutomationDomain`** (`menu/start_raid`)
5. **`BotsDomain`** (`bots`, `bots/pause_ai`, `bots/clear`, `bots/spawn`, `eft:Bots.PauseAI` mutator, `bot_update` and `physics_casts` probes)
6. **`HarmonyAuditDomain`** (`harmony` collision, transpiler, `gshared` generic hazard, and small-method inline audit)
7. **`LeakWatchdogDomain`** (`leaks`, `errors`, `watchdogs/clear_errors`, passive Unity/BepInEx error aggregation, `GCModeChanged`, `PlayerLoop.SetPlayerLoop` monitor, post-raid per-assembly budgeted static + plugin-instance leak scanner)
8. **`UiDiagDomain`** (`ui`, `ui/capture` temporary Harmony hooks for `RectTransform` redundant setters and `LayoutRebuilder.MarkLayoutForRebuild`)

All HTTP handlers marshal Unity/EFT calls onto the Unity main thread through `MainThreadQueue` (`Client/Core/MainThreadQueue.cs`) with explicit timeouts, so background `HttpListener` threads never touch Unity objects off-thread. For safe end-user defaults, `LoopbackServer` stays stopped unless `Control Plane -> Enable HTTP Control Plane` is enabled in BepInEx `F12`, and all mutating/instrumenting endpoints (`/action/*`, `/bench/run`, `/probe/run`, `/alloc/run`) plus the `Ctrl+F10` benchmark hotkey additionally require `Control Plane -> Enable Remote Control` (both toggleable live in `F12`, with loopback `Host`/`Origin`/`Sec-Fetch-Site`/`Referer`/`Content-Type` CSRF checks).

## 4. Bracketed Interleaved A/B Runner (`BenchRunner`)

A naive "run A for 10 s, then run B for 10 s" benchmark breaks down in live raids because bot activity, weather, sun angle, and background GC drift over time. `BenchRunner` (`Client/Core/BenchRunner.cs`) enforces a strict interleaved design:

- **Flanking baseline expansion**: Given $K$ test phases $T_0 \dots T_{K-1}$ with `"interleave_baselines": true`, `BenchRunner` expands the schedule into $2K + 1$ phases: `Base_0 -> T_0 -> Base_1 -> T_1 -> ... -> Base_K`.
- **Per-phase settle vs. measure**: Each phase runs `settle_sec` (`is_settle = 1`) before recording `measure_sec` (`is_settle = 0`). Both global defaults and per-phase overrides are supported (crucial when toggling multi-frame budgeted state machines or weather changes that take 1–10 seconds to finish converging).
- **Safe rollback**: `BepInExConfigMutator` temporarily sets `ConfigFile.SaveOnConfigSet = false` so A/B tests never thrash or corrupt user `.cfg` files on disk. An undo stack restores every mutated BepInEx entry, `QualitySettings` property, `SunLight` / `DistantShadow` / `WeatherDebug` state, camera freeze, and weather lock on completion, `POST /bench/abort`, `Ctrl+C`, or `OnDestroy`.
- **Statistical analysis (`tools/telem/report.py`)**: Every test phase $T_k$ is evaluated against the average of its immediate left (`Base_k`) and right (`Base_{k+1}`) flanking baselines using median frametime deltas (`Δmedian`), 95% bootstrap confidence intervals, and automatic confound flags (`BASELINE_DRIFT`, `SAWTOOTH_JITTER`, `ENGINE_BURST`, `clouds >= 0.400`, camera turns, and GC frames).

## 5. Time-Boxed Surgical Harmony Probes (`SurgicalProbeRunner`)

Instead of keeping profiling hooks active across an entire raid, `SurgicalProbeRunner` (`Client/Core/SurgicalProbeRunner.cs`):

- Attaches Harmony prefix/finalizer pairs only to requested methods for `0.25–60 s` (default `5 s`), rejecting generic open definitions and guarding against Mono `gshared` traps.
- Tracks nested inclusive vs. self QPC ticks using a `[ThreadStatic]` stack paired with per-invocation Harmony `bool __state` balance guards and an immutable `volatile ProbeSession` reference so background threads never race teardown.
- Optionally samples `StackTrace` caller frames up to a configurable cap (`max_stack_walks`, default `4000`) so caller attribution has bounded overhead.
- Unpatches its dedicated Harmony ID (`com.odt.telemetry.surgicalprobe`) automatically when the timer expires or on shutdown, leaving zero runtime detour residue.

## 6. Live Mono JIT & Native Code Cave Resolution (`JitResolver` + `etw.py`)

Windows ETW `SampledProfile` records raw 64-bit instruction pointers (`RIP`). Native DLLs (`UnityPlayer.dll`, `mono-2.0-bdwgc.dll`, `d3d11.dll`, GPU drivers) resolve offline through `xperf -quiet -symbols` against local PDB caches (`srv*C:\symbols`).

However, Mono JIT-compiled C# methods and runtime-allocated native patches live in anonymous executable memory pages that have no PDB on disk. Immediately after `wpr -stop`, `tools/telem/etw.py`:

1. Extracts all unresolved hex addresses (`0x...`) from the ETW trace via `xperf -quiet`.
2. Sends them in batches to `POST http://127.0.0.1:7777/jit/resolve` while `EscapeFromTarkov.exe` is still alive.
3. Inside `Client/Core/JitResolver.cs`, resolves each address via:
   - Registered native code caves (via an optional reflection hook for mods emitting runtime machine code, labeled `NativeCave`),
   - Mono runtime C API (`mono_jit_info_table_find` -> `mono_jit_info_get_method` -> `mono_method_full_name` in `mono-2.0-bdwgc.dll`, labeled `MonoJIT`),
   - `VirtualQuery` fallback labeling executable private allocations (`DynamicCode`) instead of leaving opaque hex.
4. Rewrites the symbolized stream into `etw_samples.csv` and `etw_butterfly.json`, stripping known profiler/focus noise (`EtwpTraceStackWalk`, `PlayerWindowActivated`, `SendMessageToEveryone`).

## 7. Post-Raid Per-Assembly Budgeted Static Leak Scanner (`LeakWatchdogDomain`)

During a raid, `LeakWatchdogDomain` weakly tracks (`WeakReference` + `ConditionalWeakTable`) the active `GameWorld`, every `Player` (including `_allPlayersEverExisted` so dead bots are not missed), `BotOwner`, and airdrop synchronizable objects.

Automatic post-raid scanning (`Enable Post-Raid Static Leak Scan`) is **disabled by default** so `ODT-Telemetry` can stay installed 24/7 with zero post-raid stutter. When explicitly enabled in `F12` (or triggered on demand via `GET /snapshot/leaks?now=true` / `.\telem.ps1 smoke`), ten seconds after leaving a raid (once Gen0 GC has run, or at a 25 s fallback) it walks:

- **Phase 1**: Live `BaseUnityPlugin` instance fields (zero `.cctor` trigger risk).
- **Phase 2**: Static reference-holding fields across every loaded plugin assembly and companion DLL under `BepInEx/plugins/`, pre-filtering primitive/config/unloaded-interop types before calling `FieldInfo.GetValue(null)`.

To prevent a single mod with a huge static cache from starving the rest of a 150-mod load order, graph traversal uses **three-tier node budgeting**: `6,000` nodes/field, `12,000` nodes/assembly, and `350,000` nodes globally — reporting `plugins_scanned`, `total_assemblies`, `assemblies_truncated`, and `truncated_assemblies` alongside exact retaining `(plugin_assembly, scope, type, field, hit_count, sample_target_types)` entries and Unity `Resources` count deltas.
