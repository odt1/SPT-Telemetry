# Workflows & Playbooks

This guide covers end-to-end recipes for both human developers (manual hotkeys and PowerShell scripts) and LLM coding agents, plus one-time offline symbol setup for deep ETW stack traces.

## 1. Setting Up Offline Unity and Mono Symbols (Optional, Recommended for `--etw`)

Without PDB symbols, `wpr`/`xperf` shows `UnityPlayer.dll!0x...` for native C++ frames (while live Mono C# JIT methods still resolve via `/jit/resolve`). Caching `UnityPlayer.dll`, `mono-2.0-bdwgc.dll`, and Windows system PDBs once locally makes every ETW capture fast and 100% offline.

1. Install **Debugging Tools for Windows** (included in the Windows SDK, `winget install Microsoft.WindowsSDK.10.0.26100`) to get `symchk.exe`.
2. Create `C:\symbols` and fetch symbols for the SPT client's native engine binaries once:
   ```powershell
   $symchk = "C:\Program Files (x86)\Windows Kits\10\Debuggers\x64\symchk.exe"
   $spt = "C:\Games\SPT"
   New-Item -ItemType Directory -Force -Path C:\symbols | Out-Null

   & $symchk "$spt\UnityPlayer.dll" /s "srv*C:\symbols*https://symbolserver.unity3d.com"
   & $symchk "$spt\MonoBleedingEdge\EmbedRuntime\mono-2.0-bdwgc.dll" /s "srv*C:\symbols*https://symbolserver.unity3d.com"
   & $symchk "$env:SystemRoot\System32\ntdll.dll" /s "srv*C:\symbols*https://msdl.microsoft.com/download/symbols"
   & $symchk "$env:SystemRoot\System32\d3d11.dll" /s "srv*C:\symbols*https://msdl.microsoft.com/download/symbols"
   ```
3. Verify with `.\telem.ps1 doctor` - `Offline Symbols` should report cached PDBs. If your cache lives elsewhere, set `$env:TELEM_SYMBOLS_PATH = "srv*D:\MySymbols"`.

`SPT-Telemetry` always passes `srv*C:\symbols` (without an `https://` upstream) to `xperf -quiet -symbols`, guaranteeing offline post-processing never hangs waiting on remote symbol servers.

## 2. Manual / Hotkey Workflow (Fast In-Game Debugging)

Best when playing normally and hunting intermittent stutters, hitches, or quick before/after checks:

1. **Instant Hitch Replay (`F10`)**:
   - Play normally; the zero-alloc ring buffer continuously holds the last 5 minutes (36,000 frames).
   - Right after a stutter, freeze, or bug, press `F10`. The HUD banner confirms the save: `ODT-Telemetry` flushes the trailing 60 seconds (`Flight Recorder -> Replay Flush Seconds`) along with `SUMMARY.md`, live domain `snapshots/*.json`, head+tail spam-collapsed `logs/`, and a privacy-scrubbed `<capture_id>.zip` archive in `captures/`.
   - Later, open `SUMMARY.md`, run `.\telem.ps1 report latest --rebuild --print` (or `.\telem.ps1 report path\to\replay.zip --print`) to inspect GC frames, camera spikes, and `PlayerLoop` stage outliers, or batch-triage multiple replays with `.\telem.ps1 triage path\to\replays_folder\`.
2. **Zero-Alt-Tab Deep Capture (`Shift+F10`)**:
   - Enable `Control Plane -> Enable HTTP Control Plane` in BepInEx `F12` (disabled by default for end users).
   - Open an **Administrator PowerShell** once before launching the game and run:
     ```powershell
     .\telem.ps1 watch --duration 15 --snapshots shadows,bots
     ```
   - Play in fullscreen/borderless. Whenever you encounter a slow spot, press `Shift+F10`. The watch daemon runs WPR + PresentMon + frame capture + live JIT resolve + DuckDB bundling while you never leave the game.
3. **One-Key A/B Benchmark (`Ctrl+F10`)**:
   - Enable `Control Plane -> Enable Remote Control` in BepInEx `F12` (disabled by default for end users).
   - Set `Hotkeys -> Default Benchmark Preset` in `F12` (defaults to `sun_shadows.json`, or drop your own `.json` into `BepInEx/plugins/ODT-Telemetry/presets/`).
   - Stand still in raid and press `Ctrl+F10` (press again to abort cleanly and restore all settings).

## 3. Scripted PowerShell Workflow (Repeatable Mod Optimization)

Best when iterating on a mod feature and comparing builds deterministically (enable `Control Plane -> Enable HTTP Control Plane` and `Enable Remote Control` in BepInEx `F12` first):

1. **Inspect your mod's exact BepInEx config keys**:
   ```powershell
   .\telem.ps1 snap configs --param guid=com.example.mymod
   ```
2. **Save a reproducible raid spot**:
   ```powershell
   @'
   {"save":"streets_lexos_sun"}
   '@ | .\telem.ps1 action raid pose --file -
   ```
3. **Copy and customize [`examples/presets/ab_config_toggle.json`](../examples/presets/ab_config_toggle.json)**:
   - Keep `"interleave_baselines": true`, `"freeze_cam": true`, `"lock_weather": true`.
   - Include `"weather": {"cloud_density": -1.0, "fog": 0.0, "rain": 0.0, "hour": 12.0}` for any rendering/lighting/shadow test so clouds cannot cross `0.4` mid-sweep.
   - Set `settle_sec` long enough for your feature to finish applying (`>= 1.3 s` for weather/sun; `>= 8–10 s` for multi-frame budgeted state machines).
4. **Run from an Administrator PowerShell** (3 s Alt-Tab countdown + focus check + completion beep are automatic):
   ```powershell
   .\telem.ps1 bench --file examples\presets\ab_config_toggle.json --etw --presentmon --snapshots shadows
   ```
5. **Compare two builds or unscoped vs. scoped captures**:
   ```powershell
   .\telem.ps1 compare latest~1 latest --phases-a 0,2,4 --phases-b 0,2,4
   ```
6. See [`examples/scripts/quick_ab_test.ps1`](../examples/scripts/quick_ab_test.ps1) for a complete runnable script and [`examples/scripts/parse_report.py`](../examples/scripts/parse_report.py) for automated pass/fail assertions.

## 4. Autonomous LLM / Coding-Agent Workflow

When working with an AI coding agent in your mod repository:

1. **Install the skill** (optional, or point the agent straight at `SPT-Telemetry`): copy `skills/spt-telemetry/SKILL.md` into your workspace's agent skills directory, or open your agent in `SPT-Telemetry` / `SPT-Telemetry-Host/` where `AGENTS.md` is auto-discovered.
2. **Typical agent loop**:
   - **Orient**: Agent runs `.\telem.ps1 doctor --json` and `.\telem.ps1 status` to inspect live state and see whether the current shell is elevated.
   - **Audit**: Agent runs `snap harmony`, `snap errors`, `snap bots`, `snap shadows`, or `snap configs` (non-elevated) to narrow hypotheses without guessing.
   - **Targeted probe**: Agent creates a custom `ProbeSpec` JSON targeting your mod's suspect `Update`/`LateUpdate` methods and runs `.\telem.ps1 probe --file ... --duration 5 --callers` to get exact `ms/frame` and top callers with zero permanent overhead.
   - **Elevated ETW + PresentMon handoff**: Because most agent shells run non-elevated, the agent writes a custom `ExperimentSpec` JSON and gives you one copy-paste **Administrator PowerShell** command (`.\telem.ps1 bench --file ... --etw --presentmon`). You Alt-Tab to the game during the 3-second countdown, wait for the completion beep, and reply "done".
   - **Analyze & verify**: Agent reads `report.md` / `report.json`, runs ad-hoc `.\telem.ps1 sql latest "..."` queries on `capture.duckdb` to verify whether gains came from `Main`, `Render`, `Optic`, or `GPU`, implements the fix, and re-runs `compare latest~1 latest` to prove the delta statistically.

## 5. Scenario-Specific Playbooks

### Sun Shadows, Culling & PiP Optics

- Run `.\telem.ps1 bench sun_shadows.json --etw --presentmon --snapshots shadows` on a clear sunny outdoor spot to separate `DistantShadow`, shadow distance, cascade count, and overcast cutoff costs.
- For PiP scope optimizations, always benchmark **both unscoped and scoped** (`@' {"aiming":true} '@ | .\telem.ps1 action raid ads --file -` or ADS manually before running `derp_scoped.json` / your custom preset), and inspect `mean_optic`, `mean_optic_cull`, `mean_optic_draw`, `mean_main_cull`, and `mean_main_draw` in `v_phase_summary`.
- If you record a free-play capture where you ADS on and off, `report.md` automatically generates a **Scoped vs. Unscoped Split** table whenever both states have at least 20 frames.

### Bot AI CPU vs. Bot Rendering Cost

- Run `.\telem.ps1 bench bots_pause_ab.json --etw --presentmon --snapshots bots` at a steady bot count. Because `eft:Bots.PauseAI` pauses AI ticks without despawning bots, `Δmedian` cleanly isolates AI + raycast CPU from skinning/animator/rendering cost.
- Follow immediately with `.\telem.ps1 probe bot_update --duration 5` and `.\telem.ps1 probe physics_casts --duration 5 --callers` to see which mod or vanilla subsystem issues the most `Physics.Raycast`/`SphereCast`/`OverlapSphere` calls per frame.
- On longer captures where bot counts vary (or using `bots/clear` + `bots/spawn`), check the **Bot-Scaling OLS Regression** section in `report.md` for marginal `ms/bot` coefficients.

### UI Layout Rebuild Stutters (Main Menu, Inventory, HUD)

- Trigger a 2-second UI rebuild capture while clicking through menus or opening inventory:
  ```powershell
  @'
  {"duration_sec":2.0}
  '@ | .\telem.ps1 action ui capture --file -
  Start-Sleep -Seconds 2.5
  .\telem.ps1 snap ui
  ```
- Inspect `rect_transform_setters.redundant_pct` (redundant setter spam writing unchanged values every frame) and `ui_rebuild_hooks.top_callers` to identify which UI mod is triggering `LayoutRebuilder.MarkLayoutForRebuild` every frame.

### Full-Modlist Stability, Harmony Collisions & Post-Raid Leak Audit

- **Harmony audit**: `.\telem.ps1 snap harmony --param collisions_only=true --out harmony.json` catches multi-mod prefix short-circuits, stacked transpilers, Mono `gshared` generic traps, and small inlined target methods.
- **Passive watchdogs**: `.\telem.ps1 snap errors` shows deduplicated exceptions attributed to plugin assemblies, plus any mod flipping `GarbageCollector.GCMode` or replacing Unity's `PlayerLoop`.
- **Post-raid leak scan**: `Watchdogs -> Enable Post-Raid Static Leak Scan` defaults to **`false`** so normal play has zero post-raid stutter. To audit leaks after leaving a raid, either enable `Enable Post-Raid Static Leak Scan` in BepInEx `F12` before the raid (wait ~10-15 s on `MainMenu` for `post_raid_auto`, then run `.\telem.ps1 snap leaks --param resources=true`), or leave auto-scan off and trigger an on-demand scan ~10 s after returning to `MainMenu`:
  ```powershell
  .\telem.ps1 snap leaks --param now=true --param resources=true
  ```
  Verify `plugins_scanned == total_assemblies` (every loaded plugin assembly scanned under per-assembly node budgeting) and inspect `leaks[]` for any mod retaining `Player`, `BotOwner`, `GameWorld`, or airdrop references after raid unload. (Avoid calling `--param now=true` after a `post_raid_auto` scan has already completed if you want to preserve its results.)

### Staged 10-Minute Systems Smoke Suite (`smoke`)

From `MainMenu` in an **Administrator PowerShell**, run:

```powershell
.\telem.ps1 smoke --location tarkovstreets --duration 600
```

This single command orchestrates six segmented WPR ETW + PresentMon stages end-to-end:

1. **Stage 1 (`01_menu_ui`)**: Captures pre-raid `harmony`, `errors`, and `ui` snapshots, runs a Main Menu ETW+PresentMon capture (`ui` and `errors` snapshots), and then runs `ui/capture` rebuild diagnostics (after ETW stops so hooks do not pollute the trace).
2. **Stage 2 (`02_raid_load`)**: Triggers `menu/start_raid`, profiles the entire scene-load transition with stall survival, and records `raid_load_timeline.json`.
3. **Stage 3 (`03_bots_pause_ab` + probes)**: Post-spawn warmup, early snapshots (`shadows`, `scene`, `bots`, `mipstreaming`, and `leaks?resources=true`), early `ui/capture`, `bots_pause_ab.json` A/B sweep, and early `bot_update`, `physics_casts`, and `early_shadow_hooks` (`shadow_hooks`) surgical probes.
4. **Stage 4 (`04_midraid_bots`, `05_lateraid_bots`, `timeline.jsonl`)**: Endurance loop tracking Mono heap OLS slope (`MB/min`), Gen0 GCs, bot count & FPS trajectory, plus mid-raid and late-raid ETW+PresentMon windows and late `bot_update` + `physics_casts` probes.
5. **Stage 5 (`06_raid_unload` + post-raid audit)**: Calls `menu/leave_raid`, profiles unload stalls, collects `post_raid_auto` without overwriting it (or waits 10 s and runs on-demand `leaks?now=true` when auto-scan is disabled), captures `leaks`, `errors`, `harmony`, and `mipstreaming`, harvests logs/WER/RaidReview, and writes `smoke_summary.md` and `smoke_summary.json`.
