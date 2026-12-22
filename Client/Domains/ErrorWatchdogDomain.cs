using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Logging;
using Newtonsoft.Json.Linq;
using OdtTelemetry.Config;
using OdtTelemetry.Core;
using UnityEngine;
using UnityEngine.Scripting;

namespace OdtTelemetry.Domains;

// Lightweight passive error, exception, and GCMode watchdog for SPT 5.0 IL2CPP + CoreCLR .NET 10.
// Captures Unity log errors/exceptions, BepInEx Error/Fatal log lines, FirstChanceException rate + samples,
// unobserved Task exceptions, and passive 2 Hz GarbageCollector.GCMode changes (never hooks stripped Unity events).
internal sealed class ErrorWatchdogDomain : ITelemetryDomain
{
    private const int MaxErrorKeys = 512;
    private const int MaxGcFlips = 100;
    private const int MaxFirstChanceSamples = 16;

    private static ErrorWatchdogDomain _instance;
    private static volatile int _lastFrameCount;

    [ThreadStatic] private static bool _inLogHook;
    [ThreadStatic] private static bool _inFirstChance;

    private readonly object _errorLock = new();
    private readonly object _firstChanceLock = new();
    private readonly Dictionary<string, ErrorBucket> _errors = new(StringComparer.Ordinal);
    private readonly List<object> _gcFlips = new();
    private readonly List<object> _firstChanceSamples = new();

    private long _totalErrors;
    private long _realErrorsCount;
    private int _droppedDistinctKeys;

    private long _firstChanceCount;
    private long _prevFirstChanceCount;
    private float _prevFirstChanceTickAt = -1f;
    private float _lastFirstChanceRate;
    private float _lastFirstChanceSampleAt = -10f;
    private int _firstChanceSampleArmed;

    private bool _installed;
    private Action<string, string, LogType> _unityLogCallback;
    private TelemetryLogListener _logListener;
    private GarbageCollector.Mode _lastGcMode = GarbageCollector.Mode.Enabled;

    internal static long RealErrorsTotal => _instance != null ? Interlocked.Read(ref _instance._realErrorsCount) : 0L;

    public string Name => "watchdogs";

    public void Register(TelemetryRegistry registry)
    {
        _instance = this;
        try { _lastFrameCount = Time.frameCount; } catch { }

        registry.RegisterSnapshot("errors", SnapshotErrors);
        registry.RegisterAction("watchdogs", "clear_errors", ActionClearErrors);

        if (TelemetryConfig.EnablePassiveWatchdogs == null || TelemetryConfig.EnablePassiveWatchdogs.Value)
        {
            Install();
        }
    }

    public void OnTick2Hz(ref WorldScalars scalars)
    {
        _lastFrameCount = Time.frameCount;

        // FirstChanceException rate calculation (zero alloc on steady state).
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

        // Passive GarbageCollector.GCMode polling (avoids stripped GarbageCollector.add_GCModeChanged in IL2CPP).
        try
        {
            var curMode = GarbageCollector.GCMode;
            if (curMode != _lastGcMode)
            {
                var prevMode = _lastGcMode;
                _lastGcMode = curMode;
                lock (_errorLock)
                {
                    if (_gcFlips.Count < MaxGcFlips)
                    {
                        _gcFlips.Add(new
                        {
                            utc = DateTime.UtcNow.ToString("O"),
                            frame = _lastFrameCount,
                            from = prevMode.ToString(),
                            to = curMode.ToString()
                        });
                    }
                }
                EventBus.Emit("gc_mode_flip", "watchdogs", new { from = prevMode.ToString(), to = curMode.ToString() }, _lastFrameCount, mirrorEtw: true);
            }
        }
        catch { }
    }

    public void OnShutdown()
    {
        Uninstall();
        if (ReferenceEquals(_instance, this)) _instance = null;
    }

    private void Install()
    {
        if (_installed) return;
        _installed = true;

        try
        {
            _unityLogCallback = OnUnityLogMessage;
            Application.logMessageReceivedThreaded += _unityLogCallback;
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
            _lastGcMode = GarbageCollector.GCMode;
        }
        catch { }

        try { TaskScheduler.UnobservedTaskException += OnUnobservedTaskException; } catch { }
        try { AppDomain.CurrentDomain.UnhandledException += OnAppDomainUnhandledException; } catch { }
        try { AppDomain.CurrentDomain.FirstChanceException += OnFirstChanceException; } catch { }
    }

