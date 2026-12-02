using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;

namespace OdtTelemetry.Core;

// Time-boxed Harmony micro-profiler that attaches cleanly for a few seconds and unpatches
// itself completely (zero permanent Harmony detour residue). Uses a ThreadStatic nesting stack
// instead of Harmony __state so it NEVER collides with other mods' __state types.
internal sealed class SurgicalProbeRunner
{
    private const string ProbeHarmonyId = "com.odt.telemetry.surgicalprobe";
    private const int MaxStackDepth = 64;

    private sealed class MethodBucket
    {
        public int Index;
        public string Label;
        public string Assembly;
        public string FullName;
        public int IlSize;
        public bool MaybeInlined;
        public long InclusiveTicks;
        public long SelfTicks;
        public long Calls;
        public long OffThreadCalls;
        public long FrameTicks;
        public long MaxFrameTicks;
        public int LastFrame = -1;
        public readonly Dictionary<string, long> Callers = new(StringComparer.Ordinal);
    }

    private struct StackFrameSlot
    {
        public int BucketIndex;
        public long StartQpc;
        public long ChildTicks;
    }

    private static readonly Assembly OwnAssembly = typeof(SurgicalProbeRunner).Assembly;
    private static readonly Assembly HarmonyAssembly = typeof(Harmony).Assembly;
    private static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;
    private static readonly double TicksToUs = 1_000_000.0 / Stopwatch.Frequency;

    [ThreadStatic] private static StackFrameSlot[] _tlsStack;
    [ThreadStatic] private static int _tlsDepth;
    [ThreadStatic] private static bool _inProbe;

    private static volatile bool _active;
    private static int _mainThreadId = -1;
    private static bool _captureCallers;
    private static int _maxStackWalks;
    private static int _stackWalks;
    private static readonly Dictionary<MethodBase, MethodBucket> BucketByMethod = new();
    private static readonly List<MethodBucket> Buckets = new();

    private Harmony _harmony;
    private ProbeSpec _spec;
    private float _startAt;
    private float _endAt;
    private int _startFrame;
    private int _ticks;
    private readonly List<string> _warnings = new();
    private object _lastResult;
    private string _saveDir;

    internal bool IsRunning => _active;
    internal object LastResult => _lastResult;

    internal object Start(ProbeSpec spec, string saveDir = null)
    {
        if (_active) throw new InvalidOperationException("A surgical probe is already active.");
        if (spec == null || spec.Targets == null || spec.Targets.Count == 0)
            throw new ArgumentException("ProbeSpec requires at least one target.");

        _mainThreadId = System.Threading.Thread.CurrentThread.ManagedThreadId;
        _spec = spec;
        _saveDir = saveDir;
        _warnings.Clear();
        BucketByMethod.Clear();
        Buckets.Clear();
        _captureCallers = spec.CaptureCallers;
        _maxStackWalks = Math.Max(0, spec.MaxStackWalks);
        _stackWalks = 0;

        var resolvedMethods = ResolveTargets(spec.Targets);
        if (resolvedMethods.Count == 0)
        {
            throw new InvalidOperationException($"No methods resolved for probe '{spec.Name}'. Warnings: {string.Join("; ", _warnings)}");
        }

        _harmony = new Harmony(ProbeHarmonyId);
        var prefix = new HarmonyMethod(typeof(SurgicalProbeRunner), nameof(ProbePrefix));
        var finalizer = new HarmonyMethod(typeof(SurgicalProbeRunner), nameof(ProbeFinalizer));

        // Track generic-definition + method name to avoid Mono gshared closed-generic trampoline collisions!
        var seenGenericBodies = new HashSet<string>(StringComparer.Ordinal);
        int patchedCount = 0;

        foreach (var (method, label) in resolvedMethods)
        {
            var decl = method.DeclaringType;
            if (decl != null && decl.IsGenericType)
            {
                string gKey = $"{decl.GetGenericTypeDefinition().FullName}::{method.Name}";
                if (!seenGenericBodies.Add(gKey))
                {
                    _warnings.Add($"Skipped gshared sibling '{decl.FullName}.{method.Name}' to prevent Mono trampoline collision.");
                    continue;
                }
            }

            int ilSize = 0;
            try { ilSize = method.GetMethodBody()?.GetILAsByteArray()?.Length ?? 0; } catch { }
            bool maybeInlined = ilSize > 0 && ilSize <= 48 && !method.IsVirtual;

            var bucket = new MethodBucket
            {
                Index = Buckets.Count,
                Label = label,
                Assembly = decl?.Assembly?.GetName()?.Name ?? "?",
                FullName = $"{decl?.FullName}.{method.Name}",
                IlSize = ilSize,
                MaybeInlined = maybeInlined
            };

            try
            {
                _harmony.Patch(method, prefix: prefix, finalizer: finalizer);
                Buckets.Add(bucket);
                BucketByMethod[method] = bucket;
                patchedCount++;
            }
            catch (Exception ex)
            {
                _warnings.Add($"Failed to patch {bucket.FullName}: {ex.Message}");
            }
        }

