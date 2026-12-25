using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using KeyboardShortcut = BepInEx.Unity.IL2CPP.Configuration.KeyboardShortcut;
using Comfort.Common;
using EFT;
using EFT.UI;
using EFT.UI.Screens;
using OdtTelemetry.Config;
using OdtTelemetry.Core;
using OdtTelemetry.Domains;
using SPTushonka.Reflection.Commands;
using UnityEngine;
using UnityEngine.Scripting;

namespace OdtTelemetry;

[BepInPlugin(ModInfo.Guid, ModInfo.Name, ModInfo.Version)]
[BepInDependency("com.sptushonka.core")]
[BepInDependency("com.fika.headless", BepInDependency.DependencyFlags.SoftDependency)]
public sealed class Plugin : BasePlugin
{
    internal static Plugin Instance { get; private set; }
    internal static new ManualLogSource Log { get; private set; }
    internal static GameObject HostObject { get; private set; }
    internal static string PluginDir { get; private set; }
    internal static string CapturesDir { get; private set; }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentThreadId();

    private static readonly int CurrentPid = ResolveCurrentPid();
    private static int _mainWin32Tid;
    private static volatile string _cachedAppVersion;

    internal static string GetAppVersion()
    {
        string cached = _cachedAppVersion;
        if (!string.IsNullOrEmpty(cached)) return cached;

        string resolved = null;
        try
        {
            using var proc = Process.GetCurrentProcess();
            string exePath = proc.MainModule?.FileName;
            if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
            {
                var fvi = FileVersionInfo.GetVersionInfo(exePath);
                if (!string.IsNullOrWhiteSpace(fvi.FileVersion))
                    resolved = fvi.FileVersion.Trim();
                else if (!string.IsNullOrWhiteSpace(fvi.ProductVersion))
                    resolved = fvi.ProductVersion.Trim();
            }
        }
        catch { }

        if (string.IsNullOrEmpty(resolved))
        {
            try
            {
                string unityVer = Application.version;
                if (!string.IsNullOrWhiteSpace(unityVer))
                    resolved = unityVer.Trim();
            }
            catch { }
        }

        resolved = string.IsNullOrEmpty(resolved) ? "unknown" : resolved;
        _cachedAppVersion = resolved;
        return resolved;
    }

