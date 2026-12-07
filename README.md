# SPT-Telemetry

> **Release (`1.0.0`)** - Built for **SPT 4.1.x** (`4.1.6` tested, Unity 2022.3.43f1, BepInEx 5).

`SPT-Telemetry` is a client plugin (`ODT-Telemetry.dll`) and optional host CLI (`telem.ps1`) built for two everyday jobs:

- **For end players**: A complete, one-key (`F10`) bug-reporting solution that bundles everything mod authors need into a single `.zip` file, using safe default settings that can stay installed and run 24/7 (no open network ports, no remote control, and no post-raid scan stutters).
- **For modders and developers**: A real-time debugging and microsecond-precision (`μs`) performance profiling toolkit. Inspect live game and mod state without restarting, run automated A/B benchmarks on any setting, time individual C# methods or track exact Mono memory allocations in real time, and optionally combine everything with Windows CPU callstacks and GPU timings in one report.
- **For AI coding agents**: Ships with [`AGENTS.md`](AGENTS.md) and [`skills/spt-telemetry/SKILL.md`](skills/spt-telemetry/SKILL.md) so coding agents (Cursor, Windsurf, Codex, Claude Code, Antigravity, Aider, etc.) can inspect, profile, and verify fixes using the exact same commands.

## What You Can Do With It

Instead of guessing from an FPS counter, digging through giant log files, or restarting the game ten times to test a tweak, `SPT-Telemetry` gives you concrete answers in seconds:

- **One-key bug report `.zip` (`F10`, zero setup)**: Continuously keeps the last 60 seconds of frame timings in a lightweight memory buffer. When a hitch, freeze, error, or weird bot bug happens, press `F10` to save `SUMMARY.md`, the trailing frametime trace, timestamped errors (Unity, BepInEx, and internal game NLog errors), live diagnostic snapshots (including native freeze/hitch stacks and cross-raid memory progression), and head+tail preserved game/BepInEx/Unity logs into one privacy-scrubbed `.zip` file.
- **Native Freeze & Hitch Watchdog (`OdtHangWatch.dll`, always-on safe)**: A tiny native Win32 watchdog thread samples MainThread callstacks on hitches (`>= 250 ms`), multi-thread stack histograms on freezes (`>= 2,000 ms`), and sustained low-FPS bursts (`>= 50 ms` for `>= 3 s`) without touching Mono while paused, resolves C# JIT method names and per-mod CPU attribution on recovery, keeps everything in memory for `F10` by default (optional `Auto Save Freeze Dumps To Disk` writes standalone `captures/<ts>_hang/hang.json`), and still writes a raw native stack dump if the game stays frozen for 15 seconds.
- **Real-time mod debugging (no restart needed)**: Query live game state while playing - loaded plugins, non-default BepInEx configs, Harmony patch collisions and short-circuits, deduplicated exceptions, UI layout rebuild storms, active bots and AI layers, cameras, shadows, mipmap streaming/VRAM health, and on-demand post-raid memory leak checks.
- **Automated A/B performance benchmarks**: Toggle any mod config entry, Unity quality setting, shadow/weather parameter, or bot AI pause switch automatically in alternating `Baseline -> Test -> Baseline` passes. Camera movement and weather are locked so drifting clouds or stray mouse movement do not ruin your numbers, and every setting is safely restored afterward without modifying your `.cfg` files on disk.
- **Microsecond-precision (`μs`) method timing (`probe`)**: Temporarily attach Harmony timers to specific C# methods (built-in presets for `mods`, `bot_update`, `physics_casts`, and `shadow_hooks`, or your own mod's methods) for 5 seconds. Get exact calls/frame, average `μs` per call, self/inclusive `ms/frame`, per-mod rollups, and top callers, then cleanly unhook everything with zero lasting overhead.
- **Live memory allocation profiling (`alloc`)**: Temporarily hook Mono's allocator via `OdtAllocProf.dll` (no Administrator privileges required) to see exact `MB/s` allocated per type, per thread, per mod assembly, and per C# call stack. Pass `--gc-after` to separate short-lived garbage churn from retained memory leaks.
- **Deep CPU + GPU traces (optional)**: Combine in-game frames with Intel PresentMon GPU/CPU busy timings and Windows Performance Recorder (`wpr`) CPU traces on the same hardware clock (`QueryPerformanceCounter`). Live Mono JIT and native code-cave symbolization resolves C# method names while `EscapeFromTushonka.exe` is still running, so traces show real C# and C++ function names instead of raw hex addresses.