    private void Uninstall()
    {
        if (!_installed) return;
        _installed = false;

        try
        {
            if (_unityLogCallback != null)
            {
                Application.logMessageReceivedThreaded -= _unityLogCallback;
                _unityLogCallback = null;
            }
        }
        catch { }

        try
        {
            if (_logListener != null)
            {
                BepInEx.Logging.Logger.Listeners.Remove(_logListener);
                _logListener.Dispose();
                _logListener = null;
            }
        }
        catch { }

        try { TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException; } catch { }
        try { AppDomain.CurrentDomain.UnhandledException -= OnAppDomainUnhandledException; } catch { }
        try { AppDomain.CurrentDomain.FirstChanceException -= OnFirstChanceException; } catch { }
    }

    private void OnUnityLogMessage(string condition, string stackTrace, LogType type)
    {
        if (type != LogType.Error && type != LogType.Exception && type != LogType.Assert) return;
        if (_inLogHook) return;
        _inLogHook = true;
        try
        {
            RecordError("unity", type.ToString(), condition, stackTrace);
        }
        finally
        {
            _inLogHook = false;
        }
    }

    private void OnBepInExLog(LogEventArgs args)
    {
        if (args == null) return;
        if ((args.Level & (LogLevel.Error | LogLevel.Fatal)) == 0) return;
        if (_inLogHook) return;
        _inLogHook = true;
        try
        {
            string src = args.Source?.SourceName ?? "BepInEx";
            string msg = args.Data?.ToString() ?? string.Empty;
            if (string.IsNullOrEmpty(msg)) return;
            RecordError($"bepinex:{src}", args.Level.ToString(), msg, null);
        }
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
            var inner = e.Exception.InnerException ?? e.Exception;
            RecordError("task_unobserved", inner.GetType().FullName, inner.Message, inner.StackTrace);
        }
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
            if (e?.ExceptionObject is Exception ex)
                RecordError("appdomain_unhandled", ex.GetType().FullName, ex.Message, ex.StackTrace);
            else
                RecordError("appdomain_unhandled", "NonException", e?.ExceptionObject?.ToString() ?? "unknown", null);
        }
        finally
        {
            _inLogHook = false;
        }
    }

    private void OnFirstChanceException(object sender, FirstChanceExceptionEventArgs e)
    {
        Interlocked.Increment(ref _firstChanceCount);
        if (Volatile.Read(ref _firstChanceSampleArmed) == 0) return;
        if (_inFirstChance) return;
        if (Interlocked.Exchange(ref _firstChanceSampleArmed, 0) != 1) return;

        _inFirstChance = true;
        try
        {
            var ex = e?.Exception;
            if (ex == null) return;
            string msg = ex.Message ?? string.Empty;
            if (msg.Length > 200) msg = msg.Substring(0, 200);
            lock (_firstChanceLock)
            {
                if (_firstChanceSamples.Count >= MaxFirstChanceSamples)
                {
                    _firstChanceSamples.RemoveAt(0);
                }
                _firstChanceSamples.Add(new
                {
                    utc = DateTime.UtcNow.ToString("O"),
                    frame = _lastFrameCount,
                    type = ex.GetType().FullName,
                    message = msg,
                    rate_per_sec = Math.Round(_lastFirstChanceRate, 1)
                });
            }
        }
        catch { }
        finally
        {
            _inFirstChance = false;
        }
    }

    private void RecordError(string source, string kind, string message, string stackTrace)
    {
        string firstLine = ExtractFirstLine(message);
        string prefix = firstLine.Length > 120 ? firstLine.Substring(0, 120) : firstLine;
        string key = $"{source}|{kind}|{prefix}";

        string topFrame = ExtractFirstStackLine(stackTrace);
        string attributedAsm = GuessAttributedAssembly(source, stackTrace);
        bool isNoise = IsLikelyNoise(firstLine);
        int frame = _lastFrameCount;

        Interlocked.Increment(ref _totalErrors);
        if (!isNoise) Interlocked.Increment(ref _realErrorsCount);

        lock (_errorLock)
        {
            if (_errors.TryGetValue(key, out var bucket))
            {
                bucket.Count++;
                bucket.LastFrame = frame;
                bucket.LastUtc = DateTime.UtcNow.ToString("O");
            }
            else if (_errors.Count < MaxErrorKeys)
            {
                string sampleStack = stackTrace ?? string.Empty;
                if (sampleStack.Length > 2048) sampleStack = sampleStack.Substring(0, 2048);
                _errors[key] = new ErrorBucket
                {
                    Source = source,
                    TypeOrPrefix = string.IsNullOrEmpty(prefix) ? kind : prefix,
                    SampleMessage = firstLine.Length > 512 ? firstLine.Substring(0, 512) : firstLine,
                    SampleStack = sampleStack,
                    TopModFrame = topFrame,
                    AttributedAssembly = attributedAsm,
                    IsNoise = isNoise,
                    Count = 1,
                    FirstFrame = frame,
                    LastFrame = frame,
                    FirstUtc = DateTime.UtcNow.ToString("O"),
                    LastUtc = DateTime.UtcNow.ToString("O")
                };
            }
            else
            {
                _droppedDistinctKeys++;
            }
        }

        try
        {
            if (!isNoise)
            {
                HangWatchdog.AppendBlackBoxLog(QpcClock.Now(), frame, $"[{source}] {prefix}");
            }
        }
        catch { }
    }

    private object SnapshotErrors(Dictionary<string, string> query)
    {
        List<object> rows;
        List<object> gcFlipsCopy;
        int dropped;
        lock (_errorLock)
        {
            rows = _errors.Values
                .OrderBy(b => b.IsNoise)
                .ThenByDescending(b => b.Count)
                .Select(b => (object)new
                {
                    source = b.Source,
                    type_or_prefix = b.TypeOrPrefix,
                    sample_message = b.SampleMessage,
                    sample_stack = b.SampleStack,
                    top_mod_frame = b.TopModFrame,
                    attributed_assembly = b.AttributedAssembly,
                    is_noise = b.IsNoise,
                    kills_coroutine = false,
                    count = b.Count,
                    first_frame = b.FirstFrame,
                    last_frame = b.LastFrame,
                    first_utc = b.FirstUtc,
                    last_utc = b.LastUtc
                })
                .ToList();
            gcFlipsCopy = new List<object>(_gcFlips);
            dropped = _droppedDistinctKeys;
        }

        List<object> fcSamples;
        lock (_firstChanceLock)
        {
            fcSamples = new List<object>(_firstChanceSamples);
        }

        return new
        {
            total_errors = Interlocked.Read(ref _totalErrors),
            real_errors = Interlocked.Read(ref _realErrorsCount),
            distinct_error_keys = rows.Count,
            dropped_distinct_keys = dropped,
            gc_mode_flip_count = gcFlipsCopy.Count,
            gc_mode_flips = gcFlipsCopy,
            player_loop_replacement_count = 0,
            first_chance_exception_count = Interlocked.Read(ref _firstChanceCount),
            first_chance_exception_rate_per_sec = Math.Round(_lastFirstChanceRate, 2),
            first_chance_samples = fcSamples,
            errors = rows
        };
    }

    private object ActionClearErrors(JObject body)
    {
        lock (_errorLock)
        {
            _errors.Clear();
            _gcFlips.Clear();
            _droppedDistinctKeys = 0;
        }
        lock (_firstChanceLock)
        {
            _firstChanceSamples.Clear();
        }
        Interlocked.Exchange(ref _totalErrors, 0);
        Interlocked.Exchange(ref _realErrorsCount, 0);
        return new { cleared = true };
    }

    private static string ExtractFirstLine(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        int nl = text.IndexOfAny(new[] { '\r', '\n' });
        return (nl >= 0 ? text.Substring(0, nl) : text).Trim();
    }

    private static string ExtractFirstStackLine(string stack)
    {
        if (string.IsNullOrWhiteSpace(stack)) return string.Empty;
        string[] lines = stack.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < lines.Length; i++)
        {
            string l = lines[i].Trim();
            if (l.Length == 0) continue;
            if (l.StartsWith("UnityEngine.Debug:", StringComparison.Ordinal)) continue;
            return l.Length > 200 ? l.Substring(0, 200) : l;
        }
        return string.Empty;
    }

    private static string GuessAttributedAssembly(string source, string stackTrace)
    {
        if (!string.IsNullOrEmpty(source) && source.StartsWith("bepinex:", StringComparison.Ordinal))
        {
            string plug = source.Substring("bepinex:".Length);
            if (!string.IsNullOrEmpty(plug)) return plug;
        }
        return "game";
    }

    private static bool IsLikelyNoise(string firstLine)
    {
        if (string.IsNullOrEmpty(firstLine)) return false;
        return firstLine.IndexOf("The referenced script on this Behaviour", StringComparison.OrdinalIgnoreCase) >= 0
            || firstLine.IndexOf("Shader is not supported on this GPU", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private sealed class ErrorBucket
    {
        public string Source;
        public string TypeOrPrefix;
        public string SampleMessage;
        public string SampleStack;
        public string TopModFrame;
        public string AttributedAssembly;
        public bool IsNoise;
        public long Count;
        public int FirstFrame;
        public int LastFrame;
        public string FirstUtc;
        public string LastUtc;
    }

    private sealed class TelemetryLogListener : ILogListener
    {
        private readonly ErrorWatchdogDomain _owner;

        public TelemetryLogListener(ErrorWatchdogDomain owner)
        {
            _owner = owner;
        }

        public LogLevel LogLevelFilter => LogLevel.Error | LogLevel.Fatal;

        public void LogEvent(object sender, LogEventArgs eventArgs)
        {
            _owner.OnBepInExLog(eventArgs);
        }

        public void Dispose()
        {
        }
    }
}