        if (patchedCount == 0)
        {
            Detach();
            throw new InvalidOperationException($"Probe '{spec.Name}' could not patch any target. Warnings: {string.Join("; ", _warnings)}");
        }

        _startAt = Time.realtimeSinceStartup;
        _endAt = _startAt + Math.Clamp(spec.DurationSec, 0.25f, 60f);
        _startFrame = Time.frameCount;
        _ticks = 0;
        _active = true;

        EtwEmitter.Emit("ProbeStart", spec.Name);
        EventBus.Emit("probe_start", "probe", new { name = spec.Name, patched = patchedCount, duration_sec = spec.DurationSec });
        HudBanner.SetPersistent($"PROBE {spec.Name} ({patchedCount} targets)");

        return new
        {
            status = "running",
            name = spec.Name,
            patched = patchedCount,
            duration_sec = spec.DurationSec,
            warnings = _warnings.ToArray()
        };
    }

    internal void Tick()
    {
        if (!_active) return;
        _ticks++;
        if (Time.realtimeSinceStartup >= _endAt)
        {
            StopAndSummarize();
        }
    }

    internal object GetStatus()
    {
        return new
        {
            running = _active,
            name = _spec?.Name,
            remaining_sec = _active ? Math.Max(0f, _endAt - Time.realtimeSinceStartup) : 0f,
            last_result = _lastResult
        };
    }

    internal void Shutdown()
    {
        if (_active)
        {
            StopAndSummarize();
        }
        else
        {
            Detach();
        }
    }

