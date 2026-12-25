using System;
using System.Collections.Generic;
using System.Text;

namespace OdtTelemetry.Host.Commands;

/// <summary>
/// Self-contained, zero-context CLI help system supporting overview (`telem --help`),
/// per-command help (`telem <cmd> --help` / `telem help <cmd>`), and deep-dive reference topics
/// (`telem help domains`, `telem help actions`, `telem help mutators`, `telem help env`).
/// </summary>
internal static class CliHelp
{
    public static void PrintOverview()
    {
        Console.Write(GetOverviewText());
    }

    public static int PrintTopicOrCommand(string topicRaw)
    {
        if (string.IsNullOrWhiteSpace(topicRaw))
        {
            PrintOverview();
            return 0;
        }

        string key = topicRaw.Trim().ToLowerInvariant();
        string text = GetHelpText(key);
        if (text != null)
        {
            Console.Write(text);
            return 0;
        }

        Console.Error.WriteLine($"Unknown help topic or command '{topicRaw}'.");
        Console.Error.WriteLine("Try 'telem --help', 'telem help domains', 'telem help actions', 'telem help mutators', or 'telem help env'.");
        return 1;
    }

    public static string GetOverviewText() => """
ODT-Telemetry v3.0 CLI (self-contained native win-x64 executable, zero Python/.NET runtime required)

WHAT IT IS
  Universal diagnostics, crash forensics, IL2CPP/CoreCLR profiling, and A/B benchmarking suite for
  SPT 5.0 (EFT 1.3.5.1+ IL2CPP / Unity 6000.5.7f1 / BepInEx 6 / CoreCLR .NET 10), with full
  backwards-compatible offline forensics for legacy SPT 4.1 bundles. Works in two modes:
    1) Offline forensics on any player .zip, extracted capture dir, raw-log dir, or crash_raw.json
       (zero game connection, zero external tools required).
    2) Live control plane against a running client on http://127.0.0.1:7777 (or :7779 on
       headless instances; override with --port <N> or TELEM_PORT; opt-in in BepInEx F12).

GUI DRAG & DROP
  Drop any replay .zip, capture folder, folder of multiple .zips, or crash_raw.json directly onto
  telem.exe to generate and open a self-contained offline REPORT.html in your default browser.

CAPTURE TARGET RESOLUTION (<cap>)
  Every offline command accepts any of:
    - Path to a .zip archive (including raw LogOutput.log/Player.log zips) or capture directory
    - Bare capture name inside TELEM_CAPTURES_DIR
    - latest (newest capture/zip) or latest~N (N captures back, e.g. latest~1)

OFFLINE FORENSICS & COMPARISON (no game required, no admin required)
  list          List captures and .zip archives in captures dir with map, size, and stream flags
  report        Build canonical SUMMARY.md (or JSON) + optional self-contained offline REPORT.html
  triage        Chronologically batch-triage multiple .zips or folders into one trend report + HTML
  diff          Covariate-matched A/B diff across perf, memory, scene, mip, configs, errors, harmony
                (alias: compare)
  explain       Attribute worst spike frames across frames.csv, events, errors, hangs, and ETW
                (alias: spikes)
  waits         Analyze off-CPU ETW CSwitch/wait chains from trace.etl (requires optional xperf)
  butterfly     Query ETW CPU hotspot butterfly rollups from etw_butterfly.json
  logs          Search logs inside any .zip/dir (LogOutput, Player, Player-prev, tushonka, eft:*, spt)
  timeline      Print merged chronological frame-transition, GC, spike, and event timeline
  errors        Query deduplicated errors (prioritizes COROUTINE_KILLED, splits throwing vs DMD)
  harmony       Search Harmony patches, collisions, type overlaps, or 18-subsystem Suspects
  configs       Search full BepInEx configs.json (or legacy configs_changed.json) offline
  snap          Read one or more live OR offline (--from <cap>) domain snapshots cleanly
  sql           Run read-only SQL over frames/events/session_heartbeat (requires optional duckdb)
  crash         Symbolize crash_raw.json/.zip via MethodAddressToToken.db/dbghelp + Iced x64 + TDR
  rva           Resolve GameAssembly.dll RVAs/VAs live or offline via MethodAddressToToken.db/tsv

LIVE CONTROL PLANE & PROFILING (requires Enable HTTP Control Plane in F12; actions/benches/probes
also require Enable Remote Control in F12; [ADMIN] = Administrator PowerShell needed for --wpr/--presentmon)
  doctor        Check admin state, SPT/captures/symbols paths, optional tools, and :7777 health
  status        Fetch live /status JSON (map, screen, FPS, bots, weather, control plane flags)
  caps          Fetch live /capabilities JSON (or --summary Markdown) of mounted domains & actions
  flush         Flush trailing flight-recorder ring + snapshots + logs + REPORT.html to a .zip
  inspect       Batched runtime Unity/C# inspector (@ue, @camera, --summary, --filter, IL2CPP collections)
  type          Dump live IL2CPP class layout (field offsets 0x..., method RVAs, vtable slots)
  eval          [TRIPLE-GATED] Evaluate live C# snippet via UnityExplorerXDX REPL (ue/eval)
  ue            Control UnityExplorerXDX bridge (status, inspect <target>, hooks, ui/mouse inspect)
  action        Execute any live domain/verb action (supports key=value shorthand or piped stdin)
  gpuprobe      Time-boxed 4-frame D3D11 GPU timestamp + RT CPU + vtable + ComputeBuffer profiler
  probe         Time-boxed surgical ModulePatch C# method profiler (presets or custom spec)
  nprobe        [TRIPLE-GATED] Time-boxed native x64 counter/histogram probe & safe memory peek
  alloc         Time-boxed CoreCLR .NET 10 EventListener + IL2CPP Boehm GC allocation profiler
  bench         List, validate, or run bracketed interleaved A/B sweeps (camera_pan + screenshots)
  capture       Live QPC-aligned capture [ADMIN for --wpr / --presentmon] with SUMMARY + REPORT.html
  smoke         Automated multi-raid load/soak/unload + optional post-raid static leak soak test
  watch         Background loopback listener (:7778) for zero-Alt-Tab Shift+F10 captures [ADMIN w/ --wpr]
  harvest       Offline log + tushonka.log + crash_raw.json harvester (works when game is closed)

DEEP-DIVE REFERENCE TOPICS (run these for zero-context onboarding!)
  telem help <command>     Detailed flags, behavior, and copy-paste examples for any command above
  telem <command> --help   Same as 'telem help <command>'
  telem help domains       In-depth guide to all 17 snapshot domains, query params, and anomalies
  telem help actions       All 27 live actions with exact JSON bodies, key=value, and PS 5.1 examples
  telem help mutators      All mutator keys (bepinex/unity/eft/ext) + ExperimentSpec & ProbeSpec JSON
  telem help env           Environment variables (TELEM_PORT/HOST), F12 safe defaults, PS 5.1 quoting
""";

