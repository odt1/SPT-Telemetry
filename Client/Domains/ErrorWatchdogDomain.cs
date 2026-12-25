using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using OdtTelemetry.Config;
using OdtTelemetry.Core;
using OdtTelemetry.Shared.Analysis;
using UnityEngine;
using UnityEngine.Scripting;

namespace OdtTelemetry.Domains;

// Passive error, exception, Harmony-blamed stack attribution, COROUTINE_KILLED, and GCMode watchdog
// for SPT 5.0 IL2CPP + CoreCLR .NET 10.
// Captures Unity log errors/exceptions, BepInEx Error/Fatal log lines, FirstChanceException rate + samples,
// unobserved Task exceptions, and passive 2 Hz GarbageCollector.GCMode changes (never hooks stripped Unity events).
internal sealed class ErrorWatchdogDomain : ITelemetryDomain
{
    private const int MaxErrorKeys = 512;
    private const int MaxGcFlips = 100;
    private const int MaxFirstChanceSamples = 16;
    private const int MaxPendingRawErrors = 256;

    private readonly struct PendingRawError
    {
        public readonly string Source;
        public readonly string Kind;
        public readonly string Message;
        public readonly string StackTrace;
        public readonly int Frame;
        public readonly long Qpc;

        public PendingRawError(string source, string kind, string message, string stackTrace, int frame, long qpc)
        {
            Source = source;
            Kind = kind;
            Message = message;
            StackTrace = stackTrace;
            Frame = frame;
            Qpc = qpc;
        }
    }

    private static readonly Regex StackFrameTypeRegex = new(
        @"(?:at\s+|DMD<)?(?<type>[A-Za-z_][A-Za-z0-9_.+`]*)(?:\:\:|\.)(?<method>[A-Za-z_<>0-9|`$]+)\s*(?:\(|>|\[|$)",
        RegexOptions.Compiled);

    private static ErrorWatchdogDomain _instance;
    private static volatile int _lastFrameCount;

    [ThreadStatic] private static bool _inLogHook;
    [ThreadStatic] private static bool _inFirstChance;

    private readonly object _errorLock = new();
    private readonly object _firstChanceLock = new();
    private readonly ConcurrentQueue<PendingRawError> _pendingRawErrors = new();
    private int _pendingRawCount;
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

    // Cached namespace/type -> ModOwnerInfo index built lazily from loaded CoreCLR plugin assemblies
    private readonly object _typeMapLock = new();
    private Dictionary<string, ModOwnerInfo> _pluginTypeOwners;
    private int _pluginCountAtTypeMapBuild = -1;
    private Dictionary<string, string[]> _harmonyPatchedOwners;
    private long _harmonyCacheBuiltTick;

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

        // Process queued raw errors from Unity/BepInEx/worker callbacks safely on MainThread.
        DrainPendingRawErrors();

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

        try { _lastGcMode = GarbageCollector.GCMode; } catch { }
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

    private void EnqueueRawError(string source, string kind, string message, string stackTrace, bool writeBlackBoxImmediately = false)
    {
        int frame = _lastFrameCount;
        long qpc = QpcClock.Now();
        string firstLine = ExtractFirstLine(message);
        bool isNoise = DiagHeuristics.IsBenignErrorNoise(source, firstLine);

        Interlocked.Increment(ref _totalErrors);
        if (!isNoise)
        {
            Interlocked.Increment(ref _realErrorsCount);
            if (writeBlackBoxImmediately)
            {
                try
                {
                    string prefix = firstLine.Length > 120 ? firstLine.Substring(0, 120) : firstLine;
                    HangWatchdog.AppendBlackBoxLog(qpc, frame, $"[{source}] {prefix}");
                }
                catch { }
            }
        }

        if (Interlocked.Increment(ref _pendingRawCount) <= MaxPendingRawErrors)
        {
            _pendingRawErrors.Enqueue(new PendingRawError(source, kind, message, stackTrace, frame, qpc));
        }
        else
        {
            Interlocked.Decrement(ref _pendingRawCount);
        }
    }

