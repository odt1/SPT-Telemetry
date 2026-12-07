# Design Spec & Roadmap: End-User Player Bug-Reporting Mode

> **Status (`1.0.0`)**: Safe 24/7 defaults (`Enable HTTP Control Plane = false`, `Enable Remote Control = false`, `Enable Post-Raid Static Leak Scan = false`), **M3** (in-process `PrivacyScrubber`, `SUMMARY.md`, head+tail spam-collapsed logs, and automatic `.zip` bundling on `F10`), host `report <replay.zip>` / `triage`, and **M6** (native `OdtHangWatch.dll` Freeze & Hitch Watchdog) are **shipped**. Ultra-lite 24/7 mode (**M1-M2**), remaining **M4-M5** polish, and extended diagnostics (**M7-M15**) remain planned milestones.

## 1. Problem Statement

`SPT-Telemetry` now ships safe-by-default for 24/7 player use: no local HTTP port is opened unless opted in, remote control is disabled, post-raid static reflection scans stay off, `F10` writes a self-contained privacy-scrubbed `<capture_id>.zip` with `SUMMARY.md` and head+tail spam-collapsed logs, and `OdtHangWatch.dll` captures freeze/hitch stacks natively.

However, the continuous flight recorder still keeps the full 66-column, 36,000-frame ring buffer (~7.5 MB) with 7 `ProfilerRecorder` counters, 3 camera hooks, `PlayerLoop` stage markers, and ETW provider registration active by default, and hard crashes or silent multi-session regressions still lack a file-backed crash black box and cross-session diff history.

**Goal**: Complete the remaining **`PlayerBugReporter` ultra-lite mode (M1-M2)** for `< 0.02 ms/frame` idle overhead and extended crash/environment diagnostics (**M7-M15**) so regular players can leave `ODT-Telemetry.dll` installed 24/7 with imperceptible cost and press `F10` (or restart after a hard crash) to hand mod authors complete evidence.

## 2. Shipped `1.0.0` Defaults vs. Target Ultra-Lite Player Mode

Every subsystem in `ODT-Telemetry.dll` has a clear cost profile. Here is what ships by default in `1.0.0` compared with the planned Ultra-Lite `PlayerBugReporter` mode (M1-M2):

| Subsystem | Shipped `1.0.0` Default | Planned Ultra-Lite Mode (M1-M2) | 24/7 Runtime Overhead in Ultra-Lite Mode |
|---|---|---|---|
| **Loopback HTTP Server (`127.0.0.1:7777`)** | **Disabled** (`Enable HTTP Control Plane = false`, `Enable Remote Control = false`; live-toggleable in `F12`) | **Disabled** (zero open sockets / zero `HttpListener` threads) | `0.00 ms/f`, `0 B` |
| **Flight Recorder (`RingRecorder`)** | Full 66 cols, 36k frames (~7.5 MB), 7 `ProfilerRecorder`s, 3 camera hooks (`Enable Flight Recorder = true`) | **Ultra-Lite Ring**: 7,200 frames (~60 s @ 120 FPS, `< 0.5 MB`), `dt_ms` + `gc_gen0_delta` + `mono_heap_mb` + 1 Hz coarse state (`map`, `in_raid`, `is_scoped`, `bots_alive`, `clouds`, `pos`); **zero `ProfilerRecorder`s, zero camera hooks** | `< 0.015 ms/f`, `0 B/f` alloc |
| **`PlayerLoop` Stage Timing** | **Enabled** (`Always Time PlayerLoop Stages = true` so `F10` includes stage and present-wait splits; ~0.004 ms/f measured across 16 live ETW traces) | **Disabled** (never modifies Unity `PlayerLoop`) | `0.00 ms/f` |
| **Passive Watchdogs** (`Application.logMessageReceivedThreaded`, BepInEx `ILogListener`, EFT NLog, `GCModeChanged`, `PlayerLoop.SetPlayerLoop`) | **Enabled** (`Enable Passive Watchdogs = true`, purely event-driven) | **Enabled** (purely event-driven, only fires when an error/exception/flip actually occurs) | `~0.00 ms/f` during normal play |
| **Freeze & Hitch Watchdog (`OdtHangWatch.dll`, M6)** | **Shipped & Enabled** (`Enable Freeze And Hitch Watchdog = true`, lock-free heartbeat ~5 ns/frame, native Win32 thread) | **Enabled** (opt-out in `F12`) | `~0.000005 ms/f`, `0 B/f` alloc |
| **Post-Raid Static Leak Scan** | **Disabled** (`Enable Post-Raid Static Leak Scan = false`; opt-in in `F12` or on-demand via `snap leaks --param now=true`) | **Disabled by default** (opt-in toggle in `F12` for players helping hunt memory leaks) | `0 ms` post-raid |
| **ETW `EventRegister` / `EventWriteString`** | Registered at startup | **Disabled** (no ETW provider registered unless user opts in) | `0.00 ms/f` |
| **On-Demand Bug Snapshot (`F10`, M3)** | **Shipped**: full `frames.csv`, `events.jsonl`, `status.json`, `SUMMARY.md`, live `snapshots/*.json`, head+tail spam-collapsed `logs/`, and privacy-scrubbed `<capture_id>.zip` in `captures/` (`Archive Replay As Zip = true`, `Scrub Personal Paths And Profile IDs = true`) | Same pure-C# `.zip` exporter with optional Desktop output folder and ultra-lite `frames_lite.csv` | One-shot ~50-150 ms async write only when player presses `F10` |
| **HUD Banner (`OnGUI`)** | Drawn only while capturing, benchmarking, probing, or flashing a 3.5 s confirmation toast | Drawn **only** for a few seconds after pressing `F10` or freeze recovery, skipped on all other frames | `0.00 ms/f` idle |

