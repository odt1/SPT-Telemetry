# Architecture

`SPT-Telemetry` splits responsibilities cleanly between a lightweight **in-game BepInEx client plugin** (`Client/`, compiled to `ODT-Telemetry.dll`, paired with two small MSYS2 UCRT64 native helpers `OdtAllocProf.dll` and `OdtHangWatch.dll`) and a **zero-dependency Python + DuckDB host pipeline** (`tools/telem/`). Keeping heavy I/O, ETW post-processing, symbol resolution, Parquet encoding, and statistical analysis out-of-process guarantees that profiling never blocks Unity's main thread or inflates Mono heap pressure during measurement windows.

```mermaid
flowchart LR
    subgraph Game["EscapeFromTarkov.exe (Unity 2022.3.43f1 / Mono)"]
        QPC["QpcClock (kernel32 QPC)"]
        RR["RingRecorder (36k prealloc struct ring)"]
        DOM["9x ITelemetryDomain (2 Hz scalars + snapshots/actions)"]
        LED["SessionRaidLedger (cross-raid memory/load ledger)"]
        BR["BenchRunner (flanking-baseline A/B)"]
        SP["SurgicalProbeRunner (time-boxed Harmony)"]
        AP["AllocProfilerRunner + OdtAllocProf.dll (Mono BDWGC)"]
        HW["HangWatchdog + OdtHangWatch.dll (Win32 stack sampler)"]
        RSB["ReplaySnapshotBundler + PrivacyScrubber (F10 zip + SUMMARY.md)"]
        JIT["JitResolver (mono_jit_info_table_find)"]
        ETW["EtwEmitter (advapi32 EventWriteString)"]
        HTTP["LoopbackServer (opt-in 127.0.0.1:7777)"]
        QPC --> RR
        QPC --> ETW
        DOM --> RR
        RR --> LED
        BR --> RR
        BR --> ETW
        RR --> RSB
        HW --> JIT
        HTTP --> DOM
        HTTP --> LED
        HTTP --> HW
        HTTP --> BR
        HTTP --> SP
        HTTP --> AP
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
        TRI["triage.py -> multi-zip replay triage"]
        CLI <--> HTTP
        WPR --> XPERF
        XPERF --> CLI
        PM --> BUN
        RR --> BUN
        RSB --> TRI
        CLI --> BUN
        BUN --> REP
    end
```

## 1. Shared Hardware QPC Clock

A subtle pitfall in Unity/Mono on Windows is that `System.Diagnostics.Stopwatch.GetTimestamp()` does **not** return raw hardware `QueryPerformanceCounter` ticks: Mono returns process-relative 100 ns ticks (`DateTime`-style monotonic offset), which cannot be joined directly against Windows ETW (`wpr`/`xperf`) or PresentMon (`--qpc_time`).

`SPT-Telemetry` solves this at the root in `Client/Core/QpcClock.cs`:

- Every timestamp in `frames.csv`, `events.jsonl`, `phases.json`, and HTTP response envelopes (`qpc_ticks`, `qpc_freq`) calls `kernel32.dll!QueryPerformanceCounter` directly via P/Invoke.
- `Client/Core/EtwEmitter.cs` registers ETW provider `{6B7E4F12-9C3A-4D88-B21E-0D77E1E00001}` (`ODT-SPT-Telemetry`) via `advapi32.dll!EventRegister` and emits UTF-16 `ODT_ETW|kind=...|qpc=...|frame=...|phase=...|settle=...|detail=...` records via `EventWriteString` so phase transitions and hitch events appear inside `.etl` traces on the exact kernel QPC timeline.
- `tools/telem/etw.py` still detects and auto-aligns legacy Mono-tick captures if an older file is ever re-bundled.

## 2. Zero-Alloc Flight Recorder (`RingRecorder`)

`Client/Core/RingRecorder.cs` maintains a preallocated circular array of `FrameSample` value-type structs (`36,000` slots by default, ~5 minutes at 120 FPS, ~6.5 MB total). During normal frames:

