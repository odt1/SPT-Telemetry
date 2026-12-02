using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using BepInEx.Bootstrap;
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
    private const int MaxPlayerLoopReplacements = 50;
    private const int MaxVisitedNodesGlobal = 250_000;
    private const int MaxVisitedNodesPerField = 40_000;
    private const float PostRaidDelaySec = 10.0f;

    private static readonly Assembly OwnAssembly = typeof(LeakWatchdogDomain).Assembly;
    private static readonly Assembly HarmonyAssembly = typeof(Harmony).Assembly;
    private static readonly object MarkerSentinel = new();

    private static LeakWatchdogDomain _instance;
    private static int _mainThreadId = -1;
    private static volatile int _lastFrameCount;

    [ThreadStatic] private static bool _inGcHook;
    [ThreadStatic] private static bool _inLoopHook;

    private readonly object _errorLock = new();
    private readonly Dictionary<ErrorKey, ErrorBucket> _errors = new();
    private long _totalErrors;
    private int _droppedDistinctKeys;
    private readonly List<object> _gcFlips = new();
    private readonly List<object> _playerLoopReplacements = new();

    private Harmony _watchdogHarmony;
    private TelemetryLogListener _logListener;
    private bool _watchdogsInstalled;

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

        bool inRaid = IsInRaid(out GameWorld gw);

        if (inRaid && !_wasInRaid)
        {
            // Raid started
            _wasInRaid = true;
            _raidEndedAt = -1f;
            _postRaidScanDone = false;
            _trackedTargets.Clear();
            _trackedMarker = new ConditionalWeakTable<object, object>();
            _currentRaidMap = !string.IsNullOrEmpty(scalars.MapId) ? scalars.MapId : (gw?.LocationId ?? "unknown");
            _raidStartResources = CaptureResourceSnapshot();
        }
        else if (!inRaid && _wasInRaid)
        {
            // Raid ended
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

        if (!inRaid && _raidEndedAt >= 0f && !_postRaidScanDone)
        {
            if (Time.unscaledTime - _raidEndedAt < PostRaidDelaySec)
            {
                _gc0AtRaidEnd = GC.CollectionCount(0);
            }
            else if (GC.CollectionCount(0) != _gc0AtRaidEnd)
            {
                _postRaidScanDone = true;
                _raidEndedAt = -1f;

                if (TelemetryConfig.EnablePostRaidLeakScan == null || TelemetryConfig.EnablePostRaidLeakScan.Value)
                {
                    try
                    {
                        var scan = RunLeakScan("post_raid_auto", clearAfterScan: true);
                        _lastLeakScan = scan;
                        EventBus.Emit("post_raid_leak_scan", "watchdogs", scan, mirrorEtw: true);
                    }
                    catch (Exception ex)
                    {
                        Plugin.Log?.LogWarning($"[ODT-Telemetry] Post-raid leak scan failed: {ex.Message}");
                    }
                }
                else
                {
                    _trackedTargets.Clear();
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
            var h = new Harmony(WatchdogHarmonyId);

            var gcSetter = AccessTools.PropertySetter(typeof(GarbageCollector), nameof(GarbageCollector.GCMode));
            if (gcSetter != null)
            {
                h.Patch(gcSetter, prefix: new HarmonyMethod(typeof(LeakWatchdogDomain), nameof(GcModeSetterPrefix)));
            }
            else
            {
                Plugin.Log?.LogWarning("[ODT-Telemetry] GarbageCollector.GCMode setter not found.");
            }

            var setLoop = AccessTools.Method(typeof(PlayerLoop), nameof(PlayerLoop.SetPlayerLoop), new[] { typeof(PlayerLoopSystem) });
            if (setLoop != null)
            {
                h.Patch(setLoop, prefix: new HarmonyMethod(typeof(LeakWatchdogDomain), nameof(SetPlayerLoopPrefix)));
            }
            else
            {
                Plugin.Log?.LogWarning("[ODT-Telemetry] PlayerLoop.SetPlayerLoop not found.");
            }

            _watchdogHarmony = h;
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed installing watchdog Harmony hooks: {ex.Message}");
        }
    }

    private void UninstallPassiveWatchdogs()
    {
        if (!_watchdogsInstalled) return;
        _watchdogsInstalled = false;

        try { Application.logMessageReceivedThreaded -= OnUnityLogMessage; } catch { }

        var listener = _logListener;
        _logListener = null;
        if (listener != null)
        {
            try { BepInEx.Logging.Logger.Listeners.Remove(listener); } catch { }
            try { listener.Dispose(); } catch { }
        }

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

    private void OnUnityLogMessage(string condition, string stackTrace, LogType type)
    {
        if (type != LogType.Error && type != LogType.Exception && type != LogType.Assert) return;

        string source = "unity:" + type;
        string msg = condition ?? string.Empty;
        string stack = stackTrace ?? string.Empty;

        string typeOrPrefix = ExtractErrorSignature(msg);
        string topModFrame = ExtractTopFrameFromText(stack, out string attributedAsm);
        RecordError(source, typeOrPrefix, topModFrame, attributedAsm, msg, stack);
    }

    private void OnBepInExLogEvent(LogEventArgs args)
    {
        if (args == null) return;
        if ((args.Level & (LogLevel.Error | LogLevel.Fatal)) == 0) return;

        string sourceName = args.Source?.SourceName ?? "BepInEx";
        // Avoid double-counting Unity messages already captured via Application.logMessageReceivedThreaded.
        if (string.Equals(sourceName, "Unity Log", StringComparison.OrdinalIgnoreCase)) return;

        string source = "bepinex:" + sourceName;
        string msg;
        string stack = string.Empty;
        string attributedAsm = sourceName;
        string topFrame = "(bepinex-log)";

        if (args.Data is Exception ex)
        {
            msg = $"{ex.GetType().FullName}: {ex.Message}";
            stack = ex.StackTrace ?? string.Empty;
            topFrame = ExtractTopFrameFromText(stack, out string parsedAsm);
            if (!string.IsNullOrEmpty(parsedAsm) && parsedAsm != "(unknown)") attributedAsm = parsedAsm;
        }
        else
        {
            msg = args.Data?.ToString() ?? string.Empty;
        }

        string typeOrPrefix = ExtractErrorSignature(msg);
        RecordError(source, typeOrPrefix, topFrame, attributedAsm, msg, stack);
    }

    private void RecordError(string source, string typeOrPrefix, string topModFrame, string attributedAsm, string message, string stack)
    {
        long qpc = Stopwatch.GetTimestamp();
        int frame = GetSafeFrameCount();

        var key = new ErrorKey(source, typeOrPrefix, topModFrame);
        lock (_errorLock)
        {
            _totalErrors++;
            if (_errors.TryGetValue(key, out var bucket))
            {
                bucket.Count++;
                bucket.LastFrame = frame;
                bucket.LastQpc = qpc;
            }
            else if (_errors.Count < MaxErrorKeys)
            {
                _errors[key] = new ErrorBucket
                {
                    Count = 1,
                    FirstFrame = frame,
                    LastFrame = frame,
                    FirstQpc = qpc,
                    LastQpc = qpc,
                    SampleMessage = Truncate(message, 500),
                    SampleStack = Truncate(stack, 1200),
                    AttributedAssembly = string.IsNullOrEmpty(attributedAsm) ? "(unknown)" : attributedAsm
                };
            }
            else
            {
                _droppedDistinctKeys++;
            }
        }
    }

    // --- Harmony Watchdog Prefixes ---

    private static void GcModeSetterPrefix(GarbageCollector.Mode value)
    {
        var inst = _instance;
        if (inst == null || _inGcHook) return;

        _inGcHook = true;
        try
        {
            var prev = GarbageCollector.GCMode;
            if (prev == value) return;

            long qpc = Stopwatch.GetTimestamp();
            int frame = GetSafeFrameCount();
            var info = CaptureManagedCaller(skipOwnCheck: false, out _);

            var record = new
            {
                qpc,
                frame,
                from = prev.ToString(),
                to = value.ToString(),
                attributed_assembly = info.AttributedAssembly,
                top_frame = info.TopFrame,
                stack = info.CompactStack
            };

            lock (inst._errorLock)
            {
                if (inst._gcFlips.Count >= MaxGcFlips) inst._gcFlips.RemoveAt(0);
                inst._gcFlips.Add(record);
            }

            EventBus.Emit("gc_mode_flip", "watchdogs", record, frame, mirrorEtw: true);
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

            long qpc = Stopwatch.GetTimestamp();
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
        return gw != null && gw is not HideoutGameWorld && gw.MainPlayer != null;
    }

    private void TrackRaidObjects(GameWorld gw)
    {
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

        if (Singleton<IBotGame>.Instantiated)
        {
            var bots = Singleton<IBotGame>.Instance?.BotsController?.Bots?._botOwners;
            if (bots != null)
            {
                foreach (var bot in bots)
                {
                    if (bot != null) TrackWeak(bot, "BotOwner");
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

    // --- All-Mod Static Leak Scanner ---

    private object RunLeakScan(string reason, bool clearAfterScan)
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
        int totalNodesVisited = 0;
        bool truncated = false;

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

            var pluginAssemblies = new HashSet<Assembly>();
            if (Chainloader.PluginInfos != null)
            {
                foreach (var info in Chainloader.PluginInfos.Values)
                {
                    var asm = info?.Instance?.GetType().Assembly;
                    if (asm != null && asm != OwnAssembly)
                    {
                        pluginAssemblies.Add(asm);
                    }
                }
            }

            const BindingFlags allDeclared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var fieldSeen = new HashSet<object>(ReferenceComparer.Instance);
            var stack = new Stack<object>(256);

            foreach (var pluginAsm in pluginAssemblies)
            {
                if (totalNodesVisited >= MaxVisitedNodesGlobal)
                {
                    truncated = true;
                    break;
                }

                pluginsScanned++;
                string pluginAsmName = pluginAsm.GetName().Name;

                Type[] types;
                try { types = pluginAsm.GetTypes(); }
                catch (ReflectionTypeLoadException rtle) { types = rtle.Types; }
                catch { continue; }
                if (types == null) continue;

                for (int ti = 0; ti < types.Length; ti++)
                {
                    if (totalNodesVisited >= MaxVisitedNodesGlobal)
                    {
                        truncated = true;
                        break;
                    }

                    var type = types[ti];
                    if (type == null || type.ContainsGenericParameters) continue;

                    FieldInfo[] staticFields;
                    try { staticFields = type.GetFields(allDeclared | BindingFlags.Static); }
                    catch { continue; }

                    for (int fi = 0; fi < staticFields.Length; fi++)
                    {
                        if (totalNodesVisited >= MaxVisitedNodesGlobal)
                        {
                            truncated = true;
                            break;
                        }

                        var field = staticFields[fi];
                        if (field.IsLiteral) continue;

                        object root;
                        try { root = field.GetValue(null); }
                        catch { continue; }
                        if (root == null) continue;

                        fieldSeen.Clear();
                        stack.Clear();
                        stack.Push(root);

                        int hits = 0;
                        int fieldNodes = 0;
                        var sampleTypes = new HashSet<string>(StringComparer.Ordinal);

                        while (stack.Count > 0)
                        {
                            if (totalNodesVisited >= MaxVisitedNodesGlobal)
                            {
                                truncated = true;
                                break;
                            }
                            if (fieldNodes >= MaxVisitedNodesPerField)
                            {
                                truncated = true;
                                break;
                            }

                            object o = stack.Pop();
                            if (!fieldSeen.Add(o)) continue;

                            totalNodesVisited++;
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
                            if (t.IsPrimitive || o is string || o is MemberInfo || o is Type ||
                                t.Name.StartsWith("ConditionalWeakTable", StringComparison.Ordinal))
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
                                        if (inv[di].Target != null) stack.Push(inv[di].Target);
                                    }
                                }
                                catch
                                {
                                    if (d.Target != null) stack.Push(d.Target);
                                }
                            }
                            else if (o is IEnumerable items &&
                                     (t.IsArray || (t.Namespace != null && t.Namespace.StartsWith("System.Collections", StringComparison.Ordinal))))
                            {
                                try
                                {
                                    foreach (var item in items)
                                    {
                                        if (item != null) stack.Push(item);
                                    }
                                }
                                catch { }
                            }
                            else if (t.Assembly == pluginAsm || t.IsValueType)
                            {
                                for (Type walk = t; walk != null && walk != typeof(object); walk = walk.BaseType)
                                {
                                    FieldInfo[] instFields;
                                    try { instFields = walk.GetFields(allDeclared | BindingFlags.Instance); }
                                    catch { break; }

                                    for (int ifi = 0; ifi < instFields.Length; ifi++)
                                    {
                                        object val;
                                        try { val = instFields[ifi].GetValue(o); }
                                        catch { continue; }
                                        if (val != null) stack.Push(val);
                                    }
                                }
                            }
                        }

                        if (hits > 0)
                        {
                            leaks.Add(new
                            {
                                plugin_assembly = pluginAsmName,
                                type = type.FullName ?? type.Name,
                                field = field.Name,
                                hit_count = hits,
                                sample_target_types = sampleTypes.OrderBy(s => s, StringComparer.Ordinal).ToArray()
                            });
                        }
                    }
                }
            }
        }

        var currentResources = CaptureResourceSnapshot();
        var deltas = ComputeResourceDeltas(_raidStartResources, currentResources);
        sw.Stop();

        Plugin.Log?.LogInfo(
            $"[ODT-Telemetry] LeakScan({reason}, map={_currentRaidMap}): {survivors.Count}/{trackedTotal} tracked objects surviving, " +
            $"{leaks.Count} static holder(s) across {pluginsScanned} plugin(s), mono={currentResources.MonoUsedMb:0.0}MB ({sw.ElapsedMilliseconds}ms)");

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
            nodes_visited = totalNodesVisited,
            scan_truncated = truncated,
            leaks,
            resource_counts = currentResources.ToDto(),
            resource_deltas = deltas
        };
    }

    // --- Snapshots & Actions ---

    private object SnapshotLeaks(Dictionary<string, string> query)
    {
        bool inRaid = IsInRaid(out _);
        if (IsTruthy(query, "now"))
        {
            _lastLeakScan = RunLeakScan("on_demand", clearAfterScan: !inRaid && _postRaidScanDone);
        }

        var currentResources = CaptureResourceSnapshot();
        return new
        {
            in_raid = inRaid,
            map = _currentRaidMap,
            pending_post_raid_scan = !inRaid && _raidEndedAt >= 0f && !_postRaidScanDone,
            tracked_count = _trackedTargets.Count,
            current_resources = currentResources.ToDto(),
            raid_start_resources = _raidStartResources.HasValue ? _raidStartResources.ToDto() : null,
            resource_deltas = ComputeResourceDeltas(_raidStartResources, currentResources),
            last_scan = _lastLeakScan
        };
    }

    private object SnapshotErrors(Dictionary<string, string> query)
    {
        object[] errors;
        object[] gcFlips;
        object[] loopReplacements;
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
            loopReplacements = _playerLoopReplacements.ToArray();
        }

        return new
        {
            watchdogs_enabled = _watchdogsInstalled,
            total_errors = totalErrors,
            distinct_error_keys = errors.Length,
            dropped_distinct_keys = droppedKeys,
            errors,
            gc_mode_flip_count = gcFlips.Length,
            gc_mode_flips = gcFlips,
            player_loop_replacement_count = loopReplacements.Length,
            player_loop_replacements = loopReplacements
        };
    }

    private object ActionClearErrors(JObject body)
    {
        lock (_errorLock)
        {
            _errors.Clear();
            _totalErrors = 0;
            _droppedDistinctKeys = 0;
            _gcFlips.Clear();
            _playerLoopReplacements.Clear();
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
            string frameName = $"{fn}.{m.Name}";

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
        int nl = message.IndexOfAny(new[] { '\r', '\n' });
        string firstLine = nl >= 0 ? message.Substring(0, nl).Trim() : message.Trim();
        return Truncate(firstLine, 96);
    }

    private static string ExtractTopFrameFromText(string stackTrace, out string attributedAsm)
    {
        attributedAsm = "(unknown)";
        if (string.IsNullOrWhiteSpace(stackTrace)) return "(no-stack)";

        string fallbackFrame = null;
        string[] lines = stackTrace.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith("at ", StringComparison.Ordinal)) line = line.Substring(3).Trim();

            int paren = line.IndexOf('(');
            string head = paren > 0 ? line.Substring(0, paren).Trim() : line;
            if (head.Length == 0) continue;

            if (fallbackFrame == null) fallbackFrame = head;

            if (head.StartsWith("UnityEngine.Debug", StringComparison.Ordinal) ||
                head.StartsWith("UnityEngine.Logger", StringComparison.Ordinal) ||
                head.StartsWith("UnityEngine.DebugLogHandler", StringComparison.Ordinal) ||
                head.StartsWith("BepInEx.", StringComparison.Ordinal) ||
                head.StartsWith("OdtTelemetry.", StringComparison.Ordinal) ||
                head.StartsWith("System.", StringComparison.Ordinal))
            {
                continue;
            }

            attributedAsm = GuessAssemblyFromFrame(head);
            return Truncate(head, 160);
        }

        if (fallbackFrame != null)
        {
            attributedAsm = GuessAssemblyFromFrame(fallbackFrame);
            return Truncate(fallbackFrame, 160);
        }

        return "(no-stack)";
    }

    private static string GuessAssemblyFromFrame(string frameHead)
    {
        if (string.IsNullOrEmpty(frameHead)) return "(unknown)";
        if (frameHead.StartsWith("UnityEngine.", StringComparison.Ordinal)) return "UnityEngine";
        if (frameHead.StartsWith("EFT.", StringComparison.Ordinal)) return "Assembly-CSharp";

        int colon = frameHead.IndexOf(':');
        string typePart = colon > 0 ? frameHead.Substring(0, colon) : frameHead;
        int dot = typePart.IndexOf('.');
        string rootNs = dot > 0 ? typePart.Substring(0, dot) : typePart;

        if (Chainloader.PluginInfos != null)
        {
            foreach (var info in Chainloader.PluginInfos.Values)
            {
                var pt = info?.Instance?.GetType();
                if (pt == null) continue;
                string pNs = pt.Namespace;
                if (!string.IsNullOrEmpty(pNs) &&
                    (string.Equals(pNs, rootNs, StringComparison.OrdinalIgnoreCase) ||
                     typePart.StartsWith(pNs + ".", StringComparison.OrdinalIgnoreCase)))
                {
                    return pt.Assembly.GetName().Name;
                }
            }
        }

        return string.IsNullOrEmpty(rootNs) ? "Assembly-CSharp" : rootNs;
    }

    private static string Truncate(string text, int maxLen)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxLen) return text ?? string.Empty;
        return text.Substring(0, maxLen) + "...";
    }

    private static bool IsTruthy(Dictionary<string, string> query, string key)
    {
        if (query == null || !query.TryGetValue(key, out string val) || string.IsNullOrEmpty(val)) return false;
        return string.Equals(val, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(val, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(val, "yes", StringComparison.OrdinalIgnoreCase);
    }

    // --- Helper Types ---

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
        public string SampleMessage;
        public string SampleStack;
        public string AttributedAssembly;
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