**Total idle footprint in `PlayerBugReporter` mode**: `< 0.02 ms/frame` (< 0.2% at 120 FPS), `0 B/frame` steady-state managed allocations, `< 1 MB` total memory, zero open network ports, zero background polling threads.

## 3. Proposed BepInEx Configuration Options (`F12`)

Add a single top-level mode selector in `Client/Config/TelemetryConfig.cs` (`[Mode]` section) plus minimal player-friendly settings:

| Setting | Type | Values / Default | Behavior |
|---|---|---|---|
| `Operating Mode` | `enum` | `PlayerBugReporter` / `Developer` (default `Developer` in alpha dev builds; ship separate player preset or default to `PlayerBugReporter` in Nexus/Forge player releases) | Master switch controlling which subsystems initialize in `Awake()` (requires restart when switching modes) |
| `Bug Report Hotkey` | `KeyboardShortcut` | `F10` (configurable in `F12`) | Captures an instant privacy-scrubbed `.zip` bug bundle |
| `Bug Report Output Folder` | `enum` | `Desktop` (default) / `PluginReportsFolder` (`BepInEx/plugins/ODT-Telemetry/reports/`) | Where players easily find the `.zip` without digging into game directories |
| `Trailing Seconds To Include` | `int` | `45` (range `15..120`) | How many trailing seconds of ultra-lite frametime/state history are written into `frames.csv` |
| `Include Screenshot` | `bool` | `false` (default off for privacy; opt-in) | Optionally attach a downscaled JPEG/PNG of the current screen when pressing `F10` |
| `Auto-Snapshot On Severe Freeze` | `float` | `0` (off by default; e.g., `2000` ms opt-in) | If `> 0`, automatically saves a throttled (max 1 per 5 min) bug bundle after a single-frame freeze exceeding this threshold |
| `Scrub Personal Paths & Profile IDs` | `bool` | `true` (default on) | Redacts Windows usernames, install root paths, profile IDs/nicknames, and server URLs/tokens before zipping |
| `Enable Post-Raid Leak Scan (Player Opt-In)` | `bool` | `false` in `PlayerBugReporter` | Lets players opt in when a mod author asks them to collect leak attribution |

## 4. One-Key `.zip` Bug Bundle Specification