- **Zero managed heap allocations** on the hot per-frame path (`CommitPendingFrame` / `BeginNextFrame`).
- **1-frame render counter alignment**: Unity's 7 `ProfilerRecorder` counters (`Main Thread`, `Render Thread`, `Draw Calls Count`, `SetPass Calls Count`, `Shadow Casters Count`, `Batches Count`, `Skinned Mesh Renderers Count`) report values for the *previously* completed frame. `RingRecorder` stores them onto the pending prior-frame record so `render_thread_ms`, `shadow_casters`, and `draw_calls` match the exact frame's `dt_ms` and camera timings.
- **Nested camera stack tracking**: Subscribes to `Camera.onPreCull`, `Camera.onPreRender`, and `Camera.onPostRender` with a fixed-size stack so nested cameras (such as `FPS Camera`, `BaseOpticCamera` during PiP scoping, and nested shadow/icon cameras) are timed cleanly without overwriting parent spans.
- **5-stage `PlayerLoop` + present-wait timing**: Injects lightweight QPC boundary markers around `EarlyUpdate`, `FixedUpdate`, `Update`, `PreLateUpdate`, `PostLateUpdate`, and `FinishFrameRendering` / `PresentAfterDraw` (on by default via `Always Time PlayerLoop Stages = true`, and restored automatically if another mod wipes `PlayerLoop`, emitting `-1` sentinels during any silent frames).
- **2 Hz world scalars & GPU/VRAM telemetry**: Scene, bot, weather, DXGI 1.4 local/non-local VRAM (`OdtHang_QueryVramInfo`), and optional dynamic NVML GPU util/clock/temp/throttle (`OdtHang_QueryGpuInfo`) queries run on a 2 Hz cadence via registered `ITelemetryDomain.OnTick2Hz` callbacks and stamp the latest `WorldScalars` struct onto every 66-column frame sample.
- **Background replay, CSV flush, `PrivacyScrubber` & `.zip` archiving**: When a capture stops or `F10` / `POST /capture/flush` flushes instant replay, `RingRecorder` copies the trailing ring slice and `ReplaySnapshotBundler` captures live domain snapshots on the main thread (including `culling` and `memory`, using fast modes for `shadows`/`scene`/`mipstreaming`/`culling` and sharing one `RenderTexture` scan across `mipstreaming` and `scene`, while running pure-CLR `mods` and `harmony` snapshots off the main thread). A background thread pool worker then writes `frames.csv`, `status.json` (including `cpu_affinity`, `boot_config`, `gpu_live`, DXGI non-local VRAM, and sibling server mods inventory), `snapshots/*.json`, head+tail preserved and duplicate-spam-collapsed `logs/` (`Player.log`, `Player-prev.log`, `LogOutput.log`, latest EFT `Logs/log_*/*.log`), `replay_manifest.json`, `SUMMARY.md`, and (when `Flight Recorder -> Archive Replay As Zip` is enabled, default `true`) a shareable `<capture_id>.zip` archive in `captures/`. When `Flight Recorder -> Scrub Personal Paths And Profile IDs` is enabled (default `true`), `Client/Core/PrivacyScrubber.cs` redacts Windows usernames, install root paths, profile IDs/nicknames, session/bearer tokens, sensitive config values, and non-loopback server URLs/IPs (while preserving loopback addresses and version strings) as entries stream into the `.zip`.

## 3. Pluggable Domain Registry (`ITelemetryDomain`) & Core Watchdogs

`Client/Core/TelemetryRegistry.cs` decouples domain features from the HTTP transport. Eleven built-in domains register snapshots, actions, mutators, and surgical probe presets at startup:

1. **`CoreDomain`** (`mods`, `configs`, `core/*`, `bepinex:*` mutator, `mods` surgical probe preset, 2 Hz DXGI/NVML polling, and shared `ModOwnership` attribution)
2. **`RenderShadowsDomain`** (`shadows`, `scene`, `weather/*`, `unity:QualitySettings.*` and `eft:*` mutators, `shadow_hooks` probe)
3. **`MipStreamingDomain`** (`mipstreaming` on-demand Texture Mipmap Streaming budget/VRAM/DXGI audit, 1P weapon mips, world Texture2D census, and `TextureQuadTree` state; zero per-frame or 2 Hz cost)
4. **`CullingDiagDomain`** (`culling` on-demand PerfectCulling, `ScreenDistanceSwitcher`, `LODGroup`/`GPUInstancer` LOD bias parity, and EngineFixes culling diagnostics; zero per-frame or 2 Hz cost)
5. **`MemoryDiagDomain`** (`memory` on-demand managed/native/Win32 process memory, DXGI VRAM, Unity GC + EngineFixes `RaidGcController`, loaded `AssetBundle` census, and EngineFixes cave/toggle health; zero per-frame or 2 Hz cost)
6. **`RaidControlDomain`** (`raid/pose`, `raid/freeze_cam`, `raid/ads`, `menu/state`, `menu/leave_raid`)
7. **`MenuAutomationDomain`** (`menu/start_raid`)
8. **`BotsDomain`** (`bots`, `bots/pause_ai`, `bots/clear`, `bots/spawn`, `eft:Bots.PauseAI` mutator, `bot_update` and `physics_casts` probes, plus automatic FIKA `ObservedPlayerView` fallback)
9. **`HarmonyAuditDomain`** (`harmony` collision, transpiler, `IAsyncStateMachine.MoveNext` async transpiler hazard, `gshared` generic hazard, small-method inline, and Chainloader dependency error audit)
10. **`LeakWatchdogDomain`** (`leaks`, `errors`, `watchdogs/clear_errors`, passive Unity/BepInEx/EFT NLog error aggregation with `DMD<Decl::Method>` Harmony attribution, `GCModeChanged`, `PlayerLoop.SetPlayerLoop` monitor, post-raid per-assembly budgeted static + plugin-instance leak scanner)
11. **`UiDiagDomain`** (`ui`, `ui/capture` temporary Harmony hooks for `RectTransform` redundant setters and `LayoutRebuilder.MarkLayoutForRebuild`)

