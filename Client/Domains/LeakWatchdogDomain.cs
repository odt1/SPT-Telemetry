using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using BepInEx.Logging;
using Comfort.Common;
using EFT;
using EFT.Airdrop;
using EFT.SynchronizableObjects;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using OdtTelemetry.Config;
using OdtTelemetry.Core;
using UnityEngine;
using UnityEngine.LowLevel;
using UnityEngine.Profiling;
using UnityEngine.Scripting;

namespace OdtTelemetry.Domains;

internal sealed class LeakWatchdogDomain : ITelemetryDomain
{
    private const string WatchdogHarmonyId = "com.odt.telemetry.watchdogs";
    private const int MaxErrorKeys = 512;
    private const int MaxGcFlips = 100;
    private const int MaxGcFlipStacks = 128;
    private const int MaxPlayerLoopReplacements = 50;
    private const int MaxVisitedNodesGlobal = 350_000;
    private const int MaxVisitedNodesPerAssembly = 12_000;
    private const int MaxVisitedNodesPerField = 6_000;
    private const float PostRaidDelaySec = 10.0f;
    private const float PostRaidFallbackTimeoutSec = 25.0f;
    private static readonly long ErrorEventMinIntervalTicks = QpcClock.Frequency * 2;

    private static readonly Assembly OwnAssembly = typeof(LeakWatchdogDomain).Assembly;
    private static readonly Assembly HarmonyAssembly = typeof(Harmony).Assembly;
    private static readonly object MarkerSentinel = new();
    private static readonly ConcurrentDictionary<Type, bool> CanContainRefCache = new();

