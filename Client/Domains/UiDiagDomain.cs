using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using OdtTelemetry.Core;
using UnityEngine;
using UnityEngine.UI;

namespace OdtTelemetry.Domains;

// Structured JSON port of Smoothie/UiRebuildDiag.cs.
// Zero overhead when idle: no Harmony patches or Canvas event subscriptions exist until
// POST /action/ui/capture starts a time-boxed capture, and all hooks detach automatically.
internal sealed class UiDiagDomain : ITelemetryDomain
{
    private const string HarmonyId = "com.odt.telemetry.uidiag";
    private const int MaxStackWalks = 5000;
    private const int MaxTransformDepth = 32;
    private const int TopEntryCount = 40;
    private const string StackCapCaller = "(stack-cap)";

    private static readonly Assembly OwnAssembly = typeof(UiDiagDomain).Assembly;
    private static readonly Assembly HarmonyAssembly = typeof(Harmony).Assembly;

    private readonly struct CallKey : IEquatable<CallKey>
    {
        public readonly string Setter;
        public readonly string Path;
        public readonly string Caller;

        public CallKey(string setter, string path, string caller)
        {
            Setter = setter;
            Path = path;
            Caller = caller;
        }

        public bool Equals(CallKey other) =>
            string.Equals(Setter, other.Setter, StringComparison.Ordinal) &&
            string.Equals(Path, other.Path, StringComparison.Ordinal) &&
            string.Equals(Caller, other.Caller, StringComparison.Ordinal);

        public override bool Equals(object obj) => obj is CallKey other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(Setter);
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(Path);
                hash = hash * 31 + StringComparer.Ordinal.GetHashCode(Caller);
                return hash;
            }
        }
    }

    private sealed class CallStats
    {
        public int Total;
        public int Redundant;
    }

    private static bool _active;
    [ThreadStatic] private static bool _inHook;

    private static Harmony _harmony;
    private static float _startAt;
    private static float _endAt;
    private static int _frames;
    private static int _startFrame;

    private static int _anchorMinCalls;
    private static int _anchorMinRedundant;
    private static int _anchorMaxCalls;
    private static int _anchorMaxRedundant;
    private static int _anchoredPosCalls;
    private static int _anchoredPosRedundant;
    private static int _sizeDeltaCalls;
    private static int _sizeDeltaRedundant;
    private static int _markLayoutCalls;
    private static int _regLayoutCalls;
    private static int _regGraphicCalls;

    private static int _stackWalks;
    private static int _stackCapCalls;
    private static int _willRenderCalls;
    private static object _firstSubscribers;
    private static object _firstPreSubscribers;
    private static object _lastCapture;

    private static readonly Dictionary<CallKey, CallStats> Entries = new();
    private static readonly Dictionary<int, string> PathCache = new();
    private static readonly List<string> PathParts = new(16);
    private static readonly StringBuilder PathBuilder = new(256);

    public string Name => "ui";

    public void Register(TelemetryRegistry registry)
    {
        registry.RegisterSnapshot("ui", SnapshotUi);
        registry.RegisterAction("ui", "capture", ActionCapture);
    }

    public void OnTick2Hz(ref WorldScalars scalars)
    {
    }

    internal void StopIfRunning()
    {
        if (!_active) return;
        Detach();
        ClearScratch();
        HudBanner.SetPersistent("ui", null);
    }

    public void OnShutdown()
    {
        Detach();
        ClearScratch();
        HudBanner.SetPersistent("ui", null);
    }

    internal void TickUpdate()
    {
        if (!_active) return;

        if (Time.frameCount > _startFrame)
        {
            _frames++;
        }

        if (Time.realtimeSinceStartup >= _endAt)
        {
            StopAndSummarize();
        }
    }

    // --- Snapshot & Action ---

    private object SnapshotUi(Dictionary<string, string> query)
    {
        var willRenderSubs = SnapshotCanvasSubscribers("willRenderCanvases");
        var preWillRenderSubs = SnapshotCanvasSubscribers("preWillRenderCanvases");
        var rootCanvases = BuildRootCanvasCensus(out var modUiCanvases);

        return new
        {
            running = _active,
            remaining_sec = _active ? Math.Round(Math.Max(0f, _endAt - Time.realtimeSinceStartup), 3) : 0.0,
            will_render_canvases_subscribers = willRenderSubs,
            pre_will_render_canvases_subscribers = preWillRenderSubs,
            root_canvas_count = rootCanvases.Count,
            root_canvases = rootCanvases,
            mod_ui_canvases = modUiCanvases,
            last_capture = _lastCapture
        };
    }

    private object ActionCapture(JObject body)
    {
        if (_active)
        {
            throw new InvalidOperationException("A UI rebuild capture is already running.");
        }

        float durationSec = Mathf.Clamp(body.Value<float?>("duration_sec") ?? 1.0f, 0.1f, 30.0f);
        StartCapture(durationSec);
        return new
        {
            status = "running",
            duration_sec = Math.Round(durationSec, 3)
        };
    }

    // --- Capture Lifecycle ---

    private void StartCapture(float durationSec)
    {
        ResetState();

        try
        {
            var harmony = new Harmony(HarmonyId);
            _harmony = harmony;

            PatchSetter(harmony, nameof(RectTransform.anchorMin), nameof(AnchorMinPrefix));
            PatchSetter(harmony, nameof(RectTransform.anchorMax), nameof(AnchorMaxPrefix));
            PatchSetter(harmony, nameof(RectTransform.anchoredPosition), nameof(AnchoredPositionPrefix));
            PatchSetter(harmony, nameof(RectTransform.sizeDelta), nameof(SizeDeltaPrefix));
            PatchMethod(
                harmony,
                typeof(LayoutRebuilder),
                nameof(LayoutRebuilder.MarkLayoutForRebuild),
                new[] { typeof(RectTransform) },
                nameof(MarkLayoutForRebuildPrefix));
            PatchMethod(
                harmony,
                typeof(CanvasUpdateRegistry),
                "InternalRegisterCanvasElementForLayoutRebuild",
                new[] { typeof(ICanvasElement) },
                nameof(RegisterLayoutRebuildPrefix));
            PatchMethod(
                harmony,
                typeof(CanvasUpdateRegistry),
                "InternalRegisterCanvasElementForGraphicRebuild",
                new[] { typeof(ICanvasElement) },
                nameof(RegisterGraphicRebuildPrefix));

            Canvas.willRenderCanvases += OnWillRenderCanvases;

            _startAt = Time.realtimeSinceStartup;
            _endAt = _startAt + durationSec;
            _frames = 0;
            _startFrame = Time.frameCount;
            _active = true;

            EtwEmitter.Emit("UiCaptureStart", $"{durationSec:0.0}s");
            EventBus.Emit("ui_capture_start", "ui", new { duration_sec = durationSec });
            HudBanner.SetPersistent("ui", $"UI DIAG ({durationSec:0.0}s)");
        }
        catch (Exception ex)
        {
            Detach();
            ClearScratch();
            Plugin.Log?.LogError($"[ODT-Telemetry] Failed to start UI capture: {ex}");
            throw;
        }
    }

    private void StopAndSummarize()
    {
        float elapsed = Math.Max(Time.realtimeSinceStartup - _startAt, 0.001f);
        int frameDelta = Time.frameCount - _startFrame;
        int frames = Math.Max(_frames, 1);
        object lastSubscribers = SnapshotCanvasSubscribers("willRenderCanvases");
        object lastPreSubscribers = SnapshotCanvasSubscribers("preWillRenderCanvases");

        Detach();

        try
        {
            int totalCalls = _anchorMinCalls + _anchorMaxCalls + _anchoredPosCalls + _sizeDeltaCalls;
            int totalRedundant = _anchorMinRedundant + _anchorMaxRedundant + _anchoredPosRedundant + _sizeDeltaRedundant;
            double redundantPct = totalCalls > 0 ? Math.Round(100.0 * totalRedundant / totalCalls, 2) : 0.0;
            int rebuildCalls = _markLayoutCalls + _regLayoutCalls + _regGraphicCalls;

            var topEntries = Entries
                .OrderByDescending(kv => kv.Value.Total)
                .ThenByDescending(kv => kv.Value.Redundant)
                .ThenBy(kv => kv.Key.Setter, StringComparer.Ordinal)
                .ThenBy(kv => kv.Key.Path, StringComparer.Ordinal)
                .ThenBy(kv => kv.Key.Caller, StringComparer.Ordinal)
                .Take(TopEntryCount)
                .Select(kv => new
                {
                    setter = kv.Key.Setter,
                    path = kv.Key.Path,
                    caller = kv.Key.Caller,
                    total = kv.Value.Total,
                    per_frame = Math.Round((double)kv.Value.Total / frames, 2),
                    redundant = kv.Value.Redundant,
                    redundant_pct = kv.Value.Total > 0 ? Math.Round(100.0 * kv.Value.Redundant / kv.Value.Total, 2) : 0.0
                })
                .ToArray();

            _lastCapture = new
            {
                status = "completed",
                timestamp_utc = DateTime.UtcNow.ToString("o"),
                elapsed_sec = Math.Round(elapsed, 3),
                ticks = _frames,
                frame_delta = frameDelta,
                rect_transform_setters = new
                {
                    total = totalCalls,
                    per_frame = Math.Round((double)totalCalls / frames, 2),
                    redundant = totalRedundant,
                    redundant_pct = redundantPct,
                    anchor_min = _anchorMinCalls,
                    anchor_min_redundant = _anchorMinRedundant,
                    anchor_max = _anchorMaxCalls,
                    anchor_max_redundant = _anchorMaxRedundant,
                    anchored_position = _anchoredPosCalls,
                    anchored_position_redundant = _anchoredPosRedundant,
                    size_delta = _sizeDeltaCalls,
                    size_delta_redundant = _sizeDeltaRedundant
                },
                ui_rebuild_hooks = new
                {
                    total = rebuildCalls,
                    per_frame = Math.Round((double)rebuildCalls / frames, 2),
                    mark_layout_for_rebuild = _markLayoutCalls,
                    register_layout_rebuild = _regLayoutCalls,
                    register_graphic_rebuild = _regGraphicCalls
                },
                stack_walks = new
                {
                    count = _stackWalks,
                    cap = MaxStackWalks,
                    capped_calls = _stackCapCalls,
                    unique_keys = Entries.Count
                },
                will_render_canvases = new
                {
                    calls = _willRenderCalls,
                    per_frame = Math.Round((double)_willRenderCalls / frames, 2),
                    subscribers_start = _firstSubscribers ?? lastSubscribers,
                    subscribers_end = lastSubscribers,
                    pre_subscribers_start = _firstPreSubscribers ?? lastPreSubscribers,
                    pre_subscribers_end = lastPreSubscribers
                },
                top_entries = topEntries
            };

            EtwEmitter.Emit("UiCaptureStop", $"setters={totalCalls},rebuilds={rebuildCalls}");
            EventBus.Emit("ui_capture_stop", "ui", new
            {
                elapsed_sec = Math.Round(elapsed, 3),
                frames,
                setters = totalCalls,
                redundant = totalRedundant,
                rebuilds = rebuildCalls
            });
            HudBanner.SetPersistent("ui", null);
            HudBanner.Flash($"UI Diag DONE: {totalCalls} setters ({redundantPct:0}% red), {rebuildCalls} rebuilds", 3.5f);
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogError($"[ODT-Telemetry] Failed summarizing UI capture: {ex}");
            HudBanner.SetPersistent("ui", null);
        }
        finally
        {
            ClearScratch();
        }
    }

    private static void Detach()
    {
        _active = false;
        try { Canvas.willRenderCanvases -= OnWillRenderCanvases; }
        catch (Exception ex)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed unsubscribing Canvas.willRenderCanvases: {ex.Message}");
        }

        var harmony = _harmony;
        _harmony = null;
        if (harmony != null)
        {
            try { harmony.UnpatchSelf(); }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed unpatching UI diag hooks: {ex.Message}");
            }
        }
    }

    private static void PatchSetter(Harmony harmony, string propertyName, string prefixName)
    {
        var target = AccessTools.PropertySetter(typeof(RectTransform), propertyName);
        if (target == null)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] Could not find RectTransform.{propertyName} setter.");
            return;
        }
        harmony.Patch(target, prefix: new HarmonyMethod(typeof(UiDiagDomain), prefixName));
    }

    private static void PatchMethod(Harmony harmony, Type targetType, string methodName, Type[] parameters, string prefixName)
    {
        var target = AccessTools.Method(targetType, methodName, parameters);
        if (target == null)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] Could not find {targetType.Name}.{methodName}.");
            return;
        }
        harmony.Patch(target, prefix: new HarmonyMethod(typeof(UiDiagDomain), prefixName));
    }

    private static void ResetState()
    {
        _frames = 0;
        _startFrame = 0;
        _anchorMinCalls = 0;
        _anchorMinRedundant = 0;
        _anchorMaxCalls = 0;
        _anchorMaxRedundant = 0;
        _anchoredPosCalls = 0;
        _anchoredPosRedundant = 0;
        _sizeDeltaCalls = 0;
        _sizeDeltaRedundant = 0;
        _markLayoutCalls = 0;
        _regLayoutCalls = 0;
        _regGraphicCalls = 0;
        _stackWalks = 0;
        _stackCapCalls = 0;
        _willRenderCalls = 0;
        ClearScratch();
    }

    private static void ClearScratch()
    {
        Entries.Clear();
        PathCache.Clear();
        PathParts.Clear();
        PathBuilder.Clear();
        _firstSubscribers = null;
        _firstPreSubscribers = null;
    }

    // --- Canvas Census & Subscribers ---

    private static List<object> BuildRootCanvasCensus(out List<object> modUiCanvases)
    {
        var result = new List<object>();
        modUiCanvases = new List<object>();
        Canvas[] allCanvases;
        try { allCanvases = UnityEngine.Object.FindObjectsByType<Canvas>(FindObjectsInactive.Exclude, FindObjectsSortMode.None); }
        catch { return result; }

        if (allCanvases == null || allCanvases.Length == 0) return result;

        var nestedCounts = new Dictionary<int, int>();
        var roots = new List<Canvas>();
        for (int i = 0; i < allCanvases.Length; i++)
        {
            var c = allCanvases[i];
            if (c == null || !c.isActiveAndEnabled) continue;
            if (c.isRootCanvas)
            {
                roots.Add(c);
            }
            else
            {
                var root = c.rootCanvas;
                if (root != null)
                {
                    int rootId = root.GetInstanceID();
                    nestedCounts.TryGetValue(rootId, out int prev);
                    nestedCounts[rootId] = prev + 1;
                }
            }
        }

        for (int i = 0; i < roots.Count; i++)
        {
            var c = roots[i];
            int id = c.GetInstanceID();
            nestedCounts.TryGetValue(id, out int nested);

            string ownerGuid = null;
            string ownerName = null;
            string ownerAsm = null;
            try
            {
                var mbs = c.GetComponents<MonoBehaviour>();
                bool hasGameBehaviour = false;
                for (int m = 0; m < mbs.Length; m++)
                {
                    if (mbs[m] == null) continue;
                    var o = ModOwnership.ResolveType(mbs[m].GetType());
                    if (string.Equals(o.Category, "game", StringComparison.Ordinal))
                    {
                        hasGameBehaviour = true;
                        if (ownerAsm == null && !string.IsNullOrEmpty(o.AssemblyName))
                        {
                            ownerAsm = o.AssemblyName;
                        }
                        continue;
                    }
                    if (!hasGameBehaviour && ownerGuid == null && o.IsPlugin)
                    {
                        ownerGuid = o.ModGuid;
                        ownerName = o.ModName;
                        ownerAsm = o.AssemblyName;
                    }
                    else if (ownerAsm == null && !string.IsNullOrEmpty(o.AssemblyName) && o.Category != "unity")
                    {
                        ownerAsm = o.AssemblyName;
                    }
                }
                if (hasGameBehaviour)
                {
                    ownerGuid = null;
                    ownerName = null;
                }
            }
            catch { }

            string path = BuildTransformPathNoCache(c.transform);
            result.Add(new
            {
                name = c.name,
                path,
                owner_mod_guid = ownerGuid,
                owner_assembly = ownerAsm,
                render_mode = c.renderMode.ToString(),
                sorting_order = c.sortingOrder,
                override_sorting = c.overrideSorting,
                pixel_perfect = c.pixelPerfect,
                scale_factor = Math.Round(c.scaleFactor, 3),
                world_camera = c.worldCamera != null ? c.worldCamera.name : null,
                nested_canvases = nested
            });

            if (!string.IsNullOrEmpty(ownerGuid))
            {
                modUiCanvases.Add(new
                {
                    mod_guid = ownerGuid,
                    mod_name = ownerName,
                    assembly = ownerAsm,
                    canvas_name = c.name,
                    render_mode = c.renderMode.ToString(),
                    nested_canvases = nested
                });
            }
        }

        return result;
    }

    private static void OnWillRenderCanvases()
    {
        if (!_active) return;
        _willRenderCalls++;
        if (_willRenderCalls == 1)
        {
            _firstSubscribers = SnapshotCanvasSubscribers("willRenderCanvases");
            _firstPreSubscribers = SnapshotCanvasSubscribers("preWillRenderCanvases");
        }
    }

    private static object SnapshotCanvasSubscribers(string fieldName)
    {
        try
        {
            var field = typeof(Canvas).GetField(fieldName, BindingFlags.Static | BindingFlags.NonPublic);
            if (field == null) return new { total = 0, handlers = Array.Empty<object>(), error = "field_not_found" };
            if (field.GetValue(null) is not Delegate multicast)
            {
                return new { total = 0, handlers = Array.Empty<object>() };
            }

            var counts = new Dictionary<string, (int Count, string Assembly, string ModGuid)>(StringComparer.Ordinal);
            var order = new List<string>();
            int total = 0;
            foreach (var handler in multicast.GetInvocationList())
            {
                var method = handler.Method;
                var declaringType = method.DeclaringType;
                if (declaringType == typeof(UiDiagDomain)) continue;

                string typeName = declaringType?.FullName ?? declaringType?.Name;
                string name = typeName != null ? $"{typeName}.{method.Name}" : method.Name;
                var owner = ModOwnership.ResolveType(declaringType);
                if (!counts.TryGetValue(name, out var cur))
                {
                    order.Add(name);
                    counts[name] = (1, owner.AssemblyName, owner.IsPlugin ? owner.ModGuid : null);
                }
                else
                {
                    counts[name] = (cur.Count + 1, cur.Assembly, cur.ModGuid);
                }
                total++;
            }

            var handlers = order
                .Select(name =>
                {
                    var entry = counts[name];
                    return new
                    {
                        handler = name,
                        count = entry.Count,
                        assembly = entry.Assembly,
                        mod_guid = entry.ModGuid
                    };
                })
                .ToArray();

            return new { total, handlers };
        }
        catch (Exception ex)
        {
            return new { total = 0, handlers = Array.Empty<object>(), error = ex.Message };
        }
    }

    // --- Harmony Prefixes ---

    private static bool ExactEquals(Vector2 a, Vector2 b) => a.x == b.x && a.y == b.y;

    private static void AnchorMinPrefix(RectTransform __instance, Vector2 value)
    {
        if (!_active || _inHook || __instance == null) return;
        _inHook = true;
        try
        {
            bool redundant = ExactEquals(value, __instance.anchorMin);
            _anchorMinCalls++;
            if (redundant) _anchorMinRedundant++;
            Record("anchorMin", GetTransformPath(__instance), redundant);
        }
        catch { }
        finally { _inHook = false; }
    }

    private static void AnchorMaxPrefix(RectTransform __instance, Vector2 value)
    {
        if (!_active || _inHook || __instance == null) return;
        _inHook = true;
        try
        {
            bool redundant = ExactEquals(value, __instance.anchorMax);
            _anchorMaxCalls++;
            if (redundant) _anchorMaxRedundant++;
            Record("anchorMax", GetTransformPath(__instance), redundant);
        }
        catch { }
        finally { _inHook = false; }
    }

    private static void AnchoredPositionPrefix(RectTransform __instance, Vector2 value)
    {
        if (!_active || _inHook || __instance == null) return;
        _inHook = true;
        try
        {
            bool redundant = ExactEquals(value, __instance.anchoredPosition);
            _anchoredPosCalls++;
            if (redundant) _anchoredPosRedundant++;
            Record("anchoredPosition", GetTransformPath(__instance), redundant);
        }
        catch { }
        finally { _inHook = false; }
    }

    private static void SizeDeltaPrefix(RectTransform __instance, Vector2 value)
    {
        if (!_active || _inHook || __instance == null) return;
        _inHook = true;
        try
        {
            bool redundant = ExactEquals(value, __instance.sizeDelta);
            _sizeDeltaCalls++;
            if (redundant) _sizeDeltaRedundant++;
            Record("sizeDelta", GetTransformPath(__instance), redundant);
        }
        catch { }
        finally { _inHook = false; }
    }

    private static void MarkLayoutForRebuildPrefix(RectTransform rect)
    {
        if (!_active || _inHook || rect == null) return;
        _inHook = true;
        try
        {
            _markLayoutCalls++;
            Record("MarkLayoutForRebuild", GetTransformPath(rect), false);
        }
        catch { }
        finally { _inHook = false; }
    }

    private static void RegisterLayoutRebuildPrefix(ICanvasElement element)
    {
        if (!_active || _inHook || element == null) return;
        _inHook = true;
        try
        {
            _regLayoutCalls++;
            Record("RegisterLayoutRebuild", GetCanvasElementPath(element), false);
        }
        catch { }
        finally { _inHook = false; }
    }

    private static void RegisterGraphicRebuildPrefix(ICanvasElement element)
    {
        if (!_active || _inHook || element == null) return;
        _inHook = true;
        try
        {
            _regGraphicCalls++;
            Record("RegisterGraphicRebuild", GetCanvasElementPath(element), false);
        }
        catch { }
        finally { _inHook = false; }
    }

    // --- Recording & Path / Caller Resolution ---

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Record(string setter, string path, bool redundant)
    {
        string caller;
        if (_stackWalks < MaxStackWalks)
        {
            _stackWalks++;
            caller = FindCaller();
        }
        else
        {
            _stackCapCalls++;
            caller = StackCapCaller;
        }

        var key = new CallKey(setter, path, caller);
        if (!Entries.TryGetValue(key, out var stats))
        {
            stats = new CallStats();
            Entries[key] = stats;
        }

        stats.Total++;
        if (redundant) stats.Redundant++;
    }

    private static string GetCanvasElementPath(ICanvasElement element)
    {
        if (element == null) return "(null)";
        if (element is Component comp)
        {
            return comp != null
                ? GetTransformPath(comp.transform)
                : $"(destroyed {comp.GetType().Name})";
        }

        if (element.IsDestroyed()) return $"(destroyed {element.GetType().Name})";
        Transform tr = element.transform;
        return tr != null
            ? GetTransformPath(tr)
            : $"({element.GetType().Name})";
    }

    private static string GetTransformPath(Transform tr)
    {
        if (tr == null) return "(null)";
        int id = tr.GetInstanceID();
        if (PathCache.TryGetValue(id, out string cached)) return cached;

        string path = BuildTransformPathNoCache(tr);
        PathCache[id] = path;
        return path;
    }

    private static string BuildTransformPathNoCache(Transform tr)
    {
        if (tr == null) return "(null)";
        PathParts.Clear();
        Transform cur = tr;
        while (cur != null && PathParts.Count < MaxTransformDepth)
        {
            PathParts.Add(cur.name);
            cur = cur.parent;
        }

        PathBuilder.Clear();
        for (int i = PathParts.Count - 1; i >= 0; i--)
        {
            if (PathBuilder.Length > 0) PathBuilder.Append('/');
            PathBuilder.Append(PathParts[i]);
        }

        return PathBuilder.Length > 0 ? PathBuilder.ToString() : "(unnamed)";
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string FindCaller()
    {
        var trace = new StackTrace(2, false);
        int count = trace.FrameCount;
        for (int i = 0; i < count; i++)
        {
            var method = trace.GetFrame(i)?.GetMethod();
            if (method == null) continue;

            var type = method.DeclaringType;
            if (type == null) continue;
            if (type == typeof(RectTransform) || type == typeof(LayoutRebuilder) || type == typeof(CanvasUpdateRegistry)) continue;
            if (type.Assembly == OwnAssembly || type.Assembly == HarmonyAssembly) continue;

            string fullName = type.FullName ?? type.Name;
            if (fullName.StartsWith("OdtTelemetry.", StringComparison.Ordinal) ||
                fullName.StartsWith("HarmonyLib.", StringComparison.Ordinal) ||
                fullName.StartsWith("Harmony.", StringComparison.Ordinal) ||
                fullName.StartsWith("MonoMod.", StringComparison.Ordinal) ||
                fullName.StartsWith("System.Reflection.", StringComparison.Ordinal) ||
                string.Equals(fullName, "System.Reflection", StringComparison.Ordinal))
            {
                continue;
            }

            return $"{fullName}.{method.Name}";
        }

        return "(unknown)";
    }
}
