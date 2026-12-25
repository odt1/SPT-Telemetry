using BepInEx.Configuration;
using BepInEx.Unity.IL2CPP.Configuration;
using UnityEngine;
using KeyboardShortcut = BepInEx.Unity.IL2CPP.Configuration.KeyboardShortcut;

namespace OdtTelemetry.Config;

internal static class TelemetryConfig
{
    private const string SectionServer = "Control Plane";
    private const string SectionRecorder = "Flight Recorder";
    private const string SectionHotkeys = "Hotkeys";
    private const string SectionWatchdogs = "Watchdogs";

    internal static ConfigEntry<bool> EnableHttpControlPlane;
    internal static ConfigEntry<bool> EnableRemoteControl;
    internal static ConfigEntry<bool> EnableLiveCSharpEval;
    internal static ConfigEntry<int> ListenPort;
    internal static ConfigEntry<int> HostWatchPort;
    internal static ConfigEntry<bool> EnableFlightRecorder;
    internal static ConfigEntry<int> RingCapacityFrames;
    internal static ConfigEntry<int> ReplayFlushSeconds;
    internal static ConfigEntry<bool> ReplayIncludeDiagnostics;
    internal static ConfigEntry<bool> ReplayIncludeDebugLogs;
    internal static ConfigEntry<bool> ReplayArchiveZip;
    internal static ConfigEntry<bool> ScrubPersonalInfo;
    internal static ConfigEntry<float> AutoHitchDumpMs;
    internal static ConfigEntry<bool> EnablePlayerLoopTiming;
    internal static ConfigEntry<bool> ShowHudBanner;

    internal static ConfigEntry<KeyboardShortcut> HotkeyFlushReplay;
    internal static ConfigEntry<KeyboardShortcut> HotkeyHostDeepCapture;
    internal static ConfigEntry<KeyboardShortcut> HotkeyRunPresetBench;
    internal static ConfigEntry<string> DefaultBenchPreset;

    internal static ConfigEntry<bool> EnablePassiveWatchdogs;
    internal static ConfigEntry<bool> EnablePostRaidLeakScan;
    internal static ConfigEntry<bool> EnableHangWatchdog;
    internal static ConfigEntry<bool> AutoSaveFreezeDumps;
    internal static ConfigEntry<int> HitchSampleThresholdMs;
    internal static ConfigEntry<int> FreezeCaptureThresholdMs;
    internal static ConfigEntry<int> FreezeUnrecoveredDumpSec;
    internal static ConfigEntry<bool> EnableLowFpsStackBurst;
    internal static ConfigEntry<int> LowFpsBurstThresholdMs;
    internal static ConfigEntry<int> LowFpsBurstSustainMs;

