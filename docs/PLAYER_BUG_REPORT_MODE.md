# TODO / Design Spec: End-User Player Bug-Reporting Mode

> **Status**: Planned (`TODO` — not yet implemented in `0.1.0-alpha.1`). This document defines the architecture, overhead budget, privacy-scrubbing guarantees, configuration options, and player-facing workflow for running `SPT-Telemetry` 24/7 on regular, non-technical **players'** machines as a one-key bug snapshotting and reporting tool.

## 1. Problem Statement

Today, `SPT-Telemetry` is tuned for **mod developers**: it opens a local HTTP server (`127.0.0.1:7777`), keeps a 36,000-frame ring buffer (~6.5 MB) with 6 `ProfilerRecorder` counters and camera hooks active, runs a ~1-second post-raid static reflection scan across all loaded assemblies, and pairs with a Python + DuckDB host CLI.

Regular players who hit a mid-raid stutter, crash, invisible bug, or mod conflict cannot be asked to install Python, DuckDB, WPR, or run Administrator PowerShell commands. Mod authors still desperately need structured context when players report bugs ("my FPS tanked after 10 minutes on Streets" or "my raid froze when looting") instead of an incomplete screenshot or a 20 MB unredacted `LogOutput.log`.

**Goal**: Add a dedicated **`PlayerBugReporter` mode** so regular players can leave `ODT-Telemetry.dll` installed 24/7 with **imperceptible overhead**, press a single hotkey (default `F10`) whenever something goes wrong, and immediately get one clean, privacy-scrubbed `.zip` file on their Desktop ready to drag into Discord or a GitHub Issue.

## 2. Current Overhead Audit vs. Target 24/7 Player Mode

Every subsystem in `ODT-Telemetry.dll` today has a clear cost profile. Here is what changes between `Developer` mode and the planned `PlayerBugReporter` mode:

| Subsystem | Current `Developer` Default | Planned `PlayerBugReporter` Mode | 24/7 Runtime Overhead in Player Mode |
|---|---|---|---|
| **Loopback HTTP Server (`127.0.0.1:7777`)** | Enabled | **Disabled** (zero open sockets / zero `HttpListener` threads) | `0.00 ms/f`, `0 B` |
| **Flight Recorder (`RingRecorder`)** | Full 57 cols, 36k frames (~6.5 MB), 6 `ProfilerRecorder`s, 3 camera hooks | **Ultra-Lite Ring**: 7,200 frames (~60 s @ 120 FPS, `< 0.5 MB`), `dt_ms` + `gc_gen0_delta` + `mono_heap_mb` + 1 Hz coarse state (`map`, `in_raid`, `is_scoped`, `bots_alive`, `clouds`, `pos`); **zero `ProfilerRecorder`s, zero camera hooks** | `< 0.015 ms/f`, `0 B/f` alloc |
| **`PlayerLoop` Stage Timing** | Attached on capture | **Disabled** (never modifies Unity `PlayerLoop`) | `0.00 ms/f` |
| **Passive Watchdogs** (`Application.logMessageReceivedThreaded`, BepInEx `ILogListener`, `GCModeChanged`, `PlayerLoop.SetPlayerLoop`) | Enabled | **Enabled** (purely event-driven — only fires when an error/exception/flip actually occurs) | `~0.00 ms/f` during normal play |
| **Post-Raid Static Leak Scan** | Enabled (~1–1.5 s reflection walk after every raid) | **Disabled by default** (opt-in toggle in `F12` for players helping hunt memory leaks) | `0 ms` post-raid |
| **ETW `EventRegister` / `EventWriteString`** | Enabled | **Disabled** (no ETW provider registered unless user opts in) | `0.00 ms/f` |
| **On-Demand Bug Snapshot (`F10`)** | Flushes raw `frames.csv` + `events.jsonl` | **Self-contained `.zip` exporter** (pure C# `System.IO.Compression`, zero Python/DuckDB needed) | One-shot ~50–150 ms async write only when player presses `F10` |
| **HUD Banner (`OnGUI`)** | Drawn while capturing/flashing | Drawn **only** for 4 seconds after pressing `F10` ("Bug report saved to Desktop!"), skipped completely on all other frames | `0.00 ms/f` idle |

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

- **Human triage**: Unzip and open `SUMMARY.md` first — it immediately shows hardware specs, SPT version, mod list, non-default configs, top attributed exceptions, Harmony collisions, and frametime spikes in under 10 seconds.
- **CLI / Agent triage**: Add a planned `.\telem.ps1 import-player-report <path.zip>` command that extracts the archive into a standard capture folder, converts `frames_lite.csv` into `capture.duckdb` + `report.md`, and lets a developer or coding agent query the player's hitch with the exact same tools as a local capture.

## 6. Implementation Milestones (Checklist)

- [ ] **M1 — Config & Zero-Overhead Mode Switch**: Add `OperatingMode` (`PlayerBugReporter` / `Developer`) in `TelemetryConfig.cs`; gate `LoopbackServer`, `ProfilerRecorder`, camera hooks, `EtwEmitter`, and automatic post-raid leak scan in `Plugin.cs` and `RingRecorder.cs`.
- [ ] **M2 — Ultra-Lite Ring Mode**: Add a compact `LiteFrameSample` (or lite tick path) in `RingRecorder.cs` skipping `ProfilerRecorder` reads and camera callbacks, targeting `< 0.015 ms/frame` verified via `bench` A/B with `ODT-Telemetry` overhead check.
- [ ] **M3 — In-Process Privacy Scrubber & Zip Bundler**: Implement `PrivacyScrubber.cs` + `BugReportBundler.cs` (using `System.IO.Compression.ZipArchive`, async background write, `SUMMARY.md` generator, `LogOutput.log` / `Player.log` tail reader with `FileShare.ReadWrite`).
- [ ] **M4 — Auto-Freeze Trigger & HUD Toast**: Add optional throttled severe-freeze auto-bundle (`AutoHitchDumpMs` / `AutoFreezeBundleMs`) and non-intrusive 4-second confirmation toast.
- [ ] **M5 — Host `import-player-report` Command & Dual Release Packaging**: Add `.\telem.ps1 import-player-report <zip>` in `tools/telem/` and an optional `-PlayerPackage` flag in `tools/package.ps1` producing a clean player-default `SPT-Telemetry-Player-<version>.zip`.