Alongside those eleven domains, two core runtime trackers register directly in `Plugin.Awake()`:

- **`SessionRaidLedger`** (`Client/Core/SessionRaidLedger.cs`, snapshot `session_raids`): 2 Hz cross-raid progression tracker recording per-raid load time, exfil unload time, Mono heap, Win32 private/working-set RAM, non-streaming VRAM, RenderTexture MB, Texture2D counts, and Harmony patch counts across up to 32 raids in a session.
- **`HangWatchdog` + `OdtHangWatch.dll`** (`Client/Core/HangWatchdog.cs`, `Native/OdtHangWatch.c`, snapshot `hangs`, actions `debug/hang` and `debug/burst`): Native MSYS2 UCRT64 Win32 watchdog thread (never attached to Mono) fed by a lock-free `OdtHang_Heartbeat()` in `Plugin.Update()`. Samples MainThread stacks on hitches (`>= 250 ms`), polls MainThread plus discovered Render/Audio/JobWorker threads every 50 ms on freezes (`>= 2,000 ms`), and triggers multi-thread stack bursts on sustained low-FPS episodes (`>= 50 ms` for `>= 3 s`, plus on-demand `debug/burst`) via brief `< 50 us` `SuspendThread` -> `GetThreadContext` + bounded stack copy -> `ResumeThread`. On recovery, resolves Mono JIT/code-cave IPs via `JitResolver.ResolveBatch`, computes per-mod sampled CPU attribution (`mod_cpu_summary`) via `ModOwnership`, keeps events in memory for `F10` by default (standalone `captures/<ts>_hang/hang.json` + HUD toast are opt-in via `AutoSaveFreezeDumps = false`), and emits an unrecovered native raw dump after `15 s` without touching Mono. Also provides `OdtHang_QueryVramInfo` (`IDXGIAdapter3`) and dynamic `OdtHang_QueryGpuInfo` (NVML) for 2 Hz GPU/VRAM telemetry.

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

To prevent a single mod with a huge static cache from starving the rest of a 150-mod load order, graph traversal uses **three-tier node budgeting**: `6,000` nodes/field, `12,000` nodes/assembly, and `350,000` nodes globally, reporting `plugins_scanned`, `total_assemblies`, `assemblies_truncated`, `truncated_assemblies`, and `truncated_fields` alongside exact retaining `(plugin_assembly, scope, type, field, hit_count, sample_target_types)` entries and Unity `Resources` count deltas.

## 8. Time-Boxed Native Mono Allocation Profiler (`AllocProfilerRunner` + `OdtAllocProf.dll`)

`Client/Core/AllocProfilerRunner.cs` paired with `Native/OdtAllocProf.c` (compiled to UCRT64 `OdtAllocProf.dll`, zero `msvcrt.dll` imports) hooks Mono's BDWGC allocation callback (`mono_profiler_set_gc_allocation_callback`) strictly for the requested window (`POST /alloc/run` or `.\telem.ps1 alloc`) and detaches (`NULL`) immediately on completion, early stop, or shutdown so idle overhead is `0.00%`. It records exact per-type and per-thread allocated bytes, byte-weighted 12-frame managed call stacks, owner-assembly rollups, and optional post-GC retention deltas (`--gc-after`) without requiring Administrator rights.

## 9. Multi-Replay Host Triage (`tools/telem/triage.py`)

`tools/telem/triage.py` (`.\telem.ps1 triage <dir_or_zip...>`) ingests folders of player-submitted `F10` `.zip` bundles or extracted replay directories chronologically without requiring `capture.duckdb` to exist first. It produces a Markdown or JSON triage report covering per-capture frametime/hitch trends, cross-raid RAM/VRAM/Mono heap growth (using `session_raids.json` and `status.json`), periodic hitch interval detection, known mod conflict rules, Harmony collision/async-transpiler hazards, deduplicated exception attribution, and native `hangs.json` freeze/hitch stack summaries.