    public static string GetHelpText(string topic)
    {
        return topic switch
        {
            "overview" or "all" => GetOverviewText(),
            "domains" or "snapshots" or "domain" => GetDomainsHelp(),
            "actions" or "action-list" => GetActionsHelp(),
            "mutators" or "mutator" or "presets" or "specs" => GetMutatorsHelp(),
            "env" or "environment" or "config" or "defaults" or "setup" => GetEnvHelp(),

            "doctor" => """
USAGE
  telem doctor [--port N] [--json]

DESCRIPTION
  Inspects the local environment and live game connectivity in one read-only call:
    - Administrator elevation status (required only for --wpr / --presentmon)
    - Resolved SPT root, captures directory, and offline PDB symbols path
    - Optional external tool discovery (duckdb.exe, wpr.exe, xperf.exe, PresentMon-*-x64.exe)
    - Live loopback control plane reachability on 127.0.0.1:<port> (default 7777, headless 7779),
      plugin version, and whether 'Enable Remote Control' is turned on in BepInEx F12

OPTIONS
  --port N     Override target loopback port (e.g. --port 7779 for a headless instance)
  --json       Emit machine-readable JSON (recommended first step for AI agents and scripts)

EXAMPLES
  telem doctor
  telem doctor --port 7779
  telem doctor --json
""",

            "list" => """
USAGE
  telem list [--limit 15] [--json]

DESCRIPTION
  Lists recent capture directories and .zip archives in TELEM_CAPTURES_DIR sorted newest-first,
  showing guessed map name, size in MB, and whether DuckDB, ETW, or PresentMon streams exist.

OPTIONS
  --limit N    Maximum rows to display (default: 15)
  --json       Emit JSON array of capture inventory objects

EXAMPLES
  telem list --limit 25
  telem list --json
""",

            "report" => """
USAGE
  telem report [<cap>] [--window t1:t2] [--filter <mod>] [--html] [--json] [-o <file>]

DESCRIPTION
  Builds the canonical inverted-pyramid SUMMARY.md (or BundleSummary JSON) for any capture folder,
  .zip archive, raw-log bundle, or latest[~N]. Runs all universal signal detectors (periodic waves,
  regime step changes, micro-stutter chains, top spikes), evaluates KnownIssuesEngine + known_issues.json,
  and enriches crash_raw.json if present.

OPTIONS
  <cap>            Capture path, .zip, bare name, or latest[~N] (default: latest)
  --window t1:t2   Restrict frame analysis to time_s in [t1, t2] seconds (e.g. --window 10:40)
  --filter <mod>   Append an ETW butterfly rollup filtered to symbols/modules matching <mod>
  --html           Also write self-contained dark-mode REPORT.html next to the capture/zip
  --json           Output canonical snake_case BundleSummary JSON instead of Markdown
  -o, --out <file> Write Markdown/JSON output to a file instead of stdout

EXAMPLES
  telem report latest --html
  telem report path\to\player_replay.zip --html
  telem report latest --window 15:45 --json -o summary.json
""",

            "triage" => """
USAGE
  telem triage <cap_or_dir...> [--html] [--json] [-o <file>]

DESCRIPTION
  Chronologically triages multiple captures, .zip archives, or a folder containing multiple player
  .zip files (including raw-log folders and crash bundles). Produces a multi-replay trend table
  (FPS, p95, RAM, DXGI local/non-local VRAM, AssetBundles, real errors, freezes), deduplicated
  findings across all replays, and an optional consolidated TRIAGE_REPORT.html. Unreadable/corrupt
  zips are skipped with a stderr warning rather than aborting the batch.

OPTIONS
  <cap_or_dir...>  One or more .zip files, capture directories, or parent folders containing zips
  --html           Write consolidated TRIAGE_REPORT.html
  --json           Emit consolidated BundleSummary JSON instead of Markdown
  -o, --out <file> Write Markdown/JSON output to a file

EXAMPLES
  telem triage C:\Reports\UserSession\ --html
  telem triage raid1.zip raid2.zip raid3.zip --html
""",

            "diff" or "compare" => """
USAGE
  telem diff [<capA>] [<capB>] [--only <domains>] [--guid <sub|plugin>] [--top 15] [-o <file>]
  telem compare ... (alias)

DESCRIPTION
  Covariate-matched comparison between two captures or .zip archives (defaults: latest~1 vs latest).
  Compares frametime percentiles, PlayerLoop stages, draw-call-matched unscoped single-camera buckets
  (eliminating camera-angle confounds), GPU clock-drift warnings (>8% boost drift), memory/VRAM/pools/
  AssetBundle prefix deltas, MipStreaming, Scene cameras/RenderTextures, BepInEx configs (handling
  v1 changed-only vs v2 full configs cleanly), non-noise error deltas, hangs, and Harmony overlaps.

OPTIONS
  <capA> <capB>     Baseline and comparison captures/zips (defaults: latest~1 latest)
  --only <list>     Comma-separated subset: perf,memory,mipstreaming,scene,configs,errors,hangs,harmony
                    (alias: --domains)
  --guid <substr>   Filter config diffs to plugin GUIDs containing <substr>
  --top N           Max rows per delta table (default: 15)
  -o, --out <file>  Write Markdown output to a file

EXAMPLES
  telem diff baseline.zip degraded.zip
  telem diff latest~1 latest --only perf,memory,configs
  telem diff good.zip bad.zip --only configs --guid mymod
""",

            "explain" or "spikes" => """
USAGE
  telem explain [<cap>] [--top 5] [--min-ms 30] [--frame N] [-o <file>]
  telem spikes ... (alias)

DESCRIPTION
  Attributes the worst frame spikes (or one exact --frame N) by cross-referencing frames.csv
  PlayerLoop stages (Early/Fixed/Update/PreLate/PostLate/PresentWait), GC Gen0 deltas, bots/physics
  counters, events.jsonl, errors.json, OdtHangWatch native/JIT stacks (with offline dbghelp PDB
  symbolization), on-CPU ETW samples, and automatic off-CPU ETW CSwitch wait fallback when on-CPU
  coverage is below 50% of the spike duration.

OPTIONS
  <cap>            Capture/zip or latest[~N] (default: latest)
  --top N          Number of worst spikes to explain (default: 5)
  --min-ms M       Minimum dt_ms threshold for spike selection (default: 30.0)
  --frame N        Explain one specific Unity frame number instead of top-N spikes
  -o, --out <file> Write Markdown output to a file

EXAMPLES
  telem explain latest --top 5
  telem explain player.zip --min-ms 50
  telem explain latest --frame 14820
""",

            "waits" => """
USAGE
  telem waits [<cap>] [--tid main|render|<id>] [--min-gap-ms 5] [--window-sec 5] [--frame N] [--top 15] [-o <file>]

DESCRIPTION
  Analyzes off-CPU scheduling waits and waking threads from an ETW trace.etl capture using fast
  streaming xperf -quiet -a dumper (CSwitch + ReadyThread events, no symbol stall). Aggregates
  Top Wakers by total off-CPU time across ALL wait intervals (catching sub-millisecond lock storms)
  plus individual wait gaps >= --min-gap-ms. When --frame is omitted, defaults to a centered 5s
  steady-state window (--window-sec 0 for full trace).

OPTIONS
  <cap>             Unzipped ETW capture folder containing trace.etl (default: latest)
  --tid <spec>      Target thread: 'main' (default, from status.json or top CPU thread), 'render', or numeric Windows TID
  --min-gap-ms M    Minimum individual off-CPU gap duration in ms (default: 5.0)
  --window-sec S    Centered steady-state window in seconds when --frame is omitted; 0 = full trace (default: 5.0)
  --frame N         Restrict analysis to the window around Unity frame N
  --top N           Max wakers and wait gaps to show (default: 15)
  -o, --out <file>  Write Markdown output to a file

EXAMPLES
  telem waits latest --tid main
  telem waits latest --tid main --window-sec 0 --min-gap-ms 2
  telem waits latest --tid main --frame 90655
""",

            "butterfly" => """
USAGE
  telem butterfly [<cap>] [--tid main|render|workers|all|<TID>[,<TID>...]] [--symbol <regex>] [--module <substr>] [--callers] [--callees] [--regenerate] [--top 20] [-o <file>]

DESCRIPTION
  Queries ETW CPU hotspot rollups from etw_butterfly.json (auto-generated by 'telem capture --wpr'
  with live IL2CPP GameAssembly.dll + NativeCave resolution, offline PDB + MethodAddressToToken.db
  IL2CPP RVA fallback, resolved native/IL2CPP caller/callee chains, and per-thread CPU highlights).
  Auto-regenerates offline from trace.etl if etw_butterfly.json is missing or empty, or when
  --regenerate is specified.

  Pass '--tid render', '--tid workers' (all non-Main/non-Render worker threads combined), '--tid all'
  (entire process across every thread), or one/more comma-separated numeric TIDs to stream a fast (~2s)
  per-frame-normalized SampledProfile + CSwitch CPU breakdown directly from trace.etl, automatically
  resolving registered NativeCaves, UnityPlayer.dll 256B RVA buckets, and offline GameAssembly.dll
  IL2CPP RVAs.

OPTIONS
  <cap>             Capture/zip containing etw_butterfly.json or trace.etl (default: latest)
  --tid <sel>       Thread selector: main (default), render (hottest RenderThread), workers (all
                    background/JobWorker threads combined), all (all process threads combined), or
                    numeric TID(s) (e.g. 13416 or 13416,21540)
  --symbol <regex>  Case-insensitive regex filter on module!symbol
  --module <substr> Substring filter on module name (alias: --filter; e.g. UnityPlayer, IL2CPP, NativeCave)
  --callers         Print top callers for each matching symbol
  --callees         Print top callees for each matching symbol
  --regenerate      Force offline regeneration of etw_butterfly.json from trace.etl
  --top N           Max entries per section (default: 20)
  -o, --out <file>  Write Markdown output to a file

EXAMPLES
  telem butterfly latest --tid render --top 25
  telem butterfly latest --tid workers --top 25
  telem butterfly latest --tid all --top 25
  telem butterfly latest --module UnityPlayer --top 15
  telem butterfly latest --module IL2CPP --top 20
  telem butterfly latest --regenerate --top 20
  telem butterfly latest --symbol "Render|Shadow" --callers --callees
""",

            "logs" => """
USAGE
  telem logs [<cap>] [--file <sel>] [--grep <regex>] [--around-frame N | --around-time S]
             [--window 2.0] [--unloads] [--traces] [--limit 100] [-o <file>]

DESCRIPTION
  Searches log files stored inside any capture folder or .zip archive (including nested
  logs/eft/log_*/* files and sibling server logs/server/spt*.log) without extracting the zip.

OPTIONS
  <cap>              Capture/zip or latest[~N] (default: latest)
  --file <sel>       File selector: all (default), LogOutput (or bepinex), Player, Player-prev
                     (or prev), spt (or server), or eft:<subname> (e.g. eft:errors, eft:traces)
  --grep <regex>     Case-insensitive regex line filter (2s regex timeout)
  --around-frame N   Match lines referencing frame N or within --window seconds of frame N's clock
  --around-time S    Match lines within --window seconds of capture time_s = S
  --window SEC       Half-window in seconds for --around-frame / --around-time (default: 2.0)
  --unloads          Shortcut filter for Unity 'Unloading N Unused Serialized files' lines
  --traces           Shortcut filter for EFT load milestones (MapLoading, PoolsCreating, SpawnLoot...)
  --limit N          Maximum matching lines to emit (default: 100)
  -o, --out <file>   Write output to a file

EXAMPLES
  telem logs player.zip --file LogOutput --grep "NullReference|Exception"
  telem logs latest --file Player-prev --grep "Crash|Violation|mono_"
  telem logs latest --file all --around-frame 12345 --window 3
  telem logs latest --file Player --unloads
""",

            "timeline" => """
USAGE
  telem timeline [<cap>] [--window f1:f2] [--last-sec N] [--limit 120] [-o <file>]

DESCRIPTION
  Prints a merged chronological timeline combining events.jsonl (config changes, raids, watchdog
  alerts, custom ETW markers) with frame-derived state transitions (bots_alive, ragdolls_active,
  physics_sim_active, GC Gen0 collections, and >= 50 ms frame spikes).

OPTIONS
  <cap>             Capture/zip or latest[~N] (default: latest)
  --window f1:f2    Restrict to Unity frame range [f1, f2] (e.g. --window 5000:5500)
  --last-sec N      Restrict to the last N seconds of the capture
  --limit N         Maximum trailing events to display (default: 120)
  -o, --out <file>  Write output to a file

EXAMPLES
  telem timeline latest --last-sec 15
  telem timeline player.zip --window 10000:10400
""",

            "errors" => """
USAGE
  telem errors [<cap>] [--filter <regex>] [--exclude-noise] [--dedupe] [--since-frame F]
               [--limit 30] [-o <file>]

DESCRIPTION
  Displays deduplicated Unity, BepInEx, and EFT NLog errors captured in snapshots/errors.json.
  Prioritizes fatal COROUTINE_KILLED errors (which silently break AI/raid loops) and separates
  throwing-frame Harmony patchers (depth <= 1) from incidental ancestor DMD wrappers (depth >= 2).

OPTIONS
  <cap>             Capture/zip or latest[~N] (default: latest)
  --filter <regex>  Filter by message, attributed assembly, or sample stack regex
  --exclude-noise   Hide benign engine/asset log noise
  --dedupe          Merge buckets sharing the same assembly + normalized first message line
                    (preserving COROUTINE_KILLED flags and coroutine method names)
  --since-frame F   Only include errors seen at or after frame F
  --limit N         Max buckets to show (default: 30)
  -o, --out <file>  Write Markdown output to a file

EXAMPLES
  telem errors player.zip --exclude-noise --dedupe
  telem errors latest --filter "NullReference|MissingMethod|Timeout"
""",

            "harmony" => """
USAGE
  telem harmony [<cap>] [--target <regex>] [--owner <regex>] [--collisions-only]
                [--subsystems] [--limit 80] [-o <file>]

DESCRIPTION
  Audits all Harmony patches captured in snapshots/harmony.json: inspect multi-mod same-method
  collisions, same-type overlaps, full all_targets listings, or the 18-subsystem Suspects matrix
  for narrowing 200+ mod conflicts by engine domain.

OPTIONS
  <cap>              Capture/zip or latest[~N] (default: latest)
  --subsystems       Show the 18-subsystem Suspects table (mods, patches, collisions, type overlaps)
  --collisions-only  Only show methods patched by >= 2 distinct owners
  --target <regex>   Regex filter on target Type.Method
  --owner <regex>    Regex filter on Harmony owner ID / mod name
  --limit N          Max rows to print (default: 80)
  -o, --out <file>   Write Markdown output to a file

EXAMPLES
  telem harmony player.zip --subsystems
  telem harmony player.zip --collisions-only
  telem harmony player.zip --target "Player\.OnDead|Ragdoll" --owner "ModA|ModB"
""",

            "configs" => """
USAGE
  telem configs [<cap>] [--guid <substr>] [--grep <regex>] [--changed-only] [--limit 120] [-o <file>]

DESCRIPTION
  Searches BepInEx plugin config entries stored in snapshots/configs.json (or v1 configs_changed.json).

OPTIONS
  <cap>             Capture/zip or latest[~N] (default: latest)
  --guid <substr>   Filter by plugin GUID or friendly plugin name substring
  --grep <regex>    Regex filter across section, key, and current value
  --changed-only    Show only settings modified from their default value
  --limit N         Max rows to print (default: 120)
  -o, --out <file>  Write Markdown output to a file

EXAMPLES
  telem configs player.zip --changed-only
  telem configs player.zip --guid mymod --changed-only
  telem configs latest --grep "F10|Shadow|Mip"
""",

            "snap" => """
USAGE
  telem snap <d1[,d2,...]> [--from <cap>] [--summary] [--guid <g>] [--section <s>]
             [--changed-only] [--param k=v ...] [-o <file>]

DESCRIPTION
  Reads one or more diagnostic domain snapshots either LIVE from http://127.0.0.1:7777 or OFFLINE
  from a capture/zip (--from <cap>). Run 'telem help domains' for an in-depth guide to all 17 domains:
    mods, configs, player_state, il2cpp, ue, shadows, scene, mipstreaming, culling, memory, bots,
    harmony, leaks, errors, hangs, session_raids, ui

OPTIONS
  <d1,d2,...>       One or more comma-separated domain names
  --from <cap>      Read offline from a capture folder, .zip, or latest[~N] instead of live HTTP
  --summary         Render compact Markdown summary instead of raw JSON (auto-enabled for >1 offline)
  --guid <g>        Shortcut query param guid=<g> (used by configs)
  --section <s>     Shortcut query param section=<s> (used by configs)
  --changed-only    Shortcut query param changed_only=true (used by configs)
  --param k=v       Repeatable raw query parameter (e.g. --param now=true --param resources=true)
  -o, --out <file>  Write output to a file

EXAMPLES
  telem snap mods,errors,memory,mipstreaming --summary
  telem snap configs --guid com.example.mymod --changed-only
  telem snap leaks --param now=true --param resources=true
  telem snap shadows,scene --from latest --summary
  telem snap harmony --param collisions_only=true -o harmony.json
""",

            "sql" => """
USAGE
  telem sql <cap> "<SQL>" [--json] [-o <file>]
  telem sql <cap> --schema

DESCRIPTION
  Executes read-only DuckDB SQL directly against any capture folder OR .zip archive using optional
  duckdb.exe. Automatically exposes CSV/JSONL views (frames, events, session_heartbeat, presentmon)
  even when no prebuilt capture.duckdb file exists; if capture.duckdb exists, queries it read-only directly.

OPTIONS
  <cap>             Capture folder, .zip archive, or latest[~N] (default: latest)
  "<SQL>"           Read-only SQL SELECT/WITH/DESCRIBE/SHOW query
  --schema          List all available tables/views and column schemas in the capture
  --json            Output rows as JSON array instead of Markdown table
  -o, --out <file>  Write output to a file

EXAMPLES
  telem sql latest --schema
  telem sql latest "SELECT frame, dt_ms, stage_update_ms, bots_alive FROM frames ORDER BY dt_ms DESC LIMIT 10"
  telem sql player.zip "SELECT utc, fps_p50, ram_private_mb, vram_nonlocal_mb FROM session_heartbeat"
""",

            "crash" => """
USAGE
  telem crash <crash_raw.json|CrashReport.zip|dir> [--symbols <path>] [--html] [--json] [-o <file>]

DESCRIPTION
  Offline native crash forensic resolver for OdtHangWatch crash dumps:
    1) Symbolizes GameAssembly.dll+RVA IL2CPP frames offline via BepInEx/interop/MethodAddressToToken.db
       or methods.tsv (zero PDB required)
    2) Symbolizes native module+RVA stack frames via WDK dbghelp.dll against offline PDBs
    3) Disassembles the faulting code bytes around RIP in-process via Iced (works for IL2CPP, PE,
       CoreCLR/Mono JIT, and native code caves)
    4) Queries Windows System Event Log for Display Event 4101 GPU TDR resets within +/- 10 minutes
    5) Optionally resolves legacy SPT 4.1 Mono BDWGC bitmap descriptors in R14 if gcdescr.exe exists

OPTIONS
  <target>          Path to crash_raw.json, CrashReport-*.zip, or capture directory
  --symbols <path>  Override offline symbol search path (default: TELEM_SYMBOLS_PATH or srv*C:\symbols)
  --html            Also write self-contained CRASH_REPORT.html next to the target
  --json            Output enriched CrashRawRecord JSON instead of Markdown
  -o, --out <file>  Write Markdown/JSON output to a file

EXAMPLES
  telem crash C:\Games\SPT5\BepInEx\plugins\ODT-Telemetry\captures\CrashReport-20261222.zip --html
  telem crash crash_raw.json --symbols srv*C:\symbols --html
""",

            "status" => """
USAGE
  telem status [-o <file>]

DESCRIPTION
  Fetches live GET /status from 127.0.0.1:7777: plugin version, current map/scene, in_raid flag,
  is_headless flag, rolling FPS/frametime stats, bot counts, weather/clouds, active runner states
  (bench/probe/gpuprobe/alloc), and control_plane settings (remote_control_enabled).
""",

            "caps" => """
USAGE
  telem caps [--summary] [--port N] [-o <file>]

DESCRIPTION
  Fetches live GET /capabilities from 127.0.0.1:7777 (or TELEM_PORT/--port): lists all currently
  mounted snapshot domains, actions, mutator prefixes, probe presets, and TelemetryBus contributors.
  Pass --summary for a compact Markdown inventory ideal for quick terminal scans and AI agents.
""",

            "flush" => """
USAGE
  telem flush [--seconds 60] [--tag replay] [-o <file>]

DESCRIPTION
  Triggers the exact same flight-recorder bundle flush as pressing F10 in-game: dumps the trailing
  ring buffer, 1-hour session_heartbeat.csv, live snapshots, SUMMARY.md, REPORT.html, and scrubbed
  logs into a .zip under captures/. Requires Enable HTTP Control Plane (does NOT need Remote Control).

OPTIONS
  --seconds N       Trailing ring seconds to flush (default: 60)
  --tag <name>      Filename tag suffix (default: replay)
  -o, --out <file>  Write JSON response to a file

EXAMPLES
  telem flush --seconds 60 --tag stutter_check
""",

            "inspect" => """
USAGE
  telem inspect <Type.Member|@ue|@ue[N]|@camera> [...] [--summary] [--filter <rx>]
                [--non-public] [--max-items 20] [--instance-id N] [--scene <name>] [-o <file>]

DESCRIPTION
  Batched live runtime Unity/C# inspector backed by POST /action/core/inspect (up to 64 queries in
  one main-thread round-trip). Supports SPT 5.0 live root shorthands (@ue / @ue[N] for
  UnityExplorerXDX Inspector tabs, @camera, @optic, @player, @gameworld, @host), nested member
  chains, bracket indexing across BCL and Il2CppSystem.Collections.Generic, non-public members,
  IL2CPP derived-type unwrapping, Unity fake-null detection, and fuzzy member-name suggestions.
  Returns exit code 2 if all queries fail. Requires Enable Remote Control in F12.

OPTIONS
  <Type.Member...>  One or more Type.MemberPath or @shorthand expressions (e.g. @ue.transform.position)
  --summary         Compact GameObject/Component/Transform/IL2CPP-size summary instead of full member dump
  --filter <rx>     Regex/substring filter for member names when dumping an object or static type
  --non-public      Include private/protected/internal fields and properties
  --max-items N     Max elements previewed per collection/dictionary (default: 20)
  --instance-id N   Target a specific Unity Object by GetInstanceID()
  --scene <name>    Restrict scene object lookup to a specific Unity scene name
  -o, --out <file>  Write JSON result to a file

EXAMPLES (PowerShell 5.1 safe: quote '@...' shorthands)
  telem inspect '@ue' --summary
  telem inspect '@ue[0].transform.position' '@camera.farClipPlane'
  telem inspect EFT.Player --filter Movement --non-public
""",

            "type" => """
USAGE
  telem type <TypeName|'@ue'|'@camera'|'@player'> [--filter <substr>] [--static] [--no-methods]
             [--declared-only] [--inherited-methods] [--max-methods 80] [--json] [-o <file>]
  telem type --assemblies [--limit 80] [--json] [-o <file>]
  telem type --search <substr> [--assembly <name>] [--namespace <prefix>] [--limit 80] [--json]
  telem type --list [--assembly <name>] [--namespace <prefix>] [--limit 80] [--json]

DESCRIPTION
  Queries POST /action/il2cpp/dump_type or /action/il2cpp/list_types on the running SPT 5.0 IL2CPP VM.
  Supports zero-knowledge discovery (--assemblies, --search, --list) plus full class layouts (live
  Il2CppClass*, instance size, inheritance chain, enum values, native field offsets 0x..., static
  fields, method RVAs, vtable slots). Unique short names (e.g. ActiveHealthController) auto-resolve;
  ambiguous or missing names return top matching candidates (exit code 2). In PowerShell, single-quote
  '@...' shorthands to prevent splatting.

OPTIONS
  --assemblies         List all loaded IL2CPP assemblies with class and namespace counts
  --search, -s <text>  Case-insensitive multi-term search across all live IL2CPP types
  --list               List live IL2CPP types (combine with --assembly / --namespace / --limit)
  --assembly, -a <str> Filter by assembly name (e.g. Assembly-CSharp, RenderStack)
  --namespace, -n <s>  Filter by namespace prefix or substring (e.g. EFT.HealthSystem)
  --limit N            Max assemblies/types returned in list/search mode (default: 80)
  --refresh            Rebuild the cached live IL2CPP type index
  --filter <substr>    Filter fields, enum values, and methods in dump mode by substring
  --static             Also display static/const fields table (shown automatically on static-only classes)
  --no-methods         Skip method table in dump mode (faster, fields only)
  --declared-only      Show only fields declared directly on the type (skip base classes)
  --inherited-methods  Also include inherited base-class methods
  --max-methods N      Max methods returned in dump mode (default: 80)
  --json               Emit raw JSON response instead of Markdown tables
  -o, --out <file>     Write output to a file

EXAMPLES
  telem type --assemblies
  telem type --search HealthController
  telem type --search Shadow --assembly RenderStack
  telem type EFT.Player --filter ManualUpdate
  telem type '@player' --no-methods
""",

            "rva" => """
USAGE
  telem rva <0xRVA|0xVA> [0xRVA2 ...] [--no-sig] [--offline] [--json] [-o <file>]

DESCRIPTION
  Resolves one or more hex GameAssembly.dll RVAs or virtual addresses to C# methods. Automatically
  uses the live game's Il2CppSymbolResolver (POST /action/il2cpp/resolve_rva) when reachable and
  falls back offline to methods.tsv or BepInEx/interop/MethodAddressToToken.db + MetadataReader.

OPTIONS
  --no-sig          Omit parameter type signatures in live mode
  --offline         Skip live HTTP probe and resolve strictly offline
  --json            Emit JSON output
  -o, --out <file>  Write output to a file

EXAMPLES
  telem rva 0x6C2000 0x25F0FA0
  telem rva 0x25F0FA0 --offline
""",

            "eval" => """
USAGE
  telem eval "<code>" [--reset] [--inspect] [--using <ns1,ns2>] [--max-items 20] [-o <file>]
  telem eval [--file <script.cs|-> | --stdin] [--reset] [--inspect] [--using <ns1,ns2>] [-o <file>]

DESCRIPTION
  Evaluates a live C# expression or statement on the Unity main thread through UnityExplorerXDX's
  Mono.CSharp REPL (POST /action/ue/eval) and returns the structured JSON result, runtime type,
  and compiler diagnostics (exit code 2 on compile or runtime error).

  NOTE (C# 5 SYNTAX):
    UnityExplorerXDX's embedded Mono.CSharp evaluator compiles C# 5 syntax only: do not use C# 6+
    string interpolation ($"...") or null-conditional operators (?.); use string.Format and explicit
    != null checks instead.

  TRIPLE-GATED SECURITY:
    Requires ALL THREE toggles enabled in BepInEx F12 (all default to false), or 'telem.dev on' in ~:
      1) Enable HTTP Control Plane
      2) Enable Remote Control
      3) Enable Live C# Eval

OPTIONS
  "<code>"           Inline C# expression/statement (avoid double quotes in Windows PS 5.1; pipe stdin)
  --file <path|->    Read C# code from file path, or '-' to read UTF-8 stdin
  --stdin            Explicitly read C# code from UTF-8 stdin (auto-detected when piped)
  --reset            Reset the UnityExplorer C# REPL session before evaluating
  --inspect          Open the returned non-null object directly in UnityExplorer's Inspector tab
  --using <ns,...>   Comma-separated namespaces to import into the REPL session before evaluating
  --max-items N      Max collection items previewed in JSON result (default: 20)
  -o, --out <file>   Write JSON response to a file

EXAMPLES (PowerShell 5.1 + Mono.CSharp C# 5 safe)
  telem eval "UnityEngine.Time.frameCount"
  @'
  var cm = EFT.CameraControl.CameraManager.Instance;
  (cm != null && cm.Camera != null) ? cm.Camera.name : "none"
  '@ | telem eval --file - --inspect
""",

            "ue" => """
USAGE
  telem ue [status] [-o <file>]
  telem ue inspect <@camera|@optic|@player|@gameworld|Type.Member> [--instance-id N] [--scene <name>] [--no-show] [--close-all]
  telem ue hooks [list | toggle <index> | delete <index>]
  telem ue ui [--show | --hide] [--mouse world|ui|stop]

DESCRIPTION
  Soft-coupled bridge to Sinai/XDX UnityExplorerXDX:
    - status   : Inspect UE menu state, open Inspector tabs, MouseInspector, active hooks, and REPL readiness
    - inspect  : Open any live object/shorthand directly in UnityExplorer's in-game Inspector window
    - hooks    : List, toggle, or delete active UnityExplorer HookList entries
    - ui       : Show/hide UnityExplorer's overlay or start/stop MouseInspector (world/ui/stop)

EXAMPLES (PowerShell 5.1 safe: quote '@...' shorthands)
  telem ue status
  telem ue inspect '@camera'
  telem ue hooks list
  telem ue ui --hide
""",

            "action" => """
USAGE
  telem action <domain>/<verb> [key=value ...] [--json '<json>' | --file <path|->] [-o <file>]
  telem action <domain> <verb> [key=value ...] [--json '<json>' | --file <path|->] [-o <file>]

DESCRIPTION
  Executes any live control action on POST /action/<domain>/<verb>. Requires Enable Remote Control
  in BepInEx F12. Run 'telem help actions' for all 27 actions, or 'telem caps --summary' to see
  currently mounted actions. Piped stdin is read automatically even without '--file -'.

  POWERSHELL 5.1 QUOTING TIPS:
    Windows PowerShell 5.1 strips unescaped double quotes passed to native .exe arguments.
    Prefer 'key=value' shorthand (auto-coerced to JSON) or pipe stdin ('@' {...} '@' | telem action ...).

OPTIONS
  key=value         Coerced JSON key/value pair (bool/int/float/null/string; zero JSON quoting!)
  --file <path|->   Read JSON request body from file path, or '-' to read UTF-8 stdin
  --json '<json>'   Inline JSON request body (safe in pwsh/bash; avoid in PS 5.1)
  -o, --out <file>  Write JSON response to a file

EXAMPLES (PowerShell 5.1 safe)
  telem action il2cpp/dump_type type=EFT.Player method_filter=Update max_methods=10
  @'
  {"cloud_density":-1.0,"fog":0.0,"rain":0.0,"hour":12.0}
  '@ | telem action weather/set
""",

            "gpuprobe" => """
USAGE
  telem gpuprobe [--duration 3] [--camera <name>] [--no-buffers] [--no-d3d-hook] [--json] [-o <file>]

DESCRIPTION
  Time-boxed per-stage CPU RenderThread + D3D11 hardware GPU timestamp + ComputeBuffer profiler
  built for shader/post-FX optimization (XeGTAO, temporal NRD, TAA, volumetrics, custom CommandBuffers).
  Zero overhead when idle: attaches a 4-frame non-stalling D3D11_QUERY_TIMESTAMP ring, optional
  ID3D11DeviceContext vtable counters (Dispatch/Draw/Map/UpdateSubresource/Copy/UAV hazards), and
  managed ComputeBuffer Harmony caller attribution, then unhooks cleanly on finish.
  Requires Enable Remote Control in F12. Mutually exclusive with active bench or surgical probe.

OPTIONS
  --duration SEC    Probe duration in seconds, clamped to 0.5..15.0 (default: 3.0)
  --camera <name>   Substring filter for target camera (default: primary gameplay/CommandBuffer cams)
  --no-buffers      Skip managed ComputeBuffer.SetData/GetData Harmony hooks
  --no-d3d-hook     Skip ID3D11DeviceContext vtable dispatch/copy/UAV counters (timestamps only)
  --json            Emit raw GpuProbeResultDto JSON instead of formatted Markdown tables
  -o, --out <file>  Write output to a file

EXAMPLES
  telem gpuprobe --duration 4 --camera "FPS Camera"
  telem gpuprobe --duration 3 --json -o gpuprobe.json
""",

            "probe" => """
USAGE
  telem probe [<preset>] [--duration 5] [--no-callers] [--no-save] [-o <file>]
  telem probe --file <spec.json|-> [--no-save] [-o <file>]
  telem probe --last [-o <file>]

DESCRIPTION
  Time-boxed surgical ModulePatch C# method profiler with IL2CPP SharedBody & [InlinedInto] guards and
  automatic unpatch on finish. Measures exact inclusive/self ms/frame, call counts, off-thread calls,
  native RVA deduplication, and sampled native/managed caller stacks. Requires Enable Remote Control in F12.

BUILT-IN PRESETS
  mods              Hot Update/LateUpdate/FixedUpdate methods across loaded BepInEx plugin assemblies
  bot_update        EFT bot brain, BotOwner, and AI decision tick methods
  physics_casts     UnityEngine.Physics Raycast/SphereCast/OverlapSphere/Linecast hot paths
  shadow_hooks      Shadow/light/rendering callbacks and culling dispatchers

OPTIONS
  <preset>          Built-in preset name (default: mods)
  --duration SEC    Probe duration in seconds, clamped to 0.5..60.0 (default: 5.0)
  --no-callers      Disable sampled stack walks for lower hook overhead
  --file <path|->   Use a custom ProbeSpec JSON file or '-' stdin (see 'telem help mutators')
  --json '<json>'   Inline custom ProbeSpec JSON
  --no-save         Do not save timestamped JSON under captures/_probes/
  --last            Print the most recently saved probe JSON (or live /probe/status)
  -o, --out <file>  Write JSON output to a file

EXAMPLES
  telem probe bot_update --duration 5
  telem probe physics_casts --duration 5
  telem probe --file examples\presets\probe_custom_mod.json
  telem probe --last
""",

            "nprobe" => """
USAGE
  telem nprobe peek <Module!0xRVA|0xAddr> [--chain 0x8,0x10] [--bytes 64] [--json] [-o <file>]
  telem nprobe <Module!0xRVA> [--sample <expr>] [--duration 3] [--expected <hex>] [--patch-len N] [--allow-jmp] [--label name] [--json] [-o <file>]
  telem nprobe --file <spec.json|-> [--json] [-o <file>]
  telem nprobe stop | --last [--json]

DESCRIPTION
  Developer-only native x86-64 counter/histogram probe & crash-proof live memory peek powered by
  OdtHangWatch.dll. Bridges static disassembler/decompiler analysis (Ghidra, Binary Ninja, IDA Pro)
  with exact live runtime distributions (call counts/frame, per-thread TID splits, min/mean/max,
  24-bucket signed/exact/log2 histograms, top-16 exact values, or auto-symbolized caller return addresses).

  SAFETY & GATING:
  - 'nprobe peek' is 100% read-only via ReadProcessMemory (requires Enable Remote Control or telem.dev on).
  - 'nprobe <target>' temporarily installs a W^X RX-locked trampoline using stop-the-world patching,
    preserves ALL 15 GPRs + RSP + RFLAGS + XMM0..5, auto-reverts on timer expiry (0.25..15s) or unload,
    and requires the triple-gate ('telem.dev on' in ~ console or Enable Live C# Eval in F12).
  - Fails closed if stolen bytes split an instruction, contain CALL/RET/short-branch, mismatch --expected,
    or start with an existing E9/EB/CC hook (unless --allow-jmp is passed for E9).

SAMPLE EXPRESSIONS (--sample)
  none                  Call counter + per-thread breakdown only (default)
  edx / rcx / r8d ...   Sample GPR (default i32 for 32-bit regs, u64 for 64-bit; override with :u32/:i64/:f32)
  [rcx+0x18]:u32        1-level memory deref at reg+offset (checks canonical user VA; verify with 'nprobe peek' first!)
  [[rcx+0x8]+0x10]:i32  2-level pointer deref (fast direct read for hot loops; unmapped user-range pointers will fault)
  retaddr               Caller return address [rsp+0x0]:u64 (auto-resolved to Module+0xRVA / IL2CPP / Cave)

OPTIONS
  --sample <expr>       Value expression to histogram (default: none)
  --duration SEC        Probe window in seconds, clamped to 0.25..15.0 (default: 3.0)
  --expected '<hex>'    Fail-closed expected prologue bytes (e.g. '48 89 5C 24 08')
  --patch-len N         Explicit stolen-byte length >= 5 (verified against x64 instruction boundary)
  --allow-jmp           Allow probing a site whose first byte is already an E9 rel32 jump
  --file <spec.json|->  Multi-site spec JSON (up to 8 concurrent sites) or '-' / piped stdin
  --chain <offsets>     Comma-separated pointer-chain offsets for 'nprobe peek' (e.g. 0x8,0x10)
  --bytes N             Byte count for 'nprobe peek' (1..256, default: 64)
  --json                Emit raw JSON instead of formatted Markdown tables

EXAMPLES (PowerShell 5.1 safe)
  telem nprobe peek UnityPlayer.dll!0x0F94950 --bytes 24
  telem nprobe UnityPlayer.dll!0x0F94950 --sample '[rcx+0x18]:u32' --duration 3 --allow-jmp
  telem nprobe UnityPlayer.dll!0x00881D0 --sample 'edx:i32' --duration 3 --allow-jmp
  telem nprobe UnityPlayer.dll!0x112D1B0 --sample retaddr --duration 3
""",

            "alloc" => """
USAGE
  telem alloc [--duration 5] [-o <file>]

DESCRIPTION
  Time-boxed CoreCLR .NET 10 EventListener + IL2CPP Boehm GC allocation profiler (zero native DLL).
  Subscribes to Microsoft-Windows-DotNETRuntime GCAllocationTick/GCStart/ExceptionThrown strictly
  during the profiling window, records Boehm GC heap & Il2CppObjectPool deltas, and detaches cleanly
  on finish so idle overhead returns to 0%. Requires Enable Remote Control in F12.

OPTIONS
  --duration SEC    Profiling window in seconds, clamped to 0.5..60.0 (default: 5.0)
  -o, --out <file>  Write JSON report to a file

EXAMPLES
  telem alloc --duration 8 -o alloc.json
""",

            "bench" => """
USAGE
  telem bench --list
  telem bench --validate [--file <spec.json|-> | --preset <name> | <preset_or_file>]
  telem bench [--preset <name> | --file <spec.json|->] [--allow-ui] [--no-wait] [--json-out] [-o <file>]

DESCRIPTION
  Runs a bracketed interleaved A/B benchmark (Base_0 -> Test_0 -> Base_1 -> ...) with automatic
  config mutation, weather/camera lock (or deterministic camera_pan for temporal shaders), optional
  paired per-phase screenshots, screen/GPU-clock/bot-drift confound checking, bracketed delta
  reporting, and guaranteed config/state rollback on completion, abort, or disconnect. Requires
  Enable Remote Control in F12.

BUILT-IN PRESETS (in BepInEx/plugins/ODT-Telemetry/presets/)
  unity_shadows_ab.json  Pure Unity QualitySettings shadow distance/cascade sweep (zero mod deps)
  sun_shadows.json       Sun shadow distance, cascades, DistantShadow, and overcast cutoff sweep
  bots_pause_ab.json     Pause bot AI ticks (eft:Bots.PauseAI) vs live bots to isolate AI CPU

OPTIONS
  --list               List all installed preset .json files and descriptions
  --validate [preset]  Verify every bepinex:* mutator key in --file/--preset/<arg> exists live
  --preset <name>      Run a built-in preset by filename (e.g. sun_shadows.json)
  --file <path|->      Run a custom ExperimentSpec JSON file or '-' stdin (see 'telem help mutators')
  --allow-ui           Allow starting a raid benchmark even when screen != BattleUI (e.g. Inventory)
  --no-wait            Return immediately after starting the benchmark without polling/analyzing
  --json-out           Emit structured JSON analysis instead of Markdown
  -o, --out <file>     Write analysis output to a file

EXAMPLES
  telem bench --list
  telem bench --validate sun_shadows.json
  telem bench --validate --file custom_ab.json
  telem bench --preset bots_pause_ab.json
  telem bench --file examples\presets\ab_config_toggle.json
""",

            "capture" => """
USAGE
  telem capture [--duration 10] [--tag <name>] [--wpr] [--wpr-profile cpu|deep] [--presentmon]
                [--probe <preset>] [--gpuprobe] [--no-player-loop] [-o <file>]

DESCRIPTION
  Runs a live QPC-synchronized capture against the game, collecting frames.csv, events.jsonl,
  session_heartbeat.csv, live snapshots, optional WPR ETW CPU trace (--wpr, ADMIN, with auto-generated
  etw_butterfly.json resolving IL2CPP GameAssembly.dll + NativeCaves live), optional Intel PresentMon hardware
  GPU/CPU busy CSV (--presentmon, ADMIN), optional concurrent surgical probe or GPU probe, and
  generates SUMMARY.md + REPORT.html automatically on stop.

OPTIONS
  --duration SEC          Capture duration in seconds (default: 10.0, max 3600)
  --tag <name>            Capture folder tag suffix (default: capture)
  --wpr                   [ADMIN] Record Windows Performance Recorder ETW trace (trace.etl)
  --wpr-profile cpu|deep  [ADMIN] WPR profile (implies --wpr; default: cpu = lean ODT_EFT_CPU;
                          deep = ODT_EFT_DEEP adding DiskIO/FileIO/HardFaults/VirtualAllocation/
                          CPU Frequency & Power for ETWAnalyzer and WPA)
  --presentmon            [ADMIN] Record Intel PresentMon hardware CPU/GPU busy stream (presentmon.csv)
  --probe <preset>        Also run a surgical Harmony probe preset during capture
  --gpuprobe              Also run a D3D11 gpuprobe pass during capture
  --no-player-loop        Disable PlayerLoop per-stage timing during this capture
  -o, --out <file>        Write summary output to a file

EXAMPLES
  telem capture --duration 15 --tag streets_baseline
  telem capture --duration 15 --tag streets_etw --wpr --presentmon               # Administrator PowerShell
  telem capture --duration 15 --tag raid_load_io --wpr-profile deep --presentmon # Deep Disk/File/VA/Freq trace
""",

            "smoke" => """
USAGE
  telem smoke [--map <location>] [--raids 2] [--raid-sec 15] [--check-leaks] [-o <file>]

DESCRIPTION
  Automated multi-raid soak test: launches raids from MainMenu (or HideoutGame, which EFT unloads
  automatically), soaks in-raid while tracking frame vitals, memory/VRAM/pool growth, and errors,
  exfils via menu/leave_raid, and optionally runs post-raid static leak scans (--check-leaks) to
  catch retained Player/BotOwner/GameWorld/ServerAirDrop references. Requires Enable Remote Control.

OPTIONS
  --map <location>   EFT location ID (default: factory4_day; e.g. bigmap, shoreline, tarkovstreets)
  --raids N          Number of consecutive raids to run (default: 2)
  --raid-sec SEC     In-raid soak duration per raid in seconds (default: 15.0)
  --check-leaks      Run post-raid /snapshot/leaks?now=true&resources=true after each raid unload
  -o, --out <file>   Write Markdown soak summary to a file

EXAMPLES
  telem smoke --map factory4_day --raids 2 --raid-sec 15 --check-leaks
""",

            "watch" => """
USAGE
  telem watch [--port 7778] [--duration 10] [--wpr] [--wpr-profile cpu|deep] [--presentmon]

DESCRIPTION
  Starts a loopback-only HTTP trigger listener (127.0.0.1:7778/trigger) with strict CSRF validation
  for zero-Alt-Tab captures. Press Shift+F10 in-game (requires Enable HTTP Control Plane in F12) to
  trigger a coordinated capture while staying in fullscreen/borderless. Run in Administrator
  PowerShell when using --wpr or --presentmon.

OPTIONS
  --port N                Loopback listen port (default: 7778)
  --duration SEC          Duration of each triggered capture in seconds (default: 10.0)
  --wpr                   [ADMIN] Include WPR ETW trace in each triggered capture
  --wpr-profile cpu|deep  [ADMIN] WPR profile (implies --wpr; default: cpu = lean ODT_EFT_CPU;
                          deep = ODT_EFT_DEEP with DiskIO/FileIO/HardFaults/VirtualAllocation/Power)
  --presentmon            [ADMIN] Include PresentMon hardware timings in each triggered capture

EXAMPLES
  telem watch --duration 15 --wpr --presentmon
  telem watch --duration 15 --wpr-profile deep --presentmon
""",

            "harvest" => """
USAGE
  telem harvest [--out <dir>]

DESCRIPTION
  Offline diagnostic harvester that works even when EscapeFromTarkov.exe is closed or crashed on
  startup. Collects BepInEx LogOutput.log, Unity Player.log / Player-prev.log, newest EFT log_*
  files, sibling SPT server logs, and any pending crash_raw*.json into a timestamped capture folder,
  and generates SUMMARY.md + REPORT.html automatically.

OPTIONS
  -o, --out <dir>    Destination directory (default: captures/<timestamp>_harvest)

EXAMPLES
  telem harvest
  telem harvest --out C:\Temp\crash_harvest
""",

            _ => null
        };
    }