    private static readonly HashSet<string> GenericInteropTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "Interop", "Compat", "Compatibility", "Integration", "Bridge", "Plugin", "Plugins",
        "Mod", "Mods", "Helper", "Helpers", "Util", "Utils", "Utility", "Utilities",
        "Internal", "External", "Common", "Core", "Shared", "Client", "Server",
        "Patch", "Patches", "Hook", "Hooks", "System", "Unity", "EFT", "SPT", "Native", "Win32"
    };

    private static LeakWatchdogDomain _instance;
    private static int _mainThreadId = -1;
    private static volatile int _lastFrameCount;
    private static volatile bool _startupComplete;
    private static volatile (string Namespace, string AssemblyName)[] _pluginNamespaceTable =
        Array.Empty<(string Namespace, string AssemblyName)>();
    private static int _pluginNamespaceTableCount = -1;

    [ThreadStatic] private static bool _inLogHook;
    [ThreadStatic] private static bool _inFirstChance;
    [ThreadStatic] private static bool _inGcHook;
    [ThreadStatic] private static bool _inLoopHook;

    private sealed class LastMsgSigCache
    {
        public readonly string RawMessage;
        public readonly string TypeOrPrefix;
        public readonly string EchoSig;

        public LastMsgSigCache(string rawMessage, string typeOrPrefix, string echoSig)
        {
            RawMessage = rawMessage;
            TypeOrPrefix = typeOrPrefix;
            EchoSig = echoSig;
        }
    }

    private static readonly char[] CrLfChars = { '\r', '\n' };
    private static readonly char[] TypeSepChars = { '.', '+' };

    private const int RecentEchoRingSize = 8;
    private static readonly long UnityNlogDedupeWindowTicks = QpcClock.Frequency / 4; // 250 ms
    private LastMsgSigCache _lastUnityMsgCache;
    private LastMsgSigCache _lastBepInExMsgCache;
    private readonly object _errorLock = new();
    private readonly object _firstChanceLock = new();
    private readonly object _nlogLock = new();
    private readonly Dictionary<ErrorKey, ErrorBucket> _errors = new();
    private readonly (string Signature, long Qpc)[] _recentUnityErrorSigs = new (string, long)[RecentEchoRingSize];
    private int _recentUnityErrorSigCursor;
    private readonly (string Signature, long Qpc, ErrorKey Key, bool Dropped, bool IsNoise)[] _recentNlogDefaultSigs = new (string, long, ErrorKey, bool, bool)[RecentEchoRingSize];
    private int _recentNlogDefaultSigCursor;
    private long _totalErrors;
    private long _realErrorsCount;
    private int _droppedDistinctKeys;

    internal static long RealErrorsTotal => _instance != null ? Interlocked.Read(ref _instance._realErrorsCount) : 0L;
    private readonly List<object> _gcFlips = new();
    private readonly List<string> _gcFlipStacks = new();
    private readonly Dictionary<string, int> _gcFlipStackIndex = new(StringComparer.Ordinal);
    private readonly List<object> _playerLoopReplacements = new();

    // Zero-alloc FirstChanceException counter + rate-limited hot-storm sampler (>10/s).
    private long _firstChanceCount;
    private long _prevFirstChanceCount;
    private float _prevFirstChanceTickAt = -1f;
    private float _lastFirstChanceRate;
    private float _lastFirstChanceSampleAt = -10f;
    private int _firstChanceSampleArmed;
    private readonly List<object> _firstChanceSamples = new();
    private const int MaxFirstChanceSamples = 16;

    private Harmony _watchdogHarmony;
    private TelemetryLogListener _logListener;
    private TelemetryNLogTarget _nlogTarget;
    private NLog.Config.LoggingConfiguration _nlogAttachedConfig;
    private volatile bool _nlogAttachedOnce;
    private bool _watchdogsInstalled;
    private GarbageCollector.Mode _lastGcMode = GarbageCollector.Mode.Enabled;

    // Raid lifecycle & weak reference tracking
    private bool _wasInRaid;
    private float _lastTrackAt = -100f;
    private float _raidEndedAt = -1f;
    private int _gc0AtRaidEnd;
    private bool _postRaidScanDone;
    private string _currentRaidMap = "menu";

    private readonly List<TrackedRef> _trackedTargets = new();
    private ConditionalWeakTable<object, object> _trackedMarker = new();

    private ResourceSnapshot _raidStartResources;
    private object _lastLeakScan;

    public string Name => "watchdogs";

    public void Register(TelemetryRegistry registry)
    {
        _instance = this;
        _mainThreadId = Thread.CurrentThread.ManagedThreadId;
        try { _lastFrameCount = Time.frameCount; } catch { }

        registry.RegisterSnapshot("leaks", SnapshotLeaks);
        registry.RegisterSnapshot("errors", SnapshotErrors);
        registry.RegisterAction("watchdogs", "clear_errors", ActionClearErrors);

        if (TelemetryConfig.EnablePassiveWatchdogs == null || TelemetryConfig.EnablePassiveWatchdogs.Value)
        {
            InstallPassiveWatchdogs();
        }
    }

    public void OnTick2Hz(ref WorldScalars scalars)
    {
        _lastFrameCount = Time.frameCount;

        // FirstChanceException rate calculation (zero alloc).
        float nowFc = Time.realtimeSinceStartup;
        long curFc = Interlocked.Read(ref _firstChanceCount);
        if (_prevFirstChanceTickAt >= 0f)
        {
            float dt = nowFc - _prevFirstChanceTickAt;
            if (dt >= 0.1f)
            {
                long delta = curFc - _prevFirstChanceCount;
                float rate = delta > 0 ? (float)(delta / dt) : 0f;
                _lastFirstChanceRate = rate;
                scalars.FirstChanceExcRate = (int)Math.Round(rate);
                if (rate > 10.0f && (nowFc - _lastFirstChanceSampleAt) >= 2.0f)
                {
                    _lastFirstChanceSampleAt = nowFc;
                    Volatile.Write(ref _firstChanceSampleArmed, 1);
                }
            }
        }
        _prevFirstChanceCount = curFc;
        _prevFirstChanceTickAt = nowFc;

        if (!_startupComplete)
        {
            _startupComplete = true;
            RefreshPluginNamespaceTable();
        }
        else
        {
            var infos = Chainloader.PluginInfos;
            if (infos != null && infos.Count != _pluginNamespaceTableCount)
            {
                RefreshPluginNamespaceTable();
            }
        }

        if (_watchdogsInstalled && !_nlogAttachedOnce)
        {
            EnsureNLogTargetAttached();
        }

        bool inRaid = IsInRaid(out GameWorld gw);

        if (inRaid && !_wasInRaid)
        {
            // Raid started
            _wasInRaid = true;
            _raidEndedAt = -1f;
            _postRaidScanDone = false;
            _trackedTargets.Clear();
            _trackedMarker = new ConditionalWeakTable<object, object>();
            string gwLocation = gw != null ? gw.LocationId : null;
            _currentRaidMap = !string.IsNullOrEmpty(scalars.MapId) ? scalars.MapId : (gwLocation ?? "unknown");
            // Do not run 5x Resources.FindObjectsOfTypeAll automatically on raid start;
            // baselines are only captured on-demand (?resources=1 / ?now=1) or post-raid scan.
            _raidStartResources = default;
        }
        else if (!inRaid && _wasInRaid)
        {
            // Raid ended: capture Gen0 GC count ONCE so scene-unload GC during the delay triggers the scan.
            _wasInRaid = false;
            _trackedMarker = new ConditionalWeakTable<object, object>();
            if (_trackedTargets.Count > 0)
            {
                _raidEndedAt = Time.unscaledTime;
                _gc0AtRaidEnd = GC.CollectionCount(0);
                _postRaidScanDone = false;
            }
        }

        if (inRaid && gw != null)
        {
            float now = Time.realtimeSinceStartup;
            if (now - _lastTrackAt >= 1.0f)
            {
                _lastTrackAt = now;
                TrackRaidObjects(gw);
            }
            return;
        }

        bool autoScanEnabled = TelemetryConfig.EnablePostRaidLeakScan != null && TelemetryConfig.EnablePostRaidLeakScan.Value;
        if (!inRaid && _raidEndedAt >= 0f && !_postRaidScanDone && autoScanEnabled)
        {
            float sinceEnd = Time.unscaledTime - _raidEndedAt;
            if (sinceEnd >= PostRaidDelaySec &&
                (GC.CollectionCount(0) != _gc0AtRaidEnd || sinceEnd >= PostRaidFallbackTimeoutSec))
            {
                _postRaidScanDone = true;
                _raidEndedAt = -1f;

                try
                {
                    var scan = RunLeakScan("post_raid_auto", clearAfterScan: true, out _);
                    _lastLeakScan = scan;
                    EventBus.Emit("post_raid_leak_scan", "watchdogs", scan, mirrorEtw: true);
                }
                catch (Exception ex)
                {
                    Plugin.Log?.LogWarning($"[ODT-Telemetry] Post-raid leak scan failed: {ex.Message}");
                }
            }
        }
    }

    public void OnShutdown()
    {
        UninstallPassiveWatchdogs();
        _trackedTargets.Clear();
        _trackedMarker = new ConditionalWeakTable<object, object>();
        if (ReferenceEquals(_instance, this)) _instance = null;
    }

    // --- Passive Watchdogs Setup / Teardown ---

    private void InstallPassiveWatchdogs()
    {
        if (_watchdogsInstalled) return;
        _watchdogsInstalled = true;

        try
        {
            Application.logMessageReceivedThreaded += OnUnityLogMessage;
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed subscribing Application.logMessageReceivedThreaded: {ex.Message}");
        }

        try
        {
            _logListener = new TelemetryLogListener(this);
            BepInEx.Logging.Logger.Listeners.Add(_logListener);
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed registering BepInEx ILogListener: {ex.Message}");
        }

        try
        {
            lock (_nlogLock)
            {
                _nlogTarget = new TelemetryNLogTarget(this) { Name = "OdtTelemetryPassiveErrorTarget" };
                _nlogAttachedConfig = null;
                _nlogAttachedOnce = false;
            }
            NLog.LogManager.ConfigurationChanged += OnNLogConfigurationChanged;
            EnsureNLogTargetAttached();
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed registering passive EFT NLog target: {ex.Message}");
        }

        try
        {
            lock (_errorLock)
            {
                _lastGcMode = GarbageCollector.GCMode;
            }
            GarbageCollector.GCModeChanged += OnGcModeChanged;
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed subscribing GarbageCollector.GCModeChanged: {ex.Message}");
        }

        try
        {
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        }
        catch { }

        try
        {
            AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException;
        }
        catch { }

        try
        {
            AppDomain.CurrentDomain.FirstChanceException += OnFirstChanceException;
        }
        catch { }

        try
        {
            var h = new Harmony(WatchdogHarmonyId);
            _watchdogHarmony = h;

            var setLoop = AccessTools.Method(typeof(PlayerLoop), nameof(PlayerLoop.SetPlayerLoop), new[] { typeof(PlayerLoopSystem) });
            if (setLoop != null)
            {
                h.Patch(setLoop, prefix: new HarmonyMethod(typeof(LeakWatchdogDomain), nameof(SetPlayerLoopPrefix)));
            }
            else
            {
                Plugin.Log?.LogWarning("[ODT-Telemetry] PlayerLoop.SetPlayerLoop not found.");
            }
        }
        catch (Exception ex)
        {
            var h = _watchdogHarmony;
            _watchdogHarmony = null;
            if (h != null)
            {
                try { h.UnpatchSelf(); } catch { }
            }
            Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed installing watchdog Harmony hooks: {ex.Message}");
        }
    }

    private void UninstallPassiveWatchdogs()
    {
        if (!_watchdogsInstalled) return;
        _watchdogsInstalled = false;

        try { Application.logMessageReceivedThreaded -= OnUnityLogMessage; } catch { }
        try { GarbageCollector.GCModeChanged -= OnGcModeChanged; } catch { }
        try { TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException; } catch { }
        try { AppDomain.CurrentDomain.UnhandledException -= OnAppDomainUnhandledException; } catch { }
        try { AppDomain.CurrentDomain.FirstChanceException -= OnFirstChanceException; } catch { }

        var listener = _logListener;
        _logListener = null;
        if (listener != null)
        {
            try { BepInEx.Logging.Logger.Listeners.Remove(listener); } catch { }
            try { listener.Dispose(); } catch { }
        }

        try { NLog.LogManager.ConfigurationChanged -= OnNLogConfigurationChanged; } catch { }
        DetachNLogTarget();

        var h = _watchdogHarmony;
        _watchdogHarmony = null;
        if (h != null)
        {
            try { h.UnpatchSelf(); }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[ODT-Telemetry] Watchdog Harmony UnpatchSelf error: {ex.Message}");
            }
        }
    }

    // --- Unity & BepInEx Error Aggregation ---

    private static void GetOrComputeMessageSigs(
        ref LastMsgSigCache slot,
        string msg,
        bool computeEchoSig,
        out string typeOrPrefix,
        out string echoSig)
    {
        var cached = Volatile.Read(ref slot);
        if (cached != null && string.Equals(cached.RawMessage, msg, StringComparison.Ordinal))
        {
            typeOrPrefix = cached.TypeOrPrefix;
            echoSig = computeEchoSig ? (cached.EchoSig ?? NormalizeEchoSignature(msg)) : null;
            return;
        }

        typeOrPrefix = ExtractErrorSignature(msg);
        echoSig = computeEchoSig ? NormalizeEchoSignature(msg) : null;
        if (msg.Length <= 2048)
        {
            Volatile.Write(ref slot, new LastMsgSigCache(msg, typeOrPrefix, echoSig));
        }
    }

    private void OnUnityLogMessage(string condition, string stackTrace, LogType type)
    {
        if (_inLogHook) return;
        if (type != LogType.Error && type != LogType.Exception && type != LogType.Assert) return;

        _inLogHook = true;
        try
        {
            string source = type switch
            {
                LogType.Error => "unity:Error",
                LogType.Exception => "unity:Exception",
                LogType.Assert => "unity:Assert",
                _ => "unity:" + type
            };
            string msg = condition ?? string.Empty;
            string stack = stackTrace ?? string.Empty;

            GetOrComputeMessageSigs(ref _lastUnityMsgCache, msg, computeEchoSig: true, out string typeOrPrefix, out string echoSig);
            string topModFrame = ExtractTopFrameFromText(stack);
            RecordError(source, typeOrPrefix, topModFrame, fallbackAttributedAsm: null, msg, stack, EchoRole.Unity, echoSig);
        }
        catch { }
        finally
        {
            _inLogHook = false;
        }
    }

    private void OnBepInExLogEvent(LogEventArgs args)
    {
        if (_inLogHook) return;
        if (args == null) return;
        if ((args.Level & (LogLevel.Error | LogLevel.Fatal)) == 0) return;

        _inLogHook = true;
        try
        {
            string sourceName = args.Source?.SourceName ?? "BepInEx";
            // Avoid double-counting Unity messages already captured via Application.logMessageReceivedThreaded.
            if (string.Equals(sourceName, "Unity Log", StringComparison.OrdinalIgnoreCase)) return;

            string source = "bepinex:" + sourceName;
            string msg;
            string stack = string.Empty;
            string topFrame = "(bepinex-log)";

            if (args.Data is Exception ex)
            {
                msg = $"{ex.GetType().FullName}: {ex.Message}";
                stack = ex.StackTrace ?? string.Empty;
                topFrame = ExtractTopFrameFromText(stack);
            }
            else
            {
                msg = args.Data?.ToString() ?? string.Empty;
            }

            GetOrComputeMessageSigs(ref _lastBepInExMsgCache, msg, computeEchoSig: false, out string typeOrPrefix, out _);
            RecordError(source, typeOrPrefix, topFrame, fallbackAttributedAsm: sourceName, msg, stack);
        }
        catch { }
        finally
        {
            _inLogHook = false;
        }
    }

    private void OnNLogConfigurationChanged(object sender, NLog.Config.LoggingConfigurationChangedEventArgs e)
    {
        if (!_watchdogsInstalled) return;
        EnsureNLogTargetAttached();
    }

    private void EnsureNLogTargetAttached()
    {
        try
        {
            lock (_nlogLock)
            {
                var target = _nlogTarget;
                if (target == null) return;

                var cfg = NLog.LogManager.Configuration;
                if (cfg == null) return;
                if (ReferenceEquals(cfg, _nlogAttachedConfig))
                {
                    _nlogAttachedOnce = true;
                    return;
                }

                if (cfg.FindTargetByName(target.Name) == null)
                {
                    cfg.AddTarget(target.Name, target);
                    lock (cfg.LoggingRules)
                    {
                        cfg.LoggingRules.Insert(0, new NLog.Config.LoggingRule("*", NLog.LogLevel.Error, target));
                    }
                    NLog.LogManager.ReconfigExistingLoggers();
                }
                _nlogAttachedConfig = cfg;
                _nlogAttachedOnce = true;
            }
        }
        catch { }
    }

    private void DetachNLogTarget()
    {
        TelemetryNLogTarget target;
        lock (_nlogLock)
        {
            target = _nlogTarget;
            _nlogTarget = null;
            _nlogAttachedConfig = null;
            _nlogAttachedOnce = false;
            if (target == null) return;

            try
            {
                var cfg = NLog.LogManager.Configuration;
                if (cfg != null)
                {
                    lock (cfg.LoggingRules)
                    {
                        for (int i = cfg.LoggingRules.Count - 1; i >= 0; i--)
                        {
                            if (cfg.LoggingRules[i].Targets.Contains(target))
                            {
                                cfg.LoggingRules.RemoveAt(i);
                            }
                        }
                    }
                    cfg.RemoveTarget(target.Name);
                }
            }
            catch { }
        }
        try { target.Dispose(); } catch { }
    }

    private void OnNLogEvent(NLog.LogEventInfo logEvent)
    {
        if (_inLogHook || logEvent == null) return;
        if (logEvent.Level == null || logEvent.Level < NLog.LogLevel.Error) return;

        _inLogHook = true;
        try
        {
            string loggerName = string.IsNullOrEmpty(logEvent.LoggerName) ? "EFT" : logEvent.LoggerName;
            string source = "nlog:" + loggerName;
            string msg;
            string stack = string.Empty;
            string topFrame = "(nlog)";

            if (logEvent.Exception != null)
            {
                var ex = logEvent.Exception;
                msg = string.IsNullOrEmpty(logEvent.FormattedMessage)
                    ? $"{ex.GetType().FullName}: {ex.Message}"
                    : $"{logEvent.FormattedMessage} | {ex.GetType().FullName}: {ex.Message}";
                stack = ex.StackTrace ?? string.Empty;
                topFrame = ExtractTopFrameFromText(stack);
            }
            else
            {
                msg = logEvent.FormattedMessage ?? logEvent.Message ?? string.Empty;
                if (msg.IndexOf("  at ", StringComparison.Ordinal) >= 0)
                {
                    stack = msg;
                    topFrame = ExtractTopFrameFromText(stack);
                }
            }

            string typeOrPrefix = ExtractErrorSignature(msg);
            bool isUnityMirrorLogger = string.Equals(loggerName, "Default", StringComparison.OrdinalIgnoreCase)
                || string.Equals(loggerName, "Unity", StringComparison.OrdinalIgnoreCase);
            EchoRole echoRole = isUnityMirrorLogger ? EchoRole.NlogUnityMirror : EchoRole.None;
            string echoSourceText = logEvent.Exception != null
                ? $"{logEvent.Exception.GetType().FullName}: {logEvent.Exception.Message}"
                : msg;
            string echoSig = isUnityMirrorLogger ? NormalizeEchoSignature(echoSourceText) : null;
            RecordError(source, typeOrPrefix, topFrame, fallbackAttributedAsm: loggerName, msg, stack, echoRole, echoSig);
        }
        catch { }
        finally
        {
            _inLogHook = false;
        }
    }

    private void OnUnobservedTaskException(object sender, UnobservedTaskExceptionEventArgs e)
    {
        if (_inLogHook || e?.Exception == null) return;
        _inLogHook = true;
        try
        {
            Exception ex = e.Exception.Flatten().InnerException ?? e.Exception;
            string msg = $"{ex.GetType().FullName}: {ex.Message}";
            string stack = ex.StackTrace ?? string.Empty;
            string topFrame = ExtractTopFrameFromText(stack);
            string sig = ExtractErrorSignature(msg);
            RecordError("task:UnobservedTaskException", sig, topFrame, fallbackAttributedAsm: null, msg, stack);
        }
        catch { }
        finally
        {
            _inLogHook = false;
        }
    }

    private void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (_inLogHook) return;
        _inLogHook = true;
        try
        {
            Exception ex = e?.ExceptionObject as Exception;
            string msg = ex != null
                ? $"{ex.GetType().FullName}: {ex.Message}"
                : (e?.ExceptionObject?.ToString() ?? "UnhandledException");
            string stack = ex?.StackTrace ?? string.Empty;
            string topFrame = ExtractTopFrameFromText(stack);
            string sig = ExtractErrorSignature(msg);
            HangWatchdog.SetCrashBreadcrumb("unhandled_exc", $"{sig} @ {topFrame}");
            RecordError("appdomain:UnhandledException", sig, topFrame, fallbackAttributedAsm: null, msg, stack);
        }
        catch { }
        finally
        {
            _inLogHook = false;
        }
    }

    private void OnFirstChanceException(object sender, FirstChanceExceptionEventArgs e)
    {
        Interlocked.Increment(ref _firstChanceCount);
        if (_inFirstChance || _inLogHook) return;
        var ex = e?.Exception;
        if (ex == null || ex is OutOfMemoryException || ex is StackOverflowException || ex is ThreadAbortException)
            return;
        if (Volatile.Read(ref _firstChanceSampleArmed) == 0) return;
        if (Interlocked.CompareExchange(ref _firstChanceSampleArmed, 0, 1) != 1) return;

        _inFirstChance = true;
        try
        {
            string msg = Truncate($"{ex.GetType().Name}: {ex.Message}", 200);
            string topFrame = ExtractTopFrameFromText(ex.StackTrace ?? string.Empty);
            if (string.IsNullOrEmpty(topFrame))
            {
                try
                {
                    var st = new StackTrace(1, false);
                    for (int i = 0; i < Math.Min(st.FrameCount, 8); i++)
                    {
                        var m = st.GetFrame(i)?.GetMethod();
                        var dt = m?.DeclaringType;
                        if (dt == null) continue;
                        string asm = dt.Assembly.GetName().Name;
                        if (asm == "ODT-Telemetry" || asm == "mscorlib" || asm == "System") continue;
                        topFrame = $"{dt.FullName}.{m.Name}";
                        break;
                    }
                }
                catch { }
            }

            if (Monitor.TryEnter(_firstChanceLock, 0))
            {
                try
                {
                    if (_firstChanceSamples.Count >= MaxFirstChanceSamples)
                        _firstChanceSamples.RemoveAt(0);
                    _firstChanceSamples.Add(new
                    {
                        frame = GetSafeFrameCount(),
                        qpc = QpcClock.Now(),
                        rate_per_sec = Math.Round(_lastFirstChanceRate, 1),
                        type = ex.GetType().FullName ?? ex.GetType().Name,
                        message = msg,
                        top_frame = topFrame
                    });
                }
                finally
                {
                    Monitor.Exit(_firstChanceLock);
                }
            }
        }
        catch { }
        finally
        {
            _inFirstChance = false;
        }
    }

    private enum EchoRole
    {
        None,
        Unity,
        NlogUnityMirror
    }

    private static string NormalizeEchoSignature(string sig)
    {
        if (string.IsNullOrWhiteSpace(sig)) return string.Empty;
        int nl = sig.IndexOfAny(CrLfChars);
        string s = (nl >= 0 ? sig.Substring(0, nl) : sig).Trim();

        // Strip leading "[<digits>] " frame prefixes emitted by EFT AbstractLogger on Debug.LogError.
        if (s.Length > 2 && s[0] == '[')
        {
            int close = s.IndexOf(']');
            if (close > 1)
            {
                bool allDigits = true;
                for (int i = 1; i < close; i++)
                {
                    if (!char.IsDigit(s[i]))
                    {
                        allDigits = false;
                        break;
                    }
                }
                if (allDigits)
                {
                    s = s.Substring(close + 1).TrimStart();
                }
            }
        }

        // Strip common EFT NLog Unity-bridge prefixes ("EXCEPTION: ", "ERROR: ", "LogError: ").
        if (s.StartsWith("EXCEPTION:", StringComparison.OrdinalIgnoreCase))
            s = s.Substring(10).TrimStart();
        else if (s.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase))
            s = s.Substring(6).TrimStart();

        // Strip trailing " | ExceptionType: ..." separator prefix if NLog prepended a short label.
        int pipeIdx = s.IndexOf(" | ", StringComparison.Ordinal);
        if (pipeIdx > 0 && pipeIdx + 3 < s.Length && s.IndexOf("Exception:", pipeIdx + 3, StringComparison.Ordinal) >= 0)
        {
            s = s.Substring(pipeIdx + 3).TrimStart();
        }

        // Strip namespace/enclosing prefix before the first ':' on exception type names
        // (e.g. "System.NullReferenceException: ..." -> "NullReferenceException: ...").
        int colon = s.IndexOf(':');
        if (colon > 0)
        {
            string head = s.Substring(0, colon);
            bool hasWhitespace = false;
            for (int i = 0; i < head.Length; i++)
            {
                if (char.IsWhiteSpace(head[i]))
                {
                    hasWhitespace = true;
                    break;
                }
            }
            if (!hasWhitespace)
            {
                int sep = head.LastIndexOfAny(TypeSepChars);
                if (sep >= 0 && sep + 1 < head.Length)
                {
                    s = head.Substring(sep + 1) + s.Substring(colon);
                }
            }
        }

        return Truncate(s, 96);
    }

    // Caller must hold _errorLock.
    private void RecordUnityErrorAndRetractNlogEcho(string signature, long nowQpc)
    {
        if (string.IsNullOrEmpty(signature)) return;
        _recentUnityErrorSigs[_recentUnityErrorSigCursor] = (signature, nowQpc);
        _recentUnityErrorSigCursor = (_recentUnityErrorSigCursor + 1) % RecentEchoRingSize;

        // EFT's Unity-to-NLog bridge often fires nlog:Default ~0.1 ms BEFORE Application.logMessageReceivedThreaded.
        // If an identical nlog:Default/Unity signature arrived within 250 ms, retract that duplicate echo so only
        // the richer unity:* entry (which carries Unity's stack trace) is counted.
        for (int i = 0; i < RecentEchoRingSize; i++)
        {
            var entry = _recentNlogDefaultSigs[i];
            if (entry.Signature == null) continue;
            if (nowQpc - entry.Qpc > UnityNlogDedupeWindowTicks) continue;
            if (!string.Equals(entry.Signature, signature, StringComparison.Ordinal)) continue;

            _recentNlogDefaultSigs[i] = default;
            if (entry.Dropped)
            {
                if (_totalErrors > 0) _totalErrors--;
                if (_droppedDistinctKeys > 0) _droppedDistinctKeys--;
            }
            else if (_errors.TryGetValue(entry.Key, out var bucket))
            {
                bucket.Count--;
                if (_totalErrors > 0) _totalErrors--;
                if (!entry.IsNoise)
                {
                    long cur = Interlocked.Decrement(ref _realErrorsCount);
                    if (cur < 0) Interlocked.CompareExchange(ref _realErrorsCount, 0L, cur);
                }
                if (bucket.Count <= 0)
                {
                    _errors.Remove(entry.Key);
                }
            }
            break;
        }
    }

    // Caller must hold _errorLock.
    private bool TryConsumeRecentUnityErrorSigLocked(string signature, long nowQpc)
    {
        if (string.IsNullOrEmpty(signature)) return false;
        for (int i = 0; i < RecentEchoRingSize; i++)
        {
            var entry = _recentUnityErrorSigs[i];
            if (entry.Signature == null) continue;
            if (nowQpc - entry.Qpc > UnityNlogDedupeWindowTicks) continue;
            if (!string.Equals(entry.Signature, signature, StringComparison.Ordinal)) continue;

            _recentUnityErrorSigs[i] = default;
            return true;
        }
        return false;
    }

    // Caller must hold _errorLock.
    private void RecordRecentNlogDefaultSigLocked(string signature, long nowQpc, ErrorKey key, bool dropped, bool isNoise)
    {
        if (string.IsNullOrEmpty(signature)) return;
        _recentNlogDefaultSigs[_recentNlogDefaultSigCursor] = (signature, nowQpc, key, dropped, isNoise);
        _recentNlogDefaultSigCursor = (_recentNlogDefaultSigCursor + 1) % RecentEchoRingSize;
    }

    private void RecordError(
        string source,
        string typeOrPrefix,
        string topModFrame,
        string fallbackAttributedAsm,
        string message,
        string stack,
        EchoRole echoRole = EchoRole.None,
        string echoSig = null)
    {
        int frame = GetSafeFrameCount();
        var key = new ErrorKey(source, typeOrPrefix, topModFrame);

        bool needsMetadata;
        lock (_errorLock)
        {
            needsMetadata = !_errors.ContainsKey(key) && _errors.Count < MaxErrorKeys;
        }

        string preAttributedAsm = null;
        string[] preThrowingPatchers = null;
        AncestorDmdPatcher[] preAncestorPatchers = null;
        bool preIsNoise = false;
        bool preKillsCoro = false;
        string preCoroMethod = null;
        if (needsMetadata)
        {
            ResolveHarmonyPatchersForStack(topModFrame, stack, out preThrowingPatchers, out preAncestorPatchers);
            preAttributedAsm = ComputeAttributedAssembly(source, topModFrame, fallbackAttributedAsm, out bool matchedPluginNamespace);
            // Only attribute to Harmony when a throwing-frame (depth <= 1) DMD patch exists;
            // never blame an unrelated depth >= 2 ancestor Harmony wrapper!
            if (!matchedPluginNamespace && preThrowingPatchers != null && preThrowingPatchers.Length > 0)
            {
                preAttributedAsm = "Harmony:" + string.Join(",", preThrowingPatchers);
            }
            preIsNoise = OdtTelemetry.Shared.Analysis.DiagHeuristics.IsBenignErrorNoise(source, message);
            preKillsCoro = OdtTelemetry.Shared.Analysis.DiagHeuristics.IsCoroutineKillStack(stack, out preCoroMethod);
        }

        long qpc = QpcClock.Now();
        bool shouldEmit = false;
        long emitCount = 0;
        string emitAttributedAsm = null;
        string[] emitHarmonyPatchers = null;
        AncestorDmdPatcher[] emitAncestorPatchers = null;
        bool emitIsNoise = false;
        bool emitKillsCoro = false;
        string emitCoroMethod = null;

        lock (_errorLock)
        {
            if (echoRole == EchoRole.Unity)
            {
                RecordUnityErrorAndRetractNlogEcho(echoSig, qpc);
            }
            else if (echoRole == EchoRole.NlogUnityMirror)
            {
                if (TryConsumeRecentUnityErrorSigLocked(echoSig, qpc))
                {
                    return;
                }
            }

            bool dropped = false;
            bool recordedIsNoise = preIsNoise;
            _totalErrors++;
            if (_errors.TryGetValue(key, out var bucket))
            {
                bucket.Count++;
                recordedIsNoise = bucket.IsNoise;
                if (!bucket.IsNoise) Interlocked.Increment(ref _realErrorsCount);
                bucket.LastFrame = frame;
                bucket.LastQpc = qpc;
                if (bucket.Count <= 3 || bucket.Count == 5 || bucket.Count == 10 ||
                    qpc - bucket.LastEmitQpc >= ErrorEventMinIntervalTicks)
                {
                    bucket.LastEmitQpc = qpc;
                    shouldEmit = true;
                    emitCount = bucket.Count;
                    emitAttributedAsm = bucket.AttributedAssembly;
                    emitHarmonyPatchers = bucket.ThrowingFramePatchers;
                    emitAncestorPatchers = bucket.AncestorDmdPatchers;
                    emitIsNoise = bucket.IsNoise;
                    emitKillsCoro = bucket.KillsCoroutine;
                    emitCoroMethod = bucket.CoroutineMethod;
                }
            }
            else if (_errors.Count < MaxErrorKeys)
            {
                string attributedAsm = preAttributedAsm ?? ComputeAttributedAssembly(source, topModFrame, fallbackAttributedAsm, out _);
                string[] throwingPatchers = preThrowingPatchers;
                AncestorDmdPatcher[] ancestorPatchers = preAncestorPatchers;
                bool isNoise = preIsNoise;
                bool killsCoro = preKillsCoro;
                string coroMethod = preCoroMethod;
                string storeMessage = message ?? string.Empty;
                string storeStack = stack ?? string.Empty;
                // BepInEx plugin logs often embed the managed stack trace inside the message string.
                // Split at the first "\n  at " so the error headline stays clean and the full stack isn't truncated!
                if (string.IsNullOrEmpty(storeStack) && !string.IsNullOrEmpty(storeMessage))
                {
                    int atIdx = storeMessage.IndexOf("\n  at ", StringComparison.Ordinal);
                    if (atIdx < 0) atIdx = storeMessage.IndexOf("\r\n  at ", StringComparison.Ordinal);
                    if (atIdx > 0)
                    {
                        storeStack = storeMessage.Substring(atIdx).TrimStart('\r', '\n');
                        storeMessage = storeMessage.Substring(0, atIdx).TrimEnd('\r', '\n');
                    }
                }
                _errors[key] = new ErrorBucket
                {
                    Count = 1,
                    FirstFrame = frame,
                    LastFrame = frame,
                    FirstQpc = qpc,
                    LastQpc = qpc,
                    LastEmitQpc = qpc,
                    SampleMessage = Truncate(storeMessage, 2048),
                    SampleStack = TruncateStackHeadTail(storeStack, 4096),
                    AttributedAssembly = attributedAsm,
                    ThrowingFramePatchers = throwingPatchers,
                    AncestorDmdPatchers = ancestorPatchers,
                    IsNoise = isNoise,
                    KillsCoroutine = killsCoro,
                    CoroutineMethod = coroMethod
                };
                if (!isNoise) Interlocked.Increment(ref _realErrorsCount);
                shouldEmit = true;
                emitCount = 1;
                emitAttributedAsm = attributedAsm;
                emitHarmonyPatchers = throwingPatchers;
                emitAncestorPatchers = ancestorPatchers;
                emitIsNoise = isNoise;
                emitKillsCoro = killsCoro;
                emitCoroMethod = coroMethod;
            }
            else
            {
                _droppedDistinctKeys++;
                dropped = true;
            }

            if (echoRole == EchoRole.NlogUnityMirror)
            {
                RecordRecentNlogDefaultSigLocked(echoSig, qpc, key, dropped, recordedIsNoise);
            }
        }

        if (shouldEmit)
        {
            EventBus.Emit("error", "watchdogs", new
            {
                source,
                type_or_prefix = typeOrPrefix,
                top_mod_frame = topModFrame,
                attributed_assembly = emitAttributedAsm,
                harmony_patchers = emitHarmonyPatchers,
                throwing_frame_patchers = emitHarmonyPatchers,
                ancestor_dmd_patchers = FormatAncestorPatchers(emitAncestorPatchers),
                is_noise = emitIsNoise,
                kills_coroutine = emitKillsCoro,
                coroutine_method = emitCoroMethod,
                count = emitCount,
                message = Truncate(message, 400),
                stack = TruncateStackHeadTail(stack, 1600)
            }, frame, mirrorEtw: true);
        }
    }

    // --- GCMode Event & PlayerLoop Harmony Watchdog ---

    private void OnGcModeChanged(GarbageCollector.Mode newMode)
    {
        if (_inGcHook) return;

        _inGcHook = true;
        try
        {
            long qpc = QpcClock.Now();
            int frame = GetSafeFrameCount();
            var info = CaptureManagedCaller(skipOwnCheck: false, out _);

            GarbageCollector.Mode prev;
            int stackId;
            lock (_errorLock)
            {
                prev = _lastGcMode;
                _lastGcMode = newMode;

                string stackKey = info.CompactStack ?? string.Empty;
                if (!_gcFlipStackIndex.TryGetValue(stackKey, out stackId))
                {
                    if (_gcFlipStacks.Count < MaxGcFlipStacks)
                    {
                        stackId = _gcFlipStacks.Count;
                        _gcFlipStacks.Add(stackKey);
                        _gcFlipStackIndex[stackKey] = stackId;
                    }
                    else
                    {
                        stackId = -1;
                    }
                }

                var record = new
                {
                    qpc,
                    frame,
                    from = prev.ToString(),
                    to = newMode.ToString(),
                    attributed_assembly = info.AttributedAssembly,
                    top_frame = info.TopFrame,
                    stack_id = stackId
                };

                if (_gcFlips.Count >= MaxGcFlips) _gcFlips.RemoveAt(0);
                _gcFlips.Add(record);
            }

            EventBus.Emit("gc_mode_flip", "watchdogs", new
            {
                qpc,
                frame,
                from = prev.ToString(),
                to = newMode.ToString(),
                attributed_assembly = info.AttributedAssembly,
                top_frame = info.TopFrame,
                stack_id = stackId
            }, frame, mirrorEtw: true);
        }
        catch { }
        finally
        {
            _inGcHook = false;
        }
    }

    private static void SetPlayerLoopPrefix(PlayerLoopSystem loop)
    {
        var inst = _instance;
        if (inst == null || _inLoopHook) return;

        _inLoopHook = true;
        try
        {
            var info = CaptureManagedCaller(skipOwnCheck: true, out bool isOwnCall);
            if (isOwnCall) return;

            long qpc = QpcClock.Now();
            int frame = GetSafeFrameCount();

            var record = new
            {
                qpc,
                frame,
                subsystem_count = loop.subSystemList?.Length ?? 0,
                attributed_assembly = info.AttributedAssembly,
                top_frame = info.TopFrame,
                stack = info.CompactStack
            };

            lock (inst._errorLock)
            {
                if (inst._playerLoopReplacements.Count >= MaxPlayerLoopReplacements)
                {
                    inst._playerLoopReplacements.RemoveAt(0);
                }
                inst._playerLoopReplacements.Add(record);
            }

            EventBus.Emit("player_loop_replaced", "watchdogs", record, frame, mirrorEtw: true);
        }
        catch { }
        finally
        {
            _inLoopHook = false;
        }
    }

    // --- Weak Raid Object Tracking ---

    private static bool IsInRaid(out GameWorld gw)
    {
        gw = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        return RaidControlDomain.IsGameWorldInRaid(gw);
    }

    private void TrackRaidObjects(GameWorld gw)
    {
        if (gw == null) return;
        TrackWeak(gw, "GameWorld");

        var alivePlayers = gw.AllAlivePlayersList;
        if (alivePlayers != null)
        {
            for (int i = 0; i < alivePlayers.Count; i++)
            {
                var p = alivePlayers[i];
                if (p != null) TrackWeak(p, "Player");
            }
        }

        // Also track _allPlayersEverExisted so bots dying between 1Hz tracking ticks are not missed.
        var allEver = gw._allPlayersEverExisted;
        if (allEver != null)
        {
            foreach (var p in allEver.Values)
            {
                if (p != null) TrackWeak(p, "Player");
            }
        }

        if (Singleton<IBotGame>.Instantiated)
        {
            IBotGame botGame = Singleton<IBotGame>.Instance;
            if (botGame != null && !(botGame is UnityEngine.Object botGameObj && botGameObj == null))
            {
                var bots = botGame.BotsController?.Bots?._botOwners;
                if (bots != null)
                {
                    foreach (var bot in bots)
                    {
                        if (bot != null) TrackWeak(bot, "BotOwner");
                    }
                }
            }
        }

        var syncProc = gw.SynchronizableObjectLogicProcessor;
        if (syncProc != null)
        {
            TrackSyncList(syncProc._activeSynchronizableObjects);
            TrackSyncList(syncProc._staticSynchronizableObjects);
        }
    }

    private void TrackSyncList(List<SynchronizableObject> list)
    {
        if (list == null) return;
        for (int i = 0; i < list.Count; i++)
        {
            var obj = list[i];
            if (obj == null) continue;
            if (obj is AirdropSynchronizableObject airdrop)
            {
                TrackWeak(airdrop, "AirdropSynchronizableObject");
            }

            var logic = obj.Logic;
            if (logic is ClientAirDrop clientDrop)
            {
                TrackWeak(clientDrop, "ClientAirDrop");
                if (clientDrop.OfflineServerLogic != null)
                {
                    TrackWeak(clientDrop.OfflineServerLogic, "ServerAirDrop");
                }
            }
            else if (logic is ServerAirDrop serverDrop)
            {
                TrackWeak(serverDrop, "ServerAirDrop");
            }
        }
    }

    private void TrackWeak(object obj, string kind)
    {
        if (obj == null) return;
        if (_trackedMarker.TryGetValue(obj, out _)) return;
        _trackedMarker.Add(obj, MarkerSentinel);
        _trackedTargets.Add(new TrackedRef(new WeakReference(obj), kind));
    }

    // --- All-Mod Static & Plugin-Instance Leak Scanner ---

    private object RunLeakScan(string reason, bool clearAfterScan, out ResourceSnapshot capturedResources, bool includeUninitialized = false)
    {
        var sw = Stopwatch.StartNew();
        int trackedTotal = _trackedTargets.Count;
        var survivors = new List<(object Obj, string Kind)>();
        var survivingCountsByType = new Dictionary<string, int>(StringComparer.Ordinal);
        var trackedCountsByType = new Dictionary<string, int>(StringComparer.Ordinal);

        for (int i = 0; i < _trackedTargets.Count; i++)
        {
            var tr = _trackedTargets[i];
            trackedCountsByType.TryGetValue(tr.Kind, out int tPrev);
            trackedCountsByType[tr.Kind] = tPrev + 1;

            object target = tr.Ref.Target;
            if (target != null)
            {
                survivors.Add((target, tr.Kind));
                survivingCountsByType.TryGetValue(tr.Kind, out int sPrev);
                survivingCountsByType[tr.Kind] = sPrev + 1;
            }
        }

        if (clearAfterScan)
        {
            _trackedTargets.Clear();
        }

        var leaks = new List<object>();
        int pluginsScanned = 0;
        int totalAssemblies = 0;
        int totalNodesVisited = 0;
        int skippedUninitializedTypes = 0;
        bool globalTruncated = false;
        var truncatedAssemblies = new HashSet<string>(StringComparer.Ordinal);
        var truncatedFields = new HashSet<string>(StringComparer.Ordinal);

        if (survivors.Count > 0)
        {
            var wanted = new HashSet<object>(ReferenceComparer.Instance);
            var kindByObj = new Dictionary<object, string>(ReferenceComparer.Instance);
            for (int i = 0; i < survivors.Count; i++)
            {
                if (wanted.Add(survivors[i].Obj))
                {
                    kindByObj[survivors[i].Obj] = survivors[i].Kind;
                }
            }

            var loadedAsmNames = CollectLoadedAssemblyNames();
            var pluginAssemblies = CollectPluginAssemblies();
            totalAssemblies = pluginAssemblies.Count;
            var asmNodesMap = new Dictionary<Assembly, int>(pluginAssemblies.Count + 16);

            const BindingFlags allDeclared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var fieldSeen = new HashSet<object>(ReferenceComparer.Instance);
            var stack = new Stack<object>(256);
            var sampleTypes = new HashSet<string>(StringComparer.Ordinal);
            var eligibleStaticFields = new List<FieldInfo>(16);

            // Phase 0 (immune to global node cap): targeted high-risk singleton & ServerAirDrop holder pre-pass.
            var targetedLeakKeys = new HashSet<string>(StringComparer.Ordinal);
            RunTargetedHighRiskLeakPrePass(
                wanted, kindByObj, pluginAssemblies, loadedAsmNames, includeUninitialized,
                leaks, targetedLeakKeys);

            // Phase 1: Walk already-live BaseUnityPlugin instance fields FIRST (zero .cctor risk).
            if (Chainloader.PluginInfos != null)
            {
                foreach (var info in Chainloader.PluginInfos.Values)
                {
                    if (totalNodesVisited >= MaxVisitedNodesGlobal)
                    {
                        globalTruncated = true;
                        break;
                    }

                    var pluginInst = info?.Instance;
                    if (pluginInst == null) continue;
                    Type pluginType = pluginInst.GetType();
                    Assembly pluginAsm = pluginType.Assembly;
                    if (pluginAsm == null || pluginAsm == OwnAssembly) continue;

                    string pluginAsmName = pluginAsm.GetName().Name;
                    asmNodesMap.TryGetValue(pluginAsm, out int asmNodesVisited);
                    bool asmTruncated = false;

                    for (Type walk = pluginType;
                         walk != null && walk != typeof(BaseUnityPlugin) && walk != typeof(MonoBehaviour) && walk != typeof(object);
                         walk = walk.BaseType)
                    {
                        if (totalNodesVisited >= MaxVisitedNodesGlobal)
                        {
                            globalTruncated = true;
                            break;
                        }
                        if (asmNodesVisited >= MaxVisitedNodesPerAssembly)
                        {
                            asmTruncated = true;
                            break;
                        }

                        FieldInfo[] instFields;
                        try { instFields = walk.GetFields(allDeclared | BindingFlags.Instance); }
                        catch { break; }

                        for (int fi = 0; fi < instFields.Length; fi++)
                        {
                            if (totalNodesVisited >= MaxVisitedNodesGlobal)
                            {
                                globalTruncated = true;
                                break;
                            }
                            if (asmNodesVisited >= MaxVisitedNodesPerAssembly)
                            {
                                asmTruncated = true;
                                break;
                            }

                            var field = instFields[fi];
                            Type ft;
                            try { ft = field.FieldType; }
                            catch { continue; }
                            if (ShouldSkipFieldType(ft)) continue;

                            object root;
                            try { root = field.GetValue(pluginInst); }
                            catch { continue; }
                            if (root == null) continue;

                            bool fieldTruncated = false;
                            int hits = WalkGraphForLeaks(
                                root, wanted, kindByObj, pluginAssemblies,
                                fieldSeen, stack, sampleTypes,
                                ref totalNodesVisited, ref asmNodesVisited, MaxVisitedNodesPerAssembly,
                                ref asmTruncated, ref globalTruncated, ref fieldTruncated);

                            if (fieldTruncated)
                            {
                                truncatedFields.Add($"{pluginAsmName}:{walk.FullName ?? walk.Name}.{field.Name}");
                            }

                            if (hits > 0)
                            {
                                string phase1Key = $"{pluginAsmName}|plugin_instance|{walk.FullName ?? walk.Name}|{field.Name}";
                                if (!targetedLeakKeys.Contains(phase1Key))
                                {
                                    leaks.Add(new
                                    {
                                        plugin_assembly = pluginAsmName,
                                        scope = "plugin_instance",
                                        type = walk.FullName ?? walk.Name,
                                        field = field.Name,
                                        hit_count = hits,
                                        sample_target_types = sampleTypes.OrderBy(s => s, StringComparer.Ordinal).ToArray()
                                    });
                                }
                            }
                        }
                    }

                    asmNodesMap[pluginAsm] = asmNodesVisited;
                    if (asmTruncated)
                    {
                        truncatedAssemblies.Add(pluginAsmName);
                    }
                }
            }

            // Phase 2: Scan static fields across entry [BepInPlugin] DLLs + companion DLLs in BepInEx/plugins.
            // Per-assembly budgeting guarantees a single mod with large static caches cannot starve later assemblies.
            foreach (var pluginAsm in pluginAssemblies)
            {
                if (totalNodesVisited >= MaxVisitedNodesGlobal)
                {
                    globalTruncated = true;
                    break;
                }

                pluginsScanned++;
                string pluginAsmName = pluginAsm.GetName().Name;
                asmNodesMap.TryGetValue(pluginAsm, out int asmNodesVisited);
                bool asmTruncated = false;

                if (asmNodesVisited >= MaxVisitedNodesPerAssembly)
                {
                    truncatedAssemblies.Add(pluginAsmName);
                    continue;
                }

                Type[] types;
                try { types = pluginAsm.GetTypes(); }
                catch (ReflectionTypeLoadException rtle) { types = rtle.Types; }
                catch { continue; }
                if (types == null) continue;

                for (int ti = 0; ti < types.Length; ti++)
                {
                    if (totalNodesVisited >= MaxVisitedNodesGlobal)
                    {
                        globalTruncated = true;
                        break;
                    }
                    if (asmNodesVisited >= MaxVisitedNodesPerAssembly)
                    {
                        asmTruncated = true;
                        break;
                    }

                    var type = types[ti];
                    if (type == null || type.ContainsGenericParameters || type.IsInterface) continue;

                    // Never touch optional unreferenced interop types (Fika, Interop, Emf, Compat, Bridge, Integration) whose dependency is not loaded.
                    if (IsUnloadedOptionalInteropType(type, pluginAsmName, loadedAsmNames)) continue;

                    // Skip types with explicit non-BeforeFieldInit static constructors unless explicitly requested
                    // so post-raid leak scanning does not forcibly execute dormant .cctors.
                    if (!includeUninitialized &&
                        (type.Attributes & TypeAttributes.BeforeFieldInit) == 0 &&
                        type.TypeInitializer != null)
                    {
                        skippedUninitializedTypes++;
                        continue;
                    }

                    FieldInfo[] staticFields;
                    try { staticFields = type.GetFields(allDeclared | BindingFlags.Static); }
                    catch { continue; }
                    if (staticFields == null || staticFields.Length == 0) continue;

                    // Pre-filter field types BEFORE calling GetValue(null) so side-effectful .cctors on
                    // config/logger/shader/primitive-only types are never triggered.
                    eligibleStaticFields.Clear();
                    for (int fi = 0; fi < staticFields.Length; fi++)
                    {
                        var field = staticFields[fi];
                        if (field.IsLiteral) continue;

                        Type ft;
                        try { ft = field.FieldType; }
                        catch { continue; }
                        if (ShouldSkipFieldType(ft)) continue;

                        eligibleStaticFields.Add(field);
                    }

                    if (eligibleStaticFields.Count == 0) continue;

                    for (int fi = 0; fi < eligibleStaticFields.Count; fi++)
                    {
                        if (totalNodesVisited >= MaxVisitedNodesGlobal)
                        {
                            globalTruncated = true;
                            break;
                        }
                        if (asmNodesVisited >= MaxVisitedNodesPerAssembly)
                        {
                            asmTruncated = true;
                            break;
                        }

                        var field = eligibleStaticFields[fi];

                        object root;
                        try { root = field.GetValue(null); }
                        catch { continue; }
                        if (root == null) continue;

                        bool fieldTruncated = false;
                        int hits = WalkGraphForLeaks(
                            root, wanted, kindByObj, pluginAssemblies,
                            fieldSeen, stack, sampleTypes,
                            ref totalNodesVisited, ref asmNodesVisited, MaxVisitedNodesPerAssembly,
                            ref asmTruncated, ref globalTruncated, ref fieldTruncated);

                        if (fieldTruncated)
                        {
                            truncatedFields.Add($"{pluginAsmName}:{type.FullName ?? type.Name}.{field.Name}");
                        }

                        if (hits > 0)
                        {
                            string phase2Key = $"{pluginAsmName}|static|{type.FullName ?? type.Name}|{field.Name}";
                            if (!targetedLeakKeys.Contains(phase2Key))
                            {
                                leaks.Add(new
                                {
                                    plugin_assembly = pluginAsmName,
                                    scope = "static",
                                    type = type.FullName ?? type.Name,
                                    field = field.Name,
                                    hit_count = hits,
                                    sample_target_types = sampleTypes.OrderBy(s => s, StringComparer.Ordinal).ToArray()
                                });
                            }
                        }
                    }
                }

                asmNodesMap[pluginAsm] = asmNodesVisited;
                if (asmTruncated)
                {
                    truncatedAssemblies.Add(pluginAsmName);
                }
            }
        }

        capturedResources = CaptureResourceSnapshot();
        var deltas = ComputeResourceDeltas(_raidStartResources, capturedResources);
        sw.Stop();

        bool scanTruncated = globalTruncated || truncatedAssemblies.Count > 0;
        var scanAnomalies = new List<string>();
        bool hasSurvivingServerAirDrop = survivingCountsByType.TryGetValue("ServerAirDrop", out int sadCount) && sadCount > 0;
        if (hasSurvivingServerAirDrop)
            scanAnomalies.Add($"UNION_CRASH_HAZARD_SERVER_AIRDROP:{sadCount}");
        if (scanTruncated)
            scanAnomalies.Add($"LEAK_SCAN_TRUNCATED:nodes={totalNodesVisited},asm_capped={truncatedAssemblies.Count},global_cap={globalTruncated}");

        Plugin.Log?.LogInfo(
            $"[ODT-Telemetry] LeakScan({reason}, map={_currentRaidMap}): {survivors.Count}/{trackedTotal} tracked objects surviving, " +
            $"{leaks.Count} holder(s) across {pluginsScanned}/{totalAssemblies} plugin assembly(ies) " +
            $"(nodes={totalNodesVisited}, asm_capped={truncatedAssemblies.Count}, global_cap={globalTruncated}), " +
            $"mono={capturedResources.MonoUsedMb:0.0}MB ({sw.ElapsedMilliseconds}ms)");

        return new
        {
            reason,
            map = _currentRaidMap,
            timestamp_utc = DateTime.UtcNow.ToString("o"),
            scan_duration_ms = Math.Round(sw.Elapsed.TotalMilliseconds, 2),
            tracked_total = trackedTotal,
            surviving_total = survivors.Count,
            tracked_counts_by_type = trackedCountsByType,
            surviving_counts_by_type = survivingCountsByType,
            plugins_scanned = pluginsScanned,
            total_assemblies = totalAssemblies,
            assemblies_truncated = truncatedAssemblies.Count,
            truncated_assemblies = truncatedAssemblies.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
            truncated_fields = truncatedFields.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
            nodes_visited = totalNodesVisited,
            skipped_uninitialized_types = skippedUninitializedTypes,
            scan_truncated = scanTruncated,
            global_truncated = globalTruncated,
            union_crash_hazard_server_airdrop = hasSurvivingServerAirDrop,
            anomalies = scanAnomalies,
            leaks,
            resource_counts = capturedResources.ToDto(),
            resource_deltas = deltas
        };
    }

    private static void RunTargetedHighRiskLeakPrePass(
        HashSet<object> wanted,
        Dictionary<object, string> kindByObj,
        HashSet<Assembly> pluginAssemblies,
        HashSet<string> loadedAsmNames,
        bool includeUninitialized,
        List<object> leaks,
        HashSet<string> seenHolderKeys)
    {
        const BindingFlags allDeclared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var hitsBuf = new HashSet<string>(StringComparer.Ordinal);

        void CheckRoot(string asmName, string scope, string typeName, string fieldName, object root)
        {
            if (root == null) return;
            hitsBuf.Clear();
            int hitCount = 0;

            if (wanted.Contains(root))
            {
                hitCount++;
                if (kindByObj.TryGetValue(root, out string k)) hitsBuf.Add(k);
            }
            else if (root is IDictionary dict)
            {
                try
                {
                    int n = 0;
                    foreach (DictionaryEntry de in dict)
                    {
                        if (++n > 256) break;
                        if (de.Key != null && wanted.Contains(de.Key))
                        {
                            hitCount++;
                            if (kindByObj.TryGetValue(de.Key, out string kk)) hitsBuf.Add(kk);
                        }
                        if (de.Value != null && wanted.Contains(de.Value))
                        {
                            hitCount++;
                            if (kindByObj.TryGetValue(de.Value, out string kv)) hitsBuf.Add(kv);
                        }
                    }
                }
                catch { }
            }
            else if (root is IEnumerable seq && !(root is string))
            {
                try
                {
                    int n = 0;
                    foreach (object item in seq)
                    {
                        if (++n > 256) break;
                        if (item != null && wanted.Contains(item))
                        {
                            hitCount++;
                            if (kindByObj.TryGetValue(item, out string k)) hitsBuf.Add(k);
                        }
                    }
                }
                catch { }
            }

            if (hitCount > 0)
            {
                string hk = $"{asmName}|{scope}|{typeName}|{fieldName}";
                if (seenHolderKeys.Add(hk))
                {
                    leaks.Add(new
                    {
                        plugin_assembly = asmName,
                        scope = "targeted_" + scope,
                        type = typeName,
                        field = fieldName,
                        hit_count = hitCount,
                        sample_target_types = hitsBuf.OrderBy(s => s, StringComparer.Ordinal).ToArray()
                    });
                }
            }
        }

        static bool IsHighRiskFieldType(Type ft)
        {
            if (ft == null || ShouldSkipFieldType(ft)) return false;
            if (ft == typeof(GameWorld) || typeof(GameWorld).IsAssignableFrom(ft) ||
                ft == typeof(Player) || typeof(Player).IsAssignableFrom(ft) ||
                ft == typeof(BotOwner) || typeof(BotOwner).IsAssignableFrom(ft) ||
                ft == typeof(ServerAirDrop) || typeof(ServerAirDrop).IsAssignableFrom(ft) ||
                ft == typeof(ClientAirDrop) || typeof(ClientAirDrop).IsAssignableFrom(ft) ||
                ft == typeof(AirdropSynchronizableObject) || typeof(AirdropSynchronizableObject).IsAssignableFrom(ft) ||
                ft == typeof(SynchronizableObject) || typeof(SynchronizableObject).IsAssignableFrom(ft))
                return true;
            if (ft.IsGenericType && ft.Namespace != null && ft.Namespace.StartsWith("System.Collections", StringComparison.Ordinal))
            {
                foreach (var ga in ft.GetGenericArguments())
                {
                    if (ga == typeof(GameWorld) || typeof(GameWorld).IsAssignableFrom(ga) ||
                        ga == typeof(Player) || typeof(Player).IsAssignableFrom(ga) ||
                        ga == typeof(BotOwner) || typeof(BotOwner).IsAssignableFrom(ga) ||
                        ga == typeof(ServerAirDrop) || ga == typeof(ClientAirDrop) ||
                        ga == typeof(AirdropSynchronizableObject) || ga == typeof(SynchronizableObject))
                        return true;
                }
            }
            return false;
        }

        if (Chainloader.PluginInfos != null)
        {
            foreach (var info in Chainloader.PluginInfos.Values)
            {
                var inst = info?.Instance;
                if (inst == null) continue;
                Type pt = inst.GetType();
                Assembly asm = pt.Assembly;
                if (asm == null || asm == OwnAssembly) continue;
                string asmName = asm.GetName().Name;
                for (Type w = pt; w != null && w != typeof(BaseUnityPlugin) && w != typeof(MonoBehaviour) && w != typeof(object); w = w.BaseType)
                {
                    FieldInfo[] fields;
                    try { fields = w.GetFields(allDeclared | BindingFlags.Instance); }
                    catch { break; }
                    for (int i = 0; i < fields.Length; i++)
                    {
                        Type ft;
                        try { ft = fields[i].FieldType; }
                        catch { continue; }
                        if (!IsHighRiskFieldType(ft)) continue;
                        object v;
                        try { v = fields[i].GetValue(inst); }
                        catch { continue; }
                        CheckRoot(asmName, "plugin_instance", w.FullName ?? w.Name, fields[i].Name, v);
                    }
                }
            }
        }

        foreach (var asm in pluginAssemblies)
        {
            string asmName = asm.GetName().Name;
            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException rtle) { types = rtle.Types; }
            catch { continue; }
            if (types == null) continue;

            for (int ti = 0; ti < types.Length; ti++)
            {
                var type = types[ti];
                if (type == null || type.ContainsGenericParameters || type.IsInterface) continue;
                if (IsUnloadedOptionalInteropType(type, asmName, loadedAsmNames)) continue;
                if (!includeUninitialized &&
                    (type.Attributes & TypeAttributes.BeforeFieldInit) == 0 &&
                    type.TypeInitializer != null)
                    continue;

                FieldInfo[] sFields;
                try { sFields = type.GetFields(allDeclared | BindingFlags.Static); }
                catch { continue; }
                for (int fi = 0; fi < sFields.Length; fi++)
                {
                    var field = sFields[fi];
                    if (field.IsLiteral) continue;
                    Type ft;
                    try { ft = field.FieldType; }
                    catch { continue; }
                    if (!IsHighRiskFieldType(ft)) continue;
                    object v;
                    try { v = field.GetValue(null); }
                    catch { continue; }
                    CheckRoot(asmName, "static", type.FullName ?? type.Name, field.Name, v);
                }
            }
        }
    }

    private static int WalkGraphForLeaks(
        object root,
        HashSet<object> wanted,
        Dictionary<object, string> kindByObj,
        HashSet<Assembly> scannedPluginAssemblies,
        HashSet<object> fieldSeen,
        Stack<object> stack,
        HashSet<string> sampleTypes,
        ref int totalNodesVisited,
        ref int asmNodesVisited,
        int maxAsmNodes,
        ref bool asmTruncated,
        ref bool globalTruncated,
        ref bool fieldTruncated)
    {
        const BindingFlags allDeclared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        fieldSeen.Clear();
        stack.Clear();
        sampleTypes.Clear();
        stack.Push(root);

        int hits = 0;
        int fieldNodes = 0;

        while (stack.Count > 0)
        {
            if (totalNodesVisited >= MaxVisitedNodesGlobal)
            {
                globalTruncated = true;
                break;
            }
            if (fieldNodes >= MaxVisitedNodesPerField)
            {
                fieldTruncated = true;
                asmTruncated = true;
                break;
            }
            if (asmNodesVisited >= maxAsmNodes)
            {
                asmTruncated = true;
                break;
            }

            object o = stack.Pop();
            if (!fieldSeen.Add(o)) continue;

            totalNodesVisited++;
            asmNodesVisited++;
            fieldNodes++;

            if (wanted.Contains(o))
            {
                hits++;
                if (sampleTypes.Count < 8 && kindByObj.TryGetValue(o, out string k))
                {
                    sampleTypes.Add(k);
                }
                continue;
            }

            Type t = o.GetType();
            if (ShouldSkipFieldType(t))
            {
                continue;
            }

            if (o is Delegate d)
            {
                try
                {
                    var inv = d.GetInvocationList();
                    for (int di = 0; di < inv.Length; di++)
                    {
                        if (totalNodesVisited + stack.Count >= MaxVisitedNodesGlobal)
                        {
                            globalTruncated = true;
                            break;
                        }
                        if (fieldNodes + stack.Count >= MaxVisitedNodesPerField)
                        {
                            fieldTruncated = true;
                            asmTruncated = true;
                            break;
                        }
                        if (asmNodesVisited + stack.Count >= maxAsmNodes)
                        {
                            asmTruncated = true;
                            break;
                        }
                        if (inv[di].Target != null) stack.Push(inv[di].Target);
                    }
                }
                catch
                {
                    if (d.Target != null &&
                        fieldNodes + stack.Count < MaxVisitedNodesPerField &&
                        asmNodesVisited + stack.Count < maxAsmNodes &&
                        totalNodesVisited + stack.Count < MaxVisitedNodesGlobal)
                    {
                        stack.Push(d.Target);
                    }
                }
            }
            else if (o is IEnumerable items &&
                     (t.IsArray || (t.Namespace != null && t.Namespace.StartsWith("System.Collections", StringComparison.Ordinal))))
            {
                bool skipCollection = false;
                if (t.IsArray)
                {
                    skipCollection = !CanContainManagedRef(t.GetElementType());
                }
                else if (t.IsGenericType)
                {
                    var gArgs = t.GetGenericArguments();
                    if (gArgs.Length > 0)
                    {
                        bool anyRef = false;
                        for (int gi = 0; gi < gArgs.Length; gi++)
                        {
                            if (CanContainManagedRef(gArgs[gi]))
                            {
                                anyRef = true;
                                break;
                            }
                        }
                        skipCollection = !anyRef;
                    }
                }

                if (!skipCollection)
                {
                    try
                    {
                        int maxIter = Math.Min(
                            Math.Min(MaxVisitedNodesPerField - fieldNodes, maxAsmNodes - asmNodesVisited),
                            MaxVisitedNodesGlobal - totalNodesVisited);
                        int iter = 0;
                        foreach (var item in items)
                        {
                            if (totalNodesVisited + stack.Count >= MaxVisitedNodesGlobal)
                            {
                                globalTruncated = true;
                                break;
                            }
                            if (iter >= maxIter || fieldNodes + stack.Count >= MaxVisitedNodesPerField)
                            {
                                fieldTruncated = true;
                                asmTruncated = true;
                                break;
                            }
                            if (asmNodesVisited + stack.Count >= maxAsmNodes)
                            {
                                asmTruncated = true;
                                break;
                            }
                            iter++;
                            if (item != null)
                            {
                                Type it = item.GetType();
                                if (wanted.Contains(item) || CanContainManagedRef(it))
                                {
                                    stack.Push(item);
                                }
                            }
                        }
                    }
                    catch { }
                }
            }
            else if (!t.IsEnum && CanContainManagedRef(t) &&
                     (scannedPluginAssemblies.Contains(t.Assembly) || t.IsValueType || IsWrapperType(t)))
            {
                bool budgetHit = false;
                for (Type walk = t; walk != null && walk != typeof(object) && walk != typeof(ValueType); walk = walk.BaseType)
                {
                    FieldInfo[] instFields;
                    try { instFields = walk.GetFields(allDeclared | BindingFlags.Instance); }
                    catch { break; }

                    for (int ifi = 0; ifi < instFields.Length; ifi++)
                    {
                        if (totalNodesVisited + stack.Count >= MaxVisitedNodesGlobal)
                        {
                            globalTruncated = true;
                            budgetHit = true;
                            break;
                        }
                        if (fieldNodes + stack.Count >= MaxVisitedNodesPerField)
                        {
                            fieldTruncated = true;
                            asmTruncated = true;
                            budgetHit = true;
                            break;
                        }
                        if (asmNodesVisited + stack.Count >= maxAsmNodes)
                        {
                            asmTruncated = true;
                            budgetHit = true;
                            break;
                        }

                        var instField = instFields[ifi];
                        Type ift;
                        try { ift = instField.FieldType; }
                        catch { continue; }
                        if (ShouldSkipFieldType(ift)) continue;

                        object val;
                        try { val = instField.GetValue(o); }
                        catch { continue; }
                        if (val != null) stack.Push(val);
                    }

                    if (budgetHit) break;
                }
            }
        }

        return hits;
    }

    private static HashSet<Assembly> CollectPluginAssemblies()
    {
        var pluginAssemblies = new HashSet<Assembly>();
        if (Chainloader.PluginInfos != null)
        {
            foreach (var info in Chainloader.PluginInfos.Values)
            {
                var inst = info?.Instance;
                var asm = inst != null ? inst.GetType().Assembly : null;
                if (asm != null && asm != OwnAssembly)
                {
                    pluginAssemblies.Add(asm);
                }
            }
        }

        // Also include companion DLLs residing under BepInEx/plugins.
        string pluginRoot = null;
        try
        {
            if (!string.IsNullOrEmpty(BepInEx.Paths.PluginPath))
            {
                pluginRoot = Path.GetFullPath(BepInEx.Paths.PluginPath)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
            }
        }
        catch { }

        if (!string.IsNullOrEmpty(pluginRoot))
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (asm == null || asm == OwnAssembly || asm.IsDynamic) continue;
                string loc;
                try { loc = asm.Location; }
                catch { continue; }
                if (string.IsNullOrEmpty(loc)) continue;
                try
                {
                    string fullLoc = Path.GetFullPath(loc);
                    if (fullLoc.StartsWith(pluginRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        pluginAssemblies.Add(asm);
                    }
                }
                catch { }
            }
        }

        return pluginAssemblies;
    }

    private static HashSet<string> CollectLoadedAssemblyNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                string n = asm?.GetName()?.Name;
                if (!string.IsNullOrEmpty(n)) names.Add(n);
            }
        }
        catch { }
        return names;
    }

    internal static bool CanContainManagedRef(Type t)
    {
        if (t == null) return false;
        if (CanContainRefCache.TryGetValue(t, out bool cached)) return cached;
        var visiting = new HashSet<Type>();
        bool sawCycle = false;
        bool result = CanContainManagedRefCore(t, visiting, ref sawCycle);
        // At root exit (visiting is empty), the entire reachable type graph from `t` has been
        // explored: even if an internal cycle existed (e.g., sealed recursive AST/key types with
        // only string/primitive leaves), `result == false` proves no external ref type is reachable.
        CanContainRefCache[t] = result;
        return result;
    }

    private static bool CanContainManagedRefCore(Type t, HashSet<Type> visiting, ref bool sawCycle)
    {
        if (t == null) return false;
        if (CanContainRefCache.TryGetValue(t, out bool cached)) return cached;

        if (t.IsPrimitive ||
            t.IsEnum ||
            t.IsPointer ||
            t == typeof(string) ||
            t == typeof(Enum) ||
            t == typeof(Type) ||
            typeof(MemberInfo).IsAssignableFrom(t) ||
            typeof(WeakReference).IsAssignableFrom(t) ||
            (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(WeakReference<>)) ||
            (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(ConditionalWeakTable<,>)) ||
            t.Name.StartsWith("ConditionalWeakTable", StringComparison.Ordinal))
        {
            CanContainRefCache[t] = false;
            return false;
        }

        if (!visiting.Add(t))
        {
            sawCycle = true;
            return false;
        }

        bool localCycle = false;
        bool result;
        try
        {
            if (t.IsArray)
            {
                result = CanContainManagedRefCore(t.GetElementType(), visiting, ref localCycle);
            }
            else if (t.IsGenericType && t.Namespace != null && t.Namespace.StartsWith("System.Collections", StringComparison.Ordinal))
            {
                var gArgs = t.GetGenericArguments();
                if (gArgs.Length == 0)
                {
                    result = true;
                }
                else
                {
                    result = false;
                    for (int i = 0; i < gArgs.Length; i++)
                    {
                        if (CanContainManagedRefCore(gArgs[i], visiting, ref localCycle))
                        {
                            result = true;
                            break;
                        }
                    }
                }
            }
            else if (t.IsValueType ||
                     (t.IsSealed &&
                      t != typeof(object) &&
                      !t.IsInterface &&
                      !typeof(UnityEngine.Object).IsAssignableFrom(t) &&
                      !typeof(Delegate).IsAssignableFrom(t) &&
                      !typeof(IEnumerable).IsAssignableFrom(t)))
            {
                result = false;
                const BindingFlags declaredInst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                for (Type walk = t; walk != null && walk != typeof(object) && walk != typeof(ValueType); walk = walk.BaseType)
                {
                    FieldInfo[] fields;
                    try
                    {
                        fields = walk.GetFields(declaredInst);
                    }
                    catch
                    {
                        result = true;
                        break;
                    }

                    for (int i = 0; i < fields.Length; i++)
                    {
                        Type ft;
                        try { ft = fields[i].FieldType; }
                        catch { result = true; break; }
                        if (CanContainManagedRefCore(ft, visiting, ref localCycle))
                        {
                            result = true;
                            break;
                        }
                    }
                    if (result) break;
                }
            }
            else
            {
                result = true;
            }
        }
        finally
        {
            visiting.Remove(t);
        }

        if (localCycle) sawCycle = true;
        if (!localCycle || result)
        {
            CanContainRefCache[t] = result;
        }
        return result;
    }

    private static bool ShouldSkipFieldType(Type ft)
    {
        if (ft == null) return true;
        if (!CanContainManagedRef(ft)) return true;
        if (typeof(ConfigEntryBase).IsAssignableFrom(ft)) return true;
        if (typeof(ManualLogSource).IsAssignableFrom(ft)) return true;
        if (typeof(Harmony).IsAssignableFrom(ft)) return true;
        if (typeof(HttpClient).IsAssignableFrom(ft)) return true;
        if (typeof(Shader).IsAssignableFrom(ft)) return true;
        if (typeof(Material).IsAssignableFrom(ft)) return true;
        if (typeof(Texture).IsAssignableFrom(ft)) return true;
        if (typeof(WeakReference).IsAssignableFrom(ft)) return true;
        if (ft.Name.StartsWith("ConditionalWeakTable", StringComparison.Ordinal)) return true;
        return false;
    }

    private static bool IsWrapperType(Type t)
    {
        if (t == null) return false;
        if (string.Equals(t.Namespace, "System", StringComparison.Ordinal))
        {
            string name = t.Name;
            if (name.StartsWith("Tuple`", StringComparison.Ordinal) ||
                name.StartsWith("ValueTuple`", StringComparison.Ordinal) ||
                name.StartsWith("Lazy`", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return t.DeclaringType != null && IsWrapperType(t.DeclaringType);
    }

    private static bool IsUnloadedOptionalInteropType(Type type, string selfAsmName, HashSet<string> loadedAsmNames)
    {
        string fullName = type.FullName ?? type.Name;
        if (string.IsNullOrEmpty(fullName)) return false;

        if (fullName.IndexOf("Fika", StringComparison.OrdinalIgnoreCase) >= 0 &&
            !HasLoadedAssemblyMatching(loadedAsmNames, "Fika", excludeAsm: null, excludeFramework: false))
        {
            return true;
        }

        bool hasEmf = ContainsIdentifierToken(fullName, "Emf") ||
                      fullName.IndexOf("EFTEffectManager", StringComparison.OrdinalIgnoreCase) >= 0;
        if (hasEmf &&
            !HasLoadedAssemblyMatching(loadedAsmNames, "EFTEffectManager", excludeAsm: null, excludeFramework: false) &&
            !HasLoadedAssemblyMatching(loadedAsmNames, "EffectManager", excludeAsm: null, excludeFramework: false) &&
            !HasLoadedAssemblyMatching(loadedAsmNames, "Emf", excludeAsm: null, excludeFramework: false))
        {
            return true;
        }

        if ((fullName.IndexOf("Interop", StringComparison.OrdinalIgnoreCase) >= 0 ||
             ContainsIdentifierToken(fullName, "Compat") ||
             ContainsIdentifierToken(fullName, "Compatibility") ||
             ContainsIdentifierToken(fullName, "Bridge") ||
             ContainsIdentifierToken(fullName, "Integration")) &&
            !MatchesAnyLoadedDependencyToken(fullName, selfAsmName, loadedAsmNames))
        {
            return true;
        }

        return false;
    }

    private static bool ContainsIdentifierToken(string text, string token)
    {
        int start = 0;
        while (start <= text.Length - token.Length)
        {
            int idx = text.IndexOf(token, start, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return false;

            bool leftOk = idx == 0 ||
                          !char.IsLetter(text[idx - 1]) ||
                          (char.IsUpper(text[idx]) && char.IsLower(text[idx - 1]));
            int end = idx + token.Length;
            bool rightOk = end == text.Length ||
                           !char.IsLetter(text[end]) ||
                           char.IsUpper(text[end]);
            if (leftOk && rightOk) return true;

            start = idx + 1;
        }
        return false;
    }

    private static bool MatchesAnyLoadedDependencyToken(string fullName, string selfAsmName, HashSet<string> loadedAsmNames)
    {
        string[] segments = fullName.Split(new[] { '.', '+', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < segments.Length; i++)
        {
            string seg = segments[i];
            if (seg.Length < 3) continue;

            string candidate = StripInteropSuffix(seg);
            if (candidate.Length < 3) continue;
            if (GenericInteropTokens.Contains(candidate)) continue;
            if (!string.IsNullOrEmpty(selfAsmName) &&
                (string.Equals(candidate, selfAsmName, StringComparison.OrdinalIgnoreCase) ||
                 selfAsmName.IndexOf(candidate, StringComparison.OrdinalIgnoreCase) >= 0))
            {
                continue;
            }

            if (HasLoadedAssemblyMatching(loadedAsmNames, candidate, excludeAsm: selfAsmName, excludeFramework: true))
            {
                return true;
            }
        }
        return false;
    }

    private static string StripInteropSuffix(string seg)
    {
        string[] suffixes = { "Interop", "Bridge", "Compatibility", "Compat", "Integration", "Helper" };
        string cur = seg;
        for (int i = 0; i < suffixes.Length; i++)
        {
            int idx = cur.IndexOf(suffixes[i], StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                cur = (cur.Substring(0, idx) + cur.Substring(idx + suffixes[i].Length)).Trim();
            }
        }
        return cur;
    }

    private static bool HasLoadedAssemblyMatching(HashSet<string> loadedAsmNames, string token, string excludeAsm, bool excludeFramework)
    {
        foreach (var asmName in loadedAsmNames)
        {
            if (excludeAsm != null && string.Equals(asmName, excludeAsm, StringComparison.OrdinalIgnoreCase)) continue;
            if (excludeFramework && (IsFrameworkAssembly(asmName) || string.Equals(asmName, "Assembly-CSharp", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            if (asmName.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
        }
        return false;
    }

    // --- Snapshots & Actions ---

    private object SnapshotLeaks(Dictionary<string, string> query)
    {
        bool inRaid = IsInRaid(out _);
        bool runNow = IsTruthy(query, "now");
        bool includeResources = IsTruthy(query, "resources");
        bool includeUninitialized = IsTruthy(query, "include_uninitialized");
        bool autoScanEnabled = TelemetryConfig.EnablePostRaidLeakScan != null && TelemetryConfig.EnablePostRaidLeakScan.Value;

        ResourceSnapshot currentResources = default;
        if (runNow)
        {
            bool clearAfter = !inRaid;
            _lastLeakScan = RunLeakScan("on_demand", clearAfterScan: clearAfter, out currentResources, includeUninitialized: includeUninitialized);
            if (!inRaid)
            {
                _postRaidScanDone = true;
                _raidEndedAt = -1f;
            }
        }
        else if (includeResources)
        {
            currentResources = CaptureResourceSnapshot();
        }

        object deltas = currentResources.HasValue
            ? ComputeResourceDeltas(_raidStartResources, currentResources)
            : null;

        if (inRaid && currentResources.HasValue && !_raidStartResources.HasValue)
        {
            _raidStartResources = currentResources;
        }

        return new
        {
            in_raid = inRaid,
            map = _currentRaidMap,
            auto_scan_enabled = autoScanEnabled,
            pending_post_raid_scan = autoScanEnabled && !inRaid && _raidEndedAt >= 0f && !_postRaidScanDone,
            tracked_count = _trackedTargets.Count,
            current_resources = currentResources.HasValue ? currentResources.ToDto() : null,
            raid_start_resources = _raidStartResources.HasValue ? _raidStartResources.ToDto() : null,
            resource_deltas = deltas,
            last_scan = _lastLeakScan
        };
    }

    private object SnapshotErrors(Dictionary<string, string> query)
    {
        object[] errors;
        object[] gcFlips;
        string[] gcFlipStacks;
        object[] loopReplacements;
        object[] fcSamples;
        long totalErrors;
        int droppedKeys;

        lock (_errorLock)
        {
            totalErrors = _totalErrors;
            droppedKeys = _droppedDistinctKeys;
            errors = _errors
                .OrderByDescending(kv => kv.Value.Count)
                .ThenByDescending(kv => kv.Value.LastQpc)
                .Select(kv => (object)new
                {
                    source = kv.Key.Source,
                    type_or_prefix = kv.Key.TypeOrPrefix,
                    top_mod_frame = kv.Key.TopModFrame,
                    attributed_assembly = kv.Value.AttributedAssembly,
                    harmony_patchers = kv.Value.ThrowingFramePatchers,
                    throwing_frame_patchers = kv.Value.ThrowingFramePatchers,
                    ancestor_dmd_patchers = FormatAncestorPatchers(kv.Value.AncestorDmdPatchers),
                    is_noise = kv.Value.IsNoise,
                    kills_coroutine = kv.Value.KillsCoroutine,
                    coroutine_method = kv.Value.CoroutineMethod,
                    count = kv.Value.Count,
                    first_frame = kv.Value.FirstFrame,
                    last_frame = kv.Value.LastFrame,
                    first_qpc = kv.Value.FirstQpc,
                    last_qpc = kv.Value.LastQpc,
                    sample_message = kv.Value.SampleMessage,
                    sample_stack = kv.Value.SampleStack
                })
                .ToArray();
            gcFlips = _gcFlips.ToArray();
            gcFlipStacks = _gcFlipStacks.ToArray();
            loopReplacements = _playerLoopReplacements.ToArray();
        }
        lock (_firstChanceLock)
        {
            fcSamples = _firstChanceSamples.ToArray();
        }

        return new
        {
            watchdogs_enabled = _watchdogsInstalled,
            total_errors = totalErrors,
            distinct_error_keys = errors.Length,
            dropped_distinct_keys = droppedKeys,
            first_chance_exception_total = Interlocked.Read(ref _firstChanceCount),
            first_chance_exception_rate_per_sec = Math.Round(_lastFirstChanceRate, 2),
            first_chance_samples = fcSamples,
            errors,
            gc_mode_flip_count = gcFlips.Length,
            gc_mode_flips = gcFlips,
            gc_flip_stacks = gcFlipStacks,
            player_loop_replacement_count = loopReplacements.Length,
            player_loop_replacements = loopReplacements
        };
    }

    private object ActionClearErrors(JObject body)
    {
        lock (_errorLock)
        {
            _errors.Clear();
            Array.Clear(_recentUnityErrorSigs, 0, _recentUnityErrorSigs.Length);
            _recentUnityErrorSigCursor = 0;
            Array.Clear(_recentNlogDefaultSigs, 0, _recentNlogDefaultSigs.Length);
            _recentNlogDefaultSigCursor = 0;
            _totalErrors = 0;
            Interlocked.Exchange(ref _realErrorsCount, 0L);
            _droppedDistinctKeys = 0;
            _gcFlips.Clear();
            _gcFlipStacks.Clear();
            _gcFlipStackIndex.Clear();
            _playerLoopReplacements.Clear();
        }
        lock (_firstChanceLock)
        {
            _firstChanceSamples.Clear();
        }
        return new { cleared = true };
    }

    // --- Stack & Resource Helpers ---

    private static int GetSafeFrameCount()
    {
        if (Thread.CurrentThread.ManagedThreadId == _mainThreadId)
        {
            try { return Time.frameCount; } catch { }
        }
        return _lastFrameCount;
    }

    private static ResourceSnapshot CaptureResourceSnapshot()
    {
        return new ResourceSnapshot
        {
            HasValue = true,
            RenderTextures = SafeCountResources<RenderTexture>(),
            Textures2D = SafeCountResources<Texture2D>(),
            Materials = SafeCountResources<Material>(),
            Meshes = SafeCountResources<Mesh>(),
            AudioClips = SafeCountResources<AudioClip>(),
            MonoUsedMb = Math.Round(Profiler.GetMonoUsedSizeLong() / (1024.0 * 1024.0), 2),
            MonoHeapMb = Math.Round(Profiler.GetMonoHeapSizeLong() / (1024.0 * 1024.0), 2)
        };
    }

    private static int SafeCountResources<T>() where T : UnityEngine.Object
    {
        try { return Resources.FindObjectsOfTypeAll<T>().Length; }
        catch { return -1; }
    }

    private static object ComputeResourceDeltas(ResourceSnapshot start, ResourceSnapshot current)
    {
        if (!start.HasValue || !current.HasValue) return null;
        return new
        {
            render_textures = current.RenderTextures - start.RenderTextures,
            textures_2d = current.Textures2D - start.Textures2D,
            materials = current.Materials - start.Materials,
            meshes = current.Meshes - start.Meshes,
            audio_clips = current.AudioClips - start.AudioClips,
            mono_used_mb = Math.Round(current.MonoUsedMb - start.MonoUsedMb, 2),
            mono_heap_mb = Math.Round(current.MonoHeapMb - start.MonoHeapMb, 2)
        };
    }

    private struct CallerInfo
    {
        public string AttributedAssembly;
        public string TopFrame;
        public string CompactStack;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static CallerInfo CaptureManagedCaller(bool skipOwnCheck, out bool isOwnCall)
    {
        isOwnCall = false;
        var trace = new StackTrace(2, false);
        int count = trace.FrameCount;

        string firstNonWrapperAsm = null;
        string firstNonWrapperFrame = null;
        string modAsm = null;
        string modFrame = null;
        var sb = new StringBuilder(384);
        int printed = 0;

        for (int i = 0; i < count; i++)
        {
            var m = trace.GetFrame(i)?.GetMethod();
            var t = m?.DeclaringType;
            if (t == null) continue;

            var asm = t.Assembly;
            string fn = t.FullName ?? t.Name;

            if (asm == HarmonyAssembly ||
                fn.StartsWith("HarmonyLib.", StringComparison.Ordinal) ||
                fn.StartsWith("MonoMod.", StringComparison.Ordinal) ||
                t == typeof(LeakWatchdogDomain) ||
                t == typeof(GarbageCollector) ||
                t == typeof(PlayerLoop))
            {
                continue;
            }

            if (skipOwnCheck && firstNonWrapperFrame == null && asm == OwnAssembly)
            {
                isOwnCall = true;
                return default;
            }

            string asmName = asm.GetName().Name;
            string cleanType = CompactGenericTypeName(fn);
            string frameName = $"{cleanType}.{m.Name}";

            if (firstNonWrapperFrame == null)
            {
                firstNonWrapperFrame = frameName;
                firstNonWrapperAsm = asmName;
            }

            if (modFrame == null && !IsFrameworkAssembly(asmName) && asm != OwnAssembly)
            {
                modFrame = frameName;
                modAsm = asmName;
            }

            if (printed < 10)
            {
                if (printed > 0) sb.Append(" <- ");
                sb.Append(frameName);
                printed++;
            }
        }

        return new CallerInfo
        {
            AttributedAssembly = modAsm ?? firstNonWrapperAsm ?? "(unknown)",
            TopFrame = modFrame ?? firstNonWrapperFrame ?? "(unknown)",
            CompactStack = sb.ToString()
        };
    }

    private static bool IsFrameworkAssembly(string asmName)
    {
        if (string.IsNullOrEmpty(asmName)) return true;
        return asmName.StartsWith("UnityEngine", StringComparison.Ordinal)
            || asmName.StartsWith("System", StringComparison.Ordinal)
            || string.Equals(asmName, "mscorlib", StringComparison.Ordinal)
            || string.Equals(asmName, "netstandard", StringComparison.Ordinal)
            || string.Equals(asmName, "0Harmony", StringComparison.Ordinal)
            || string.Equals(asmName, "BepInEx", StringComparison.Ordinal);
    }

    private static string ExtractErrorSignature(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "(empty)";
        int nl = message.IndexOfAny(CrLfChars);
        string firstLine = nl >= 0 ? message.Substring(0, nl).Trim() : message.Trim();
        return Truncate(firstLine, 96);
    }

    private static string CompactGenericTypeName(string fullName)
    {
        if (string.IsNullOrEmpty(fullName) || fullName.IndexOf("[[", StringComparison.Ordinal) < 0)
            return fullName;

        // Strip assembly-qualified generic arguments (e.g. `[[System.Boolean, mscorlib, Version=..., PublicKeyToken=...]]` -> `<Boolean>`).
        var sb = new StringBuilder(fullName.Length);
        int i = 0;
        while (i < fullName.Length)
        {
            if (i + 1 < fullName.Length && fullName[i] == '[' && fullName[i + 1] == '[')
            {
                int depth = 0;
                int start = i;
                while (i < fullName.Length)
                {
                    if (fullName[i] == '[') depth++;
                    else if (fullName[i] == ']')
                    {
                        depth--;
                        if (depth == 0) { i++; break; }
                    }
                    i++;
                }
                string inner = fullName.Substring(start + 2, Math.Max(0, i - start - 4));
                var args = new List<string>();
                int pos = 0;
                while (pos < inner.Length)
                {
                    int comma = inner.IndexOf(',', pos);
                    int close = inner.IndexOf("],[", pos, StringComparison.Ordinal);
                    string typeToken = comma >= 0 && (close < 0 || comma < close)
                        ? inner.Substring(pos, comma - pos).Trim()
                        : (close >= 0 ? inner.Substring(pos, close - pos).Trim() : inner.Substring(pos).Trim());
                    int lastDot = typeToken.LastIndexOf('.');
                    args.Add(lastDot >= 0 ? typeToken.Substring(lastDot + 1) : typeToken);
                    if (close < 0) break;
                    pos = close + 3;
                }
                sb.Append('<').Append(string.Join(",", args)).Append('>');
            }
            else
            {
                sb.Append(fullName[i]);
                i++;
            }
        }
        return sb.ToString();
    }

    internal static bool TryParseDmdFrame(string line, out string declType, out string methodName, out string normalized)
    {
        declType = null;
        methodName = null;
        normalized = null;
        if (string.IsNullOrEmpty(line)) return false;

        int dmdIdx = line.IndexOf("DMD<", StringComparison.Ordinal);
        if (dmdIdx < 0) return false;
        int depth = 1;
        int closeIdx = -1;
        for (int i = dmdIdx + 4; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\r' || c == '\n') break;
            if (c == '<') depth++;
            else if (c == '>')
            {
                depth--;
                if (depth == 0)
                {
                    closeIdx = i;
                    break;
                }
            }
        }
        if (closeIdx <= dmdIdx + 4) return false;

        string inside = line.Substring(dmdIdx + 4, closeIdx - (dmdIdx + 4)).Trim();
        int sep = inside.IndexOf("::", StringComparison.Ordinal);
        if (sep <= 0 || sep + 2 >= inside.Length) return false;

        declType = inside.Substring(0, sep).Trim();
        methodName = inside.Substring(sep + 2).Trim();
        normalized = $"DMD<{declType}::{methodName}>";
        return true;
    }

    internal sealed class AncestorDmdPatcher
    {
        public string Method;
        public int Depth;
        public string[] Owners;
    }

    private static object[] FormatAncestorPatchers(AncestorDmdPatcher[] list)
    {
        if (list == null || list.Length == 0) return null;
        var res = new object[list.Length];
        for (int i = 0; i < list.Length; i++)
        {
            res[i] = new
            {
                method = list[i].Method,
                depth = list[i].Depth,
                owners = list[i].Owners
            };
        }
        return res;
    }

    private static void ResolveHarmonyPatchersForStack(
        string topModFrame,
        string stack,
        out string[] throwingFramePatchers,
        out AncestorDmdPatcher[] ancestorDmdPatchers)
    {
        throwingFramePatchers = null;
        ancestorDmdPatchers = null;

        var candidates = new List<(string DeclType, string MethodName, string Normalized, int Depth)>();
        if (!string.IsNullOrEmpty(stack))
        {
            string[] lines = stack.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            int depth = 0;
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("at ", StringComparison.Ordinal)) line = line.Substring(3).Trim();

                if (TryParseDmdFrame(line, out string dDecl, out string dMethod, out string dNorm))
                {
                    if (IsLoggingWrapperFrame(dDecl)) continue;
                    candidates.Add((dDecl, dMethod, dNorm, depth));
                    depth++;
                    continue;
                }

                int paren = line.IndexOf('(');
                string head = paren > 0 ? line.Substring(0, paren).Trim() : line;
                if (head.Length == 0 || IsLoggingWrapperFrame(head)) continue;
                depth++;
            }
        }

        if (candidates.Count == 0 && TryParseDmdFrame(topModFrame, out string topDecl, out string topMethod, out string topNorm))
        {
            candidates.Add((topDecl, topMethod, topNorm, 0));
        }

        if (candidates.Count == 0) return;

        try
        {
            var patched = Harmony.GetAllPatchedMethods()?.ToList();
            if (patched == null || patched.Count == 0) return;

            var throwingOwners = new HashSet<string>(StringComparer.Ordinal);
            var ancestors = new List<AncestorDmdPatcher>();
            var seenAncestorMethods = new HashSet<string>(StringComparer.Ordinal);

            foreach (var cand in candidates)
            {
                var owners = new HashSet<string>(StringComparer.Ordinal);
                for (int pi = 0; pi < patched.Count; pi++)
                {
                    var m = patched[pi];
                    if (m == null || !string.Equals(m.Name, cand.MethodName, StringComparison.Ordinal)) continue;
                    string mDecl = m.DeclaringType?.FullName ?? m.DeclaringType?.Name;
                    if (string.IsNullOrEmpty(mDecl)) continue;
                    if (!string.Equals(mDecl, cand.DeclType, StringComparison.Ordinal) &&
                        !mDecl.EndsWith("." + cand.DeclType, StringComparison.Ordinal) &&
                        !mDecl.EndsWith("+" + cand.DeclType, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var pInfo = Harmony.GetPatchInfo(m);
                    if (pInfo?.Owners == null) continue;
                    foreach (var o in pInfo.Owners)
                    {
                        if (!string.IsNullOrEmpty(o)) owners.Add(o);
                    }
                }

                if (owners.Count == 0) continue;

                if (cand.Depth <= 1)
                {
                    foreach (var o in owners) throwingOwners.Add(o);
                }
                else if (seenAncestorMethods.Add(cand.Normalized))
                {
                    ancestors.Add(new AncestorDmdPatcher
                    {
                        Method = cand.Normalized,
                        Depth = cand.Depth,
                        Owners = owners.OrderBy(o => o, StringComparer.Ordinal).ToArray()
                    });
                }
            }

            if (throwingOwners.Count > 0)
                throwingFramePatchers = throwingOwners.OrderBy(o => o, StringComparer.Ordinal).ToArray();
            if (ancestors.Count > 0)
                ancestorDmdPatchers = ancestors.ToArray();
        }
        catch { }
    }

    private static bool IsLoggingWrapperFrame(string head)
    {
        return head.StartsWith("UnityEngine.Debug", StringComparison.Ordinal)
            || head.StartsWith("UnityEngine.Logger", StringComparison.Ordinal)
            || head.StartsWith("UnityEngine.DebugLogHandler", StringComparison.Ordinal)
            || head.StartsWith("BepInEx.", StringComparison.Ordinal)
            || head.StartsWith("OdtTelemetry.", StringComparison.Ordinal)
            || head.StartsWith("System.", StringComparison.Ordinal);
    }

    private static string ExtractTopFrameFromText(string stackTrace)
    {
        if (string.IsNullOrWhiteSpace(stackTrace)) return "(no-stack)";

        string fallbackFrame = null;
        string[] lines = stackTrace.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("at ", StringComparison.Ordinal)) line = line.Substring(3).Trim();

            if (TryParseDmdFrame(line, out string dmdDecl, out _, out string dmdNorm))
            {
                if (fallbackFrame == null) fallbackFrame = dmdNorm;
                if (IsLoggingWrapperFrame(dmdDecl)) continue;
                return Truncate(dmdNorm, 160);
            }

            if (line.StartsWith("(wrapper ", StringComparison.Ordinal))
            {
                int closeParen = line.IndexOf(')');
                if (closeParen > 0 && closeParen + 1 < line.Length)
                {
                    line = line.Substring(closeParen + 1).Trim();
                }
            }

            int paren = line.IndexOf('(');
            string head = paren > 0 ? line.Substring(0, paren).Trim() : line;
            if (head.Length == 0) continue;

            if (fallbackFrame == null) fallbackFrame = head;

            if (IsLoggingWrapperFrame(head))
            {
                continue;
            }

            return Truncate(head, 160);
        }

        if (fallbackFrame != null)
        {
            return Truncate(fallbackFrame, 160);
        }

        return "(no-stack)";
    }

    private static string ComputeAttributedAssembly(string source, string topModFrame, string fallbackAttributedAsm, out bool matchedPluginNamespace)
    {
        matchedPluginNamespace = false;
        if (!string.IsNullOrEmpty(topModFrame) &&
            topModFrame != "(no-stack)" &&
            topModFrame != "(bepinex-log)" &&
            topModFrame != "(nlog)")
        {
            string guessed = GuessAssemblyFromFrame(topModFrame, out matchedPluginNamespace);
            if (!string.IsNullOrEmpty(guessed) && guessed != "(unknown)")
            {
                return guessed;
            }
        }
        if (string.IsNullOrEmpty(fallbackAttributedAsm) &&
            !string.IsNullOrEmpty(source) &&
            source.StartsWith("unity:", StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrEmpty(topModFrame) || topModFrame == "(no-stack)"))
        {
            return "UnityEngine (native)";
        }
        return string.IsNullOrEmpty(fallbackAttributedAsm) ? "(unknown)" : fallbackAttributedAsm;
    }

    private static void RefreshPluginNamespaceTable()
    {
        try
        {
            var infos = Chainloader.PluginInfos;
            if (infos == null) return;
            int count = infos.Count;
            var entries = new List<(string Namespace, string AssemblyName)>(count);
            foreach (var info in infos.Values)
            {
                var inst = info?.Instance;
                var pt = inst != null ? inst.GetType() : null;
                if (pt == null) continue;
                string pNs = pt.Namespace;
                if (string.IsNullOrEmpty(pNs)) continue;
                string asmName = pt.Assembly?.GetName()?.Name;
                if (string.IsNullOrEmpty(asmName)) continue;
                entries.Add((pNs, asmName));
            }
            entries.Sort((a, b) => b.Namespace.Length.CompareTo(a.Namespace.Length));
            _pluginNamespaceTable = entries.ToArray();
            _pluginNamespaceTableCount = count;
        }
        catch { }
    }

    private static string GuessAssemblyFromFrame(string frameHead, out bool matchedPluginNamespace)
    {
        matchedPluginNamespace = false;
        if (string.IsNullOrEmpty(frameHead)) return "(unknown)";
        if (TryParseDmdFrame(frameHead, out string dmdDecl, out _, out _))
        {
            frameHead = dmdDecl;
        }
        if (frameHead.StartsWith("UnityEngine.", StringComparison.Ordinal)) return "UnityEngine";
        if (frameHead.StartsWith("EFT.", StringComparison.Ordinal)) return "Assembly-CSharp";

        int colon = frameHead.IndexOf(':');
        string typePart = colon > 0 ? frameHead.Substring(0, colon) : frameHead;
        int dot = typePart.IndexOf('.');
        string rootNs = dot > 0 ? typePart.Substring(0, dot) : typePart;

        var table = _pluginNamespaceTable;
        if (table.Length == 0 && _startupComplete && Thread.CurrentThread.ManagedThreadId == _mainThreadId)
        {
            RefreshPluginNamespaceTable();
            table = _pluginNamespaceTable;
        }

        for (int i = 0; i < table.Length; i++)
        {
            string pNs = table[i].Namespace;
            if (string.Equals(pNs, rootNs, StringComparison.OrdinalIgnoreCase) ||
                typePart.StartsWith(pNs + ".", StringComparison.OrdinalIgnoreCase))
            {
                matchedPluginNamespace = true;
                return table[i].AssemblyName;
            }
        }

        return string.IsNullOrEmpty(rootNs) ? "Assembly-CSharp" : rootNs;
    }

    private static string Truncate(string text, int maxLen)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLen) return text ?? string.Empty;
        return text.Substring(0, maxLen) + "...";
    }

    internal static string TruncateStackHeadTail(string stack, int maxLen)
    {
        if (string.IsNullOrEmpty(stack)) return string.Empty;
        if (stack.Length <= maxLen) return stack;

        string[] lines = stack.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length > 16)
        {
            var sb = new StringBuilder(Math.Min(maxLen, stack.Length));
            for (int i = 0; i < 10; i++)
            {
                if (i > 0) sb.Append('\n');
                sb.Append(lines[i]);
            }
            sb.Append("\n  ... (").Append(lines.Length - 16).Append(" frames omitted) ...");
            for (int i = lines.Length - 6; i < lines.Length; i++)
            {
                sb.Append('\n').Append(lines[i]);
            }
            string combined = sb.ToString();
            if (combined.Length <= maxLen) return combined;
            // Preserve tail even when lines are very long
            int headBudget = (int)(maxLen * 0.65);
            int tailBudget = Math.Max(128, maxLen - headBudget - 24);
            return combined.Substring(0, Math.Min(headBudget, combined.Length))
                + "\n  ... (truncated) ...\n"
                + combined.Substring(Math.Max(0, combined.Length - tailBudget));
        }

        int hb = (int)(maxLen * 0.65);
        int tb = Math.Max(128, maxLen - hb - 24);
        return stack.Substring(0, Math.Min(hb, stack.Length))
            + "\n  ... (truncated) ...\n"
            + stack.Substring(Math.Max(0, stack.Length - tb));
    }

    private static bool IsTruthy(Dictionary<string, string> query, string key)
    {
        if (query == null || !query.TryGetValue(key, out string val) || string.IsNullOrEmpty(val)) return false;
        return string.Equals(val, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(val, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(val, "yes", StringComparison.OrdinalIgnoreCase);
    }

    // --- Helper Types ---

    private sealed class TelemetryNLogTarget : NLog.Targets.Target
    {
        private readonly LeakWatchdogDomain _owner;

        public TelemetryNLogTarget(LeakWatchdogDomain owner)
        {
            _owner = owner;
        }

        protected override void Write(NLog.LogEventInfo logEvent)
        {
            try { _owner.OnNLogEvent(logEvent); }
            catch { }
        }
    }

    private sealed class TelemetryLogListener : ILogListener
    {
        private readonly LeakWatchdogDomain _owner;

        public TelemetryLogListener(LeakWatchdogDomain owner)
        {
            _owner = owner;
        }

        public void LogEvent(object sender, LogEventArgs eventArgs)
        {
            try { _owner.OnBepInExLogEvent(eventArgs); }
            catch { }
        }

        public void Dispose()
        {
        }
    }

    private readonly struct ErrorKey : IEquatable<ErrorKey>
    {
        public readonly string Source;
        public readonly string TypeOrPrefix;
        public readonly string TopModFrame;

        public ErrorKey(string source, string typeOrPrefix, string topModFrame)
        {
            Source = source ?? string.Empty;
            TypeOrPrefix = typeOrPrefix ?? string.Empty;
            TopModFrame = topModFrame ?? string.Empty;
        }

        public bool Equals(ErrorKey other)
            => string.Equals(Source, other.Source, StringComparison.Ordinal)
            && string.Equals(TypeOrPrefix, other.TypeOrPrefix, StringComparison.Ordinal)
            && string.Equals(TopModFrame, other.TopModFrame, StringComparison.Ordinal);

        public override bool Equals(object obj) => obj is ErrorKey other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int h = 17;
                h = h * 31 + StringComparer.Ordinal.GetHashCode(Source);
                h = h * 31 + StringComparer.Ordinal.GetHashCode(TypeOrPrefix);
                h = h * 31 + StringComparer.Ordinal.GetHashCode(TopModFrame);
                return h;
            }
        }
    }

    private sealed class ErrorBucket
    {
        public long Count;
        public int FirstFrame;
        public int LastFrame;
        public long FirstQpc;
        public long LastQpc;
        public long LastEmitQpc;
        public string SampleMessage;
        public string SampleStack;
        public string AttributedAssembly;
        public string[] ThrowingFramePatchers;
        public AncestorDmdPatcher[] AncestorDmdPatchers;
        public bool IsNoise;
        public bool KillsCoroutine;
        public string CoroutineMethod;
    }

    private readonly struct TrackedRef
    {
        public readonly WeakReference Ref;
        public readonly string Kind;

        public TrackedRef(WeakReference r, string kind)
        {
            Ref = r;
            Kind = kind;
        }
    }

    private struct ResourceSnapshot
    {
        public bool HasValue;
        public int RenderTextures;
        public int Textures2D;
        public int Materials;
        public int Meshes;
        public int AudioClips;
        public double MonoUsedMb;
        public double MonoHeapMb;

        public object ToDto() => new
        {
            render_textures = RenderTextures,
            textures_2d = Textures2D,
            materials = Materials,
            meshes = Meshes,
            audio_clips = AudioClips,
            mono_used_mb = MonoUsedMb,
            mono_heap_mb = MonoHeapMb
        };
    }

    private sealed class ReferenceComparer : IEqualityComparer<object>
    {
        internal static readonly ReferenceComparer Instance = new();
        bool IEqualityComparer<object>.Equals(object x, object y) => ReferenceEquals(x, y);
        public int GetHashCode(object o) => RuntimeHelpers.GetHashCode(o);
    }
}
