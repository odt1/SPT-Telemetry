# SPT-Telemetry

> **Alpha Release (`0.1.0-alpha.3`)** - Built for **SPT 4.1.x** (`4.1.6` tested, Unity 2022.3.43f1, BepInEx 5). Primarily aimed at SPT mod developers, performance engineers, and coding-agent workflows.

`SPT-Telemetry` is a self-contained client telemetry and autonomous control plugin (`ODT-Telemetry.dll`) and zero-dependency Python + DuckDB host toolkit for profiling, A/B benchmarking, controlling and debugging modded SPT clients. It unifies in-game frame counters, Unity camera and `PlayerLoop` stage timings, Intel PresentMon GPU/Present metrics, and symbolized Native C++ + live Mono C# JIT ETW traces onto one shared hardware `QueryPerformanceCounter` (QPC) clock inside a single queryable DuckDB bundle (`capture.duckdb`), 60 second instant-replay ring buffer and human/LLM-readable report (`report.md` / `report.json`).

## Why This Exists (The Problems It Solves)

Performance and stability work on a heavily modded SPT client (100–150+ BepInEx plugins) usually breaks down for six concrete reasons:

- **Eyeballing an FPS counter lies**: Cloud cover drifting past `0.4` shuts off sun shadows mid-test, a bot wave spawns 20 seconds in, or an unfocused window after Alt-Tabbing skews CPU scheduling — turning a real optimization into noise or a false regression.
- **Unaligned clocks**: Game logs, Unity counters, PresentMon GPU metrics, and Windows ETW CPU samples normally live on different timestamps, making it painful to tell whether a 45 ms hitch was a Mono Gen0 GC pause, a shadow-caster culling spike, a GPU stall, or a bot raycast storm.
- **Unresolved Mono JIT addresses in ETW traces**: Windows Performance Recorder (`wpr`) sees native `UnityPlayer.dll` C++ frames, while every C# method in the base game and BepInEx plugins shows up as anonymous hex addresses (`0x7ff...`) once the game exits.
- **Always-on profilers distort what they measure**: Permanent Harmony profiling hooks add steady overhead across every frame, masking small wins and polluting ETW traces.
- **150-mod interactions are opaque**: Multi-mod Harmony prefix short-circuits, stacked transpilers, Mono `gshared` generic patch crashes, silent per-frame exceptions, unexpected `GCMode` flips, UI `RectTransform` rebuild storms, and post-raid static references retaining dead raid objects are tedious to hunt one plugin at a time.
- **Human-only workflows don't scale to coding agents**: Clicking menus, reading screenshots, and hand-correlating CSVs wastes hours when an autonomous coding agent could inspect live state, run a bracketed A/B sweep, query SQL, pinpoint the exact offending method, patch it, and re-verify in minutes.

`SPT-Telemetry` solves all six in one tool:

- **Shared hardware QPC clock** across in-game frames, native ETW markers (`advapi32!EventWriteString` under provider `{6B7E4F12-9C3A-4D88-B21E-0D77E1E00001}`), and PresentMon 2.6.x (`--qpc_time --v2_metrics`).
- **Bracketed interleaved A/B runner (`Base_0 -> Test_0 -> Base_1 -> ...`)** with automatic camera freeze, weather lock, BepInEx `SaveOnConfigSet = false` rollback safety, flanking-baseline median deltas, 95% bootstrap confidence intervals, and confound detectors (`BASELINE_DRIFT`, `SAWTOOTH_JITTER`, `ENGINE_BURST`, cloud-shadow warnings).
- **Live Mono JIT & native code cave symbolization** via `mono_jit_info_table_find` while `EscapeFromTushonka.exe` is still running, merging resolved C# plugin/game frames with offline `UnityPlayer.dll` and `mono-2.0-bdwgc.dll` PDBs.
- **Time-boxed surgical Harmony probes** that attach for 3–10 seconds using a thread-local nesting stack, measure exact `calls/f`, `incl ms/f`, `self ms/f`, and sampled caller stacks, and completely unpatch themselves afterward.
- **Native Mono BDWGC allocation profiler (`OdtAllocProf.dll`, `.\telem.ps1 alloc`)** that attaches directly to `mono-2.0-bdwgc.dll`'s profiler API for 5–30 seconds with zero managed allocations in the callback, capturing exact `MB/s` per allocated type, thread, owner assembly, and symbolized managed callstack (`--gc-after` separates live heap leaks from short-lived garbage churn) — works without Administrator privileges.
- **Full modlist auditing** (`harmony`, `errors`, `leaks`, `ui`, `bots`, `shadows`, `scene`, `mods`, `configs`) plus a staged 10-minute systems smoke suite (`smoke`) covering Main Menu UI, raid load, bot AI A/B, endurance heap slope, raid unload, and post-raid leak scanning across every loaded plugin assembly.

