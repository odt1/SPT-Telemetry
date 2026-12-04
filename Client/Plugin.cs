using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using EFT.UI.Screens;
using OdtTelemetry.Config;
using OdtTelemetry.Core;
using OdtTelemetry.Domains;
using UnityEngine;
using UnityEngine.Scripting;

namespace OdtTelemetry;

[BepInPlugin(ModInfo.Guid, ModInfo.Name, ModInfo.Version)]
[BepInDependency("com.SPT.core", "4.1.0")]
public sealed class Plugin : BaseUnityPlugin
{
    internal static ManualLogSource Log { get; private set; }
    internal static string PluginDir { get; private set; }
    internal static string CapturesDir { get; private set; }

    private MainThreadQueue _mainThread;
    private TelemetryRegistry _registry;
    private RingRecorder _recorder;
    private BenchRunner _bench;
    private SurgicalProbeRunner _probes;
    private AllocProfilerRunner _alloc;
    private LoopbackServer _server;
    private UiDiagDomain _uiDiag;
    private readonly Dictionary<string, float> _lastUpdateErrAt = new(StringComparer.Ordinal);

    private void Awake()
    {
        Log = Logger;
        useGUILayout = false;
        string assemblyPath = Assembly.GetExecutingAssembly().Location;
        PluginDir = !string.IsNullOrEmpty(assemblyPath)
            ? Path.GetDirectoryName(assemblyPath)
            : Path.Combine(BepInEx.Paths.PluginPath, "ODT-Telemetry");
        CapturesDir = Path.Combine(PluginDir, "captures");
        Directory.CreateDirectory(CapturesDir);

        TelemetryConfig.Bind(Config);

        _mainThread = new MainThreadQueue();
        _mainThread.BindMainThread();

        EtwEmitter.Initialize();
        EtwEmitter.SetFrame(Time.frameCount);
        _recorder = new RingRecorder();
        _recorder.Initialize(
            TelemetryConfig.RingCapacityFrames.Value,
            TelemetryConfig.EnableFlightRecorder.Value,
            TelemetryConfig.EnablePlayerLoopTiming.Value);

        EventBus.Initialize(_recorder.OriginQpc);

        _registry = new TelemetryRegistry();
        _registry.RegisterDomain(new CoreDomain());
        _registry.RegisterDomain(new RenderShadowsDomain());
        _registry.RegisterDomain(new MipStreamingDomain());
        _registry.RegisterDomain(new RaidControlDomain());
        _registry.RegisterDomain(new MenuAutomationDomain());
        _registry.RegisterDomain(new BotsDomain());
        _registry.RegisterDomain(new HarmonyAuditDomain());
        _registry.RegisterDomain(new LeakWatchdogDomain());
        _uiDiag = new UiDiagDomain();
        _registry.RegisterDomain(_uiDiag);

        _probes = new SurgicalProbeRunner();
        _alloc = new AllocProfilerRunner();
        _bench = new BenchRunner(_registry, _recorder, _probes);

        _server = new LoopbackServer(
            TelemetryConfig.ListenPort.Value,
            _mainThread,
            _registry,
            _recorder,
            _bench,
            _probes,
            _alloc,
            CapturesDir,
            BuildStatus);
        _server.Start();

        Log.LogInfo($"{ModInfo.Name} {ModInfo.DisplayVersion} loaded ({_registry.Domains.Count} domains, ETW={(EtwEmitter.IsRegistered ? "on" : "off")}, port={TelemetryConfig.ListenPort.Value})");
    }

    private void Update()
    {
        EtwEmitter.SetFrame(Time.frameCount);

        try { _mainThread.Drain(); }
        catch (Exception ex) { LogUpdateError("MainThreadDrain", ex); }

        try { _recorder.CommitPendingFrame(TelemetryConfig.AutoHitchDumpMs.Value); }
        catch (Exception ex) { LogUpdateError("CommitPendingFrame", ex); }

        try { _bench.Tick(); }
        catch (Exception ex) { LogUpdateError("BenchTick", ex); }

        try { _probes.Tick(); }
        catch (Exception ex) { LogUpdateError("ProbesTick", ex); }

        try { _alloc.Tick(); }
        catch (Exception ex) { LogUpdateError("AllocTick", ex); }

        try { _uiDiag?.TickUpdate(); }
        catch (Exception ex) { LogUpdateError("UiDiagTick", ex); }

        try { PollHotkeys(); }
        catch (Exception ex) { LogUpdateError("PollHotkeys", ex); }

        try { _recorder.BeginNextFrame(_registry, TelemetryConfig.EnableFlightRecorder.Value); }
        catch (Exception ex) { LogUpdateError("BeginNextFrame", ex); }
    }