## Why This Exists & The Problems It Solves

Debugging and optimizing a heavily modded SPT setup (often 100-150+ plugins) usually runs into the same six walls:

- **Eyeballing an FPS counter lies**: Clouds drifting past `0.4` quietly turn off sun shadows mid-test, a bot wave spawns 20 seconds in, or an unfocused game window after Alt-Tabbing changes CPU scheduling. A real optimization can easily look like noise or a regression. `SPT-Telemetry` freezes camera movement and weather, alternates `Baseline -> Test -> Baseline` passes, and flags drift, bursts, or cloud flips automatically.
- **Logs, frames, and CPU/GPU traces do not line up**: Game logs, Unity counters, PresentMon GPU metrics, and Windows CPU samples normally use different clocks, making it hard to tell whether a 45 ms hitch was a Mono GC pause, a shadow-culling spike, a GPU stall, or a bot raycast storm. Everything here shares Windows' hardware `QueryPerformanceCounter` (QPC) clock so every spike lines up to the microsecond.
- **Windows CPU traces hide C# method names**: Standard Windows traces (`wpr`) show native `UnityPlayer.dll` C++ functions, while C# methods from the base game and BepInEx plugins turn into unreadable hex addresses (`0x7ff...`) once the game closes. `SPT-Telemetry` resolves live Mono JIT methods and native code caves while `EscapeFromTushonka.exe` is still running and merges them with offline engine PDBs.
- **Always-on profilers distort what they measure**: Leaving Harmony profiling hooks attached for an entire raid adds steady per-frame overhead that masks small wins and skews traces. Surgical `probe` and native `alloc` runs attach only for a few seconds and unhook completely afterward.
- **Large modlist bugs are painful to narrow down**: Two mods patching the same method, a prefix short-circuiting another plugin, silent per-frame exceptions, UI layout rebuild loops, or static references leaking dead raid objects are tedious to hunt one plugin at a time. Live snapshots and `F10` `.zip` bundles capture all of that state in one shot, whether you are debugging locally or triaging a player's bug report.
- **Manual test loops are slow to repeat**: Clicking menus, reading screenshots, and comparing CSVs by hand burns hours. Because every action, snapshot, benchmark, and SQL report works over the same CLI, both human modders and AI coding agents can inspect live state, benchmark a change, pinpoint the exact slow method, and verify the fix in minutes.

## For Players: 24/7 Bug Reporting (No Tools Needed)

You do **not** need Python, DuckDB, PowerShell, or Administrator access to use `SPT-Telemetry` as a bug reporter:

1. Download `SPT-Telemetry-<version>.zip` from GitHub Releases and extract the `BepInEx/` folder into your SPT install folder (it installs `BepInEx/plugins/ODT-Telemetry/`).
2. Play normally. With the default settings, no local HTTP port is opened, remote control is disabled, and heavy post-raid reflection scans stay off.
3. Hit a stutter, freeze, error, or mod bug? Press **`F10`** once. A brief top-left banner confirms the save.
4. Open `BepInEx/plugins/ODT-Telemetry/captures/` and drag the newest `<timestamp>_<map>_replay.zip` file into Discord or a GitHub issue.

Each `F10` `.zip` typically compresses to a few hundred KB and contains:

- `SUMMARY.md`: plain-English triage summary (hardware, RAM/VRAM health, FPS/hitch stats, top attributed errors, freeze/hitch stacks, and key warnings).
- `frames.csv` and `events.jsonl`: the last 60 seconds of per-frame timings, draw/shadow/camera counts, GC collections, and timestamped error/watchdog events.
- `status.json` and `replay_manifest.json`: hardware/memory/pagefile/VRAM summary, local server mod inventory, current screen/map/FPS stats, and a quick triage summary.
- `snapshots/`: live snapshots for `errors`, `hangs`, `session_raids`, `bots`, `player_state`, `mods`, `configs_changed`, `harmony`, `mipstreaming`, `culling`, `memory`, `shadows`, `scene`, `ui`, and `leaks`.
- `logs/`: head+tail preserved, spam-collapsed copies of `LogOutput.log`, `Player.log`, `Player-prev.log`, and the latest game `Logs/log_*/*.log` files.