## Manual & Scripted Workflows vs. LLM / Agent-Driven Workflows

`SPT-Telemetry` is intentionally built to serve both human modders and zero-setup AI coding agents with the exact same primitives.

| Dimension | Manual / Hotkey & Scripted Workflow | LLM / Coding-Agent Workflow |
|---|---|---|
| **Entry point** | In-game `F10` / `Shift+F10` / `Ctrl+F10` hotkeys, or PowerShell scripts calling `.\telem.ps1` | Agent reads [`AGENTS.md`](AGENTS.md) and [`skills/spt-telemetry/SKILL.md`](skills/spt-telemetry/SKILL.md), then runs `.\telem.ps1 doctor --json` |
| **Live inspection** | Run `.\telem.ps1 snap shadows`, `snap bots`, `snap leaks`, or inspect `BepInEx` `F12` settings | Agent queries `/status`, `/caps`, and `/snapshot/*` JSON to verify exact runtime state before touching code |
| **A/B benchmarking** | Press `Ctrl+F10` in-raid or run `.\telem.ps1 bench sun_shadows.json --etw --presentmon` from Admin PowerShell | Agent writes a custom `ExperimentSpec` JSON toggling your mod's config keys, hands you one copy-paste elevated command (with built-in 3 s Alt-Tab countdown + completion beep), and reads `report.md` / `report.json` |
| **Root-cause drilldown** | Open `report.md` or run saved queries from [`examples/sql/cookbook.sql`](examples/sql/cookbook.sql) | Agent runs targeted `.\telem.ps1 sql latest "..."` queries against `capture.duckdb`, launches 5 s surgical `probe`s with `--callers`, and diffs before/after builds with `.\telem.ps1 compare` |
| **Best suited for** | Quick hitch replays (`F10`), repeatable CI/regression scripts ([`examples/scripts/quick_ab_test.ps1`](examples/scripts/quick_ab_test.ps1)), verifying a tweak while playing | Deep multi-hop CPU/GPU/GC/leak investigations across large modpacks, automated optimization loops, and generating structured diagnostic reports |

### Example: Manual / Hotkey Workflow (Zero CLI Required for Replays)

1. Install the plugin and launch the game normally.
2. Notice a hitch, bug, or stuck bot in raid? Press **`F10`** to flush the last 60 seconds of the zero-alloc ring buffer (57 columns/frame), QPC-aligned error/watchdog events, live diagnostic snapshots (`errors`, `bots`, `player_state`, `mods`, `configs_changed`, `harmony`, `mipstreaming`, `shadows`, `scene`, `ui`, `leaks`), and debug logs (`Player.log`, `LogOutput.log`, latest game `Logs/log_*/*.log`) into `BepInEx/plugins/ODT-Telemetry/captures/`, and automatically archive the bundle into a single shareable `<capture_id>.zip` (`Flight Recorder -> Archive Replay As Zip`, enabled by default).
3. Want a full WPR CPU + PresentMon GPU + live Mono JIT capture without Alt-Tabbing? Start `.\telem.ps1 watch` once in an Administrator PowerShell window, then press **`Shift+F10`** in-game whenever you want a 15-second deep capture.
4. Want to run a quick A/B preset from inside the game? Press **`Ctrl+F10`** to run the preset configured in `F12` (`sun_shadows.json` by default).
5. Turn any raw `F10` replay directory or shared `<capture_id>.zip` archive into a full DuckDB database + Markdown report at any time with `.\telem.ps1 report latest --rebuild --print` (or `.\telem.ps1 report path\to\replay.zip --print`).