    private void DrainPendingRawErrors()
    {
        int processed = 0;
        while (processed < MaxPendingRawErrors && _pendingRawErrors.TryDequeue(out var raw))
        {
            Interlocked.Decrement(ref _pendingRawCount);
            processed++;
            try
            {
                ProcessQueuedError(raw.Source, raw.Kind, raw.Message, raw.StackTrace, raw.Frame, raw.Qpc);
            }
            catch { }
        }
    }

    private void OnUnityLogMessage(string condition, string stackTrace, LogType type)
    {
        if (type != LogType.Error && type != LogType.Exception && type != LogType.Assert) return;
        if (_inLogHook) return;
        _inLogHook = true;
        try { EnqueueRawError("unity", type.ToString(), condition, stackTrace); }
        finally { _inLogHook = false; }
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
            EnqueueRawError($"bepinex:{src}", args.Level.ToString(), msg, null);
        }
        finally { _inLogHook = false; }
    }

    private void OnUnobservedTaskException(object sender, UnobservedTaskExceptionEventArgs e)
    {
        if (_inLogHook || e?.Exception == null) return;
        _inLogHook = true;
        try
        {
            var inner = e.Exception.InnerException ?? e.Exception;
            EnqueueRawError("task_unobserved", inner.GetType().FullName, inner.Message, inner.StackTrace);
        }
        finally { _inLogHook = false; }
    }

    private void OnAppDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (_inLogHook) return;
        _inLogHook = true;
        try
        {
            // Keep fatal unhandled-exception path lock-light: write blackbox breadcrumb immediately and
            // enqueue without running AppDomain/Harmony reflection on the dying thread.
            if (e?.ExceptionObject is Exception ex)
                EnqueueRawError("appdomain_unhandled", ex.GetType().FullName, ex.Message, ex.StackTrace, writeBlackBoxImmediately: true);
            else
                EnqueueRawError("appdomain_unhandled", "NonException", e?.ExceptionObject?.ToString() ?? "unknown", null, writeBlackBoxImmediately: true);
        }
        finally { _inLogHook = false; }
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
                    _firstChanceSamples.RemoveAt(0);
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
        finally { _inFirstChance = false; }
    }

    private void ProcessQueuedError(string source, string kind, string message, string stackTrace, int frame, long qpc)
    {
        string firstLine = ExtractFirstLine(message);
        string prefix = firstLine.Length > 120 ? firstLine.Substring(0, 120) : firstLine;
        string key = $"{source}|{kind}|{prefix}";

        bool isNoise = DiagHeuristics.IsBenignErrorNoise(source, firstLine);

        bool shouldEmitEvent = false;
        long countAfter = 1;
        ErrorBucket createdOrUpdated = null;
        bool needNewBucket = false;

        lock (_errorLock)
        {
            if (_errors.TryGetValue(key, out var bucket))
            {
                bucket.Count++;
                bucket.LastFrame = frame;
                bucket.LastUtc = DateTime.UtcNow.ToString("O");
                countAfter = bucket.Count;
                createdOrUpdated = bucket;
                if (!isNoise && (countAfter == 10 || countAfter == 100 || countAfter == 1000))
                {
                    shouldEmitEvent = true;
                }
            }
            else if (_errors.Count < MaxErrorKeys)
            {
                needNewBucket = true;
            }
            else
            {
                _droppedDistinctKeys++;
            }
        }

        if (needNewBucket)
        {
            // Compute stack attribution and Harmony/plugin caches OUTSIDE _errorLock so threaded
            // Unity log callbacks never block main-thread OnTick2Hz or concurrent log listeners.
            string sampleStack = stackTrace ?? string.Empty;
            if (sampleStack.Length > 2048) sampleStack = sampleStack.Substring(0, 2048);

            bool killsCoro = DiagHeuristics.IsCoroutineKillStack(sampleStack, out string coroMethod);
            AnalyzeStackAttribution(
                source,
                sampleStack,
                out string attributedAsm,
                out string topModFrame,
                out string[] throwingPatchers,
                out AncestorPatcherInfo[] ancestorPatchers);

            lock (_errorLock)
            {
                if (_errors.TryGetValue(key, out var existing))
                {
                    existing.Count++;
                    existing.LastFrame = frame;
                    existing.LastUtc = DateTime.UtcNow.ToString("O");
                    countAfter = existing.Count;
                    createdOrUpdated = existing;
                    if (!isNoise && (countAfter == 10 || countAfter == 100 || countAfter == 1000))
                        shouldEmitEvent = true;
                }
                else if (_errors.Count < MaxErrorKeys)
                {
                    var nb = new ErrorBucket
                    {
                        Source = source,
                        TypeOrPrefix = string.IsNullOrEmpty(prefix) ? kind : prefix,
                        SampleMessage = firstLine.Length > 512 ? firstLine.Substring(0, 512) : firstLine,
                        SampleStack = sampleStack,
                        TopModFrame = topModFrame,
                        AttributedAssembly = attributedAsm,
                        IsNoise = isNoise,
                        KillsCoroutine = killsCoro,
                        CoroutineMethod = killsCoro ? coroMethod : string.Empty,
                        ThrowingFramePatchers = throwingPatchers,
                        AncestorDmdPatchers = ancestorPatchers,
                        Count = 1,
                        FirstFrame = frame,
                        LastFrame = frame,
                        FirstUtc = DateTime.UtcNow.ToString("O"),
                        LastUtc = DateTime.UtcNow.ToString("O")
                    };
                    _errors[key] = nb;
                    createdOrUpdated = nb;
                    shouldEmitEvent = !isNoise;
                }
                else
                {
                    _droppedDistinctKeys++;
                }
            }
        }

        if (shouldEmitEvent && createdOrUpdated != null)
        {
            try
            {
                EventBus.Emit("error", "watchdogs", new
                {
                    source = createdOrUpdated.Source,
                    attributed_assembly = createdOrUpdated.AttributedAssembly,
                    kills_coroutine = createdOrUpdated.KillsCoroutine,
                    count = countAfter,
                    message = createdOrUpdated.TypeOrPrefix
                }, frame);
            }
            catch { }
        }

        try
        {
            if (!isNoise && !string.Equals(source, "appdomain_unhandled", StringComparison.Ordinal))
            {
                HangWatchdog.AppendBlackBoxLog(qpc, frame, $"[{source}] {prefix}");
            }
        }
        catch { }
    }

    private void AnalyzeStackAttribution(
        string source,
        string stackTrace,
        out string attributedAssembly,
        out string topModFrame,
        out string[] throwingFramePatchers,
        out AncestorPatcherInfo[] ancestorDmdPatchers)
    {
        topModFrame = string.Empty;
        attributedAssembly = null;
        var throwingSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ancestorList = new List<AncestorPatcherInfo>();
        var seenAncestors = new HashSet<string>(StringComparer.Ordinal);

        if (!string.IsNullOrWhiteSpace(stackTrace))
        {
            EnsureAttributionCaches();
            var pluginTypes = _pluginTypeOwners;
            var harmonyOwners = _harmonyPatchedOwners;

            string[] lines = stackTrace.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            int depth = 0;
            string firstNonDebugFrame = string.Empty;

            for (int i = 0; i < lines.Length && depth < 32; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("UnityEngine.Debug:", StringComparison.Ordinal) ||
                    line.StartsWith("UnityEngine.Logger:", StringComparison.Ordinal))
                {
                    continue;
                }

                if (firstNonDebugFrame.Length == 0)
                {
                    firstNonDebugFrame = line.Length > 200 ? line.Substring(0, 200) : line;
                }

                Match m = StackFrameTypeRegex.Match(line);
                if (m.Success)
                {
                    string typeName = m.Groups["type"].Value;
                    string methodName = m.Groups["method"].Value;
                    string fullMethod = $"{typeName}.{methodName}";

                    if (pluginTypes != null && TryMatchPluginOwner(pluginTypes, typeName, out var owner))
                    {
                        if (string.IsNullOrEmpty(attributedAssembly))
                        {
                            attributedAssembly = owner.ModName ?? owner.AssemblyName ?? owner.ModGuid;
                            topModFrame = line.Length > 200 ? line.Substring(0, 200) : line;
                        }
                    }

                    if (harmonyOwners != null && harmonyOwners.TryGetValue(fullMethod, out string[] owners) && owners.Length > 0)
                    {
                        if (depth <= 1)
                        {
                            for (int o = 0; o < owners.Length; o++) throwingSet.Add(owners[o]);
                        }
                        else if (seenAncestors.Add(fullMethod))
                        {
                            ancestorList.Add(new AncestorPatcherInfo
                            {
                                Method = fullMethod,
                                Depth = depth,
                                Owners = owners
                            });
                        }
                    }
                }

                depth++;
            }

            if (string.IsNullOrEmpty(topModFrame))
            {
                topModFrame = firstNonDebugFrame;
            }
        }

        if (string.IsNullOrEmpty(attributedAssembly) && !string.IsNullOrEmpty(source) && source.StartsWith("bepinex:", StringComparison.Ordinal))
        {
            string plugSrc = source.Substring("bepinex:".Length).Trim();
            if (!string.IsNullOrEmpty(plugSrc))
            {
                var owner = ModOwnership.ResolveAssemblyName(plugSrc);
                attributedAssembly = owner.IsPlugin ? (owner.ModName ?? owner.ModGuid) : plugSrc;
            }
        }

        if (string.IsNullOrEmpty(attributedAssembly))
        {
            attributedAssembly = string.IsNullOrWhiteSpace(stackTrace) ? "UnityEngine (native)" : "game";
        }

        throwingFramePatchers = throwingSet.Count > 0 ? throwingSet.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray() : Array.Empty<string>();
        ancestorDmdPatchers = ancestorList.Count > 0 ? ancestorList.ToArray() : Array.Empty<AncestorPatcherInfo>();
    }

    private void EnsureAttributionCaches()
    {
        long nowTicks = Environment.TickCount64;
        int curPluginCount = IL2CPPChainloader.Instance?.Plugins?.Count ?? 0;
        if (_pluginTypeOwners != null && _pluginCountAtTypeMapBuild == curPluginCount
            && _harmonyPatchedOwners != null && (nowTicks - _harmonyCacheBuiltTick) < 15000)
        {
            return;
        }

        lock (_typeMapLock)
        {
            curPluginCount = IL2CPPChainloader.Instance?.Plugins?.Count ?? 0;
            if (_pluginTypeOwners != null && _pluginCountAtTypeMapBuild == curPluginCount
                && _harmonyPatchedOwners != null && (nowTicks - _harmonyCacheBuiltTick) < 15000)
            {
                return;
            }

            if (_pluginTypeOwners == null || _pluginCountAtTypeMapBuild != curPluginCount)
            {
                var map = new Dictionary<string, ModOwnerInfo>(StringComparer.Ordinal);
                try
                {
                    foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        if (asm == null || asm.IsDynamic) continue;
                        var owner = ModOwnership.ResolveAssembly(asm);
                        if (!owner.IsPlugin) continue;
                        Type[] types;
                        try { types = asm.GetTypes(); }
                        catch (ReflectionTypeLoadException rtle) { types = rtle.Types; }
                        catch { continue; }
                        if (types == null) continue;
                        for (int i = 0; i < types.Length; i++)
                        {
                            var t = types[i];
                            if (t == null || string.IsNullOrEmpty(t.FullName)) continue;
                            if (!map.ContainsKey(t.FullName)) map[t.FullName] = owner;
                            string dotName = t.FullName.Replace('+', '.');
                            if (!map.ContainsKey(dotName)) map[dotName] = owner;
                        }
                    }
                }
                catch { }
                _pluginTypeOwners = map;
                _pluginCountAtTypeMapBuild = curPluginCount;
            }

            var hMap = new Dictionary<string, string[]>(StringComparer.Ordinal);
            try
            {
                foreach (MethodBase mb in Harmony.GetAllPatchedMethods())
                {
                    if (mb?.DeclaringType == null) continue;
                    var info = Harmony.GetPatchInfo(mb);
                    if (info == null) continue;
                    var owners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    CollectPatchOwners(info.Prefixes, owners);
                    CollectPatchOwners(info.Postfixes, owners);
                    CollectPatchOwners(info.Finalizers, owners);
                    CollectPatchOwners(info.Transpilers, owners);
                    if (owners.Count == 0) continue;

                    string full = $"{mb.DeclaringType.FullName}.{mb.Name}";
                    string dotFull = full.Replace('+', '.');
                    string[] arr = owners.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray();
                    hMap[full] = arr;
                    hMap[dotFull] = arr;
                }
            }
            catch { }

            _harmonyPatchedOwners = hMap;
            _harmonyCacheBuiltTick = nowTicks;
        }
    }

    private static void CollectPatchOwners(IEnumerable<Patch> patches, HashSet<string> owners)
    {
        if (patches == null) return;
        foreach (var p in patches)
        {
            if (p == null) continue;
            string ownerLabel = p.owner;
            if (p.PatchMethod?.DeclaringType != null)
            {
                var info = ModOwnership.ResolveType(p.PatchMethod.DeclaringType);
                if (info.IsPlugin) ownerLabel = info.ModName ?? info.ModGuid;
            }
            if (!string.IsNullOrWhiteSpace(ownerLabel)) owners.Add(ownerLabel);
        }
    }

    private static bool TryMatchPluginOwner(Dictionary<string, ModOwnerInfo> map, string typeName, out ModOwnerInfo owner)
    {
        if (map.TryGetValue(typeName, out owner)) return true;
        int tick = typeName.IndexOf('`');
        if (tick > 0 && map.TryGetValue(typeName.Substring(0, tick), out owner)) return true;
        return false;
    }

    private object SnapshotErrors(Dictionary<string, string> query)
    {
        DrainPendingRawErrors();
        List<object> rows;
        List<object> gcFlipsCopy;
        int dropped;
        int coroutineKilledTotal = 0;
        lock (_errorLock)
        {
            rows = _errors.Values
                .OrderBy(b => b.IsNoise)
                .ThenByDescending(b => b.Count)
                .Select(b =>
                {
                    if (!b.IsNoise && b.KillsCoroutine) coroutineKilledTotal++;
                    return (object)new
                    {
                        source = b.Source,
                        type_or_prefix = b.TypeOrPrefix,
                        sample_message = b.SampleMessage,
                        sample_stack = b.SampleStack,
                        top_mod_frame = b.TopModFrame,
                        attributed_assembly = b.AttributedAssembly,
                        is_noise = b.IsNoise,
                        kills_coroutine = b.KillsCoroutine,
                        coroutine_method = b.CoroutineMethod,
                        throwing_frame_patchers = b.ThrowingFramePatchers ?? Array.Empty<string>(),
                        ancestor_dmd_patchers = (b.AncestorDmdPatchers ?? Array.Empty<AncestorPatcherInfo>())
                            .Select(a => new { method = a.Method, depth = a.Depth, owners = a.Owners })
                            .ToArray(),
                        count = b.Count,
                        first_frame = b.FirstFrame,
                        last_frame = b.LastFrame,
                        first_utc = b.FirstUtc,
                        last_utc = b.LastUtc
                    };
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
            coroutine_killed_distinct = coroutineKilledTotal,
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

    private object ActionClearErrors(JsonObject body)
    {
        // Drain any queued raw errors before resetting buckets/counters so pre-clear errors
        // cannot reappear on the next 2 Hz tick.
        while (_pendingRawErrors.TryDequeue(out _))
        {
            Interlocked.Decrement(ref _pendingRawCount);
        }
        Interlocked.Exchange(ref _pendingRawCount, 0);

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

    private sealed class AncestorPatcherInfo
    {
        public string Method;
        public int Depth;
        public string[] Owners;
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
        public bool KillsCoroutine;
        public string CoroutineMethod;
        public string[] ThrowingFramePatchers;
        public AncestorPatcherInfo[] AncestorDmdPatchers;
        public long Count;
        public int FirstFrame;
        public int LastFrame;
        public string FirstUtc;
        public string LastUtc;
    }

    private sealed class TelemetryLogListener : ILogListener
    {
        private readonly ErrorWatchdogDomain _owner;

        public TelemetryLogListener(ErrorWatchdogDomain owner) => _owner = owner;

        public LogLevel LogLevelFilter => LogLevel.Error | LogLevel.Fatal;

        public void LogEvent(object sender, LogEventArgs eventArgs) => _owner.OnBepInExLog(eventArgs);

        public void Dispose() { }
    }
}