    private void LogUpdateError(string stage, Exception ex)
    {
        float now = Time.realtimeSinceStartup;
        if (!_lastUpdateErrAt.TryGetValue(stage, out float last) || now - last >= 5f)
        {
            _lastUpdateErrAt[stage] = now;
            Log?.LogError($"[ODT-Telemetry] Update.{stage} error: {ex}");
        }
    }

    private void OnGUI()
    {
        HudBanner.DrawIfActive(TelemetryConfig.ShowHudBanner.Value);
    }

    private void OnDestroy()
    {
        try { _server?.Stop(); } catch { }
        try { _bench?.Shutdown(); } catch { }
        try { _probes?.Shutdown(); } catch { }
        try { _alloc?.Shutdown(); } catch { }
        try { _recorder?.Shutdown(); } catch { }
        try { _registry?.ShutdownAll(); } catch { }
        try { EventBus.Shutdown(); } catch { }
        try { EtwEmitter.Shutdown(); } catch { }
    }

    private void PollHotkeys()
    {
        try
        {
            // Check modified shortcuts first so Shift+F10 / Ctrl+F10 take priority cleanly,
            // without letting held gameplay keys (WASD, Mouse1, etc.) block the shortcut.
            if (IsShortcutTriggered(TelemetryConfig.HotkeyRunPresetBench.Value))
            {
                if (_bench.IsRunning)
                {
                    _bench.Abort("hotkey_toggle");
                }
                else
                {
                    string presetFile = TelemetryConfig.DefaultBenchPreset.Value;
                    string presetPath = Path.IsPathRooted(presetFile)
                        ? presetFile
                        : Path.Combine(PluginDir, "presets", presetFile);
                    _bench.StartFromPresetFile(presetPath, CapturesDir);
                }
                return;
            }

            if (IsShortcutTriggered(TelemetryConfig.HotkeyHostDeepCapture.Value))
            {
                LoopbackServer.TriggerHostWatchAsync(
                    TelemetryConfig.HostWatchPort.Value,
                    _recorder.LatestScalars.MapId,
                    "hotkey");
                return;
            }

            if (IsShortcutTriggered(TelemetryConfig.HotkeyFlushReplay.Value))
            {
                bool includeDiag = TelemetryConfig.ReplayIncludeDiagnostics.Value;
                bool includeLogs = TelemetryConfig.ReplayIncludeDebugLogs.Value;
                float seconds = TelemetryConfig.ReplayFlushSeconds.Value;
                var handle = _recorder.FlushReplaySnapshot(CapturesDir, seconds, "replay", out var frames, flashHud: false);
                var payload = ReplaySnapshotBundler.CaptureOnMainThread(
                    _registry,
                    BuildStatus,
                    handle,
                    includeDiag,
                    includeLogs);
                _ = ReplaySnapshotBundler.WriteAllAsync(handle, frames, payload);

                string extras = includeDiag && includeLogs ? " + snapshots + logs"
                    : includeDiag ? " + snapshots"
                    : includeLogs ? " + logs"
                    : string.Empty;
                HudBanner.Flash($"Flushed {frames.Length} frames ({seconds:0}s){extras} -> {handle.Id}", 3.5f);
            }
        }
        catch (Exception ex)
        {
            Log.LogError($"[ODT-Telemetry] Hotkey action failed: {ex.Message}");
            HudBanner.Flash($"Hotkey error: {ex.Message}", 4.0f);
        }
    }