When a player presses `F10` in `PlayerBugReporter` mode, `BugReportBundler.cs` snapshots lightweight main-thread state (< 5 ms), hands the data to a background `Task.Run` worker, scrubs PII, and writes a single `SPT-BugReport-<yyyyMMdd-HHmmss>_<map>.zip` (target size: **100 KB – 1.5 MB**, well below Discord's free upload limit):

```text
SPT-BugReport-20261203-141522_tarkovstreets.zip
├── SUMMARY.md                 # Plain-English triage card: SPT/Unity/GPU/RAM/OS, FPS p50/p95/max hitch, top 5 errors, mod count, Harmony collisions
├── system_info.json           # CPU, GPU, VRAM, System RAM, OS build, Unity version, display resolution/refresh, graphics settings
├── frames_lite.csv            # Trailing 45 s ultra-lite ring (qpc_ticks, frame, time_s, dt_ms, gc_gen0_delta, mono_heap_mb, gc_mode, in_raid, is_scoped, bots_alive, clouds)
├── mods.json                  # Full BepInEx plugin list (GUID, Name, Version, SHA-256 prefix) + Chainloader errors
├── configs_changed.json       # ONLY BepInEx ConfigEntries differing from defaults (with sensitive keys redacted)
├── errors.json                # Deduplicated Unity + BepInEx exceptions with attributed plugin assemblies and sample stacks
├── harmony_collisions.json    # Multi-mod Harmony collisions, prefix short-circuits, stacked transpilers, and Mono gshared hazards
├── state_snapshot.json        # Current screen, map, bots summary, shadows/weather summary, active canvases count
├── logs/
│   ├── LogOutput_tail.log     # Last 1,500 lines of BepInEx/LogOutput.log (scrubbed)
│   ├── Player_tail.log        # Last 500 lines of Unity Player.log (scrubbed)
│   └── application_gc.log     # Trailing GC/error lines from latest EFT *application.log (scrubbed)
└── screenshot.jpg             # Included ONLY when "Include Screenshot" is explicitly enabled
```

### Automatic Privacy & PII Scrubbing Rules

Before any text file enters the `.zip`, a single shared `PrivacyScrubber` pass applies:

1. **Windows user paths**: Replace `C:\Users\<actual_user>` (and `%USERPROFILE%`) case-insensitively with `C:\Users\<REDACTED>`.
2. **Custom install root**: Replace the SPT install path prefix with `<SPT_ROOT>` so personal drive/folder names are not leaked.
3. **Profile & session identifiers**: Redact active `Profile.Id`, `Profile.Nickname` (replaced with `<PLAYER>`), `PHPSESSID=...`, and any `Authorization:` / bearer / token headers in log lines.
4. **Sensitive config entries**: Skip or mask any `ConfigEntry` whose key/section matches `token`, `secret`, `password`, `apikey`, `webhook`, `cookie`, `ip`, or `host` (except loopback `127.0.0.1` / `localhost`).
5. **Non-loopback URLs / IPs**: Mask external IPv4 addresses and non-localhost URLs in harvested log tails.

## 5. Planned Player-Facing Instructions (Zero Technical Knowhow)

Once implemented, players will receive a 4-step guide (no CLI, no Python, no Admin required):

1. **Install**: Extract `SPT-Telemetry-Player.zip` into your SPT folder (it adds `BepInEx/plugins/ODT-Telemetry/`). Nothing else to install.
2. **Play normally**: The plugin runs silently in the background with virtually zero FPS impact.
3. **Hit a bug, freeze, or huge stutter?**: Press **`F10`** once. A small green banner in the top-left confirms: `Bug report saved to Desktop\SPT-BugReport-....zip`.
4. **Share with the mod author**: Drag and drop that `.zip` file into the mod's Discord support channel or GitHub Issue along with 1 sentence describing what you were doing. Personal paths and profile IDs are scrubbed automatically.

### How Mod Authors Consume a Player's `.zip`

- **Human triage**: Unzip and open `SUMMARY.md` first: it immediately shows hardware specs, SPT version, mod list, non-default configs, top attributed exceptions, Harmony collisions, and frametime spikes in under 10 seconds.
- **CLI / Agent triage**: Run `.\telem.ps1 report path\to\replay.zip --print` (or batch-triage multiple bundles with `.\telem.ps1 triage path\to\replays\`) to convert a player's archive into `capture.duckdb` + `report.md` and inspect hitches with the exact same tools as a local capture.

## 6. Implementation Milestones (Checklist)

- [ ] **M1 - Config & Zero-Overhead Mode Switch**: Add `OperatingMode` (`PlayerBugReporter` / `Developer`) in `TelemetryConfig.cs`; gate `ProfilerRecorder`, camera hooks, and `EtwEmitter` in `Plugin.cs` and `RingRecorder.cs` (HTTP control plane, remote control, and automatic post-raid leak scan already default to `false`).
- [ ] **M2 - Ultra-Lite Ring Mode**: Add a compact `LiteFrameSample` (or lite tick path) in `RingRecorder.cs` skipping `ProfilerRecorder` reads and camera callbacks, targeting `< 0.015 ms/frame` verified via `bench` A/B with `ODT-Telemetry` overhead check.
- [x] **M3 - In-Process Privacy Scrubber & Zip Bundler**: Implemented `PrivacyScrubber.cs` (default-on `Scrub Personal Paths And Profile IDs` redacting Windows usernames, install root, profile IDs/nicknames, session tokens, sensitive config values, and non-loopback URLs/IPs while preserving loopback and version strings) + `ReplaySnapshotBundler.cs` (`ZipArchive`, background pure-CLR snapshot execution, `SUMMARY.md` generator, and head+tail spam-collapsed `Player.log` / `LogOutput.log` / EFT log copying with `FileShare.ReadWrite`).
- [ ] **M4 - Auto-Freeze Trigger & HUD Toast**: Native severe-freeze capture (`captures/<ts>_hang/hang.json` + ring flush + HUD toast) is implemented via M6 (`OdtHangWatch.dll`); optional full-diagnostic bundle auto-trigger remains TODO.
- [ ] **M5 - Host `import-player-report` Command & Dual Release Packaging**: `telem report <replay.zip>` and multi-zip `telem triage <dir|zip...>` are implemented; optional `-PlayerPackage` flag in `tools/package.ps1` remains TODO.

### Extended Diagnostics Milestones (beyond what BepInEx logs cover)

These milestones add evidence that `LogOutput.log`, `Player.log`, and the game's own logs cannot provide: what a frozen or crashed process was doing, what changed on the player's machine, and problems that never produce a log line. They are listed in recommended implementation order (M6 to M10 first: highest value for the "it froze", "it crashed", "it broke after I updated something", and "it silently doesn't work" reports). Every item must keep the player-mode budget: no measurable per-frame cost, work only on events, timers of 1 Hz or slower, or when a problem is detected.

Motivating case (2026-12-04): entering the hideout from the main menu produced a single 127,915 ms main-thread frame (`20261204-131704_hideout_hideout_hang` replay). The flight recorder proved the stall and its timing, and the game logged a Unity audio `SoundChannel.cpp(345) ... invalid seek position` error at the instant it recovered, but nothing recorded the stuck call stack, so the culprit (RealSoundSimulation's `AudioSource.time` seeks vs. the base game's broadcast/ambience seeks) stayed an inference.

- [x] **M6: Freeze Watchdog (Main/Render/Audio Thread Stack Sampler)**: Implemented native `OdtHangWatch.dll` (MSYS2 UCRT64 `gcc`, raw Win32 thread never attached to Mono) + managed `HangWatchdog.cs` wrapper.
  - Lock-free `OdtHang_Heartbeat()` in `Plugin.Update()` with automatic suppression during `F10` captures.
  - Dual threshold: light hitch sampling (`>= 250 ms` default, 1-2 MainThread stack snapshots) and full freeze capture (`>= 2,000 ms` default, 50 ms polling of MainThread + discovered Render/Audio threads into preallocated unique-stack buffers).
  - Deadlock-free stack capture: `< 50 us` `SuspendThread` -> `GetThreadContext` + bounded `ReadProcessMemory` stack slice -> `ResumeThread`, followed by post-resume x64 `UNWIND_INFO` walking + RBP frame-chain fallback for Mono JIT frames and cached module+RVA resolution.
  - On recovery, resolves JIT/code-cave IPs via live `JitResolver.ResolveBatch`, computes per-mod CPU attribution (`mod_cpu_summary`), keeps events in memory for `snapshots/hangs.json` inside `F10` bundles by default (`Auto Save Freeze Dumps To Disk = false`), and optionally writes `captures/<ts>_hang/hang.json` + ring flush + HUD toast when opted in. After `15 s` without recovery, writes `captures/<ts>_hang_unrecovered/hang_raw.json` directly from native Win32 without touching Mono. Includes sustained low-FPS multi-thread stack bursts (`OdtHang_ConfigureLowFps`/`OdtHang_TriggerBurst`), `OdtHang_QueryVramInfo` (`IDXGIAdapter3`), dynamic `OdtHang_QueryGpuInfo` (NVML), and remote-control-gated `debug/hang` and `debug/burst` actions for `DEV1` validation.
- [ ] **M7: Crash Black Box & Next-Launch Crash Report**: Keep a small file-backed memory-mapped "black box" under the plugin folder, updated continuously: current screen, map, raid phase, frame number, Mono heap, last ~200 Unity/BepInEx log lines with QPC timestamps (from the existing passive watchdog listeners), and the last events. File-backed pages survive a hard crash or kill.
  - Write a clean-exit marker in `OnApplicationQuit`/`OnDestroy`; on the next launch, a missing marker triggers an automatic "previous session crashed" bundle containing the black box, Windows Application event 1000 (faulting module, offset, exception code), the newest `%LOCALAPPDATA%\CrashDumps\EscapeFromTarkov.exe.*.dmp` path, and the faulting address mapped to a module and, where possible, a plugin assembly.
  - Optional native crash hook: a chained vectored/unhandled exception handler that appends the crashing thread's address, registers, and raw stack to the black box. It must only chain onto Unity's and Mono's handlers, never replace them, and must not run for Mono's own first-chance faults (null-reference and stack-probe signals).
  - Rationale: the game ships without `UnityCrashHandler64.exe`, so today a crash leaves only a WER dump (when enabled) and a log that may be cut off.
- [ ] **M8: "What Changed Since Your Last Good Session" History**: Persist a compact per-session record (plugin GUID/version/SHA-256 prefix, server mod list from M9, hashes of each `BepInEx/config/*.cfg`, game/BepInEx/SPT versions, and whether the session ended cleanly with zero new error signatures). `SUMMARY.md` then states the diff against the most recent clean session: mods added, removed, or updated, and config files and keys changed. Keep the last ~20 sessions (a few KB each).
- [ ] **M9: Client/Server Mod Pairing Check**: Query the server's loaded-mod list (SPT 4.1 route, read-only) and the server version, and compare against installed client plugins: client plugins whose server half is missing or on a different version, server mods without their client half, and mods installed in the wrong place (a server mod inside `BepInEx/plugins`, a client DLL under `SPT_Runtime/user/mods`). Ship the known pairs as a data file so it works without per-mod code.
- [ ] **M10: First-Chance (Swallowed) Exception Counter**: Subscribe to `AppDomain.CurrentDomain.FirstChanceException` and count exceptions per type and throwing assembly (attributed by the existing plugin namespace table), keeping one sample stack per signature with a per-signature cap. This exposes exceptions mods catch and hide, which never reach the logs but cost performance and often explain "it silently doesn't work". The handler must stay allocation-light and never throw.
- [ ] **M11: Memory Pressure & GPU Driver Health Timeline**: At 1 Hz, record process commit and working set, system commit charge vs. limit and pagefile usage, Unity native memory (`Profiler.GetTotalAllocatedMemoryLong`/`GetTotalReservedMemoryLong`), and VRAM usage vs. budget (`IDXGIAdapter3::QueryVideoMemoryInfo`) into the lite ring. Detect `DXGI_ERROR_DEVICE_REMOVED`/hung-device states and pull matching display-driver reset events (TDR, `nvlddmkm`/`amdkmdag`) from the Windows System log. Many crashes are RAM or VRAM exhaustion that no log shows.
- [ ] **M12: Install Integrity & Environment Scan**: One-shot at startup and on bundle: duplicate copies of the same plugin assembly, wrong game/BepInEx/SPT versions, a modified `Assembly-CSharp.dll` (hash against the known build), install path under OneDrive, Program Files, or a non-ASCII path, low free disk space, disabled pagefile, and third-party DLLs injected into the game process (RTSS/Afterburner, Discord, Overwolf, NVIDIA overlays, ReShade, antivirus hooks), plus power plan, Game Mode, and hardware-accelerated GPU scheduling state.
- [ ] **M13: Known-Problem Rules Engine**: A data-driven `known_issues.json` (shipped with the plugin, checked offline) that matches installed mods, versions, configs, Harmony conflicts, and error signatures against known bad combinations (examples: RealSoundSimulation together with SPT-SEB, Smoothie together with EngineFixes, SVM installed, the airdrop union GC crash conditions) and prints a plain-language fix at the top of `SUMMARY.md`.
- [ ] **M14: Runtime Context Without Log Lines**: Cheap event-driven context that explains problems the logs only hint at:
  - Server request timing: hook SPT's client request handler to time every backend request and record slow or failed ones (the log prints `[REQUEST]` lines without durations), separating server stalls from client freezes.
  - Long-frame cause labels: timestamp known stutter sources (GC collections and GC mode flips, asset bundle loads, `Resources.UnloadUnusedAssets`, scene loads) so every frame over the threshold is labelled `gc`, `asset_load`, `scene_load`, or `unexplained`.
  - Player action trail: the last screen transitions and backend action names (hideout, trader, items moving, raid start/end), with no key logging, as reproduction steps.
  - Profile and stash size: profile JSON size and item count, which explain menu lag better than any log.
  - Game settings: the graphics, post-processing, and sound settings files from `%APPDATA%\Battlestate Games\Escape from Tarkov\Settings` (scrubbed).
- [ ] **M15: Report Workflow Improvements**:
  - "What happened?" box: a one-line IMGUI text field shown when the player presses `F10` (skippable with `Enter`), saved into `SUMMARY.md`.
  - Report signature: a stable short hash built from the top attributed frames of the crash, freeze, or dominant exception, so authors can group duplicates and `SUMMARY.md` can say "matches known issue #N" (feeds M13).
  - Mod contributor hook: a reflection-based convention (no hard dependency on Telemetry) that lets any mod register a callback returning a small JSON-serializable state object (for example SAIN brain stats or DERP scope state) included in the bundle.