    private static string GetDomainsHelp() => """
ODT-TELEMETRY v3.0 - ALL 17 SNAPSHOT DOMAINS (IN-DEPTH REFERENCE)

Inspect any domain live (`telem snap <domain> [--param k=v]`) or offline (`telem snap <domain> --from <cap>`).
Combine multiple domains in one call: `telem snap mods,errors,memory,mipstreaming --summary`.

1. mods  (CoreDomain)
   Params  : (none)
   Captures: Every loaded BepInEx plugin (guid, name, assembly_name, version, product_version,
             file_version, location, config_count, has_instance, enabled), preloader patchers,
             extra DLLs, root graphics DLLs, native_hooks (root proxy DLLs + injected overlays like
             ReShade/RTSS/Discord/SpecialK/OBS), and install_hygiene checks (OneDrive sync path,
             Program Files permissions, non-ASCII path, duplicate DLLs, low free disk space).
   Anomalies: DUPLICATE_PLUGIN_DLL, INSTALL_HYGIENE_*.

2. configs  (CoreDomain)
   Params  : guid=<substr>, section=<substr>, changed_only=true
   Captures: Complete BepInEx ConfigEntry dump across all loaded plugins (guid, plugin_name,
             section, key, value, default_value, is_default). Used offline by 'telem configs',
             'telem diff --only configs', KnownIssuesEngine, and REPORT.html's searchable Configs tab.

3. player_state  (CoreDomain / ReplaySnapshotBundler)
   Params  : (none)
   Captures: Live player posture, movement state, active weapon and optic/aim state, indoor flag,
             health/hydration/energy, and world coordinates (x, y, z, yaw, pitch).

4. shadows  (RenderStackDomain)
   Params  : fast=true, include_inactive_lights=true
   Captures: Active sun/moon Light properties (RenderStack PbrSky preferred, TOD_Sky fallback),
             Unity QualitySettings shadows/cascades/distance, RenderStack DistantShadows + legacy
             DistantShadow state, and 32-layer shadow caster census with distance buckets and top
             caster shaders (skipped when fast=true during quick F10 replays).

5. scene  (RenderStackDomain)
   Params  : fast=true
   Captures: Active Unity Camera inventory (name, enabled, depth, renderingPath, cullingMask,
             farClipPlane, owner_mod_guid, temporal_state jitter), EFT 1.3.5.1 RenderStack snapshot
             (features, CameraRenderers, IFeatureRenderers, IImageEffects, antialiasing, upscaler,
             RenderStackVolumeSystem volumes/errors), per-mod GPU footprint, lightweight O(1) culling
             summary (including HiZGpuCulling), reflection probes, and RenderTexture census with
             duplicate-RT grouping.
   Anomalies: DUPLICATE_RENDER_TEXTURES, RENDERSTACK_VOLUME_ERRORS.

6. mipstreaming  (MipStreamingDomain)
   Params  : top=<N>, include_all_1p=true, fast=true
   Captures: Unity 6 QualitySettings streamingMipmaps budget/desired/current VRAM, DXGI VRAM,
             120-slot 2 Hz rolling mip upload ring (upload_rate_10s_per_sec / upload_rate_60s_per_sec),
             dormant_nonstream_mb, budget_minus_desired_mb, 1P weapon mip sharpness audit, world
             Texture2D census, and TextureQuadTree bounds/worker health.
   Anomalies: DESIRED_EXCEEDS_BUDGET, BUDGET_STARVED_BY_NON_STREAMING, HIGH_UPLOAD_CHURN,
              LOW_STREAMING_HEADROOM, DISCARD_UNUSED_MIPS_ON, FIRST_PERSON_WEAPON_BLURRED,
              OPTIC_CAMERA_OVERBIASED, VRAM_OVERSUBSCRIBED, SDMODE_GLOBAL_MIP_LIMIT_STUCK,
              QUADTREE_WORKER_DEAD, QUADTREE_INVALID_BOUNDS.

7. culling  (CullingDiagDomain)
   Params  : top=<N>, fast=true
   Captures: PerfectCulling active cell/groups/snap rays (via IL2CPP Monitor.TryEnter),
             ScreenDistanceSwitcher proxy audit, LODGroup and GPUInstancer LOD bias parity,
             DisablerCullingObject indoor/lock parity, and RenderStack HiZGpuCulling state.
   Anomalies: DISABLER_CULLING_LOCKED_MISMATCH, PERFECT_CULLING_ACTIVE_CELL_NULL,
              PERFECT_CULLING_ALL_SNAP_RAYS_BLOCKED, PERFECT_CULLING_LOD_BIAS_DESYNC,
              GPU_INSTANCER_LOD_BIAS_DESYNC, SCREEN_SWITCHER_MISSING_PROXY.

8. memory  (MemoryDiagDomain)
   Params  : top=<N>
   Captures: Win32 process private/working-set/commit RAM, Boehm & CoreCLR heaps + GC mode,
             DXGI local VRAM / budget / non-local system-RAM spillover, AssetBundle total & top
             prefix census, EFT ObjectsFactory pools + DependencyGraph, PhysicsExtensions live
             simulation + active Cloth census, and EnvironmentManagerBase trigger groups.
   Anomalies: VRAM_SPILLOVER_HIGH, ASSET_BUNDLES_HIGH, OBJECTSFACTORY_STALE_CROSS_RAID_POOLS,
              OBJECTSFACTORY_ZOMBIE_POOLS, PLAYER_ZOMBIE_POOL_LEAKED, POOLED_PREFAB_LIVE_PHYSICS,
              PHYSICS_SIMULATE_ACTIVE_NO_RAGDOLLS, ZOMBIE_ENVIRONMENT_TRIGGER_GROUP.

9. bots  (BotsDomain)
   Params  : (none)
   Captures: Active bot count/spawner queue, per-bot brain/layer/animator state, active ragdoll
             telemetry (spinning ragdoll / floating weapon detection), recent deaths ring
             (OnPlayerDeadStatic), LookSensor.HeadPoint staleness check, and ObservedPlayerView fallback.
   Anomalies: ANOMALY_SPINNING_RAGDOLL_OR_FLOATING_WEAPON, STALE_BOT_LOOK_SENSOR.

10. harmony  (HarmonyAuditDomain)
    Params  : collisions_only=true, all=true, include_targets=true
    Captures: Every Harmony patch across the process: multi-mod same-method collisions (with prefix/
              postfix/transpiler/finalizer owners, resolved friendly mod names, and risk flags),
              full all_targets map, same_type_overlaps, subsystem Suspects matrix, and IL2CPP
              Chainloader plugin status.

11. leaks  (LeakWatchdogDomain)
    Params  : now=true, resources=true
    Captures: Slim SPT 5.0 post-raid static leak scanner inspecting CoreCLR plugin static fields
              for retained Il2CppObjectBase raid wrappers (Player, BotOwner, GameWorld, destroyed
              UnityEngine.Object handles) plus Il2CppObjectPool, AssetBundle, RenderTexture, and
              Unity resource deltas. Off by default on raid exit; invoke on demand with
              `--param now=true --param resources=true`.
    Anomalies: RETAINED_IL2CPP_RAID_WRAPPERS, IL2CPP_OBJECT_POOL_GROWTH.

12. errors  (ErrorWatchdogDomain)
    Params  : (none)
    Captures: Deduplicated Unity and BepInEx errors with real ModOwnership stack attribution.
              Separates depth <= 1 throwing_frame_patchers from depth >= 2 ancestor_dmd_patchers,
              flags COROUTINE_KILLED errors (with coroutine_method), classifies benign is_noise vs
              real errors, tracks FirstChanceException total/rate/samples, UnobservedTaskException,
              and passive GarbageCollector.GCMode flips.

13. hangs  (Plugin / HangWatchdog)
    Params  : (none)
    Captures: Native OdtHangWatch.dll watchdog status, recovered hitches (>= 250 ms), gameplay
              freezes (>= 2,000 ms), loading stalls, sustained low-FPS bursts (>= 50 ms for >= 3 s)
              with live-resolved IL2CPP + native stacks, per-mod CPU attribution (mod_cpu_summary),
              and 64 KB mmap blackbox.bin crash watchdog status.

14. session_raids  (Plugin / SessionRaidLedger)
    Params  : (none)
    Captures: Cross-raid ledger tracking each raid's map, duration, load_sec, exfil_unload_sec,
              end private RAM, Boehm & CoreCLR heaps, non-streaming textures, AssetBundle count,
              ObjectsFactory pools, DXGI local/non-local VRAM, and mip upload deltas across the session.

15. ui  (UiDiagDomain)
    Params  : (none)
    Captures: Passive root Unity Canvas census (with owner_mod_guid attribution and child graphic
              counts) plus best-effort Canvas.willRenderCanvases subscriber count. Zero hooks.

16. il2cpp  (Il2CppDiagDomain - SPT 5.0)
    Params  : (none)
    Captures: IL2CPP Boehm GC vs CoreCLR .NET 10 GC heaps, Il2CppObjectPool live wrapper counts,
              MethodAddressToToken.db zero-PDB GameAssembly.dll symbolizer status, loaded interop
              assembly count, UnityExplorerXDX detection, and tushonka.log / tushonka.fault.*.log.

17. ue  (UnityExplorerBridgeDomain - SPT 5.0)
    Params  : (none)
    Captures: Soft-coupled UnityExplorerXDX status: overlay visibility, open Inspector tabs, active
              MouseInspector state, HookList entries, ConsoleController REPL readiness, and
              triple-gate evaluation status (http + remote + live_eval).
""";