### Example: Scripted PowerShell Workflow

```powershell
# Save your test spot once, lock clear sun, run an elevated ETW+PresentMon A/B sweep, and compare two captures
@'
{"save":"streets_lexos_sun"}
'@ | .\telem.ps1 action raid pose --file -

.\telem.ps1 bench sun_shadows.json --etw --presentmon --snapshots shadows
.\telem.ps1 compare latest~1 latest --phases-a 0,2,4 --phases-b 0,2,4
```

See [`examples/scripts/quick_ab_test.ps1`](examples/scripts/quick_ab_test.ps1) and [`examples/scripts/parse_report.py`](examples/scripts/parse_report.py) for complete copy-paste scripts.

### Example: Zero-Setup LLM / Coding-Agent Workflow

Point any coding agent (Cursor, Windsurf, Codex, Claude Code, Antigravity, Aider, etc.) at this repository or the extracted `SPT-Telemetry-Host/` folder and ask it to profile your mod:

> "Read `AGENTS.md` and `skills/spt-telemetry/SKILL.md`. Run `.\telem.ps1 doctor --json`, inspect my mod `com.example.mymod`, build an A/B benchmark toggling its main feature, and find our top CPU and allocation hotspots."

Because `AGENTS.md`, `skills/spt-telemetry/SKILL.md`, `docs/HTTP_API.md`, and `docs/DATA_SCHEMA.md` document every endpoint, schema, PowerShell quoting rule, and confound trap from scratch, the agent requires zero prior knowledge of this tool.

## Prerequisites

### Required (Core Telemetry, Snapshots, Benchmarks, Probes, DuckDB Reports)

- **Windows 10/11 (x64)** and an **SPT 4.1.x** install (`4.1.6` verified).
- **Python 3.10+** on `PATH` (standard library only — **zero `pip` packages required**):
  ```powershell
  winget install Python.Python.3.13
  ```
  OR (recommended) `uv` managed `python` installation - https://docs.astral.sh/uv/getting-started/installation/#__tabbed_1_2

- **DuckDB CLI (`duckdb.exe`)** on `PATH` (used to build Parquet files, `capture.duckdb`, reports, and SQL queries):
  ```powershell
  winget install DuckDB.cli
  ```

### Required Only When Building from Source

- **.NET 10 SDK** (targets `netstandard2.1` for the client plugin and `net10.0` for offline self-tests):
  ```powershell
  winget install Microsoft.DotNet.SDK.10
  ```

### Optional (Deep Native + Mono JIT CPU Profiling & Hardware GPU/Present Metrics)

All live snapshots, ring captures, A/B frametime benchmarks, surgical Harmony probes, leak scans, and DuckDB reports work **without** these tools and **without** Administrator privileges. Install them when you want native C++ + Mono JIT CPU callstacks (`--etw`) and hardware CPU/GPU busy times (`--presentmon`):