    private static bool IsShortcutTriggered(KeyboardShortcut shortcut)
    {
        KeyCode main = shortcut.MainKey;
        if (main == KeyCode.None || !Input.GetKeyDown(main)) return false;

        bool needShift = false;
        bool needCtrl = false;
        bool needAlt = false;

        foreach (KeyCode mod in shortcut.Modifiers)
        {
            if (mod == KeyCode.LeftShift || mod == KeyCode.RightShift) needShift = true;
            else if (mod == KeyCode.LeftControl || mod == KeyCode.RightControl) needCtrl = true;
            else if (mod == KeyCode.LeftAlt || mod == KeyCode.RightAlt) needAlt = true;
            else if (!Input.GetKey(mod)) return false;
        }

        bool mainIsShift = main == KeyCode.LeftShift || main == KeyCode.RightShift;
        bool mainIsCtrl = main == KeyCode.LeftControl || main == KeyCode.RightControl;
        bool mainIsAlt = main == KeyCode.LeftAlt || main == KeyCode.RightAlt;

        bool shiftHeld = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
        bool ctrlHeld = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
        bool altHeld = Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt);

        if (!mainIsShift && shiftHeld != needShift) return false;
        if (!mainIsCtrl && ctrlHeld != needCtrl) return false;
        if (!mainIsAlt && altHeld != needAlt) return false;

        return true;
    }

    private object BuildStatus()
    {
        var s = _recorder.LatestScalars;
        string screenType = "Unknown";
        try
        {
            var ctrl = EftScreenManager.Instance?.CurrentScreenController;
            if (ctrl != null) screenType = ctrl.ScreenType.ToString();
        }
        catch { }

        string profileId = null;
        string profileName = null;
        try
        {
            if (TarkovApplication.Exist(out var app) && app?.Session?.Profile != null)
            {
                profileId = app.Session.Profile.Id;
                profileName = app.Session.Profile.Nickname;
            }
            else if (Singleton<GameWorld>.Instantiated && Singleton<GameWorld>.Instance != null)
            {
                var mp = Singleton<GameWorld>.Instance.MainPlayer;
                if (mp != null && mp.Profile != null)
                {
                    profileId = mp.Profile.Id;
                    profileName = mp.Profile.Nickname;
                }
            }
        }
        catch { }

        return new
        {
            version = ModInfo.DisplayVersion,
            pid = Process.GetCurrentProcess().Id,
            frame = Time.frameCount,
            qpc_ticks = QpcClock.Now(),
            qpc_freq = QpcClock.Frequency,
            etw_registered = EtwEmitter.IsRegistered,
            captures_dir = CapturesDir,
            plugin_dir = PluginDir,
            screen = screenType,
            in_raid = s.InRaid,
            in_hideout = s.InHideout,
            map = s.MapId,
            profile = new { id = profileId, name = profileName },
            perf = _recorder.GetRollingStats(),
            gc = new
            {
                mode = GarbageCollector.GCMode.ToString(),
                incremental = GarbageCollector.isIncremental,
                gen0_count = GC.CollectionCount(0),
                mono_heap_mb = Math.Round(UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong() / (1024.0 * 1024.0), 2)
            },
            player = new
            {
                x = Math.Round(s.PosX, 3),
                y = Math.Round(s.PosY, 3),
                z = Math.Round(s.PosZ, 3),
                yaw = Math.Round(s.Yaw, 2),
                pitch = Math.Round(s.Pitch, 2),
                is_scoped = s.IsScoped,
                optic_tpl = s.OpticTpl
            },
            environment = new
            {
                sun_alt_deg = Math.Round(s.SunAltDeg, 2),
                clouds = Math.Round(s.Clouds, 4),
                fog = Math.Round(s.Fog, 4),
                rain = Math.Round(s.Rain, 4),
                sun_intensity = Math.Round(s.SunIntensity, 4),
                sun_shadows_mode = s.SunShadowsMode,
                shadow_cascades = s.ShadowCascades,
                shadow_dist = Math.Round(s.ShadowDist, 1),
                lod_bias = Math.Round(s.LodBias, 3),
                indoor = s.Indoor
            },
            bots = new
            {
                alive = s.BotsAlive,
                active = s.BotsActive,
                combat = s.BotsCombat,
                visible = s.BotsVisible,
                within_30m = s.BotsWithin30m,
                within_80m = s.BotsWithin80m,
                loading = s.BotsLoading,
                delayed = s.BotsDelayed,
                ragdolls = s.RagdollsActive,
                animators = s.AnimatorsActive
            },
            capturing = _recorder.IsCapturing,
            active_capture = _recorder.ActiveCapture,
            bench = _bench.GetStatus(),
            probe = _probes.GetStatus(),
            alloc_running = _alloc?.IsRunning ?? false
        };
    }
}