    internal static void Bind(ConfigFile config)
    {
        EnableHttpControlPlane = config.Bind(
            SectionServer,
            "Enable HTTP Control Plane",
            false,
            "Off by default so end users run with zero open local ports. Enable to start the loopback-only (127.0.0.1) HTTP server for live status, diagnostic snapshots, captures, and ETW JIT symbolization, and to enable the Shift+F10 host deep-capture hotkey. Toggleable live in F12.");

        EnableRemoteControl = config.Bind(
            SectionServer,
            "Enable Remote Control",
            false,
            "Off by default for safe end-user play. Enable to allow remote-control actions (/action/*: config/member edits, RVA resolution, screenshots), A/B benchmarks (/bench/run and Ctrl+F10), surgical probes (/probe/run), and live CoreCLR allocation profiling (/alloc/run). Toggleable live in F12.");

        EnableLiveCSharpEval = config.Bind(
            SectionServer,
            "Enable Live C# Eval",
            false,
            "Off by default (triple-gated behind HTTP Control Plane + Remote Control + this toggle). Allows live C# REPL evaluation via the UnityExplorerXDX bridge (POST /action/ue/eval and 'telem eval').");

        ListenPort = config.Bind(
            SectionServer,
            "Listen Port",
            7777,
            new ConfigDescription(
                "Loopback HTTP port on 127.0.0.1 used when 'Enable HTTP Control Plane' is enabled (headless instances default to 7779 and auto-step if occupied so the game client keeps 7777).",
                new AcceptableValueRange<int>(1, 65535)));

        HostWatchPort = config.Bind(
            SectionServer,
            "Host Watch Port",
            7778,
            new ConfigDescription(
                "Loopback port where the host `telem watch` daemon listens for in-game deep-capture triggers.",
                new AcceptableValueRange<int>(1, 65535)));

        EnableFlightRecorder = config.Bind(
            SectionRecorder,
            "Enable Flight Recorder",
            true,
            "Keep zero-alloc per-frame telemetry ring buffer active for instant-replay dumps.");

        RingCapacityFrames = config.Bind(
            SectionRecorder,
            "Ring Capacity Frames",
            36000,
            "Preallocated frame ring capacity (36000 frames ~ 5 min at 120 FPS, ~6.5 MB).");

        ReplayFlushSeconds = config.Bind(
            SectionRecorder,
            "Replay Flush Seconds",
            60,
            "Seconds of trailing ring history saved when pressing the Flush Replay hotkey.");

        ReplayIncludeDiagnostics = config.Bind(
            SectionRecorder,
            "Include Full Diagnostics In Replay",
            true,
            "When flushing instant replay (F10 or /capture/flush), also save live status, system info, and domain snapshots (errors, bots, mods, changed configs, Harmony collisions, mipstreaming, shadows, scene, UI, leaks, player state).");

        ReplayIncludeDebugLogs = config.Bind(
            SectionRecorder,
            "Include Debug Logs In Replay",
            true,
            "When flushing instant replay (F10 or /capture/flush), also copy Unity Player.log, BepInEx LogOutput.log, and EFT's latest Logs/log_*/*.log files (capped safely per file) into logs/ on a background thread.");

        ReplayArchiveZip = config.Bind(
            SectionRecorder,
            "Archive Replay As Zip",
            true,
            "When flushing instant replay (F10 or /capture/flush), also compress the capture folder into a single shareable <capture_id>.zip archive in captures/ on a background thread.");

        ScrubPersonalInfo = config.Bind(
            SectionRecorder,
            "Scrub Personal Paths And Profile IDs",
            true,
            "When archiving an F10 replay into a shareable .zip, redact Windows usernames, install root paths, profile IDs/names, session tokens, sensitive config values, and non-loopback server URLs/IPs.");

        AutoHitchDumpMs = config.Bind(
            SectionRecorder,
            "Auto Hitch Dump Threshold Ms",
            0f,
            "If > 0, logs a hitch event into events.jsonl and ETW whenever a single frame exceeds this ms (does not create a separate capture folder; 0 = off).");

        EnablePlayerLoopTiming = config.Bind(
            SectionRecorder,
            "Always Time PlayerLoop Stages",
            true,
            "Keep lightweight Unity PlayerLoop stage markers (Early/Fixed/Update/PreLate/PostLate + FinishFrameRendering present wait) active continuously so F10 replays always isolate CPU simulation vs RenderThread/GPU present waits.");

        ShowHudBanner = config.Bind(
            SectionRecorder,
            "Show HUD Status Banner",
            true,
            "Show a compact top-left status banner while capturing, benchmarking, or probing.");

        HotkeyFlushReplay = config.Bind(
            SectionHotkeys,
            "Flush Instant Replay",
            new KeyboardShortcut(KeyCode.F10),
            "Flush trailing ring buffer, live diagnostic snapshots, and debug logs to the captures folder.");

        HotkeyHostDeepCapture = config.Bind(
            SectionHotkeys,
            "Trigger Host Deep Capture",
            new KeyboardShortcut(KeyCode.F10, KeyCode.LeftShift),
            "Signal the host `telem watch` daemon to start a coordinated WPR + PresentMon + JIT capture without Alt-Tab. Only active when 'Enable HTTP Control Plane' is enabled.");

        HotkeyRunPresetBench = config.Bind(
            SectionHotkeys,
            "Run Preset A/B Benchmark",
            new KeyboardShortcut(KeyCode.F10, KeyCode.LeftControl),
            "Run the configured JSON bracketed interleaved A/B preset from presets/. Only active when 'Enable Remote Control' is enabled.");

        DefaultBenchPreset = config.Bind(
            SectionHotkeys,
            "Default Benchmark Preset",
            "unity_shadows_ab.json",
            "JSON preset filename under plugins/ODT-Telemetry/presets/ triggered by the benchmark hotkey.");

        EnablePassiveWatchdogs = config.Bind(
            SectionWatchdogs,
            "Enable Passive Watchdogs",
            true,
            "Track exceptions, GCMode flips, and PlayerLoop replacements with attributed stack traces.");

        EnablePostRaidLeakScan = config.Bind(
            SectionWatchdogs,
            "Enable Post-Raid Static Leak Scan",
            false,
            "Off by default so ODT-Telemetry can stay installed 24/7 with zero post-raid stutter. Enable to automatically scan all loaded BepInEx plugins after raid end + GC for retained raid objects (Player, BotOwner, Airdrops), or trigger on demand via /snapshot/leaks?now=true.");

        EnableHangWatchdog = config.Bind(
            SectionWatchdogs,
            "Enable Freeze And Hitch Watchdog",
            true,
            "Run the low-overhead native watchdog thread (OdtHangWatch.dll) to capture MainThread stacks on hitches, multi-thread stack histograms on freezes, and sustained low-FPS bursts in memory (included in F10 replays). Toggleable live in F12.");

        AutoSaveFreezeDumps = config.Bind(
            SectionWatchdogs,
            "Auto Save Freeze Dumps To Disk",
            false,
            "Off by default so routine SPT loading/GC stalls stay in memory (included in F10 replays) without flooding captures/ with *_hang folders or HUD popups. Enable to automatically write standalone captures/<ts>_hang folders, raw unrecovered crash dumps, and HUD freeze toasts.");

        HitchSampleThresholdMs = config.Bind(
            SectionWatchdogs,
            "Hitch Sample Threshold Ms",
            250,
            new ConfigDescription(
                "Main-thread stall duration in ms that triggers a single lightweight stack sample in memory (0 = disable light hitch sampling, keep freeze/low-FPS capture only).",
                new AcceptableValueRange<int>(0, 5000)));

        FreezeCaptureThresholdMs = config.Bind(
            SectionWatchdogs,
            "Freeze Capture Threshold Ms",
            2000,
            new ConfigDescription(
                "Main-thread freeze duration in ms that triggers 50 ms multi-thread stack polling in memory (also writes captures/<ts>_hang/hang.json and shows a HUD toast when 'Auto Save Freeze Dumps To Disk' is enabled; 0 = off).",
                new AcceptableValueRange<int>(0, 30000)));

        FreezeUnrecoveredDumpSec = config.Bind(
            SectionWatchdogs,
            "Unrecovered Freeze Raw Dump Sec",
            15,
            new ConfigDescription(
                "When 'Auto Save Freeze Dumps To Disk' is enabled and the main thread stays completely frozen for this many seconds without recovering, write a raw native stack dump directly to captures/ so force-closing the game does not lose the stacks (0 = off).",
                new AcceptableValueRange<int>(0, 120)));

        EnableLowFpsStackBurst = config.Bind(
            SectionWatchdogs,
            "Enable Sustained Low-FPS Stack Burst",
            true,
            "When frame times stay above 'Low-FPS Burst Frame Threshold Ms' continuously for 'Low-FPS Burst Sustain Duration Ms' (while the game window is focused), capture a rate-limited multi-thread stack burst across Main, RenderThread, and Job.Workers in memory for per-mod CPU attribution in F10 replays.");

        LowFpsBurstThresholdMs = config.Bind(
            SectionWatchdogs,
            "Low-FPS Burst Frame Threshold Ms",
            50,
            new ConfigDescription(
                "Sustained per-frame duration in ms (50 ms = 20 FPS) that arms the sustained low-FPS multi-thread stack burst sampler.",
                new AcceptableValueRange<int>(20, 500)));

        LowFpsBurstSustainMs = config.Bind(
            SectionWatchdogs,
            "Low-FPS Burst Sustain Duration Ms",
            3000,
            new ConfigDescription(
                "How long frame times must stay above the low-FPS threshold (in ms) before firing a rate-limited stack burst (30 s cooldown).",
                new AcceptableValueRange<int>(500, 30000)));
    }
}
