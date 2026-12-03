using BepInEx.Configuration;
using UnityEngine;

namespace OdtTelemetry.Config;

internal static class TelemetryConfig
{
    private const string SectionServer = "Control Plane";
    private const string SectionRecorder = "Flight Recorder";
    private const string SectionHotkeys = "Hotkeys";
    private const string SectionWatchdogs = "Watchdogs";

    internal static ConfigEntry<int> ListenPort;
    internal static ConfigEntry<int> HostWatchPort;
    internal static ConfigEntry<bool> EnableFlightRecorder;
    internal static ConfigEntry<int> RingCapacityFrames;
    internal static ConfigEntry<int> ReplayFlushSeconds;
    internal static ConfigEntry<float> AutoHitchDumpMs;
    internal static ConfigEntry<bool> EnablePlayerLoopTiming;
    internal static ConfigEntry<bool> ShowHudBanner;

    internal static ConfigEntry<KeyboardShortcut> HotkeyFlushReplay;
    internal static ConfigEntry<KeyboardShortcut> HotkeyHostDeepCapture;
    internal static ConfigEntry<KeyboardShortcut> HotkeyRunPresetBench;
    internal static ConfigEntry<string> DefaultBenchPreset;

    internal static ConfigEntry<bool> EnablePassiveWatchdogs;
    internal static ConfigEntry<bool> EnablePostRaidLeakScan;

    internal static void Bind(ConfigFile config)
    {
        ListenPort = config.Bind(
            SectionServer,
            "Listen Port",
            7777,
            "Loopback HTTP port on 127.0.0.1 for telemetry control and queries.");

        HostWatchPort = config.Bind(
            SectionServer,
            "Host Watch Port",
            7778,
            "Loopback port where the host `telem watch` daemon listens for in-game deep-capture triggers.");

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

        AutoHitchDumpMs = config.Bind(
            SectionRecorder,
            "Auto Hitch Dump Threshold Ms",
            0f,
            "If > 0, automatically logs an ETW hitch event and dumps context when a single frame exceeds this ms (0 = off).");

        EnablePlayerLoopTiming = config.Bind(
            SectionRecorder,
            "Always Time PlayerLoop Stages",
            false,
            "Keep Unity PlayerLoop stage markers active continuously (otherwise attached only during captures/benchmarks).");

        ShowHudBanner = config.Bind(
            SectionRecorder,
            "Show HUD Status Banner",
            true,
            "Show a compact top-left status banner while capturing, benchmarking, or probing.");

        HotkeyFlushReplay = config.Bind(
            SectionHotkeys,
            "Flush Instant Replay",
            new KeyboardShortcut(KeyCode.F10),
            "Flush trailing ring buffer + live state snapshot to the captures folder.");

        HotkeyHostDeepCapture = config.Bind(
            SectionHotkeys,
            "Trigger Host Deep Capture",
            new KeyboardShortcut(KeyCode.F10, KeyCode.LeftShift),
            "Signal the host `telem watch` daemon to start a coordinated WPR + PresentMon + JIT capture without Alt-Tab.");

        HotkeyRunPresetBench = config.Bind(
            SectionHotkeys,
            "Run Preset A/B Benchmark",
            new KeyboardShortcut(KeyCode.F10, KeyCode.LeftControl),
            "Run the configured JSON bracketed interleaved A/B preset from presets/.");

        DefaultBenchPreset = config.Bind(
            SectionHotkeys,
            "Default Benchmark Preset",
            "sun_shadows.json",
            "JSON preset filename under plugins/ODT-Telemetry/presets/ triggered by the benchmark hotkey.");

        EnablePassiveWatchdogs = config.Bind(
            SectionWatchdogs,
            "Enable Passive Watchdogs",
            true,
            "Track exceptions, GCMode flips, and PlayerLoop replacements with attributed stack traces.");

        EnablePostRaidLeakScan = config.Bind(
            SectionWatchdogs,
            "Enable Post-Raid Static Leak Scan",
            true,
            "After raid end + GC, scan all loaded BepInEx plugins for retained raid objects (Player, BotOwner, Airdrops).");
    }
}