    private static int ResolveCurrentPid()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            return proc.Id;
        }
        catch
        {
            return 0;
        }
    }

    private MainThreadQueue _mainThread;
    private TelemetryRegistry _registry;
    private RaidControlDomain _raidDomain;
    private RenderStackDomain _renderStackDomain;
    private BotsDomain _botsDomain;
    private RingRecorder _recorder;
    private BenchRunner _bench;
    private SurgicalProbeRunner _probes;
    private AllocProfilerRunner _alloc;
    private GpuProbeRunner _gpuProbe;
    private NativeProbeRunner _nativeProbe;
    private SessionRaidLedger _raidLedger;
    private SessionHeartbeatRing _heartbeatRing;
    private SessionHistoryStore _sessionHistory;
    private HangWatchdog _hangWatchdog;
    private bool _sessionHistoryInitialized;
    private bool _cleanExitMarked;
    private bool _shutdownDone;
    private string _previousSessionNote;
    private LoopbackServer _server;
    private TelemetryHostBehaviour _hostBehaviour;
    private HudBannerHost _hudBannerHost;
    private volatile bool _remoteControlEnabled;
    private volatile bool _controlPlaneConfigDirty;
    private volatile bool _remoteControlDisabledPending;
    private volatile bool _liveEvalDisabledPending;
    private volatile bool _hangConfigDirty;
    private volatile bool _recorderConfigDirty;
    private long _nextLedgerTickQpc;
    private long _nextFastCacheTickQpc;
    private bool _cachedIsFocused = true;
    private int _cachedTargetFrameRate = -1;
    private byte _cachedGcModeEnabled = 1;
    private System.Threading.Tasks.Task _priorCrashTask;
    private object _lastScreenController;
    private string _lastScreenType;
    private readonly Dictionary<string, long> _lastUpdateErrQpc = new(StringComparer.Ordinal);

    public override void Load()
    {
        Instance = this;
        Log = base.Log;

        string assemblyPath = Assembly.GetExecutingAssembly().Location;
        PluginDir = !string.IsNullOrEmpty(assemblyPath)
            ? Path.GetDirectoryName(assemblyPath)
            : Path.Combine(BepInEx.Paths.PluginPath, "ODT-Telemetry");
        CapturesDir = Path.Combine(PluginDir, "captures");
        Directory.CreateDirectory(CapturesDir);

        TelemetryConfig.Bind(Config);

        _mainThread = new MainThreadQueue();
        _mainThread.BindMainThread();
        try { _mainWin32Tid = unchecked((int)GetCurrentThreadId()); } catch { }

        EtwEmitter.Initialize();
        EtwEmitter.SetFrame(Time.frameCount);

        // Attach Unity MonoBehaviours first so TelemetryHostBehaviour is registered in IL2CPP
        // before RingRecorder binds PlayerLoop marker types.
        _hostBehaviour = AddComponent<TelemetryHostBehaviour>();
        _hostBehaviour.Bind(this);
        HostObject = _hostBehaviour.gameObject;

        if (!Il2CppSymbolResolver.IsHeadlessRuntime())
        {
            _hudBannerHost = AddComponent<HudBannerHost>();
            _hudBannerHost.enabled = false;
        }

        _recorder = new RingRecorder();
        _recorder.Initialize(
            TelemetryConfig.RingCapacityFrames.Value,
            TelemetryConfig.EnableFlightRecorder.Value,
            TelemetryConfig.EnablePlayerLoopTiming.Value);

        EventBus.Initialize(_recorder.OriginQpc);

        _registry = new TelemetryRegistry();
        _registry.RegisterDomain(new CoreDomain());
        _registry.RegisterDomain(new MemoryDiagDomain());
        _registry.RegisterDomain(new HarmonyAuditDomain());
        _registry.RegisterDomain(new ErrorWatchdogDomain());
        _registry.RegisterDomain(new Il2CppDiagDomain());
        _registry.RegisterDomain(new UnityExplorerBridgeDomain());
        _raidDomain = new RaidControlDomain();
        _registry.RegisterDomain(_raidDomain);
        _registry.RegisterDomain(new MenuAutomationDomain());
        _renderStackDomain = new RenderStackDomain();
        _registry.RegisterDomain(_renderStackDomain);
        _registry.RegisterDomain(new MipStreamingDomain());
        _registry.RegisterDomain(new CullingDiagDomain());
        _botsDomain = new BotsDomain();
        _registry.RegisterDomain(_botsDomain);
        _registry.RegisterDomain(new LeakWatchdogDomain());
        _registry.RegisterDomain(new UiDiagDomain());

        _probes = new SurgicalProbeRunner();
        _alloc = new AllocProfilerRunner();
        _gpuProbe = new GpuProbeRunner();
        _nativeProbe = new NativeProbeRunner();
        _bench = new BenchRunner(_registry, _recorder, _probes, () =>
            (_alloc != null && _alloc.IsRunning)
            || (_gpuProbe != null && _gpuProbe.IsRunning)
            || (_nativeProbe != null && _nativeProbe.IsRunning));

        _raidLedger = new SessionRaidLedger();
        _raidLedger.Initialize();
        _registry.RegisterSnapshot("session_raids", _ => _raidLedger.BuildSnapshot());

        _heartbeatRing = new SessionHeartbeatRing();
        _sessionHistory = new SessionHistoryStore(PluginDir);

        _hangWatchdog = new HangWatchdog();
        _hangWatchdog.Initialize(_recorder, CapturesDir);
        HangWatchdog.InitCrashWatchdogFromPlugin(PluginDir, CapturesDir);
        CheckAndPackagePriorCrashOnStartup();
        _registry.RegisterSnapshot("hangs", _ => _hangWatchdog.BuildSnapshot());
        _registry.RegisterAction("debug", "hang", _hangWatchdog.ActionDebugHang);
        _registry.RegisterAction("debug", "burst", _hangWatchdog.ActionDebugBurst);

        // Attach TelemetryBus AFTER all built-in snapshots and actions are registered so
        // deferred external registrations cannot collide with built-in names.
        TelemetryBus.Attach(_registry);

        _remoteControlEnabled = EffectiveRemoteControlEnabled;
        _server = new LoopbackServer(
            ResolveConfiguredListenPort(),
            _mainThread,
            _registry,
            _recorder,
            _bench,
            _probes,
            _alloc,
            CapturesDir,
            BuildStatus,
            () => _remoteControlEnabled,
            _hangWatchdog,
            _gpuProbe,
            _nativeProbe,
            () => _heartbeatRing?.SnapshotChronological(),
            () => _sessionHistory?.DeltaSinceLastClean,
            () => _previousSessionNote);

        TelemetryConfig.EnableHttpControlPlane.SettingChanged += OnControlPlaneSettingChanged;
        TelemetryConfig.ListenPort.SettingChanged += OnControlPlaneSettingChanged;
        TelemetryConfig.EnableRemoteControl.SettingChanged += OnRemoteControlSettingChanged;
        TelemetryConfig.EnableLiveCSharpEval.SettingChanged += OnLiveEvalSettingChanged;
        TelemetryConfig.EnableHangWatchdog.SettingChanged += OnHangConfigSettingChanged;
        TelemetryConfig.AutoSaveFreezeDumps.SettingChanged += OnHangConfigSettingChanged;
        TelemetryConfig.HitchSampleThresholdMs.SettingChanged += OnHangConfigSettingChanged;
        TelemetryConfig.FreezeCaptureThresholdMs.SettingChanged += OnHangConfigSettingChanged;
        TelemetryConfig.FreezeUnrecoveredDumpSec.SettingChanged += OnHangConfigSettingChanged;
        TelemetryConfig.EnableLowFpsStackBurst.SettingChanged += OnHangConfigSettingChanged;
        TelemetryConfig.LowFpsBurstThresholdMs.SettingChanged += OnHangConfigSettingChanged;
        TelemetryConfig.LowFpsBurstSustainMs.SettingChanged += OnHangConfigSettingChanged;
        TelemetryConfig.EnablePlayerLoopTiming.SettingChanged += OnRecorderConfigSettingChanged;
        TelemetryConfig.EnableFlightRecorder.SettingChanged += OnRecorderConfigSettingChanged;

        try
        {
            ConsoleCommandRegistry.RegisterCommandGroup<TelemetryConsoleCommands>();
        }
        catch (Exception ex)
        {
            Log.LogWarning($"[ODT-Telemetry] ConsoleCommandRegistry registration skipped: {ex.Message}");
        }

        SyncHttpServerState();

        string httpState = _server.IsRunning ? $"http=on (127.0.0.1:{_server.Port})" : "http=off";
        string remoteState = _remoteControlEnabled ? "remote=on" : "remote=off";
        string hangState = _hangWatchdog.IsRunning ? "hangwatch=on" : "hangwatch=off";
        Log.LogInfo($"{ModInfo.Name} {ModInfo.DisplayVersion} loaded [SPT 5.0 IL2CPP] ({_registry.Domains.Count} domains, ETW={(EtwEmitter.IsRegistered ? "on" : "off")}, {hangState}, {httpState}, {remoteState})");
    }

    private void OnControlPlaneSettingChanged(object sender, EventArgs e)
    {
        _controlPlaneConfigDirty = true;
    }

    private void OnHangConfigSettingChanged(object sender, EventArgs e)
    {
        _hangConfigDirty = true;
    }

    private void OnRecorderConfigSettingChanged(object sender, EventArgs e)
    {
        _recorderConfigDirty = true;
    }

    internal static volatile bool DevSessionOverride;
    internal static bool EffectiveHttpEnabled
        => DevSessionOverride || (TelemetryConfig.EnableHttpControlPlane != null && TelemetryConfig.EnableHttpControlPlane.Value);
    internal static bool EffectiveRemoteControlEnabled
        => DevSessionOverride || (TelemetryConfig.EnableRemoteControl != null && TelemetryConfig.EnableRemoteControl.Value);
    internal static bool EffectiveLiveCSharpEvalEnabled
        => DevSessionOverride || (TelemetryConfig.EnableLiveCSharpEval != null && TelemetryConfig.EnableLiveCSharpEval.Value);

    private void OnRemoteControlSettingChanged(object sender, EventArgs e)
    {
        bool enabled = EffectiveRemoteControlEnabled;
        _remoteControlEnabled = enabled;
        if (!enabled)
        {
            _remoteControlDisabledPending = true;
        }
        else
        {
            Log?.LogInfo("[ODT-Telemetry] Remote control enabled via config.");
        }
    }

    private void OnLiveEvalSettingChanged(object sender, EventArgs e)
    {
        if (!EffectiveLiveCSharpEvalEnabled)
        {
            _liveEvalDisabledPending = true;
        }
    }

    private int ResolveConfiguredListenPort()
    {
        int port = TelemetryConfig.ListenPort.Value;
        if (port < 1 || port > 65535)
        {
            Log?.LogWarning($"[ODT-Telemetry] Invalid Listen Port {port}; falling back to 7777.");
            return 7777;
        }
        return port;
    }

    private int ResolveConfiguredHostWatchPort()
    {
        int port = TelemetryConfig.HostWatchPort.Value;
        if (port < 1 || port > 65535)
        {
            Log?.LogWarning($"[ODT-Telemetry] Invalid Host Watch Port {port}; falling back to 7778.");
            return 7778;
        }
        return port;
    }

    private void SyncHttpServerState()
    {
        if (_server == null) return;
        bool wantHttp = EffectiveHttpEnabled;
        int desiredPort = ResolveConfiguredListenPort();
        int watchPort = ResolveConfiguredHostWatchPort();

        if (!wantHttp)
        {
            if (_server.IsRunning)
            {
                _server.Stop();
                Log?.LogInfo("[ODT-Telemetry] HTTP control plane disabled (stopped listening).");
            }
            return;
        }

        _server.Start(desiredPort, watchPort);
    }

    private void SyncControlPlaneFromConfig()
    {
        if (_controlPlaneConfigDirty)
        {
            _controlPlaneConfigDirty = false;
            SyncHttpServerState();
        }

        if (_hangConfigDirty)
        {
            _hangConfigDirty = false;
            _hangWatchdog?.ApplyConfig();
        }

        if (_recorderConfigDirty)
        {
            _recorderConfigDirty = false;
            _recorder?.SetAlwaysTimeLoop(
                TelemetryConfig.EnablePlayerLoopTiming.Value,
                TelemetryConfig.EnableFlightRecorder.Value);
        }

        if (_remoteControlDisabledPending)
        {
            _remoteControlDisabledPending = false;
            if (!_remoteControlEnabled)
            {
                if (_bench != null && _bench.IsRunning)
                {
                    try { _bench.Abort("remote_control_disabled"); } catch { }
                }
                if (_probes != null && _probes.IsRunning)
                {
                    try { _probes.Shutdown(); } catch { }
                }
                if (_alloc != null && _alloc.IsRunning)
                {
                    try { _alloc.StopEarly(); } catch { }
                }
                if (_gpuProbe != null && _gpuProbe.IsRunning)
                {
                    try { _gpuProbe.StopEarly(); } catch { }
                }
                if (_nativeProbe != null && _nativeProbe.IsRunning)
                {
                    try { _nativeProbe.StopEarly(); } catch { }
                }
                try { _raidDomain?.ClearFreezeCam(); } catch { }
                try { _renderStackDomain?.ClearRemoteOverrides(); } catch { }
                try { _botsDomain?.ClearRemoteOverrides(); } catch { }
                Log?.LogInfo("[ODT-Telemetry] Remote control disabled; stopped active remote sessions.");
            }
        }

        if (_liveEvalDisabledPending)
        {
            _liveEvalDisabledPending = false;
            if (!EffectiveLiveCSharpEvalEnabled && _nativeProbe != null && _nativeProbe.IsRunning)
            {
                try { _nativeProbe.StopEarly(); } catch { }
                Log?.LogInfo("[ODT-Telemetry] Live C# Eval disabled; stopped active native probe.");
            }
        }
    }

    internal void TickFromHost()
    {
        int frame = Time.frameCount;
        long nowQpc = QpcClock.Now();
        EtwEmitter.SetFrame(frame);

        // Refresh focus, targetFrameRate, and GCMode BEFORE HangWatchdog.TickHeartbeat so startup
        // and headless 1 FPS idle transitions never sample a stale -1 / 20 targetFrameRate.
        if (nowQpc >= _nextFastCacheTickQpc)
        {
            _nextFastCacheTickQpc = nowQpc + (QpcClock.Frequency / 2L);
            try { _cachedIsFocused = Application.isFocused; } catch { }
            try { _cachedTargetFrameRate = Application.targetFrameRate; } catch { }
            try { _cachedGcModeEnabled = GarbageCollector.GCMode == GarbageCollector.Mode.Enabled ? (byte)1 : (byte)0; } catch { }
        }

        try { _hangWatchdog?.TickHeartbeat(frame, nowQpc, _cachedIsFocused, _cachedTargetFrameRate); }
        catch (Exception ex) { LogUpdateError("HangWatchdog", ex); }

        try { SyncControlPlaneFromConfig(); }
        catch (Exception ex) { LogUpdateError("SyncControlPlane", ex); }

        try { _mainThread.Drain(); }
        catch (Exception ex) { LogUpdateError("MainThreadDrain", ex); }

        try { _recorder.CommitPendingFrame(TelemetryConfig.AutoHitchDumpMs.Value, _cachedGcModeEnabled, nowQpc); }
        catch (Exception ex) { LogUpdateError("CommitPendingFrame", ex); }

        try { _bench?.Tick(); }
        catch (Exception ex) { LogUpdateError("BenchTick", ex); }

        try { _probes?.Tick(); }
        catch (Exception ex) { LogUpdateError("ProbesTick", ex); }

        try { _alloc?.Tick(); }
        catch (Exception ex) { LogUpdateError("AllocTick", ex); }

        try { _gpuProbe?.Tick(); }
        catch (Exception ex) { LogUpdateError("GpuProbeTick", ex); }

        try { _nativeProbe?.Tick(); }
        catch (Exception ex) { LogUpdateError("NativeProbeTick", ex); }

        try { PollHotkeys(); }
        catch (Exception ex) { LogUpdateError("PollHotkeys", ex); }

        try { _recorder.BeginNextFrame(_registry, TelemetryConfig.EnableFlightRecorder.Value, frame, nowQpc); }
        catch (Exception ex) { LogUpdateError("BeginNextFrame", ex); }

        if (nowQpc >= _nextLedgerTickQpc)
        {
            _nextLedgerTickQpc = nowQpc + (QpcClock.Frequency / 2L);

            try { PollScreenBreadcrumb(frame); } catch { }

            if (!_sessionHistoryInitialized)
            {
                _sessionHistoryInitialized = true;
                try { _sessionHistory?.InitializeOnStartup(GetAppVersion()); } catch { }
                try { TelemetryBus.RunReflectionDiscoveryOnce(); } catch { }
            }
            try
            {
                var scalars = _recorder.LatestScalars;
                _raidLedger?.Tick2Hz(ref scalars, _lastScreenType);
                _heartbeatRing?.Tick2Hz(ref scalars, _recorder, ErrorWatchdogDomain.RealErrorsTotal);

                bool headlessRaidStarted = scalars.InRaid && RaidControlDomain.IsHeadlessRaidStarted();
                bool isLoading = !headlessRaidStarted && (
                    OdtTelemetry.Shared.Analysis.DiagHeuristics.IsLoadingOrPreRaidScreen(_lastScreenType)
                    || (!scalars.InRaid && !scalars.InHideout && UnityEngine.SceneManagement.SceneManager.sceneCount > 1));
                HangWatchdog.SetGameplayContext(scalars.InRaid, isLoading, _lastScreenType ?? "Unknown");
                ReplaySnapshotBundler.QueryProcessMemoryBytes(out _, out long privBytes);
                float boehmMb = (float)Il2CppSymbolResolver.GetBoehmUsedMb();
                HangWatchdog.UpdateBlackBoxVitals(
                    frame,
                    nowQpc,
                    (float)(privBytes / (1024.0 * 1024.0)),
                    boehmMb,
                    scalars.VramLocalMb,
                    scalars.VramNonlocalMb);
            }
            catch (Exception ex) { LogUpdateError("SessionRaidLedger", ex); }
        }

        if (_hudBannerHost != null)
        {
            bool wantHud = HudBanner.ShouldRenderHost(TelemetryConfig.ShowHudBanner.Value);
            if (_hudBannerHost.enabled != wantHud)
            {
                _hudBannerHost.enabled = wantHud;
            }
        }
    }

    private void PollScreenBreadcrumb(int frame)
    {
        if (!Singleton<IScreenManager>.Instantiated) return;
        var ctrl = EftScreenManager.Instance?.CurrentScreenController;
        if (ReferenceEquals(ctrl, _lastScreenController)) return;
        _lastScreenController = ctrl;
        string nextType = ctrl != null ? ctrl.ScreenType.ToString() : "None";
        if (string.Equals(nextType, _lastScreenType, StringComparison.Ordinal)) return;
        string prevType = _lastScreenType;
        _lastScreenType = nextType;
        if (prevType != null)
        {
            EventBus.Emit("screen_change", "core", new
            {
                from = prevType,
                to = nextType
            }, frame, mirrorEtw: true);
        }
    }

    private void LogUpdateError(string stage, Exception ex)
    {
        long nowQpc = QpcClock.Now();
        if (!_lastUpdateErrQpc.TryGetValue(stage, out long last) || nowQpc - last >= QpcClock.Frequency * 5L)
        {
            _lastUpdateErrQpc[stage] = nowQpc;
            Log?.LogError($"[ODT-Telemetry] Update.{stage} error: {ex}");
        }
    }

    private static bool IsProcessAliveByPid(int pid)
    {
        if (pid <= 0) return false;
        if (pid == CurrentPid) return true;
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch (ArgumentException)
        {
            return false; // Process does not exist.
        }
        catch
        {
            // Access denied or transient failure: conservatively treat as alive so we never clobber a running peer.
            return true;
        }
    }

    private static bool TryParseBlackboxPid(string fileName, out int pid)
    {
        pid = 0;
        if (string.IsNullOrEmpty(fileName)) return false;
        const string prefix = "blackbox_";
        if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        int dot = fileName.IndexOf('.', prefix.Length);
        if (dot <= prefix.Length) return false;
        return int.TryParse(fileName.Substring(prefix.Length, dot - prefix.Length), out pid) && pid > 0;
    }

    private void CheckAndPackagePriorCrashOnStartup()
    {
        try
        {
            string claimedBbPath = null;
            string claimedBbOrigPath = null;
            string priorBbJson = null;

            // Scan both legacy blackbox.bin(.prev) and per-PID blackbox_<pid>.bin(.prev) files
            // so concurrent FIKA Headless processes never clobber live sibling blackboxes.
            var candidates = new List<string>();
            string legacyPrev = Path.Combine(PluginDir, "blackbox.bin.prev");
            if (File.Exists(legacyPrev)) candidates.Add(legacyPrev);
            if (Directory.Exists(PluginDir))
            {
                foreach (string f in Directory.GetFiles(PluginDir, "blackbox_*.bin*", SearchOption.TopDirectoryOnly))
                {
                    string name = Path.GetFileName(f);
                    if (name.EndsWith(".handled", StringComparison.OrdinalIgnoreCase)
                        || name.Contains(".claiming.", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (TryParseBlackboxPid(name, out int filePid))
                    {
                        bool isPrev = name.EndsWith(".prev", StringComparison.OrdinalIgnoreCase);
                        if (filePid == CurrentPid && !isPrev)
                            continue;
                        if (!isPrev && IsProcessAliveByPid(filePid))
                            continue;
                    }
                    candidates.Add(f);
                }
            }

            candidates.Sort((a, b) => File.GetLastWriteTimeUtc(b).CompareTo(File.GetLastWriteTimeUtc(a)));
            foreach (string cand in candidates)
            {
                string claimPath = cand + $".claiming.{CurrentPid}";
                try
                {
                    File.Move(cand, claimPath);
                }
                catch
                {
                    continue; // Locked by live process or already claimed by a sibling instance.
                }

                string json = HangWatchdog.TryReadPreviousBlackBoxJson(claimPath);
                bool wasClean = false;
                if (!string.IsNullOrWhiteSpace(json) && TelemetryJson.TryParseObject(json, out var bbObj))
                {
                    wasClean = bbObj.GetBool("clean_exit") ?? false;
                    int hdrPid = bbObj.GetInt("pid") ?? 0;
                    if (hdrPid > 0 && hdrPid != CurrentPid && IsProcessAliveByPid(hdrPid))
                    {
                        // Defensive restore (unlikely since we checked filename PID).
                        try { File.Move(claimPath, cand); } catch { }
                        continue;
                    }
                }

                if (wasClean)
                {
                    // Cleanly exited dead sibling blackbox: prune silently.
                    try { File.Delete(claimPath); } catch { }
                    continue;
                }

                if (claimedBbPath == null)
                {
                    claimedBbPath = claimPath;
                    claimedBbOrigPath = cand;
                    priorBbJson = json;
                }
                else
                {
                    try
                    {
                        string handledOld = cand + ".handled";
                        if (File.Exists(handledOld)) File.Delete(handledOld);
                        File.Move(claimPath, handledOld);
                    }
                    catch { }
                }
            }

            bool hasPrevBb = claimedBbPath != null;
            string latestCrashRaw = null;
            if (Directory.Exists(CapturesDir))
            {
                var crashFiles = new List<string>();
                foreach (string f in Directory.GetFiles(CapturesDir, "crash_raw*.json", SearchOption.TopDirectoryOnly))
                {
                    if (!f.EndsWith(".packaged", StringComparison.OrdinalIgnoreCase))
                        crashFiles.Add(f);
                }
                foreach (string dir in Directory.GetDirectories(CapturesDir, "crash_*", SearchOption.TopDirectoryOnly))
                {
                    string candidate = Path.Combine(dir, "crash_raw.json");
                    if (File.Exists(candidate))
                        crashFiles.Add(candidate);
                }
                if (crashFiles.Count > 0)
                {
                    crashFiles.Sort((a, b) => File.GetLastWriteTimeUtc(a).CompareTo(File.GetLastWriteTimeUtc(b)));
                    latestCrashRaw = crashFiles[crashFiles.Count - 1];
                }
            }

            if (!hasPrevBb && string.IsNullOrEmpty(latestCrashRaw)) return;

            if (hasPrevBb)
            {
                try
                {
                    string handled = (claimedBbOrigPath ?? claimedBbPath) + ".handled";
                    if (File.Exists(handled)) File.Delete(handled);
                    File.Move(claimedBbPath, handled);
                }
                catch
                {
                    try { if (File.Exists(claimedBbPath)) File.Delete(claimedBbPath); } catch { }
                }
            }

            _previousSessionNote = !string.IsNullOrEmpty(latestCrashRaw)
                ? $"Prior session crashed (crash record: {Path.GetFileName(latestCrashRaw)})."
                : "Prior session ended uncleanly (blackbox was not marked clean).";

            var scrubCtx = ReplaySnapshotBundler.BuildScrubContextOnMainThread();
            bool scrubZip = TelemetryConfig.ScrubPersonalInfo?.Value ?? true;
            string gameRoot = BepInEx.Paths.GameRootPath;
            string bepLog = Path.Combine(BepInEx.Paths.BepInExRootPath, "LogOutput.log");
            string playerPrev = null;
            try
            {
                string pl = Application.consoleLogPath;
                if (!string.IsNullOrWhiteSpace(pl))
                    playerPrev = Path.Combine(Path.GetDirectoryName(pl) ?? string.Empty, "Player-prev.log");
            }
            catch { }

            _priorCrashTask = System.Threading.Tasks.Task.Run(() =>
            {
                bool hasCrashRaw = !string.IsNullOrEmpty(latestCrashRaw) && File.Exists(latestCrashRaw);
                string zipPath = BundleSummaryBuilder.PackagePriorCrashReport(
                    PluginDir, CapturesDir, gameRoot, playerPrev, bepLog, priorBbJson, latestCrashRaw, scrubCtx, scrubZip);
                if (!string.IsNullOrEmpty(zipPath))
                {
                    if (hasCrashRaw)
                    {
                        Log?.LogWarning($"[ODT-Telemetry] Auto-packaged prior crash report -> {zipPath}");
                        HudBanner.Flash($"Prior crash detected! Saved {Path.GetFileName(zipPath)}", 6.0f);
                    }
                    else
                    {
                        Log?.LogInfo($"[ODT-Telemetry] Auto-packaged prior unclean exit report -> {zipPath}");
                        HudBanner.Flash($"Prior unclean exit saved -> {Path.GetFileName(zipPath)}", 4.5f);
                    }
                }
            });
        }
        catch (Exception ex)
        {
            Log?.LogWarning($"[ODT-Telemetry] Prior crash startup check error: {ex.Message}");
        }
    }

    internal void OnQuitFromHost()
    {
        MarkCleanExitOnce();
        ShutdownFromHost();
    }

    public override bool Unload()
    {
        ShutdownFromHost();
        return base.Unload();
    }

    private void MarkCleanExitOnce()
    {
        if (_cleanExitMarked) return;
        _cleanExitMarked = true;
        try { HangWatchdog.MarkCleanExit(); } catch { }
        double? fpsP50 = null;
        try
        {
            if (_recorder != null && _recorder.TryGetRollingPercentilesMs(out double p50Ms, out _) && p50Ms > 0.01)
                fpsP50 = Math.Round(1000.0 / p50Ms, 1);
        }
        catch { }
        try { _sessionHistory?.MarkCleanExit(fpsP50, ErrorWatchdogDomain.RealErrorsTotal); } catch { }
    }

    internal void ShutdownFromHost()
    {
        if (_shutdownDone) return;
        _shutdownDone = true;
        MarkCleanExitOnce();
        if (TelemetryConfig.EnableHttpControlPlane != null)
            TelemetryConfig.EnableHttpControlPlane.SettingChanged -= OnControlPlaneSettingChanged;
        if (TelemetryConfig.ListenPort != null)
            TelemetryConfig.ListenPort.SettingChanged -= OnControlPlaneSettingChanged;
        if (TelemetryConfig.EnableRemoteControl != null)
            TelemetryConfig.EnableRemoteControl.SettingChanged -= OnRemoteControlSettingChanged;
        if (TelemetryConfig.EnableLiveCSharpEval != null)
            TelemetryConfig.EnableLiveCSharpEval.SettingChanged -= OnLiveEvalSettingChanged;
        if (TelemetryConfig.EnableHangWatchdog != null)
            TelemetryConfig.EnableHangWatchdog.SettingChanged -= OnHangConfigSettingChanged;
        if (TelemetryConfig.AutoSaveFreezeDumps != null)
            TelemetryConfig.AutoSaveFreezeDumps.SettingChanged -= OnHangConfigSettingChanged;
        if (TelemetryConfig.HitchSampleThresholdMs != null)
            TelemetryConfig.HitchSampleThresholdMs.SettingChanged -= OnHangConfigSettingChanged;
        if (TelemetryConfig.FreezeCaptureThresholdMs != null)
            TelemetryConfig.FreezeCaptureThresholdMs.SettingChanged -= OnHangConfigSettingChanged;
        if (TelemetryConfig.FreezeUnrecoveredDumpSec != null)
            TelemetryConfig.FreezeUnrecoveredDumpSec.SettingChanged -= OnHangConfigSettingChanged;
        if (TelemetryConfig.EnableLowFpsStackBurst != null)
            TelemetryConfig.EnableLowFpsStackBurst.SettingChanged -= OnHangConfigSettingChanged;
        if (TelemetryConfig.LowFpsBurstThresholdMs != null)
            TelemetryConfig.LowFpsBurstThresholdMs.SettingChanged -= OnHangConfigSettingChanged;
        if (TelemetryConfig.LowFpsBurstSustainMs != null)
            TelemetryConfig.LowFpsBurstSustainMs.SettingChanged -= OnHangConfigSettingChanged;
        if (TelemetryConfig.EnablePlayerLoopTiming != null)
            TelemetryConfig.EnablePlayerLoopTiming.SettingChanged -= OnRecorderConfigSettingChanged;
        if (TelemetryConfig.EnableFlightRecorder != null)
            TelemetryConfig.EnableFlightRecorder.SettingChanged -= OnRecorderConfigSettingChanged;

        if (_hudBannerHost != null)
        {
            _hudBannerHost.enabled = false;
            try { UnityEngine.Object.Destroy(_hudBannerHost); } catch { }
            _hudBannerHost = null;
        }

        try { _server?.Stop(); } catch { }
        try { _mainThread?.Shutdown(); } catch { }
        try { _hangWatchdog?.Shutdown(); } catch { }
        try { _raidLedger?.Shutdown(); } catch { }
        try { _bench?.Shutdown(); } catch { }
        try { _probes?.Shutdown(); } catch { }
        try { _alloc?.Shutdown(); } catch { }
        try { _gpuProbe?.Shutdown(); } catch { }
        try { _nativeProbe?.Shutdown(); } catch { }
        try { _recorder?.Shutdown(); } catch { }
        try { _priorCrashTask?.Wait(2000); } catch { }
        try { ReplaySnapshotBundler.WaitForPendingWrites(3000); } catch { }
        try { TelemetryBus.Detach(); } catch { }
        try { _registry?.ShutdownAll(); } catch { }
        try { EventBus.Shutdown(); } catch { }
        try { EtwEmitter.Shutdown(); } catch { }
    }

    internal string FlushReplayInteractive(float? secondsOverride = null)
    {
        bool includeDiag = TelemetryConfig.ReplayIncludeDiagnostics.Value;
        bool includeLogs = TelemetryConfig.ReplayIncludeDebugLogs.Value;
        bool archiveZip = TelemetryConfig.ReplayArchiveZip.Value;
        bool scrubZip = TelemetryConfig.ScrubPersonalInfo.Value;
        float seconds = secondsOverride ?? TelemetryConfig.ReplayFlushSeconds.Value;

        CaptureHandle handle;
        FrameSample[] frames;
        ReplayDiagnosticPayload payload;
        _hangWatchdog?.BeginSuppress();
        try
        {
            handle = _recorder.FlushReplaySnapshot(CapturesDir, seconds, "replay", out frames, flashHud: false, deferEventsWrite: true);
            payload = ReplaySnapshotBundler.CaptureOnMainThread(
                _registry,
                BuildStatus,
                handle,
                includeDiag,
                includeLogs,
                archiveZip,
                scrubZip,
                _heartbeatRing?.SnapshotChronological(),
                _sessionHistory?.DeltaSinceLastClean,
                _previousSessionNote);
        }
        finally
        {
            _hangWatchdog?.EndSuppress();
        }

        _ = ReplaySnapshotBundler.WriteAllAsync(handle, frames, payload);

        string extras = includeDiag && includeLogs ? " + snapshots + logs"
            : includeDiag ? " + snapshots"
            : includeLogs ? " + logs"
            : string.Empty;
        string targetLabel = archiveZip ? $"{handle.Id}.zip" : handle.Id;
        HudBanner.Flash($"Flushed {frames.Length} frames ({seconds:0}s){extras} -> {targetLabel}", 3.5f);
        return targetLabel;
    }

    private void PollHotkeys()
    {
        try
        {
            if (IsShortcutTriggered(TelemetryConfig.HotkeyRunPresetBench.Value))
            {
                if (_bench != null && _bench.IsRunning)
                {
                    _bench.Abort("hotkey_toggle");
                }
                else if (_remoteControlEnabled)
                {
                    string presetFile = TelemetryConfig.DefaultBenchPreset.Value;
                    string presetsRoot = Path.GetFullPath(Path.Combine(PluginDir, "presets"));
                    string presetPath = LoopbackServer.ResolveConfinedPresetPath(presetFile, presetsRoot);
                    _bench.StartFromPresetFile(presetPath, CapturesDir);
                }
                return;
            }

            if (IsShortcutTriggered(TelemetryConfig.HotkeyHostDeepCapture.Value))
            {
                if (EffectiveHttpEnabled && _server != null && _server.IsRunning)
                {
                    LoopbackServer.TriggerHostWatchAsync(
                        ResolveConfiguredHostWatchPort(),
                        _recorder.LatestScalars.MapId,
                        "hotkey");
                }
                return;
            }

            if (IsShortcutTriggered(TelemetryConfig.HotkeyFlushReplay.Value))
            {
                FlushReplayInteractive();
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

    internal string SetDevSessionNonPersisted(bool enable)
    {
        // Keep dev-session override purely in memory so saving unrelated F12 settings can never
        // persist EnableHttpControlPlane / EnableRemoteControl / EnableLiveCSharpEval to .cfg.
        DevSessionOverride = enable;
        _remoteControlEnabled = EffectiveRemoteControlEnabled;
        if (!_remoteControlEnabled) _remoteControlDisabledPending = true;
        if (!EffectiveLiveCSharpEvalEnabled) _liveEvalDisabledPending = true;
        SyncHttpServerState();
        return enable
            ? "ODT-Telemetry DEV session -> ON (HTTP + Remote + Live Eval enabled in memory ONLY; ConfigEntry values untouched and never saved to .cfg)."
            : "ODT-Telemetry DEV session -> OFF (in-memory dev override cleared; restored to F12 .cfg defaults).";
    }

    internal string BuildConsoleStatusLine()
    {
        string http = _server != null && _server.IsRunning ? $"http=127.0.0.1:{_server.Port}" : "http=off";
        string remote = _remoteControlEnabled ? "remote=on" : "remote=off";
        double boehmMb = Il2CppSymbolResolver.GetBoehmUsedMb();
        double coreClrMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
        return $"ODT-Telemetry {ModInfo.DisplayVersion} [SPT 5.0 IL2CPP] | {http} | {remote} | Boehm={boehmMb:0.0}MB | CoreCLR={coreClrMb:0.0}MB | Errors={ErrorWatchdogDomain.RealErrorsTotal}";
    }

    internal string RunOrAbortBenchFromConsole(string arg)
    {
        if (_bench == null) return "BenchRunner not initialized.";
        string token = (arg ?? string.Empty).Trim();
        if (string.Equals(token, "abort", StringComparison.OrdinalIgnoreCase))
        {
            if (!_bench.IsRunning) return "No benchmark is currently running.";
            _bench.Abort("console_abort");
            return "Benchmark aborted and settings restored.";
        }
        if (string.Equals(token, "status", StringComparison.OrdinalIgnoreCase))
        {
            return _bench.IsRunning ? "Benchmark is currently running." : "Benchmark runner is idle.";
        }
        if (_bench.IsRunning)
        {
            return "A benchmark is already running. Use 'telem.bench abort' first.";
        }
        if ((_gpuProbe != null && _gpuProbe.IsRunning)
            || (_probes != null && _probes.IsRunning)
            || (_alloc != null && _alloc.IsRunning)
            || (_nativeProbe != null && _nativeProbe.IsRunning))
        {
            return "Another profiler (gpuprobe, surgical probe, native probe, or alloc profiler) is active; wait for it to finish before starting a benchmark.";
        }

        string presetName = string.IsNullOrEmpty(token) ? TelemetryConfig.DefaultBenchPreset.Value : token;
        if (!presetName.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) presetName += ".json";
        string presetsRoot = Path.GetFullPath(Path.Combine(PluginDir, "presets"));
        string presetPath;
        try
        {
            presetPath = LoopbackServer.ResolveConfinedPresetPath(presetName, presetsRoot);
        }
        catch (Exception ex)
        {
            return $"Invalid preset name '{presetName}': {ex.Message}";
        }
        if (!File.Exists(presetPath))
        {
            return $"Preset not found: {presetPath}";
        }
        _bench.StartFromPresetFile(presetPath, CapturesDir);
        return $"Started benchmark preset '{presetName}' -> {CapturesDir}";
    }

    internal object BuildStatus()
    {
        var s = _recorder.LatestScalars;
        string screenType = "Unknown";
        try
        {
            if (Singleton<IScreenManager>.Instantiated)
            {
                var ctrl = EftScreenManager.Instance?.CurrentScreenController;
                if (ctrl != null) screenType = ctrl.ScreenType.ToString();
            }
        }
        catch { }

        string profileId = null;
        string profileName = null;
        try
        {
            if (TarkovApplication.Exist(out var app) && app != null && app.Session != null && app.Session.Profile != null)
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

        int mainTid = _mainWin32Tid;
        if (mainTid == 0)
        {
            try
            {
                mainTid = unchecked((int)GetCurrentThreadId());
                _mainWin32Tid = mainTid;
            }
            catch { }
        }

        double boehmUsedMb = Math.Round(Il2CppSymbolResolver.GetBoehmUsedMb(), 2);
        double coreClrMb = Math.Round(GC.GetTotalMemory(false) / (1024.0 * 1024.0), 2);
        Il2CppSymbolResolver.TryReadObjectPoolStats(out int poolCached, out int poolLive, out _, out _);
        bool hasUe = Il2CppDiagDomain.DetectUnityExplorer(out _, out string ueVer);

        return new
        {
            captured_at_utc = DateTime.UtcNow.ToString("O"),
            version = ModInfo.DisplayVersion,
            runtime = "IL2CPP + CoreCLR .NET 10",
            spt_version = ModInfo.SptVersion,
            pid = CurrentPid,
            main_tid = mainTid,
            frame = Time.frameCount,
            qpc_ticks = QpcClock.Now(),
            qpc_freq = QpcClock.Frequency,
            etw_registered = EtwEmitter.IsRegistered,
            unity_explorer_detected = hasUe,
            unity_explorer_version = ueVer,
            system = new
            {
                app_version = GetAppVersion(),
                unity_version = Application.unityVersion,
                os = SystemInfo.operatingSystem,
                cpu = SystemInfo.processorType,
                cpu_cores = SystemInfo.processorCount,
                gpu = SystemInfo.graphicsDeviceName,
                gpu_vram_mb = SystemInfo.graphicsMemorySize,
                gpu_api = Il2CppSymbolResolver.GetEffectiveGpuApiString(),
                system_ram_mb = SystemInfo.systemMemorySize,
                is_headless = Il2CppSymbolResolver.IsHeadlessRuntime()
            },
            control_plane = new
            {
                http_enabled = _server?.IsRunning ?? false,
                port = _server?.Port ?? ResolveConfiguredListenPort(),
                remote_control_enabled = _remoteControlEnabled,
                live_eval_enabled = EffectiveLiveCSharpEvalEnabled,
                dev_session_override = DevSessionOverride
            },
            captures_dir = CapturesDir,
            plugin_dir = PluginDir,
            screen = screenType,
            is_headless = Il2CppSymbolResolver.IsHeadlessRuntime(),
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
                mono_heap_mb = boehmUsedMb,
                boehm_used_mb = boehmUsedMb,
                coreclr_heap_mb = coreClrMb,
                il2cpp_pool_cached = poolCached,
                il2cpp_pool_live = poolLive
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
            probe = _probes.GetStatusSummary(),
            alloc_running = _alloc?.IsRunning ?? false,
            gpu_probe_running = _gpuProbe?.IsRunning ?? false,
            native_probe_running = _nativeProbe?.IsRunning ?? false,
            hang_watchdog = new
            {
                running = _hangWatchdog?.IsRunning ?? false,
                native_loaded = HangWatchdog.IsNativeLoaded,
                auto_save_freeze_dumps = TelemetryConfig.AutoSaveFreezeDumps?.Value ?? false,
                low_fps_burst_enabled = TelemetryConfig.EnableLowFpsStackBurst?.Value ?? true
            }
        };
    }
}

internal sealed class TelemetryHostBehaviour : MonoBehaviour
{
    public TelemetryHostBehaviour(IntPtr pointer) : base(pointer) { }

    private Plugin _plugin;

    internal void Bind(Plugin plugin)
    {
        _plugin = plugin;
        hideFlags = HideFlags.HideAndDontSave;
    }

    private void Update()
    {
        _plugin?.TickFromHost();
    }

    private void OnApplicationQuit()
    {
        _plugin?.OnQuitFromHost();
    }

    private void OnDestroy()
    {
        _plugin?.ShutdownFromHost();
    }
}

internal sealed class TelemetryConsoleCommands
{
    [ConsoleCommand("telem.status", "Print ODT-Telemetry runtime status")]
    public static void Status()
    {
        var inst = Plugin.Instance;
        ConsoleScreen.Log(inst != null ? inst.BuildConsoleStatusLine() : "ODT-Telemetry not initialized.");
    }

    [ConsoleCommand("telem.dev", "Toggle non-persisted dev session (HTTP + Remote + Live Eval) in memory (on/off/status)")]
    public static void ToggleDevSession([ConsoleArgument("status", "on, off, or status")] string mode)
    {
        var inst = Plugin.Instance;
        if (inst == null) { ConsoleScreen.LogError("ODT-Telemetry not initialized."); return; }
        if (IsStatusQuery(mode))
        {
            string tag = Plugin.DevSessionOverride ? " (dev session override)" : string.Empty;
            ConsoleScreen.Log(
                $"ODT-Telemetry dev gates{tag}: HTTP={(Plugin.EffectiveHttpEnabled ? "ON" : "OFF")}, " +
                $"Remote={(Plugin.EffectiveRemoteControlEnabled ? "ON" : "OFF")}, " +
                $"Eval={(Plugin.EffectiveLiveCSharpEvalEnabled ? "ON" : "OFF")}");
            return;
        }
        ConsoleScreen.Log(inst.SetDevSessionNonPersisted(ParseToggleOn(mode)));
    }

    [ConsoleCommand("telem.http", "Toggle HTTP control plane (on/off/status)")]
    public static void ToggleHttp([ConsoleArgument("status", "on, off, or status")] string mode)
    {
        if (IsStatusQuery(mode))
        {
            string tag = Plugin.DevSessionOverride ? " (dev session override)" : string.Empty;
            ConsoleScreen.Log($"ODT-Telemetry HTTP control plane is {(Plugin.EffectiveHttpEnabled ? "ON" : "OFF")}{tag}");
            return;
        }
        bool enable = ParseToggleOn(mode);
        TelemetryConfig.EnableHttpControlPlane.Value = enable;
        ConsoleScreen.Log($"ODT-Telemetry HTTP control plane -> {(enable ? "ON" : "OFF")}");
    }

    [ConsoleCommand("telem.remote", "Toggle Remote Control (on/off/status)")]
    public static void ToggleRemote([ConsoleArgument("status", "on, off, or status")] string mode)
    {
        if (IsStatusQuery(mode))
        {
            string tag = Plugin.DevSessionOverride ? " (dev session override)" : string.Empty;
            ConsoleScreen.Log($"ODT-Telemetry Remote Control is {(Plugin.EffectiveRemoteControlEnabled ? "ON" : "OFF")}{tag}");
            return;
        }
        bool enable = ParseToggleOn(mode);
        TelemetryConfig.EnableRemoteControl.Value = enable;
        ConsoleScreen.Log($"ODT-Telemetry Remote Control -> {(enable ? "ON" : "OFF")}");
    }

    [ConsoleCommand("telem.eval", "Toggle Live C# Eval triple-gate (on/off/status)")]
    public static void ToggleEval([ConsoleArgument("status", "on, off, or status")] string mode)
    {
        if (IsStatusQuery(mode))
        {
            string tag = Plugin.DevSessionOverride ? " (dev session override)" : string.Empty;
            ConsoleScreen.Log($"ODT-Telemetry Live C# Eval is {(Plugin.EffectiveLiveCSharpEvalEnabled ? "ON" : "OFF")}{tag}");
            return;
        }
        bool enable = ParseToggleOn(mode);
        TelemetryConfig.EnableLiveCSharpEval.Value = enable;
        ConsoleScreen.Log($"ODT-Telemetry Live C# Eval -> {(enable ? "ON" : "OFF")}");
    }

    private static bool IsStatusQuery(string mode)
        => string.IsNullOrWhiteSpace(mode)
        || string.Equals(mode.Trim(), "status", StringComparison.OrdinalIgnoreCase);

    private static bool ParseToggleOn(string mode)
        => string.Equals(mode?.Trim(), "on", StringComparison.OrdinalIgnoreCase)
        || string.Equals(mode?.Trim(), "true", StringComparison.OrdinalIgnoreCase)
        || string.Equals(mode?.Trim(), "1", StringComparison.Ordinal);

    [ConsoleCommand("telem.flush", "Flush instant replay bundle now")]
    public static void FlushReplay([ConsoleArgument(60f, "Trailing seconds to flush")] float seconds)
    {
        var inst = Plugin.Instance;
        if (inst == null)
        {
            ConsoleScreen.LogError("ODT-Telemetry not initialized.");
            return;
        }
        string label = inst.FlushReplayInteractive(seconds);
        ConsoleScreen.Log($"ODT-Telemetry flushed replay -> {label}");
    }

    [ConsoleCommand("telem.ue", "Print UnityExplorerXDX bridge status and active Inspector selection")]
    public static void UnityExplorerSummary()
    {
        ConsoleScreen.Log(UnityExplorerBridgeDomain.BuildConsoleSummary());
    }

    [ConsoleCommand("telem.bench", "Run a benchmark preset filename, or pass 'abort' / 'status'")]
    public static void BenchControl([ConsoleArgument("status", "Preset filename, 'abort', or 'status'")] string arg)
    {
        var inst = Plugin.Instance;
        if (inst == null)
        {
            ConsoleScreen.LogError("ODT-Telemetry not initialized.");
            return;
        }
        try
        {
            ConsoleScreen.Log(inst.RunOrAbortBenchFromConsole(arg));
        }
        catch (Exception ex)
        {
            ConsoleScreen.LogError($"ODT-Telemetry bench error: {ex.Message}");
        }
    }
}