Personal paths, Windows usernames, profile IDs/names, session tokens, sensitive config values, and non-loopback server URLs/IPs are automatically redacted inside the `.zip` archive (`Flight Recorder -> Scrub Personal Paths And Profile IDs`, on by default). Any mod author who receives your `.zip` can read `SUMMARY.md`, feed a single `.zip` into `.\telem.ps1 report path\to\replay.zip --print`, or batch-triage a folder of multiple replays with `.\telem.ps1 triage path\to\replays_folder\`.

## Safe Defaults & `F12` Settings

All sensitive or heavy features are **off by default** so end users can run the plugin safely 24/7. Modders can toggle the `Control Plane` switches **live in BepInEx `F12`** (or `BepInEx/config/com.odt.telemetry.cfg`) without restarting the game:

| `F12` Setting | Default | What It Controls |
|---|---|---|
| `Control Plane -> Enable HTTP Control Plane` | `false` | Opens the loopback-only `127.0.0.1:7777` HTTP server for `status`, `caps`, `snap`, `capture`, `flush`, `watch`, and live ETW JIT symbolization, and enables `Shift+F10`. Leave `false` for zero open ports. |
| `Control Plane -> Enable Remote Control` | `false` | Enables game/config control actions (`/action/*`: teleport, bots, weather, raid/menu control, live config/member edits), A/B benchmarks (`/bench/run` and `Ctrl+F10`), surgical Harmony probes (`/probe/run`), and Mono allocation profiling (`/alloc/run`). Turning it off live immediately aborts active runs and restores camera freeze, weather lock, and bot AI pause overrides. |
| `Flight Recorder -> Archive Replay As Zip` | `true` | Automatically packages every `F10` (and `/capture/flush`) replay into a single shareable `<capture_id>.zip` inside `captures/` on a background thread. |
| `Flight Recorder -> Scrub Personal Paths And Profile IDs` | `true` | Redacts Windows usernames, install root paths, profile IDs/names, session tokens, sensitive config keys, and non-loopback server URLs/IPs inside archived `.zip` bundles. |
| `Flight Recorder -> Always Time PlayerLoop Stages` | `true` | Injects Unity `PlayerLoop` stage and `FinishFrameRendering` present-wait timers continuously (`EarlyUpdate`, `FixedUpdate`, `Update`, `PreLateUpdate`, `PostLateUpdate`, `stage_present_wait_ms`) so `F10` captures always include stage and GPU-present wait splits. |
| `Watchdogs -> Enable Freeze And Hitch Watchdog` | `true` | Runs the native Win32 watchdog thread (`OdtHangWatch.dll`) to capture MainThread stacks on hitches (`>= 250 ms`), multi-thread stack histograms on freezes (`>= 2,000 ms`), and sustained low-FPS bursts (`>= 50 ms` for `>= 3 s`) with live C# JIT symbol and per-mod CPU attribution on recovery. Toggleable live in `F12`. |
| `Watchdogs -> Auto Save Freeze Dumps To Disk` | `false` | When `false` (default), recovered freezes, hitches, and low-FPS bursts stay in memory for `F10` reports without creating standalone `captures/<ts>_hang` folders or HUD toasts; unrecovered 15 s deadlocks still write a raw native crash dump. |
| `Watchdogs -> Enable Post-Raid Static Leak Scan` | `false` | Automatically walks all loaded plugin assemblies after raid exit to find retained raid objects (`Player`, `BotOwner`, airdrops). Off by default for zero post-raid stutter; still available on demand via `snap leaks --param now=true` or `smoke`. |

Even when enabled, the loopback server (`:7777`) and watch daemon (`:7778`) reject non-loopback `Host` headers, browser `Origin` headers, cross-context `Sec-Fetch-Site`, non-loopback `Referer`, CORS preflights, and non-JSON `POST` content types.

### In-Game Hotkeys (`F12 -> Hotkeys`)

- **`F10`** - Always active. Flushes the last 60 seconds of frametimes, live diagnostic snapshots, and debug logs to `captures/`, and archives them into `<capture_id>.zip`.
- **`Shift+F10`** - Requires `Enable HTTP Control Plane`. Signals a running `.\telem.ps1 watch` daemon (`127.0.0.1:7778`) to run a coordinated WPR + PresentMon + live JIT capture without Alt-Tabbing.
- **`Ctrl+F10`** - Requires `Enable Remote Control`. Starts or aborts the configured A/B benchmark preset (`sun_shadows.json` by default).

## Prerequisites

### For Players (`F10` Bug Reports Only)

- **Windows 10/11 (x64)** and an **SPT 4.1.x** install (`4.1.6` tested). No external tools required.

### For Modders (Host CLI, Live Inspection, Probes, Alloc Profiler & Reports)

- **Python 3.10+** on `PATH` (standard library only, **zero `pip` packages required**):
  ```powershell
  winget install Python.Python.3.13
  ```
  Or (recommended) a `uv`-managed Python installation: https://docs.astral.sh/uv/getting-started/installation/#__tabbed_1_2
- **DuckDB CLI (`duckdb.exe`)** on `PATH` (builds Parquet files, `capture.duckdb`, reports, and runs SQL queries):
  ```powershell
  winget install DuckDB.cli
  ```

### Only If Building From Source

- **.NET 10 SDK** (targets `netstandard2.1` for the plugin and `net10.0` for offline self-tests):
  ```powershell
  winget install Microsoft.DotNet.SDK.10
  ```

### Optional (Deep Native C++ + Mono JIT CPU Traces & Hardware GPU Timings)

Live snapshots, ring captures, A/B frametime benchmarks, surgical Harmony probes, Mono allocation profiling, leak scans, and DuckDB reports all work **without** these tools and **without** Administrator rights. Install them only when you want native + Mono JIT CPU callstacks (`--etw`) and hardware CPU/GPU busy times (`--presentmon`):

- **Windows Performance Toolkit (`wpr.exe` and `xperf.exe`)**: Installed via the Windows ADK (`winget install Microsoft.WindowsADK`, select only **Windows Performance Toolkit**). Capturing requires an **Administrator PowerShell**.
- **Offline Unity & Mono Symbol Cache (`C:\symbols`)**: Resolves native `UnityPlayer.dll` and `mono-2.0-bdwgc.dll` C++ function names offline so `xperf` never hits the network. See [`docs/WORKFLOWS.md#1-setting-up-offline-unity-and-mono-symbols-optional-recommended-for---etw`](docs/WORKFLOWS.md#1-setting-up-offline-unity-and-mono-symbols-optional-recommended-for---etw).
- **Intel PresentMon 2.x CLI (`PresentMon-2.6.0-x64.exe` or newer)**: Open-source release from [GameTechDev/PresentMon](https://github.com/GameTechDev/PresentMon/releases). Place in `C:\Program Files\Intel\PresentMon\PresentMonConsoleApplication\`, put on `PATH`, or set `TELEM_PRESENTMON_EXE`. Requires **Administrator** (or `Performance Log Users` group).

## Installation

### Option A: Release ZIP (No .NET SDK Needed)

1. Download `SPT-Telemetry-<version>.zip` from GitHub Releases.
2. Extract it into your SPT root folder (for example `C:\Games\SPT` or `D:\Games\SPT`):
   - `BepInEx/plugins/ODT-Telemetry/` installs the client plugin (`ODT-Telemetry.dll`, native allocation profiler `OdtAllocProf.dll`, native freeze/hitch watchdog `OdtHangWatch.dll`, and default `presets/*.json`).
   - `SPT-Telemetry-Host/` installs the standalone host CLI (`telem.ps1`, `tools/`, `AGENTS.md`, `skills/`, `docs/`, `examples/`). When placed inside your SPT folder, `telem.ps1` auto-detects your SPT path automatically.
3. (Modders only) Verify your host environment:
   ```powershell
   .\SPT-Telemetry-Host\telem.ps1 doctor
   ```

### Option B: Clone and Build From Source

```powershell
git clone https://github.com/odt1/SPT-Telemetry.git
cd SPT-Telemetry

# Option 1: Pass your SPT path on the command line (default is C:\Games\SPT)
dotnet build Client\Telemetry.Client.csproj -c Debug -p:SptPath="D:\Games\SPT"

# Option 2: Or copy Spt.User.props.example -> Spt.User.props once and edit <SptPath>
Copy-Item Spt.User.props.example Spt.User.props
dotnet build Client\Telemetry.Client.csproj -c Debug
```

- **Debug builds** automatically deploy to `<SptPath>\BepInEx\plugins\ODT-Telemetry\` (protected by a `.spt-toolchain` marker; pass `-p:SptDeploy=false` to compile while the game is open).
- **Native DLLs (only if modifying `Native/*.c`)**: Prebuilt `Native\OdtAllocProf.dll` and `Native\OdtHangWatch.dll` are already checked in; rebuild both with MSYS2 UCRT64 `gcc` (zero `msvcrt.dll` imports):
  ```powershell
  & 'C:\Program Files\Git\bin\bash.exe' Native/build.sh
  ```
- **Release ZIP packaging** (cleans `Client\bin\Release`, verifies plugin, native DLLs, presets, and host CLI files, and writes spec-compliant `/` ZIP entries):
  ```powershell
  pwsh -NoProfile -File tools\package.ps1 -SptPath "D:\Games\SPT"
  # Writes dist/SPT-Telemetry-1.0.0.zip
  ```
- **Run offline tests** (pass `-p:SptPath="D:\Games\SPT"` if your install is not at `C:\Games\SPT`):
  ```powershell
  dotnet run --project Tests\Telemetry.Tests\Telemetry.Tests.csproj -p:SptPath="D:\Games\SPT"
  python -W default -m unittest discover -s tools\telem\tests -v
  ```
- **Optional global CLI install** (exposes `telem` and `spt-telem` on `PATH`):
  ```powershell
  pip install -e .
  ```

### Environment Variables (Optional Overrides)

| Variable | Default | Purpose |
|---|---|---|
| `TELEM_SPT_PATH` / `SPT_PATH` | Auto-detected from parent dir, else `C:\Games\SPT` | SPT install root for log harvesting and default capture directory |
| `TELEM_CAPTURES_DIR` | `<SPT_PATH>\BepInEx\plugins\ODT-Telemetry\captures` | Where `latest` / `latest~N` aliases and captures resolve |
| `TELEM_SYMBOLS_PATH` | `srv*C:\symbols` | Offline `_NT_SYMBOL_PATH` passed to `xperf -quiet` |
| `TELEM_DUCKDB_EXE` | Auto-discovered on `PATH` | Custom path to `duckdb.exe` |
| `TELEM_PRESENTMON_EXE` | Auto-discovered on `PATH` or `Program Files\Intel\PresentMon\...` | Custom path to `PresentMon-*-x64.exe` |
| `TELEM_WPR_EXE` / `TELEM_XPERF_EXE` | Auto-discovered on `PATH` or Windows Performance Toolkit dir | Custom paths to WPR / xperf |

## Modder Quickstart & Core Commands

Launch the game, open BepInEx **`F12` -> Telemetry -> Control Plane**, and enable **`Enable HTTP Control Plane`** (for `status`, `caps`, `snap`, `capture`, `flush`, and `watch`). Also enable **`Enable Remote Control`** when you want `action`, `bench`, `probe`, `alloc`, `smoke`, or `Ctrl+F10`.

```powershell
# 1. Check installed tools, elevation, and live connection to the game
.\telem.ps1 doctor

# 2. See live game state (screen, map, FPS, weather, shadows, bots, GC) and available endpoints
.\telem.ps1 status
.\telem.ps1 caps

# 3. Debug live subsystems in real time (no Admin required)
.\telem.ps1 snap mods
.\telem.ps1 snap configs --param changed_only=true
.\telem.ps1 snap harmony --param collisions_only=true
.\telem.ps1 snap errors
.\telem.ps1 snap leaks --param now=true
.\telem.ps1 snap bots
.\telem.ps1 snap shadows
.\telem.ps1 snap culling
.\telem.ps1 snap memory
.\telem.ps1 snap mipstreaming
.\telem.ps1 snap hangs
.\telem.ps1 snap session_raids
.\telem.ps1 snap ui

# 4. Measure your mod's exact C# method timings (us precision) or live Mono allocations (no Admin required)
.\telem.ps1 probe bot_update --duration 5
.\telem.ps1 probe physics_casts --duration 5 --callers --alloc
.\telem.ps1 probe --file examples\presets\probe_custom_mod.json --duration 5
.\telem.ps1 alloc --duration 10 --gc-after

# 5. Run a synchronized capture or bracketed A/B benchmark
#    (Run from Administrator PowerShell for --etw --presentmon; omit them for non-Admin frametime runs.
#     Commands wait 3 s by default so you can Alt-Tab back to the game, check focus, and beep when done.)
.\telem.ps1 capture --duration 15 --tag streets_sun --snapshots shadows,bots --print
.\telem.ps1 bench sun_shadows.json --tag sun_v2 --etw --presentmon --snapshots shadows
.\telem.ps1 bench --file examples\presets\ab_config_toggle.json --etw --presentmon

# 6. Turn any capture folder or shared player F10 .zip into a report, batch-triage multiple zips, diff two runs, or query SQL
.\telem.ps1 report latest --rebuild --print
.\telem.ps1 report path\to\20261205-121608_replay.zip --print
.\telem.ps1 triage path\to\player_replays_folder\
.\telem.ps1 compare latest~1 latest --phases-a 0,2,4 --phases-b 0,2,4
.\telem.ps1 sql latest "SELECT phase_name, n, ROUND(p50_dt, 2) AS p50_ms, ROUND(p95_dt, 2) AS p95_ms FROM v_phase_summary"

# 7. Run a 10-minute automated smoke suite from MainMenu (UI + raid load + bot A/B + endurance + leaks)
.\telem.ps1 smoke --location bigmap --duration 600

# 8. Start the watch daemon so pressing Shift+F10 in-game triggers a deep capture without Alt-Tabbing
.\telem.ps1 watch --duration 15 --snapshots shadows,bots
```

> **Windows PowerShell 5.1 quoting note**: PowerShell 5.1 strips unescaped double quotes passed to native commands. Whenever passing JSON bodies to `action`, `bench`, or `probe`, pipe via stdin (`@' {...} '@ | .\telem.ps1 action ... --file -`) or pass `--file path.json`.

### Using With an AI Coding Agent

Point any coding agent at this repo or your extracted `SPT-Telemetry-Host/` folder and ask it to debug or profile your mod:

> "Read `AGENTS.md` and `skills/spt-telemetry/SKILL.md`. Run `.\telem.ps1 doctor --json`, inspect my mod `com.example.mymod`, build an A/B benchmark toggling its main feature, and find our top CPU and allocation hotspots."

Because the included docs describe every endpoint, schema, PowerShell quoting rule, and benchmark confound check, the agent can run the full loop without guesswork.

## Understanding Capture Outputs

Every capture lives in `<SPT_PATH>\BepInEx\plugins\ODT-Telemetry\captures\<yyyyMMdd-HHmmss>_<map>_<tag>\` (plus `<capture_id>.zip` for `F10` / `flush` replays) and produces three layers:

1. **Readable Summary (`report.md` and `report.json`)**:
   - **Bottleneck verdict**: Classifies CPU-Main vs. CPU-Render vs. GPU-Bound vs. Stutter/GC-Bound.
   - **Confound checks**: Flags camera movement, cloudiness crossing `0.4` (where the base game disables sun shadows), GC pauses, bot count swings, baseline drift, sawtooth jitter, and transient engine bursts so you know whether a result is trustworthy.
   - **A/B diff tables**: Compares each test phase against the average of its surrounding baselines (`Δmedian` + 95% confidence interval, CPU/Main/Optic/GPU deltas, shadow-caster deltas, and top ETW CPU movers).
   - **Automatic splits**: Generates a Scoped vs. Unscoped breakdown whenever a capture contains both states, plus a per-bot scaling regression when bot counts vary.
2. **Queryable Analytics Database (`capture.duckdb` + Parquet files)**:
   - `frames`: 66 QPC-timestamped columns per frame (frametime, main thread, render thread, draw/setpass/shadow-caster counts, main + optic camera cull/draw, 5 `PlayerLoop` stages + present wait, GC/heap, pose, weather/sun, bot counts, and 2 Hz DXGI VRAM / NVML GPU metrics).
   - `presentmon`: Hardware CPU/GPU busy, wait, display latency, present mode, and dropped-frame flags.
   - `etw_samples`: CPU callstack samples across `Main`, `Render`, `JobWorker`, and `Other` threads with native C++ symbols, `NativeCave`, and live-resolved `MonoJIT` C# methods.
   - Pre-built views: `phases`, `v_frames_gpu`, `v_phase_summary`, and `v_etw_hotspots`.
3. **Raw Snapshots & Logs (`snapshots/*.json`, `logs/`, `logs_slice/`)**:
   - Exact JSON snapshots for every requested domain, plus harvested `LogOutput.log`, `Player.log`, game logs, WER crash dump inventory, WAL-safe `RaidReview` SQLite copy, and recent `ModProfiler` exports.

```powershell
# Example: Top 10 Main-thread hotspots (Native C++ + resolved Mono C# JIT) in the latest capture
.\telem.ps1 sql latest "SELECT module, symbol, is_jit, samples, pct_role FROM v_etw_hotspots WHERE thread_role = 'Main' ORDER BY samples DESC LIMIT 10"

# Example: Parse report.json and assert a performance budget from Python
python examples\scripts\parse_report.py latest
```

See [`docs/DATA_SCHEMA.md`](docs/DATA_SCHEMA.md) for every column definition and [`examples/sql/cookbook.sql`](examples/sql/cookbook.sql) for ready-to-run SQL queries.

## Documentation Index

| Document | Purpose |
|---|---|
| [`AGENTS.md`](AGENTS.md) | Zero-setup entry point and operational rules for AI coding agents |
| [`skills/spt-telemetry/SKILL.md`](skills/spt-telemetry/SKILL.md) | Portable agent skill / runbook |
| [`docs/WORKFLOWS.md`](docs/WORKFLOWS.md) | Step-by-step playbooks for manual, scripted, and agent profiling + offline symbol setup |
| [`docs/HTTP_API.md`](docs/HTTP_API.md) | Complete `127.0.0.1:7777` HTTP/JSON API, snapshots, actions, mutators, and preset specs |
| [`docs/DATA_SCHEMA.md`](docs/DATA_SCHEMA.md) | Full 66-column frame schema, DuckDB views, `report.json` format, and SQL cookbook |
| [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) | Internal design: QPC clock alignment, ring buffer, A/B runner, surgical probes, and live JIT resolver |
| [`docs/PLAYER_BUG_REPORT_MODE.md`](docs/PLAYER_BUG_REPORT_MODE.md) | Design spec & milestone status for 24/7 player mode (shipped M3/M6 and planned ultra-lite mode, crash black box, and M7+ diagnostics) |
| [`examples/`](examples/) | Template A/B preset, custom probe preset, DuckDB SQL cookbook, PowerShell script, and Python parser |

## Roadmap: Next Player-Mode Milestones

Today's default settings already make `SPT-Telemetry` safe to leave installed 24/7 with automatic privacy scrubbing, plain-English `SUMMARY.md`, and the native `OdtHangWatch.dll` freeze/hitch watchdog. Upcoming milestones documented in [`docs/PLAYER_BUG_REPORT_MODE.md`](docs/PLAYER_BUG_REPORT_MODE.md) go even further:

- **Ultra-lite 24/7 mode (M1-M2)**: Optional mode disabling continuous `ProfilerRecorder` counters, camera hooks, and ETW registration for `< 0.02 ms/frame` idle overhead.
- **Crash black box & next-launch crash report (M7)**: File-backed crash black box that survives hard crashes or kills and automatically bundles faulting-module and crash-dump context on the next launch.
- **Session diff & install integrity checks (M8-M9, M12)**: Record per-session mod/config hashes to show what changed since your last clean session, verify client/server mod pairing, and flag environment or injected-overlay hazards.
- **Deeper runtime forensics (M10-M11, M13-M15)**: Swallowed first-chance exception counters, 1 Hz memory/VRAM/TDR health timelines, offline known-issues rules, backend request timing, and a one-line "What happened?" note on `F10`.

## License

MIT License - see [`LICENSE`](LICENSE).