    private static string GetActionsHelp() => """
ODT-TELEMETRY v3.0 - ALL 27 LIVE ACTIONS (`telem action <domain>/<verb> [key=value | --file -]`)

All live actions require 'Enable HTTP Control Plane' AND 'Enable Remote Control' in BepInEx F12.
In Windows PowerShell 5.1, always pipe JSON via stdin ('--file -') so quotes are never stripped:
  @'
  {"key":"value"}
  '@ | telem action <domain>/<verb> --file -

CORE DOMAIN
  core/set_config       Update a BepInEx ConfigEntry live (default persist=false, safe rollback).
                        Body: {"guid":"...","section":"...","key":"...","value":true,"persist":false}
  core/mutator          Read or update any registered mutator live (bepinex:*, unity:QualitySettings.*,
                        eft:*, or external TelemetryBus.RegisterMutator keys; defaults to 'set' when
                        value is given, otherwise 'get').
                        Body: {"target":"eft:Bots.PauseAI"} | {"target":"mymod:fast_path","value":false}
  core/inspect          Inspect/modify live Unity & C# objects (prefer 'telem inspect' for get_member).
                        Single ops:
                          {"op":"find_objects","type":"UnityEngine.Camera","name_contains":"FPS",
                           "include_inactive":false,"scene":"","max_results":20}
                          {"op":"get_member","type":"EFT.GameWorld","member":"MainPlayer.Location",
                           "include_non_public":true,"max_items":20,"instance_id":0,"scene":""}
                          {"op":"set_member","type":"...","member":"...","value":...,"instance_id":0}
                        Batched (up to 64 queries in one round-trip):
                          {"queries":[{"id":"q1","op":"get_member","type":"...","member":"..."}, ...]}
  core/screenshot       Capture a PNG screenshot from the live game viewport (confined to captures/).
                        Body: {"path":"shot.png","super_size":1}
  core/modprofiler      Toggle ModProfiler headless capture mode if ModProfiler is installed.
                        Body: {"headless":true}

WEATHER & RENDER DOMAIN
  weather/set           Override EFT weather fields immediately (clear sun: cloud_density=-1.0).
                        Body: {"cloud_density":-1.0,"fog":0.0,"rain":0.0,"wind_magnitude":0.0,"hour":12.0}
  weather/lock          Lock or unlock weather overrides so dynamic weather cannot drift mid-test.
                        Body: {"locked":true}

RAID CONTROL DOMAIN
  raid/pose             Save, load, or list reproducible player camera/position poses in raid.
                        Body: {"save":"spot1"} | {"load":"spot1"} | {"action":"list"}
  raid/freeze_cam       Freeze/unfreeze player camera rotation and movement during benchmarks.
                        Body: {"enabled":true}
  raid/ads              Toggle optic/ADS aiming state and optional optic magnification/aim index.
                        Body: {"aiming":true,"aim_index":0}  (also accepts "aim" or "enabled")

MENU AUTOMATION DOMAIN
  menu/state            Query current screen, raid state, Hideout state, and menu readiness.
                        Body: {}
  menu/select_character Select a character/game-mode slot on EFT 1.3.5.1's CharacterSelection screen
                        and enter MainMenu (mode: "Pve" default, or "Regular").
                        Body: {"mode":"Pve"}
  menu/start_raid       Start an offline SPT raid from MainMenu OR HideoutGame (unloads Hideout safely).
                        Pass "fika_host":true to host a FIKA raid when Fika.Core is installed.
                        Body: {"location":"factory4_day","bot_amount":"AsOnline","difficulty":"AsOnline",
                               "side":"Pmc","time":"CURR","bosses":true,"allow_locked":false,"fika_host":false}
  menu/leave_raid       Exit the current raid cleanly back to MainMenu (guarded against gear-loss status
                        without confirm_gear_loss=true and against connected FIKA peers without
                        force_disconnect_peers=true).
                        Body: {"exit_status":"Survived","confirm_gear_loss":false,"force_disconnect_peers":false}

BOTS DOMAIN
  bots/pause_ai         Pause/resume bot AI ticks without despawning bots (isolates AI CPU vs skinning).
                        Body: {"paused":true}  (also accepts "enabled")
  bots/clear            Despawn active bots in the current raid (guarded while FIKA peers are connected
                        unless "force_desync":true is passed).
                        Body: {"force_desync":false}
  bots/spawn            Request additional bot spawns in raid.
                        Body: {"count":5,"role":"assault","difficulty":"normal"}

WATCHDOGS & DEBUG DOMAINS
  watchdogs/clear_errors Clear accumulated error buckets in ErrorWatchdogDomain.
                         Body: {}
  debug/hang            Inject a synthetic main-thread stall to test OdtHangWatch freeze capture.
                        Body: {"ms":2500,"mode":"managed"}
  debug/burst           Trigger an on-demand OdtHangWatch stack-sampling burst.
                        Body: {"samples":20,"interval_ms":30}

IL2CPP & UNITYEXPLORER BRIDGE DOMAINS (SPT 5.0)
  il2cpp/resolve_rva    Resolve one or more hex GameAssembly.dll RVAs or VAs live via MethodAddressToToken.db.
                        Body: {"rva":"0x6C2000","signature":true} | {"addresses":["0x..."]}
  il2cpp/dump_type      Dump live IL2CPP class layout (Il2CppClass*, instance size, inheritance chain, native
                        field offsets 0x..., and method RVAs + vtable slots) for any type or @shorthand.
                        Unique short names auto-resolve; misses return ranked "Did you mean" candidates.
                        Body: {"type":"EFT.Player","include_inherited":true,"method_filter":"Update"}
  il2cpp/list_types     Browse or search all loaded live IL2CPP assemblies and classes (zero-knowledge discovery).
                        Body: {"assemblies_only":true} | {"query":"HealthController","assembly":"Assembly-CSharp","limit":80}
  ue/eval               [TRIPLE-GATED] Evaluate C# snippet via UnityExplorerXDX ConsoleScriptEvaluator.
                        Body: {"code":"UnityEngine.Time.frameCount","reset":false,"inspect":false,"add_usings":["EFT"]}
  ue/inspect            Open a live object or shorthand (@ue/@camera/@player/@gameworld) in UnityExplorer Inspector.
                        Body: {"type":"@camera","show_ui":true} | {"close_all":true}
  ue/hooks              List, toggle, or delete active UnityExplorer HookList entries.
                        Body: {"op":"list"} | {"op":"toggle","index":0} | {"op":"delete","index":0}
  ue/ui                 Toggle UnityExplorer overlay visibility or MouseInspector mode.
                        Body: {"show":true,"mouse_inspect":"world"}
""";