- **Windows Performance Toolkit (`wpr.exe` and `xperf.exe`)**: Installed via the Windows Assessment and Deployment Kit (ADK) — select only **Windows Performance Toolkit** in the installer (`winget install Microsoft.WindowsADK`). Requires an **Administrator PowerShell** when capturing.
- **Offline Unity & Mono Symbol Cache (`C:\symbols`)**: Required for readable `UnityPlayer.dll` and `mono-2.0-bdwgc.dll` C++ function names inside ETW traces. Pre-populate once offline using `symchk.exe` (from Debugging Tools for Windows / Windows SDK) against Microsoft + Unity symbol servers (`https://symbolserver.unity3d.com`) so `xperf` never hits the network during post-processing. See [`docs/WORKFLOWS.md#setting-up-offline-unity-and-mono-symbols`](docs/WORKFLOWS.md#setting-up-offline-unity-and-mono-symbols).
- **Intel PresentMon 2.x CLI (`PresentMon-2.6.0-x64.exe` or newer)**: Open-source release from [GameTechDev/PresentMon](https://github.com/GameTechDev/PresentMon/releases). Place in `C:\Program Files\Intel\PresentMon\PresentMonConsoleApplication\`, put on `PATH`, or point `TELEM_PRESENTMON_EXE` to the binary. Requires **Administrator** (or `Performance Log Users` group).

## Installation

### Option A: From a Release ZIP (No .NET SDK Needed)

1. Download `SPT-Telemetry-<version>.zip` from GitHub Releases.
2. Extract the archive into your SPT root folder (for example `C:\Games\SPT` or `D:\Games\SPT`):
   - `BepInEx/plugins/ODT-Telemetry/` installs the client plugin (`ODT-Telemetry.dll`, native allocation profiler `OdtAllocProf.dll`, and default `presets/*.json`).
   - `SPT-Telemetry-Host/` installs the standalone host CLI (`telem.ps1`, `tools/`, `AGENTS.md`, `skills/`, `docs/`, `examples/`). When placed inside your SPT folder, `telem.ps1` auto-detects your SPT path automatically.
3. Verify your host environment:
   ```powershell
   .\SPT-Telemetry-Host\telem.ps1 doctor
   ```

### Option B: Clone and Build from Source

```powershell
git clone https://github.com/odt1/SPT-Telemetry.git
cd SPT-Telemetry

# Option 1: Pass your SPT path on the command line (default is C:\Games\SPT)
dotnet build Client\Telemetry.Client.csproj -c Debug -p:SptPath="D:\Games\SPT"

# Option 2: Or copy Spt.User.props.example -> Spt.User.props once and edit <SptPath>
Copy-Item Spt.User.props.example Spt.User.props
dotnet build Client\Telemetry.Client.csproj -c Debug
```

- **Debug builds** automatically deploy to `<SptPath>\BepInEx\plugins\ODT-Telemetry\` (protected by a `.spt-toolchain` ownership marker; pass `-p:SptDeploy=false` to compile without deploying while the game is open).
- **Release ZIP packaging**:
  ```powershell
  pwsh -NoProfile -File tools\package.ps1 -SptPath "D:\Games\SPT"
  # Writes dist/SPT-Telemetry-0.1.0-alpha.3.zip
  ```
- **Run offline tests**:
  ```powershell
  dotnet run --project Tests\Telemetry.Tests\Telemetry.Tests.csproj
  python -W default -m unittest discover -s tools\telem\tests -v
  ```
- **Optional editable Python CLI install** (exposes `telem` and `spt-telem` globally):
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

## Safe End-User Defaults (`F12` Opt-In Switches)

Out of the box, `ODT-Telemetry.dll` runs in a safe passive mode for regular players:

- **Zero open local ports by default**: `Control Plane -> Enable HTTP Control Plane` defaults to `false`, so `127.0.0.1:7777` is not bound and `Shift+F10` host deep capture is inactive until you opt in.
- **Remote control disabled by default**: `Control Plane -> Enable Remote Control` defaults to `false`, so mutating actions (`/action/*`: teleport, bot spawn/clear/pause, weather overrides, raid/menu automation, live config/member edits), A/B benchmarks (`/bench/run` and `Ctrl+F10`), surgical Harmony probes (`/probe/run`), and native Mono allocation profiling (`/alloc/run`) stay blocked (`403 Forbidden`) until you explicitly enable them. Disabling it live in `F12` immediately aborts any running benchmark/probe/alloc/UI capture and restores camera freeze, weather lock, and bot AI pause overrides.
- **Instant bug/hitch replay (`F10`) works out of the box**: The trailing ring buffer, passive error/GC/PlayerLoop watchdogs, and `F10` full diagnostic + debug log flush run locally with no open ports, automatically packaging each replay into a single shareable `<capture_id>.zip` in `captures/` (`Flight Recorder -> Archive Replay As Zip`, default `true`), and automatic post-raid static leak scanning defaults to `false` for zero post-raid stutter.
- **Loopback CSRF hardening**: Even when enabled, the loopback control plane (`:7777`) and host watch daemon (`:7778`) reject non-loopback `Host` headers, `Origin`, cross-context `Sec-Fetch-Site`, non-loopback `Referer`, CORS preflights, and non-JSON `POST` content types.

Both `Control Plane` switches take effect **live in BepInEx `F12`** (or `BepInEx/config/com.odt.telemetry.cfg`) without restarting the game.

## Quickstart & Core Commands

Start the game with `ODT-Telemetry.dll` installed. To use the host CLI (`telem.ps1`), open BepInEx **`F12` -> Telemetry -> Control Plane** and enable **`Enable HTTP Control Plane`** (for `status`, `caps`, `snap`, `capture`, `flush`, `watch`, and live ETW JIT symbolization; check `BepInEx/LogOutput.log` for `Control plane listening on http://127.0.0.1:7777/`). Also enable **`Enable Remote Control`** when you want `action`, `bench`, `probe`, `alloc`, `smoke`, or `Ctrl+F10`.

```powershell
# 1. Verify prerequisites, tools, elevation, and live game reachability
.\telem.ps1 doctor

# 2. Check live game state (map, screen, pose, FPS, weather, shadows, bots, GC)
.\telem.ps1 status
.\telem.ps1 caps

# 3. Inspect live subsystems (works without Administrator)
.\telem.ps1 snap mods
.\telem.ps1 snap configs --param changed_only=true
.\telem.ps1 snap shadows
.\telem.ps1 snap bots
.\telem.ps1 snap harmony --param collisions_only=true
.\telem.ps1 snap errors
.\telem.ps1 snap leaks --param now=true
.\telem.ps1 snap ui

# 4. Run a coordinated live capture (Admin PowerShell for WPR ETW + PresentMon; add --no-etw --no-presentmon if non-Admin)
# `capture`, `bench`, and `probe` wait 3 s by default so you can Alt-Tab back into the game, check window focus, and beep when done.
.\telem.ps1 capture --duration 15 --tag streets_sun --snapshots shadows,bots --print

# 5. Run a bracketed interleaved A/B benchmark (built-in preset or your own JSON file)
.\telem.ps1 bench sun_shadows.json --etw --presentmon --snapshots shadows
.\telem.ps1 bench --file examples\presets\ab_config_toggle.json --etw --presentmon

# 6. Run a 5-second zero-residue surgical Harmony probe or a 10-second live Mono allocation profile (no Admin required)
.\telem.ps1 probe bot_update --duration 5
.\telem.ps1 probe physics_casts --duration 5 --callers
.\telem.ps1 probe --file examples\presets\probe_custom_mod.json --duration 5
.\telem.ps1 alloc --duration 10 --gc-after

# 7. Bundle, report, compare, and query SQL
.\telem.ps1 report latest --rebuild --print
.\telem.ps1 compare latest~1 latest --phases-a 0,2,4 --phases-b 0,2,4
.\telem.ps1 sql latest "SELECT phase_name, n, ROUND(p50_dt, 2) AS p50_ms, ROUND(p95_dt, 2) AS p95_ms FROM v_phase_summary"

# 8. Run the staged 10-minute systems smoke suite from MainMenu (UI + Raid Load + Bots A/B + Endurance + Unload + Post-Raid Leaks)
.\telem.ps1 smoke --location bigmap --duration 600

# 9. Zero-Alt-Tab watch daemon (press Shift+F10 in-game to trigger a full ETW+PresentMon capture)
.\telem.ps1 watch --duration 15 --snapshots shadows,bots
```

> **Windows PowerShell 5.1 quoting note**: PowerShell 5.1 strips unescaped double quotes passed to native commands. Whenever passing JSON bodies to `action`, `bench`, or `probe`, always pipe via stdin (`@' {...} '@ | .\telem.ps1 action ... --file -`) or pass `--file path.json`.

### In-Game Hotkeys (Configurable via BepInEx `F12`)

- **`F10`** - Always active. Flushes trailing instant-replay ring buffer (`60 s` default), QPC-aligned error/watchdog events, full live diagnostic snapshots, and debug logs (`Player.log`, `LogOutput.log`, latest game `Logs/log_*/*.log`) to `BepInEx/plugins/ODT-Telemetry/captures/` and archives them into a shareable `<capture_id>.zip` (configurable via `Flight Recorder -> Archive Replay As Zip`, default `true`).
- **`Shift+F10`** - Requires `Control Plane -> Enable HTTP Control Plane` (`false` by default). Signals `.\telem.ps1 watch` on `127.0.0.1:7778` to run a coordinated WPR + PresentMon + live JIT capture without Alt-Tabbing.
- **`Ctrl+F10`** - Requires `Control Plane -> Enable Remote Control` (`false` by default). Starts or aborts the configured benchmark preset (`DefaultBenchPreset`, `sun_shadows.json` by default).

## Parsing and Using the Resulting Data

Every capture lives in `<SPT_PATH>\BepInEx\plugins\ODT-Telemetry\captures\<yyyyMMdd-HHmmss>_<map>_<tag>\` and produces three complementary layers:

1. **Human & LLM Executive Summary (`report.md` and `report.json`)**:
   - **Executive Verdict** classifying CPU-Main vs. CPU-Render vs. GPU-Bound (using PresentMon `cpu_busy_ms` / `gpu_busy_ms`, or falling back cleanly to Unity `main_thread_ms` when PresentMon is absent).
   - **Confound Checks**: automatic warnings for camera movement (`max_cam_turn`), cloud transitions across `0.4` (sun-shadow toggle threshold), GC frames, bot count drift, flanking-baseline drift, sawtooth jitter, and transient engine bursts (`>1.5 ms` outlier baselines).
   - **Per-Phase Summary & A/B Diff Table**: flanking-baseline median delta (`Δmedian`), 95% bootstrap CI, `ΔCPU`, `ΔMain`, `ΔOptic`, `ΔGPU`, `ΔShadowC`, and per-phase ETW top movers (`s/1k frames` and `% Role`).
   - **Scoped vs. Unscoped Split** (auto-generated on mixed captures with `>= 20` frames in each state) and **Bot-Scaling OLS Regression** (`dt_ms ~ intercept + β_alive*bots_alive + β_combat*bots_combat + β_visible*bots_visible + β_shadow*shadow_casters`).
2. **Queryable Analytics Database (`capture.duckdb` + ZSTD Parquet files)**:
   - `frames` (`frames.parquet`): 57 QPC-timestamped columns covering frametime, `ProfilerRecorder` draw/setpass/shadow-caster counters, nested `FPS Camera` + `BaseOpticCamera` cull/draw timings, 5-stage `PlayerLoop` breakdown, GC/heap, pose, weather/sun, and 2 Hz bot/ragdoll/animator scalars.
   - `presentmon` (`presentmon.parquet`): normalized hardware CPU/GPU busy, wait, display latency, present mode, and dropped-frame flags.
   - `etw_samples` (`etw_samples.parquet`): QPC-timestamped CPU samples across `Main`, `Render`, `JobWorker`, and `Other` threads with native C++ symbols, `NativeCave`, `DynamicCode`, and live-resolved `MonoJIT` C# methods.
   - Pre-built SQL views: `phases`, `v_frames_gpu` (±50 ms QPC `ASOF LEFT JOIN`), `v_phase_summary`, and `v_etw_hotspots` (noise-filtered).
3. **Structured Snapshots & Forensic Harvest (`snapshots/*.json`, `logs_slice/`, `smoke_summary.md`)**:
   - Raw JSON snapshots for every requested domain, plus harvested `LogOutput.log`, `Player.log`, `*application.log` GC lines, WER crash dump inventory, WAL-safe `RaidReview` SQLite snapshot, and recent `ModProfiler` exports.

```powershell
# Example: Top 10 Main-thread hotspots (Native C++ + resolved Mono C# JIT) in the latest capture
.\telem.ps1 sql latest "SELECT module, symbol, is_jit, samples, pct_role FROM v_etw_hotspots WHERE thread_role = 'Main' ORDER BY samples DESC LIMIT 10"

# Example: Parse report.json and assert a performance budget from Python
python examples\scripts\parse_report.py latest
```

See [`docs/DATA_SCHEMA.md`](docs/DATA_SCHEMA.md) for every column definition and [`examples/sql/cookbook.sql`](examples/sql/cookbook.sql) for ready-to-run queries.

## Documentation Index

| Document | Purpose |
|---|---|
| [`AGENTS.md`](AGENTS.md) | Zero-setup entry point and operational rules for LLM / AI coding agents |
| [`skills/spt-telemetry/SKILL.md`](skills/spt-telemetry/SKILL.md) | Portable agent skill / runbook (drop into any agent's skills directory) |
| [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) | Deep dive into QPC clock alignment, zero-alloc flight recorder, A/B runner, surgical probes, and live JIT resolution |
| [`docs/HTTP_API.md`](docs/HTTP_API.md) | Complete loopback `127.0.0.1:7777` HTTP/JSON API, snapshots, actions, mutators, and preset specs |
| [`docs/DATA_SCHEMA.md`](docs/DATA_SCHEMA.md) | Full 57-column frame schema, DuckDB views, `report.json` format, and parsing cookbook |
| [`docs/WORKFLOWS.md`](docs/WORKFLOWS.md) | Step-by-step playbooks for manual, scripted, and agent-driven profiling + offline symbol setup |
| [`docs/PLAYER_BUG_REPORT_MODE.md`](docs/PLAYER_BUG_REPORT_MODE.md) | **TODO / Design Spec**: 24/7 ultra-low-overhead End-User Player bug-snapshotting & privacy-scrubbed report bundler |
| [`examples/`](examples/) | Template A/B preset, custom probe preset, DuckDB SQL cookbook, PowerShell script, and Python parser |

## Roadmap & TODO: End-User Player Bug-Reporting Mode

Right now, `SPT-Telemetry` ships with safe end-user control defaults (`Enable HTTP Control Plane`, `Enable Remote Control`, and `Enable Post-Raid Static Leak Scan` all default to `false` so there are zero open ports, zero remote-control endpoints, and zero post-raid reflection stutters until you opt in live via `F12`), while keeping the full 36,000-frame ring buffer, `ProfilerRecorder` counters, camera hooks, passive watchdogs, and `F10` replay bundler active.

A major planned milestone is a dedicated **End-User Player Mode** (`PlayerBugReporter`) for regular, non-technical **players** who want to leave `SPT-Telemetry` installed 24/7 with near-zero overhead so that whenever a freeze, bug, stutter, or mod conflict happens, pressing one key produces a clean, privacy-scrubbed `.zip` bundle they can drag straight into a Discord support channel or GitHub issue — with **no Python, no DuckDB, no PowerShell, and no Administrator terminal required**.

Planned highlights (full architectural blueprint, per-subsystem overhead budget, privacy-scrubbing checklist, and player-facing instructions live in [`docs/PLAYER_BUG_REPORT_MODE.md`](docs/PLAYER_BUG_REPORT_MODE.md)):

- **Zero-network, near-zero-overhead 24/7 preset**: Disable the loopback HTTP server, disable continuous `ProfilerRecorder` / camera hooks and automatic post-raid reflection leak scans, shrink the ring buffer to a tiny dt/state-only circular log (`< 0.5 MB`, `< 0.02 ms/frame`), and keep only event-driven passive error/`GCMode`/`PlayerLoop` watchdogs active.
- **One-key Bug Snapshot Bundle (`F10`)**: Writes a single `Desktop\SPT-BugReport-<timestamp>.zip` containing the last 30–60 s frametime & world-state trace, installed mod list + versions, non-default BepInEx configs, deduplicated error stacks, Harmony collision summary, and the trailing slice of `LogOutput.log` / `Player.log` / GC logs, plus a friendly on-screen confirmation banner.
- **Automatic PII & path scrubbing**: Redacts Windows usernames (`C:\Users\<USER>\...`), custom drive labels, profile IDs/nicknames, and server URLs/tokens before writing the archive.
- **Zero-friction triage for mod authors**: Any mod developer receiving a player's `.zip` can feed it directly into `.\telem.ps1 report` or hand it to a coding agent for instant diagnosis.

## License

MIT License — see [`LICENSE`](LICENSE).