    private void StopAndSummarize()
    {
        _active = false;
        float elapsed = Math.Max(0.001f, Time.realtimeSinceStartup - _startAt);
        int frames = Math.Max(1, Time.frameCount - _startFrame);

        Detach();
        EtwEmitter.Emit("ProbeStop", _spec?.Name ?? "probe");

        var rows = Buckets
            .OrderByDescending(b => b.InclusiveTicks)
            .Select(b => new
            {
                label = b.Label,
                assembly = b.Assembly,
                method = b.FullName,
                il_size = b.IlSize,
                maybe_inlined = b.MaybeInlined,
                calls = b.Calls,
                calls_per_frame = Math.Round((double)b.Calls / frames, 3),
                off_thread_calls = b.OffThreadCalls,
                inclusive_ms_total = Math.Round(b.InclusiveTicks * TicksToMs, 3),
                inclusive_ms_per_frame = Math.Round(b.InclusiveTicks * TicksToMs / frames, 4),
                self_ms_per_frame = Math.Round(b.SelfTicks * TicksToMs / frames, 4),
                avg_us_per_call = b.Calls > 0 ? Math.Round(b.InclusiveTicks * TicksToUs / b.Calls, 3) : 0.0,
                max_frame_ms = Math.Round(b.MaxFrameTicks * TicksToMs, 3),
                top_callers = b.Callers.OrderByDescending(kv => kv.Value).Take(12)
                    .Select(kv => new { caller = kv.Key, calls = kv.Value }).ToArray()
            })
            .ToArray();

        _lastResult = new
        {
            status = "completed",
            name = _spec?.Name,
            elapsed_sec = Math.Round(elapsed, 3),
            frames,
            stack_walks = _stackWalks,
            warnings = _warnings.ToArray(),
            methods = rows
        };

        if (!string.IsNullOrEmpty(_saveDir))
        {
            try
            {
                string probesDir = Path.Combine(_saveDir, "probes");
                Directory.CreateDirectory(probesDir);
                string file = Path.Combine(probesDir, $"probe_{RingRecorder.SanitizeToken(_spec?.Name)}_{DateTime.Now:HHmmss}.json");
                File.WriteAllText(file, JsonConvert.SerializeObject(_lastResult, Formatting.Indented), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed writing probe result: {ex.Message}");
            }
        }

        EventBus.Emit("probe_stop", "probe", new { name = _spec?.Name, frames, methods = rows.Length });
        HudBanner.SetPersistent(null);
        HudBanner.Flash($"Probe DONE: {_spec?.Name} ({frames} frames)", 3.0f);
    }

    private void Detach()
    {
        var h = _harmony;
        _harmony = null;
        if (h != null)
        {
            try { h.UnpatchSelf(); }
            catch (Exception ex) { Plugin.Log?.LogWarning($"[ODT-Telemetry] Probe UnpatchSelf error: {ex.Message}"); }
        }
        BucketByMethod.Clear();
    }

    private List<(MethodBase Method, string Label)> ResolveTargets(List<ProbeTargetSpec> specs)
    {
        var list = new List<(MethodBase, string)>();
        var seen = new HashSet<MethodBase>();

        foreach (var spec in specs)
        {
            if (string.IsNullOrWhiteSpace(spec.Type) || string.IsNullOrWhiteSpace(spec.Method)) continue;
            Type type = FindType(spec.Assembly, spec.Type);
            if (type == null)
            {
                _warnings.Add($"Type not found: {spec.Assembly}:{spec.Type}");
                continue;
            }

            IEnumerable<MethodBase> matches;
            if (spec.ParameterTypes != null && spec.ParameterTypes.Length > 0)
            {
                var pTypes = spec.ParameterTypes.Select(pt => FindType(null, pt)).ToArray();
                if (pTypes.Any(t => t == null))
                {
                    _warnings.Add($"Parameter type missing for {spec.Type}.{spec.Method}");
                    continue;
                }
                var m = AccessTools.Method(type, spec.Method, pTypes);
                matches = m != null ? new MethodBase[] { m } : Array.Empty<MethodBase>();
            }
            else
            {
                matches = type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                    .Where(m => string.Equals(m.Name, spec.Method, StringComparison.Ordinal) && !m.IsAbstract && !m.ContainsGenericParameters)
                    .Cast<MethodBase>();
            }

            bool any = false;
            foreach (var m in matches)
            {
                any = true;
                if (!seen.Add(m)) continue;
                string label = !string.IsNullOrEmpty(spec.Label) ? spec.Label : $"{type.Name}.{m.Name}";
                list.Add((m, label));
            }
            if (!any) _warnings.Add($"Method not found: {spec.Type}.{spec.Method}");
        }
        return list;
    }

    private static Type FindType(string assemblyHint, string typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName)) return null;
        if (!string.IsNullOrEmpty(assemblyHint))
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (!string.Equals(asm.GetName().Name, assemblyHint, StringComparison.OrdinalIgnoreCase)) continue;
                var t = asm.GetType(typeName, throwOnError: false);
                if (t != null) return t;
            }
        }
        return AccessTools.TypeByName(typeName);
    }

    private static void ProbePrefix(MethodBase __originalMethod)
    {
        if (!_active || _inProbe || __originalMethod == null) return;
        if (!BucketByMethod.TryGetValue(__originalMethod, out var bucket)) return;

        var stack = _tlsStack ??= new StackFrameSlot[MaxStackDepth];
        if (_tlsDepth >= MaxStackDepth) return;

        stack[_tlsDepth++] = new StackFrameSlot
        {
            BucketIndex = bucket.Index,
            StartQpc = Stopwatch.GetTimestamp(),
            ChildTicks = 0
        };
    }

    private static void ProbeFinalizer(MethodBase __originalMethod)
    {
        if (_tlsDepth <= 0) return;
        long endQpc = Stopwatch.GetTimestamp();
        var stack = _tlsStack;
        var slot = stack[--_tlsDepth];
        if (!_active) return;

        long elapsed = Math.Max(0, endQpc - slot.StartQpc);
        long self = Math.Max(0, elapsed - slot.ChildTicks);

        if (_tlsDepth > 0)
        {
            stack[_tlsDepth - 1].ChildTicks += elapsed;
        }

        if (slot.BucketIndex < 0 || slot.BucketIndex >= Buckets.Count) return;
        var bucket = Buckets[slot.BucketIndex];

        if (System.Threading.Thread.CurrentThread.ManagedThreadId != _mainThreadId)
        {
            System.Threading.Interlocked.Increment(ref bucket.OffThreadCalls);
            return;
        }

        bucket.Calls++;
        bucket.InclusiveTicks += elapsed;
        bucket.SelfTicks += self;

        int frame = Time.frameCount;
        if (bucket.LastFrame != frame)
        {
            if (bucket.FrameTicks > bucket.MaxFrameTicks) bucket.MaxFrameTicks = bucket.FrameTicks;
            bucket.LastFrame = frame;
            bucket.FrameTicks = elapsed;
        }
        else
        {
            bucket.FrameTicks += elapsed;
        }
        if (bucket.FrameTicks > bucket.MaxFrameTicks) bucket.MaxFrameTicks = bucket.FrameTicks;

        if (_captureCallers && _stackWalks < _maxStackWalks)
        {
            _inProbe = true;
            try
            {
                _stackWalks++;
                string caller = FindCaller();
                bucket.Callers.TryGetValue(caller, out long prev);
                bucket.Callers[caller] = prev + 1;
            }
            finally
            {
                _inProbe = false;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string FindCaller()
    {
        var trace = new StackTrace(2, false);
        int count = trace.FrameCount;
        for (int i = 0; i < count; i++)
        {
            var m = trace.GetFrame(i)?.GetMethod();
            var t = m?.DeclaringType;
            if (t == null) continue;
            if (t.Assembly == OwnAssembly || t.Assembly == HarmonyAssembly) continue;
            string fn = t.FullName ?? t.Name;
            if (fn.StartsWith("HarmonyLib.", StringComparison.Ordinal) ||
                fn.StartsWith("MonoMod.", StringComparison.Ordinal) ||
                fn.StartsWith("UnityEngine.Physics", StringComparison.Ordinal))
            {
                continue;
            }
            return $"{fn}.{m.Name}";
        }
        return "(unknown)";
    }
}