    private static string GetMutatorsHelp() => """
ODT-TELEMETRY v3.0 - MUTATORS, EXPERIMENT SPEC & PROBE SPEC

1. MUTATOR KEYS (used inside BenchRunner phase mutations[])
   All mutations are recorded before execution and automatically restored on finish or abort.

   bepinex:<guid>:<section>:<key>
     Mutates any loaded BepInEx plugin's ConfigEntry<T> live (SaveOnConfigSet disabled during bench).
     Discover exact keys via: telem snap configs --guid <substr>
     Validate before running: telem bench --validate <preset_or_file>

   unity:QualitySettings.<property>
     Supported properties (case-insensitive):
       shadowCascades, shadowDistance, shadowResolution, shadows,
       lodBias, maximumLODLevel, pixelLightCount, vSyncCount

   eft:SunLight.<property>
     shadows (None|Hard|Soft), shadowResolution (Low|Medium|High|VeryHigh), intensity (float)

   eft:DistantShadow.enabled         (bool)
   eft:Weather.CloudDensity          (float, -1.0 = clear sky; >= 0.4 disables sun shadows!)
   eft:Weather.Fog                   (float, 0.0 = clear)
   eft:Weather.Rain                  (float, 0.0 = dry)
   eft:Weather.WindMagnitude         (float)
   eft:Weather.Hour                  (float, 0.0..24.0)
   eft:Bots.PauseAI                  (bool, pauses AI ticks without despawning bots)

2. EXPERIMENT SPEC JSON (`telem bench --file spec.json`)
   {
     "name": "my_shader_ab",
     "settle_sec": 1.5,                // Per-phase warmup before measuring (>= 1.3s for weather/sun)
     "measure_sec": 3.0,               // Per-phase measured window
     "interleave_baselines": true,     // Expands to Base_0 -> Test_0 -> Base_1 -> Test_1 -> Base_2
     "freeze_cam": true,               // Locks camera pose (ignored during camera_pan)
     "lock_weather": true,             // Prevents dynamic clouds from crossing 0.4 mid-sweep
     "weather": { "cloud_density": -1.0, "fog": 0.0, "rain": 0.0, "hour": 12.0 },
     "enable_player_loop": true,       // Records per-stage PlayerLoop timings
     "capture_screenshots": true,      // Saves paired per-phase PNGs for visual QA
     "wait_distant_shadow_idle": false,
     "camera_pan": {                   // Deterministic sweep for temporal shaders (XeGTAO+NRD/TAA/DLSS)
       "enabled": true,
       "yaw_deg": 45.0,
       "pitch_deg": 0.0,
       "ping_pong": true
     },
     "phases": [
       {
         "name": "Feature_Off",
         "settle_sec": 2.0,
         "measure_sec": 3.0,
         "mutations": [
           { "target": "bepinex:com.example.mod:General:EnableFeature", "value": false }
         ]
       },
       {
         "name": "Feature_On",
         "mutations": [
           { "target": "bepinex:com.example.mod:General:EnableFeature", "value": true }
         ]
       }
     ]
   }

3. CUSTOM SURGICAL PROBE SPEC JSON (`telem probe --file probe.json`)
   {
     "name": "custom_mod_probe",
     "duration_sec": 5.0,
     "capture_callers": true,
     "max_stack_walks": 4000,
     "targets": [
       { "assembly": "MyMod", "type": "MyMod.HotController", "method": "Update", "label": "Hot.Update" },
       {
         "type": "UnityEngine.Physics",
         "method": "Raycast",
         "label": "Physics.Raycast(Ray,out Hit,float,int)",
         "parameter_types": ["UnityEngine.Ray","UnityEngine.RaycastHit&","System.Single","System.Int32"]
       }
     ]
   }
""";

