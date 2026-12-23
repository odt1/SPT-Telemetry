using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Il2CppInterop.Common;
using Il2CppInterop.Common.Attributes;
using Newtonsoft.Json;
using SPTushonka.Reflection.Patching;
using UnityEngine;

namespace OdtTelemetry.Core;

// Time-boxed Harmony micro-profiler that attaches cleanly for a few seconds and unpatches
// itself completely (zero permanent Harmony detour residue). Uses a ThreadStatic nesting stack
// paired with per-patch Harmony `bool __state` balance tracking and an immutable volatile
// ProbeSession snapshot so worker threads never race teardown or contaminate a subsequent probe.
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
        public int ActiveDepth; // Main-thread recursion depth for this bucket
        public readonly Dictionary<string, long> Callers = new(StringComparer.Ordinal);
    }

    private sealed class ProbeSession
    {
        public readonly int Generation;
        public readonly Dictionary<MethodBase, MethodBucket> BucketByMethod;
        public readonly MethodBucket[] Buckets;
        public readonly int MainThreadId;
        public readonly bool CaptureCallers;
        public readonly int MaxStackWalks;
        public int StackWalks; // Interlocked

        public ProbeSession(
            int generation,
            Dictionary<MethodBase, MethodBucket> bucketByMethod,
            MethodBucket[] buckets,
            int mainThreadId,
            bool captureCallers,
            int maxStackWalks)
        {
            Generation = generation;
            BucketByMethod = bucketByMethod;
            Buckets = buckets;
            MainThreadId = mainThreadId;
            CaptureCallers = captureCallers;
            MaxStackWalks = maxStackWalks;
        }
    }

    private struct StackFrameSlot
    {
        public int Generation;
        public int BucketIndex;
        public MethodBase Method;
        public long StartQpc;
        public long ChildTicks;
    }

    private static readonly Assembly OwnAssembly = typeof(SurgicalProbeRunner).Assembly;
    private static readonly Assembly HarmonyAssembly = typeof(Harmony).Assembly;
    private static readonly double TicksToMs = 1000.0 / QpcClock.Frequency;
    private static readonly double TicksToUs = 1_000_000.0 / QpcClock.Frequency;

    [ThreadStatic] private static StackFrameSlot[] _tlsStack;
    [ThreadStatic] private static int _tlsDepth;
    [ThreadStatic] private static bool _inProbe;

    private sealed class DynamicProbePatch : ModulePatch
    {
        private readonly MethodBase _target;

        public DynamicProbePatch(MethodBase target)
            : base(ProbeHarmonyId)
        {
            _target = target;
        }

        protected override MethodBase GetTargetMethod() => _target;

        [PatchPrefix]
        private static void Prefix(MethodBase __originalMethod, out bool __state)
            => ProbePrefix(__originalMethod, out __state);

        [PatchFinalizer]
        private static void Finalizer(MethodBase __originalMethod, bool __state)
            => ProbeFinalizer(__originalMethod, __state);
    }

    private static volatile ProbeSession _activeSession;
    private static int _generationCounter;

    private readonly List<DynamicProbePatch> _activePatches = new();
    private readonly List<MethodBase> _patchedMethods = new();
    private ProbeSession _session;
    private ProbeSpec _spec;
    private float _startAt;
    private float _endAt;
    private int _startFrame;
    private readonly List<string> _warnings = new();
    private object _lastResult;
    private object _lastSummary;
    private string _saveDir;
    private volatile Task _lastWriteTask;

    internal bool IsRunning => _activeSession != null;
    internal object LastResult => _lastResult;

    internal object Start(ProbeSpec spec, string saveDir = null)
    {
        if (_activeSession != null) throw new InvalidOperationException("A surgical probe is already active.");
        if (spec == null || spec.Targets == null || spec.Targets.Count == 0)
            throw new ArgumentException("ProbeSpec requires at least one target.");

        float rawDuration = (float.IsNaN(spec.DurationSec) || float.IsInfinity(spec.DurationSec))
            ? 5.0f
            : spec.DurationSec;
        float effectiveDuration = Math.Clamp(rawDuration, 0.25f, 60f);

        int mainThreadId = Thread.CurrentThread.ManagedThreadId;
        _spec = spec;
        _saveDir = saveDir;
        _warnings.Clear();
        _activePatches.Clear();
        _patchedMethods.Clear();

        var resolvedMethods = ResolveTargets(spec.Targets);
        if (resolvedMethods.Count == 0)
        {
            throw new InvalidOperationException($"No methods resolved for probe '{spec.Name}'. Warnings: {string.Join("; ", _warnings)}");
        }

        int patchedCount = 0;
        try
        {
            // Seed generic-definition + native RVA maps from ALL already-patched Harmony methods
            // to prevent gshared or COMDAT-folded native RVA collisions with other mods or sibling targets.
            var seenGenericBodies = new Dictionary<string, MethodBase>(StringComparer.Ordinal);
            var seenNativeRvas = new Dictionary<ulong, MethodBase>();
            try
            {
                foreach (var existing in Harmony.GetAllPatchedMethods())
                {
                    if (existing == null) continue;
                    string existingKey = GetGenericBodyKey(existing);
                    if (existingKey != null && !seenGenericBodies.ContainsKey(existingKey))
                    {
                        seenGenericBodies[existingKey] = existing;
                    }
                    ulong existingRva = TryReadNativeRva(existing);
                    if (existingRva != 0 && !seenNativeRvas.ContainsKey(existingRva))
                    {
                        seenNativeRvas[existingRva] = existing;
                    }
                }
            }
            catch (Exception ex)
            {
                _warnings.Add($"Could not seed gshared/RVA guard from Harmony.GetAllPatchedMethods: {ex.Message}");
            }

            var buckets = new List<MethodBucket>(resolvedMethods.Count);
            var bucketByMethod = new Dictionary<MethodBase, MethodBucket>(resolvedMethods.Count);

            foreach (var (method, label) in resolvedMethods)
            {
                var decl = method.DeclaringType;
                string gKey = GetGenericBodyKey(method);
                if (gKey != null)
                {
                    if (seenGenericBodies.TryGetValue(gKey, out var conflict) && !Equals(conflict, method))
                    {
                        _warnings.Add(
                            $"Skipped gshared sibling '{decl?.FullName}.{method.Name}' (conflicts with '{conflict.DeclaringType?.FullName}.{conflict.Name}') to prevent trampoline collision.");
                        continue;
                    }
                    seenGenericBodies[gKey] = method;
                }

                // SPT 5.0 IL2CPP safety: never detour COMDAT-folded shared-body methods or duplicate native RVAs.
                try
                {
                    var sbAttr = method.GetCustomAttribute<SharedBodyAttribute>();
                    if (sbAttr != null && sbAttr.Count > 1)
                    {
                        _warnings.Add(
                            $"Skipped IL2CPP shared-body method '{decl?.FullName}.{method.Name}' (shared by {sbAttr.Count} methods).");
                        continue;
                    }
                }
                catch { }

                ulong nativeRva = TryReadNativeRva(method);
                if (nativeRva != 0)
                {
                    if (seenNativeRvas.TryGetValue(nativeRva, out var rvaConflict) && !Equals(rvaConflict, method))
                    {
                        _warnings.Add(
                            $"Skipped duplicate native RVA 0x{nativeRva:X} on '{decl?.FullName}.{method.Name}' (already targeted via '{rvaConflict.DeclaringType?.FullName}.{rvaConflict.Name}').");
                        continue;
                    }
                    seenNativeRvas[nativeRva] = method;
                }

                int ilSize = 0;
                try { ilSize = method.GetMethodBody()?.GetILAsByteArray()?.Length ?? 0; } catch { }
                bool maybeInlined = ilSize > 0 && ilSize <= 48 && !method.IsVirtual && nativeRva == 0;
                bool skipFullyInlined = false;
                try
                {
                    var inlAttr = method.GetCustomAttribute<InlinedIntoAttribute>();
                    var ccAttr = method.GetCustomAttribute<CallerCountAttribute>();
                    if (inlAttr != null && inlAttr.DirectCalls == 0)
                    {
                        string callersPreview = (inlAttr.Callers != null && inlAttr.Callers.Length > 0)
                            ? string.Join(", ", inlAttr.Callers.Take(3))
                            : "native callers";
                        _warnings.Add(
                            $"Skipped fully inlined IL2CPP method '{decl?.FullName}.{method.Name}' (DirectCalls=0, [InlinedInto({callersPreview})]).");
                        skipFullyInlined = true;
                    }
                    else if (inlAttr != null || (ccAttr != null && ccAttr.Count == 0))
                    {
                        maybeInlined = true;
                        if (inlAttr != null && inlAttr.Callers != null && inlAttr.Callers.Length > 0)
                        {
                            _warnings.Add(
                                $"Method '{decl?.FullName}.{method.Name}' is marked [InlinedInto({string.Join(", ", inlAttr.Callers.Take(3))})]; native callers may bypass detour.");
                        }
                    }
                }
                catch { }

                if (skipFullyInlined) continue;

                var bucket = new MethodBucket
                {
                    Index = buckets.Count,
                    Label = label,
                    Assembly = decl?.Assembly?.GetName()?.Name ?? "?",
                    FullName = $"{decl?.FullName}.{method.Name}",
                    IlSize = ilSize,
                    MaybeInlined = maybeInlined
                };

                DynamicProbePatch patch = null;
                try
                {
                    patch = new DynamicProbePatch(method);
                    patch.Enable();
                    _activePatches.Add(patch);
                    _patchedMethods.Add(method);
                    buckets.Add(bucket);
                    bucketByMethod[method] = bucket;
                    patchedCount++;
                }
                catch (Exception ex)
                {
                    try { patch?.Disable(); } catch { }
                    TelemetryRegistry.PruneEphemeralModulePatchMissing(nameof(DynamicProbePatch));
                    _warnings.Add($"Failed to patch {bucket.FullName}: {ex.Message}");
                }
            }

            if (patchedCount == 0)
            {
                throw new InvalidOperationException($"Probe '{spec.Name}' could not patch any target. Warnings: {string.Join("; ", _warnings)}");
            }

            int generation = Interlocked.Increment(ref _generationCounter);
            var session = new ProbeSession(
                generation,
                bucketByMethod,
                buckets.ToArray(),
                mainThreadId,
                spec.CaptureCallers,
                Math.Max(0, spec.MaxStackWalks));

            _session = session;
            _startAt = Time.realtimeSinceStartup;
            _endAt = _startAt + effectiveDuration;
            _startFrame = Time.frameCount;
            _activeSession = session;
        }
        catch
        {
            _activeSession = null;
            _session = null;
            Detach();
            throw;
        }

        EtwEmitter.Emit("ProbeStart", spec.Name);
        EventBus.Emit("probe_start", "probe", new { name = spec.Name, patched = patchedCount, duration_sec = effectiveDuration });
        HudBanner.SetPersistent("probe", $"PROBE {spec.Name} ({patchedCount} targets)");

        return new
        {
            status = "running",
            name = spec.Name,
            patched = patchedCount,
            duration_sec = effectiveDuration,
            warnings = _warnings.ToArray()
        };
    }

    internal void Tick()
    {
        if (_activeSession == null) return;
        if (Time.realtimeSinceStartup >= _endAt)
        {
            StopAndSummarize();
        }
    }

    internal object GetStatus()
    {
        bool running = _activeSession != null;
        return new
        {
            running,
            name = _spec?.Name,
            remaining_sec = running ? Math.Max(0f, _endAt - Time.realtimeSinceStartup) : 0f,
            last_result = _lastResult
        };
    }

    internal object GetStatusSummary()
    {
        bool running = _activeSession != null;
        return new
        {
            running,
            name = _spec?.Name,
            remaining_sec = running ? Math.Max(0f, _endAt - Time.realtimeSinceStartup) : 0f,
            last_result = _lastSummary
        };
    }

    internal void Shutdown()
    {
        if (_activeSession != null)
        {
            StopAndSummarize();
        }
        else
        {
            Detach();
        }
        var writeTask = _lastWriteTask;
        if (writeTask != null)
        {
            try { writeTask.Wait(1500); } catch { }
        }
    }

    private void StopAndSummarize()
    {
        var session = _session;
        _activeSession = null;
        _session = null;

        float elapsed = Math.Max(0.001f, Time.realtimeSinceStartup - _startAt);
        int frames = Math.Max(1, Time.frameCount - _startFrame);

        Detach();
        EtwEmitter.Emit("ProbeStop", _spec?.Name ?? "probe");

        var buckets = session?.Buckets ?? Array.Empty<MethodBucket>();
        int stackWalks = session != null
            ? Math.Min(session.MaxStackWalks, Volatile.Read(ref session.StackWalks))
            : 0;

        var rows = buckets
            .OrderByDescending(b => b.InclusiveTicks)
            .Select(b =>
            {
                var owner = ModOwnership.ResolveAssemblyName(b.Assembly);
                return new
                {
                    label = b.Label,
                    assembly = b.Assembly,
                    mod_guid = owner.IsPlugin ? owner.ModGuid : null,
                    mod_name = owner.IsPlugin ? owner.ModName : null,
                    method = b.FullName,
                    il_size = b.IlSize,
                    maybe_inlined = b.MaybeInlined,
                    calls = b.Calls,
                    calls_per_frame = Math.Round((double)b.Calls / frames, 3),
                    off_thread_calls = Interlocked.Read(ref b.OffThreadCalls),
                    inclusive_ms_total = Math.Round(b.InclusiveTicks * TicksToMs, 3),
                    inclusive_ms_per_frame = Math.Round(b.InclusiveTicks * TicksToMs / frames, 4),
                    self_ms_per_frame = Math.Round(b.SelfTicks * TicksToMs / frames, 4),
                    avg_us_per_call = b.Calls > 0 ? Math.Round(b.InclusiveTicks * TicksToUs / b.Calls, 3) : 0.0,
                    max_frame_ms = Math.Round(b.MaxFrameTicks * TicksToMs, 3),
                    top_callers = b.Callers.OrderByDescending(kv => kv.Value).Take(12)
                        .Select(kv => new { caller = kv.Key, calls = kv.Value }).ToArray()
                };
            })
            .ToArray();

        // Roll up per-mod / per-assembly exact CPU timings (most useful for `probe mods`).
        // Rank by self_ms_per_frame (additive without nested double-counting) and expose max_method_inclusive_ms_per_frame
        // alongside sum_inclusive_ms_per_frame (kept as inclusive_ms_per_frame for compatibility).
        var byMod = buckets
            .GroupBy(b =>
            {
                var o = ModOwnership.ResolveAssemblyName(b.Assembly);
                return o.IsPlugin ? o.ModGuid : (b.Assembly ?? "?");
            }, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var firstOwner = ModOwnership.ResolveAssemblyName(g.First().Assembly);
                long incTicks = g.Sum(x => x.InclusiveTicks);
                long maxMethodIncTicks = g.Max(x => x.InclusiveTicks);
                long selfTicks = g.Sum(x => x.SelfTicks);
                long calls = g.Sum(x => x.Calls);
                long maxTicks = g.Max(x => x.MaxFrameTicks);
                return new
                {
                    key = g.Key,
                    mod_guid = firstOwner.IsPlugin ? firstOwner.ModGuid : null,
                    mod_name = firstOwner.IsPlugin ? firstOwner.ModName : null,
                    assembly = g.First().Assembly,
                    category = firstOwner.Category,
                    methods_instrumented = g.Count(),
                    methods_hit = g.Count(x => x.Calls > 0),
                    calls,
                    calls_per_frame = Math.Round((double)calls / frames, 3),
                    self_ms_per_frame = Math.Round(selfTicks * TicksToMs / frames, 4),
                    inclusive_ms_per_frame = Math.Round(incTicks * TicksToMs / frames, 4),
                    max_method_inclusive_ms_per_frame = Math.Round(maxMethodIncTicks * TicksToMs / frames, 4),
                    max_frame_ms = Math.Round(maxTicks * TicksToMs, 3),
                    top_methods = g.Where(x => x.Calls > 0)
                        .OrderByDescending(x => x.SelfTicks)
                        .ThenByDescending(x => x.InclusiveTicks)
                        .Take(3)
                        .Select(x => new
                        {
                            method = x.FullName,
                            self_ms_per_frame = Math.Round(x.SelfTicks * TicksToMs / frames, 4),
                            inclusive_ms_per_frame = Math.Round(x.InclusiveTicks * TicksToMs / frames, 4),
                            calls_per_frame = Math.Round((double)x.Calls / frames, 3)
                        })
                        .ToArray()
                };
            })
            .OrderByDescending(m => m.self_ms_per_frame)
            .ThenByDescending(m => m.max_method_inclusive_ms_per_frame)
            .ThenByDescending(m => m.calls)
            .ToArray();

        _lastResult = new
        {
            status = "completed",
            name = _spec?.Name,
            elapsed_sec = Math.Round(elapsed, 3),
            frames,
            stack_walks = stackWalks,
            warnings = _warnings.ToArray(),
            by_mod = byMod,
            methods = rows
        };

        _lastSummary = new
        {
            status = "completed",
            name = _spec?.Name,
            elapsed_sec = Math.Round(elapsed, 3),
            frames,
            stack_walks = stackWalks,
            warnings_count = _warnings.Count,
            methods_instrumented = rows.Length,
            methods_hit = rows.Count(r => r.calls > 0),
            mods_count = byMod.Length,
            top_mods = byMod.Take(5).Select(m => new
            {
                mod = m.mod_name ?? m.key,
                self_ms_per_frame = m.self_ms_per_frame,
                inclusive_ms_per_frame = m.inclusive_ms_per_frame
            }).ToArray(),
            full_endpoint = "/probe/status"
        };

        if (!string.IsNullOrEmpty(_saveDir))
        {
            string saveDirSnap = _saveDir;
            string specNameSnap = _spec?.Name;
            object resultSnap = _lastResult;
            _lastWriteTask = Task.Run(() =>
            {
                string tmpFile = null;
                try
                {
                    string probesDir = Path.Combine(saveDirSnap, "probes");
                    Directory.CreateDirectory(probesDir);
                    string file = Path.Combine(probesDir, $"probe_{RingRecorder.SanitizeToken(specNameSnap)}_{DateTime.Now:HHmmss}.json");
                    tmpFile = file + ".tmp";
                    File.WriteAllText(tmpFile, JsonConvert.SerializeObject(resultSnap, Formatting.Indented), new UTF8Encoding(false));
                    RingRecorder.ReplaceFileAtomic(tmpFile, file);
                }
                catch (Exception ex)
                {
                    if (!string.IsNullOrEmpty(tmpFile))
                    {
                        try { if (File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
                    }
                    Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed writing probe result: {ex.Message}");
                }
            });
        }

        EventBus.Emit("probe_stop", "probe", new { name = _spec?.Name, frames, methods = rows.Length });
        HudBanner.SetPersistent("probe", null);
        HudBanner.Flash($"Probe DONE: {_spec?.Name} ({frames} frames)", 3.0f);
    }

    private void Detach()
    {
        for (int i = _activePatches.Count - 1; i >= 0; i--)
        {
            var patch = _activePatches[i];
            try { patch.Disable(); }
            catch (Exception ex) { Plugin.Log?.LogWarning($"[ODT-Telemetry] Probe Disable error: {ex.Message}"); }
        }
        _activePatches.Clear();

        // Verify every tracked method was cleanly unpatched; force explicit unpatch if any residue remains.
        Harmony cleaner = null;
        for (int i = 0; i < _patchedMethods.Count; i++)
        {
            var m = _patchedMethods[i];
            try
            {
                var info = Harmony.GetPatchInfo(m);
                if (info != null && info.Owners != null && info.Owners.Contains(ProbeHarmonyId))
                {
                    Plugin.Log?.LogWarning($"[ODT-Telemetry] Probe patch residue detected on {m.DeclaringType?.FullName}.{m.Name}; forcing explicit unpatch.");
                    cleaner ??= new Harmony(ProbeHarmonyId);
                    cleaner.Unpatch(m, HarmonyPatchType.All, ProbeHarmonyId);
                }
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[ODT-Telemetry] Probe cleanup verify error on {m.DeclaringType?.FullName}.{m.Name}: {ex.Message}");
            }
        }
        _patchedMethods.Clear();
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
            if (IsForbiddenProbeType(type, out string forbiddenReason))
            {
                _warnings.Add($"Skipped forbidden probe target '{type.FullName}': {forbiddenReason}.");
                continue;
            }

            IEnumerable<MethodBase> matches;
            if (spec.ParameterTypes != null)
            {
                Type[] pTypes = spec.ParameterTypes.Length == 0
                    ? Type.EmptyTypes
                    : spec.ParameterTypes.Select(pt => Type.GetType(pt, false) ?? FindType(null, pt)).ToArray();
                if (pTypes.Any(t => t == null))
                {
                    _warnings.Add($"Parameter type missing for {spec.Type}.{spec.Method}");
                    continue;
                }
                var m = AccessTools.Method(type, spec.Method, pTypes);
                matches = m != null && !m.IsAbstract && !m.ContainsGenericParameters
                    ? new MethodBase[] { m }
                    : Array.Empty<MethodBase>();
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
                if (IsForbiddenProbeType(m.DeclaringType, out string declForbiddenReason))
                {
                    _warnings.Add($"Skipped forbidden probe target '{m.DeclaringType?.FullName}.{m.Name}': {declForbiddenReason}.");
                    continue;
                }
                bool isExternOrIcall = m.GetMethodBody() == null ||
                    (m.GetMethodImplementationFlags() & MethodImplAttributes.InternalCall) != 0;
                if (isExternOrIcall)
                {
                    _warnings.Add($"Skipped extern/InternalCall method '{type.FullName}.{m.Name}' (cannot be safely unpatched by HarmonyX).");
                    continue;
                }

                if (!seen.Add(m)) continue;
                string label = !string.IsNullOrEmpty(spec.Label) ? spec.Label : $"{type.Name}.{m.Name}";
                list.Add((m, label));
            }
            if (!any) _warnings.Add($"Method not found: {spec.Type}.{spec.Method}");
        }
        return list;
    }

    private static bool IsForbiddenProbeType(Type type, out string reason)
    {
        reason = null;
        if (type == null) return false;

        var asm = type.Assembly;
        if (asm == OwnAssembly)
        {
            reason = "belongs to ODT-Telemetry itself (re-entrancy hazard)";
            return true;
        }
        if (asm == HarmonyAssembly)
        {
            reason = "belongs to HarmonyLib (patcher re-entrancy hazard)";
            return true;
        }

        string asmName = asm?.GetName()?.Name ?? string.Empty;
        string fullName = type.FullName ?? type.Name ?? string.Empty;
        if (asmName.StartsWith("MonoMod", StringComparison.OrdinalIgnoreCase) ||
            asmName.StartsWith("Il2CppInterop", StringComparison.OrdinalIgnoreCase) ||
            asmName.StartsWith("BepInEx", StringComparison.OrdinalIgnoreCase) ||
            asmName.Equals("SPTushonka.Reflection", StringComparison.OrdinalIgnoreCase) ||
            fullName.StartsWith("MonoMod.", StringComparison.Ordinal) ||
            fullName.StartsWith("HarmonyLib.", StringComparison.Ordinal) ||
            fullName.StartsWith("Il2CppInterop.", StringComparison.Ordinal))
        {
            reason = "belongs to MonoMod/HarmonyLib/Il2CppInterop/BepInEx runtime";
            return true;
        }

        if (type == typeof(QpcClock))
        {
            reason = "QpcClock is used inside the probe hook";
            return true;
        }
        if (type == typeof(Thread))
        {
            reason = "System.Threading.Thread is used inside the probe hook";
            return true;
        }
        if (type == typeof(UnityEngine.Time))
        {
            reason = "UnityEngine.Time is used inside the probe hook";
            return true;
        }

        for (Type cur = type; cur != null; cur = cur.DeclaringType)
        {
            if (cur == typeof(Dictionary<,>) ||
                (cur.IsGenericType && cur.GetGenericTypeDefinition() == typeof(Dictionary<,>)))
            {
                reason = "Dictionary<,> is used inside the probe hook";
                return true;
            }
        }

        return false;
    }

    internal static unsafe ulong TryReadNativeRva(MethodBase method)
    {
        try
        {
            var ptrField = Il2CppInteropUtils.GetIl2CppMethodInfoPointerFieldForGeneratedMethod(method);
            if (ptrField == null) return 0;
            if (ptrField.GetValue(null) is not IntPtr miPtr || miPtr == IntPtr.Zero) return 0;
            IntPtr fnPtr = *(IntPtr*)miPtr;
            if (fnPtr == IntPtr.Zero) return 0;
            ulong va = unchecked((ulong)fnPtr.ToInt64());
            ulong gaBase = Il2CppSymbolResolver.GameAssemblyBase;
            ulong gaSize = Il2CppSymbolResolver.GameAssemblySize;
            if (gaBase != 0 && va >= gaBase && va < gaBase + gaSize) return va - gaBase;
        }
        catch { }
        return 0;
    }

    private static string GetGenericBodyKey(MethodBase method)
    {
        var decl = method?.DeclaringType;
        if (decl == null) return null;

        bool declIsGeneric = decl.IsGenericType;
        var mi = method as MethodInfo;
        bool methodIsClosedGeneric = mi != null && mi.IsGenericMethod && !mi.IsGenericMethodDefinition;
        if (!declIsGeneric && !methodIsClosedGeneric) return null;

        string defTypeName;
        string typeArgShape = string.Empty;
        Type genTypeDef = null;
        if (declIsGeneric)
        {
            genTypeDef = decl.GetGenericTypeDefinition();
            defTypeName = genTypeDef.FullName ?? genTypeDef.Name;
            typeArgShape = FormatCanonicalGenericArgs(decl.GetGenericArguments());
        }
        else
        {
            defTypeName = decl.FullName ?? decl.Name;
        }

        string methodArgShape = methodIsClosedGeneric
            ? FormatCanonicalGenericArgs(mi.GetGenericArguments())
            : string.Empty;

        MethodBase openMethod = null;
        try
        {
            if (methodIsClosedGeneric)
            {
                openMethod = mi.GetGenericMethodDefinition();
            }

            if (declIsGeneric && genTypeDef != null)
            {
                int token = (openMethod ?? method).MetadataToken;
                const BindingFlags allDeclared = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                var genMethods = genTypeDef.GetMethods(allDeclared);
                for (int i = 0; i < genMethods.Length; i++)
                {
                    if (genMethods[i].MetadataToken == token)
                    {
                        openMethod = genMethods[i];
                        break;
                    }
                }
                if (openMethod == null)
                {
                    var genCtors = genTypeDef.GetConstructors(allDeclared);
                    for (int i = 0; i < genCtors.Length; i++)
                    {
                        if (genCtors[i].MetadataToken == token)
                        {
                            openMethod = genCtors[i];
                            break;
                        }
                    }
                }
            }
        }
        catch { }

        var sigSource = openMethod ?? method;
        ParameterInfo[] ps;
        try { ps = sigSource.GetParameters(); }
        catch { ps = Array.Empty<ParameterInfo>(); }

        var sb = new StringBuilder(defTypeName.Length + typeArgShape.Length + method.Name.Length + methodArgShape.Length + ps.Length * 24 + 8);
        sb.Append(defTypeName).Append(typeArgShape).Append("::").Append(method.Name).Append(methodArgShape).Append('(');
        for (int i = 0; i < ps.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(FormatParamType(ps[i].ParameterType));
        }
        sb.Append(')');
        return sb.ToString();
    }

    private static string FormatCanonicalGenericArgs(Type[] args)
    {
        if (args == null || args.Length == 0) return string.Empty;
        var sb = new StringBuilder(args.Length * 16 + 2);
        sb.Append('<');
        for (int i = 0; i < args.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(FormatCanonicalGenericArg(args[i]));
        }
        sb.Append('>');
        return sb.ToString();
    }

    private static string FormatCanonicalGenericArg(Type t)
    {
        if (t == null) return "?";
        if (t.IsGenericParameter) return "__Canon";
        if (!t.IsValueType) return "__Canon";
        if (t.IsGenericType)
        {
            var def = t.GetGenericTypeDefinition();
            return (def.FullName ?? def.Name) + FormatCanonicalGenericArgs(t.GetGenericArguments());
        }
        return t.FullName ?? t.Name;
    }

    private static string FormatParamType(Type pt)
    {
        if (pt == null) return "?";
        if (pt.IsGenericParameter)
        {
            return pt.DeclaringMethod != null
                ? $"!!{pt.GenericParameterPosition}"
                : $"!{pt.GenericParameterPosition}";
        }
        if (pt.IsByRef) return FormatParamType(pt.GetElementType()) + "&";
        if (pt.IsArray) return FormatParamType(pt.GetElementType()) + "[]";
        if (pt.IsGenericType)
        {
            var def = pt.GetGenericTypeDefinition();
            var args = pt.GetGenericArguments();
            var sb = new StringBuilder();
            sb.Append(def.FullName ?? def.Name).Append('[');
            for (int i = 0; i < args.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(FormatParamType(args[i]));
            }
            sb.Append(']');
            return sb.ToString();
        }
        return pt.FullName ?? pt.Name;
    }

    private static Type FindType(string assemblyHint, string typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName)) return null;
        typeName = typeName.Trim();

        // Split assembly-qualified strings ("Namespace.Type, AssemblyName, Version=...") on the first comma
        // outside generic bracket depth [...] so BepInEx Load-Neither plugin assemblies resolve cleanly.
        int bracketDepth = 0;
        int commaIdx = -1;
        for (int i = 0; i < typeName.Length; i++)
        {
            char c = typeName[i];
            if (c == '[') bracketDepth++;
            else if (c == ']' && bracketDepth > 0) bracketDepth--;
            else if (c == ',' && bracketDepth == 0)
            {
                commaIdx = i;
                break;
            }
        }
        if (commaIdx > 0)
        {
            string baseName = typeName.Substring(0, commaIdx).Trim();
            string asmPart = typeName.Substring(commaIdx + 1).Trim();
            int nextComma = asmPart.IndexOf(',');
            string parsedAsm = nextComma >= 0 ? asmPart.Substring(0, nextComma).Trim() : asmPart;
            string effectiveHint = string.IsNullOrEmpty(assemblyHint) ? parsedAsm : assemblyHint;

            Type resolved = FindType(effectiveHint, baseName);
            if (resolved != null) return resolved;

            return Type.GetType(typeName, ResolveLoadedAssembly, ResolveTypeFromAssembly, throwOnError: false);
        }

        if (typeName.EndsWith("&", StringComparison.Ordinal))
        {
            Type elem = FindType(assemblyHint, typeName.Substring(0, typeName.Length - 1));
            return elem?.MakeByRefType();
        }

        if (typeName.EndsWith("[]", StringComparison.Ordinal))
        {
            Type elem = FindType(assemblyHint, typeName.Substring(0, typeName.Length - 2));
            return elem?.MakeArrayType();
        }

        var assemblies = AppDomain.CurrentDomain.GetAssemblies();
        if (!string.IsNullOrEmpty(assemblyHint))
        {
            for (int i = 0; i < assemblies.Length; i++)
            {
                var asm = assemblies[i];
                if (!string.Equals(asm.GetName().Name, assemblyHint, StringComparison.OrdinalIgnoreCase)) continue;
                var t = asm.GetType(typeName, throwOnError: false);
                if (t != null) return t;
            }
        }

        Type viaCustomResolver = Type.GetType(typeName, ResolveLoadedAssembly, ResolveTypeFromAssembly, throwOnError: false);
        if (viaCustomResolver != null) return viaCustomResolver;

        for (int i = 0; i < assemblies.Length; i++)
        {
            var t = assemblies[i].GetType(typeName, throwOnError: false);
            if (t != null) return t;
        }

        return AccessTools.TypeByName(typeName);
    }

    private static Assembly ResolveLoadedAssembly(AssemblyName asmName)
    {
        if (asmName == null || string.IsNullOrEmpty(asmName.Name)) return null;
        var assemblies = AppDomain.CurrentDomain.GetAssemblies();
        for (int i = 0; i < assemblies.Length; i++)
        {
            if (string.Equals(assemblies[i].GetName().Name, asmName.Name, StringComparison.OrdinalIgnoreCase))
            {
                return assemblies[i];
            }
        }
        return null;
    }

    private static Type ResolveTypeFromAssembly(Assembly asm, string name, bool ignoreCase)
    {
        if (asm != null)
        {
            var t = asm.GetType(name, throwOnError: false, ignoreCase: ignoreCase);
            if (t != null) return t;
        }
        var assemblies = AppDomain.CurrentDomain.GetAssemblies();
        for (int i = 0; i < assemblies.Length; i++)
        {
            var t = assemblies[i].GetType(name, throwOnError: false, ignoreCase: ignoreCase);
            if (t != null) return t;
        }
        return null;
    }

    private static void ProbePrefix(MethodBase __originalMethod, out bool __state)
    {
        __state = false;
        if (_inProbe) return;
        var session = _activeSession;
        if (session == null || __originalMethod == null) return;

        _inProbe = true;
        try
        {
            if (!session.BucketByMethod.TryGetValue(__originalMethod, out var bucket)) return;

            var stack = _tlsStack ??= new StackFrameSlot[MaxStackDepth];
            if (_tlsDepth >= MaxStackDepth) return;

            if (Thread.CurrentThread.ManagedThreadId == session.MainThreadId)
            {
                bucket.ActiveDepth++;
            }

            stack[_tlsDepth++] = new StackFrameSlot
            {
                Generation = session.Generation,
                BucketIndex = bucket.Index,
                Method = __originalMethod,
                StartQpc = QpcClock.Now(),
                ChildTicks = 0
            };
            __state = true;
        }
        finally
        {
            _inProbe = false;
        }
    }

    private static void ProbeFinalizer(MethodBase __originalMethod, bool __state)
    {
        if (!__state || _inProbe || _tlsDepth <= 0) return;

        _inProbe = true;
        try
        {
            long endQpc = QpcClock.Now();
            var stack = _tlsStack;
            if (stack == null) return;
            var session = _activeSession;

            int topIdx = _tlsDepth - 1;
            int matchIdx = -1;
            for (int i = topIdx; i >= 0; i--)
            {
                if ((ReferenceEquals(stack[i].Method, __originalMethod) || Equals(stack[i].Method, __originalMethod)) &&
                    (session == null || stack[i].Generation == session.Generation))
                {
                    matchIdx = i;
                    break;
                }
            }
            if (matchIdx < 0 && session != null)
            {
                for (int i = topIdx; i >= 0; i--)
                {
                    if (ReferenceEquals(stack[i].Method, __originalMethod) || Equals(stack[i].Method, __originalMethod))
                    {
                        matchIdx = i;
                        break;
                    }
                }
            }
            if (matchIdx < 0) return;

            bool isMainThread = session != null && Thread.CurrentThread.ManagedThreadId == session.MainThreadId;
            for (int i = topIdx; i > matchIdx; i--)
            {
                var orphan = stack[i];
                if (isMainThread && session != null && orphan.Generation == session.Generation &&
                    orphan.BucketIndex >= 0 && orphan.BucketIndex < session.Buckets.Length)
                {
                    var orphanBucket = session.Buckets[orphan.BucketIndex];
                    if (orphanBucket.ActiveDepth > 0) orphanBucket.ActiveDepth--;
                }
                stack[i] = default;
            }

            var slot = stack[matchIdx];
            stack[matchIdx] = default;
            _tlsDepth = matchIdx;

            if (session == null || session.Generation != slot.Generation) return;
            if (slot.BucketIndex < 0 || slot.BucketIndex >= session.Buckets.Length) return;

            long elapsed = Math.Max(0, endQpc - slot.StartQpc);
            long self = Math.Max(0, elapsed - slot.ChildTicks);

            if (_tlsDepth > 0 && stack[_tlsDepth - 1].Generation == slot.Generation)
            {
                stack[_tlsDepth - 1].ChildTicks += elapsed;
            }

            var bucket = session.Buckets[slot.BucketIndex];

            if (!isMainThread)
            {
                Interlocked.Increment(ref bucket.OffThreadCalls);
                return;
            }

            if (bucket.ActiveDepth > 0) bucket.ActiveDepth--;
            bool isOutermost = bucket.ActiveDepth == 0;

            bucket.Calls++;
            bucket.SelfTicks += self;

            if (isOutermost)
            {
                bucket.InclusiveTicks += elapsed;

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
            }

            if (session.CaptureCallers && Volatile.Read(ref session.StackWalks) < session.MaxStackWalks)
            {
                int walkIdx = Interlocked.Increment(ref session.StackWalks);
                if (walkIdx <= session.MaxStackWalks)
                {
                    long walkStartQpc = QpcClock.Now();
                    string caller = FindCaller();
                    bucket.Callers.TryGetValue(caller, out long prev);
                    bucket.Callers[caller] = prev + 1;
                    long walkTicks = Math.Max(0, QpcClock.Now() - walkStartQpc);
                    if (_tlsDepth > 0 && stack[_tlsDepth - 1].Generation == slot.Generation)
                    {
                        stack[_tlsDepth - 1].ChildTicks += walkTicks;
                    }
                }
                else
                {
                    Interlocked.Decrement(ref session.StackWalks);
                }
            }
        }
        finally
        {
            _inProbe = false;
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
                fn.StartsWith("Il2CppInterop.", StringComparison.Ordinal) ||
                fn.StartsWith("UnityEngine.Physics", StringComparison.Ordinal))
            {
                continue;
            }
            return $"{fn}.{m.Name}";
        }
        if (Il2CppSymbolResolver.TryCaptureNativeCaller(out string nativeSym, out _))
        {
            return nativeSym;
        }
        return "(unknown)";
    }
}