    private static string GetEnvHelp() => """
ODT-TELEMETRY v3.0 - ENVIRONMENT, SAFE DEFAULTS & OPERATIONAL RULES

1. ENVIRONMENT VARIABLES (all optional)
   TELEM_HOST                  Loopback host for live HTTP calls (default: 127.0.0.1)
   TELEM_PORT                  Loopback port for live HTTP calls (default: 7777; headless instances
                               default to 7779 and auto-step around busy ports skipping 7778, or
                               accept -telem-port=<port>; override per command with --port N)
   TELEM_SPT_PATH / SPT_PATH   SPT install root (auto-detected from exe/cwd parent dirs, else C:\Games\SPT5)
   TELEM_IL2CPP_METHODS_TSV    Optional path to offline EFT methods.tsv for GameAssembly.dll crash symbols
   TELEM_CAPTURES_DIR          Captures root for latest[~N] and list (default: <SPT>\BepInEx\plugins\ODT-Telemetry\captures)
   TELEM_SYMBOLS_PATH          Offline _NT_SYMBOL_PATH for xperf & crash PDBs (default: srv*C:\symbols)
   TELEM_DUCKDB_EXE            Override path to optional duckdb.exe (needed only for 'telem sql')
   TELEM_WPR_EXE               Override path to optional wpr.exe (needed only for '--wpr')
   TELEM_XPERF_EXE             Override path to optional xperf.exe (needed only for '--wpr'/'waits')
   TELEM_PRESENTMON_EXE        Override path to optional PresentMon-*-x64.exe (needed only for '--presentmon')
   TELEM_GCDESCR_EXE           Override path to optional legacy SPT 4.1 gcdescr.exe (default: PATH lookup)

2. SAFE 24/7 CLIENT DEFAULTS (toggleable live in BepInEx F12 without restarting)
   Control Plane -> Enable HTTP Control Plane    : false  (no open loopback :7777 port by default)
   Control Plane -> Enable Remote Control        : false  (blocks action/inspect/bench/probe/gpuprobe/alloc/smoke/nprobe peek)
   Control Plane -> Enable Live C# Eval          : false  (triple-gated; blocks ue/eval and nprobe hooks unless all 3 toggles are true or 'telem.dev on')
   Watchdogs     -> Enable Freeze/Hitch Watchdog : true   (OdtHangWatch.dll + 64 KB mmap blackbox.bin)
   Watchdogs     -> Auto Save Freeze Dumps       : false  (keeps recovered freezes in memory for F10; hard crashes always write)
   Watchdogs     -> Enable Post-Raid Leak Scan   : false  (zero post-raid stutter; use 'snap leaks --param now=true')
   Hotkeys:
     F10       : Always active - saves privacy-scrubbed replay .zip with SUMMARY.md + REPORT.html
     Shift+F10 : Triggers 'telem watch' on 127.0.0.1:7778 (requires Enable HTTP Control Plane)
     Ctrl+F10  : Starts/aborts default bench preset (requires Enable Remote Control)

3. ELEVATION & SHELL RULES
   - Offline commands, live status/snap/inspect/action/probe/gpuprobe/alloc/bench/smoke, and
     frametime-only captures run in a NORMAL non-elevated shell.
   - Only '--wpr' and '--presentmon' require an Administrator PowerShell.
   - Windows PowerShell 5.1 strips unescaped double quotes in arguments passed to native .exe tools:
     always pass JSON bodies via '--file -' (piped from a single-quoted here-string @' ... '@) or '--file path.json'.
   - Always pass '-quiet' if invoking xperf.exe manually (telem.exe enforces '-quiet' and strictly
     offline symbol paths automatically).
""";
}
