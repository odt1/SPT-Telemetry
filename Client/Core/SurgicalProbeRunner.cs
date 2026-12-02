using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using HarmonyLib;
using Newtonsoft.Json;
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
    private static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;
    private static readonly double TicksToUs = 1_000_000.0 / Stopwatch.Frequency;

    [ThreadStatic] private static StackFrameSlot[] _tlsStack;
    [ThreadStatic] private static int _tlsDepth;
    [ThreadStatic] private static bool _inProbe;

    private static volatile ProbeSession _activeSession;
    private static int _generationCounter;

    private Harmony _harmony;
    private readonly List<MethodBase> _patchedMethods = new();
    private ProbeSession _session;
    private ProbeSpec _spec;
    private float _startAt;
    private float _endAt;
    private int _startFrame;
    private int _ticks;
    private readonly List<string> _warnings = new();
    private object _lastResult;
    private string _saveDir;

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
        _patchedMethods.Clear();

        var resolvedMethods = ResolveTargets(spec.Targets);
        if (resolvedMethods.Count == 0)
        {
            throw new InvalidOperationException($"No methods resolved for probe '{spec.Name}'. Warnings: {string.Join("; ", _warnings)}");
        }

        _harmony = new Harmony(ProbeHarmonyId);
        var prefix = new HarmonyMethod(typeof(SurgicalProbeRunner), nameof(ProbePrefix));
        var finalizer = new HarmonyMethod(typeof(SurgicalProbeRunner), nameof(ProbeFinalizer));

        // Seed generic-definition + parameter-signature map from ALL already-patched Harmony methods
        // to prevent Mono gshared closed-generic trampoline collisions with other mods or sibling targets.
        var seenGenericBodies = new Dictionary<string, MethodBase>(StringComparer.Ordinal);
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
            }
        }
        catch (Exception ex)
        {
            _warnings.Add($"Could not seed gshared guard from Harmony.GetAllPatchedMethods: {ex.Message}");
        }

        var buckets = new List<MethodBucket>(resolvedMethods.Count);
        var bucketByMethod = new Dictionary<MethodBase, MethodBucket>(resolvedMethods.Count);
        int patchedCount = 0;

        foreach (var (method, label) in resolvedMethods)
        {
            var decl = method.DeclaringType;
            string gKey = GetGenericBodyKey(method);
            if (gKey != null)
            {
                if (seenGenericBodies.TryGetValue(gKey, out var conflict) && !Equals(conflict, method))
                {
                    _warnings.Add(
                        $"Skipped gshared sibling '{decl?.FullName}.{method.Name}' (conflicts with '{conflict.DeclaringType?.FullName}.{conflict.Name}') to prevent Mono trampoline collision.");
                    continue;
                }
                seenGenericBodies[gKey] = method;
            }

            int ilSize = 0;
            try { ilSize = method.GetMethodBody()?.GetILAsByteArray()?.Length ?? 0; } catch { }
            bool maybeInlined = ilSize > 0 && ilSize <= 48 && !method.IsVirtual;

            var bucket = new MethodBucket
            {
                Index = buckets.Count,
                Label = label,
                Assembly = decl?.Assembly?.GetName()?.Name ?? "?",
                FullName = $"{decl?.FullName}.{method.Name}",
                IlSize = ilSize,
                MaybeInlined = maybeInlined
            };

            try
            {
                _harmony.Patch(method, prefix: prefix, finalizer: finalizer);
                _patchedMethods.Add(method);
                buckets.Add(bucket);
                bucketByMethod[method] = bucket;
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
        _ticks = 0;
        _activeSession = session;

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
        _ticks++;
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
            .Select(b => new
            {
                label = b.Label,
                assembly = b.Assembly,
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
            })
            .ToArray();

        _lastResult = new
        {
            status = "completed",
            name = _spec?.Name,
            elapsed_sec = Math.Round(elapsed, 3),
            frames,
            stack_walks = stackWalks,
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
                string tmpFile = file + ".tmp";
                File.WriteAllText(tmpFile, JsonConvert.SerializeObject(_lastResult, Formatting.Indented), new UTF8Encoding(false));
                RingRecorder.ReplaceFileAtomic(tmpFile, file);
            }
            catch (Exception ex)
            {
                Plugin.Log?.LogWarning($"[ODT-Telemetry] Failed writing probe result: {ex.Message}");
            }
        }

        EventBus.Emit("probe_stop", "probe", new { name = _spec?.Name, frames, methods = rows.Length });
        HudBanner.SetPersistent("probe", null);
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

        // Verify every tracked method was cleanly unpatched; force explicit unpatch if any residue remains.
        for (int i = 0; i < _patchedMethods.Count; i++)
        {
            var m = _patchedMethods[i];
            try
            {
                var info = Harmony.GetPatchInfo(m);
                if (info != null && info.Owners != null && info.Owners.Contains(ProbeHarmonyId))
                {
                    Plugin.Log?.LogWarning($"[ODT-Telemetry] Probe patch residue detected on {m.DeclaringType?.FullName}.{m.Name}; forcing explicit unpatch.");
                    var cleaner = h ?? new Harmony(ProbeHarmonyId);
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

    private static string GetGenericBodyKey(MethodBase method)
    {
        var decl = method?.DeclaringType;
        if (decl == null || !decl.IsGenericType) return null;

        var genDef = decl.GetGenericTypeDefinition();
        string defName = genDef.FullName ?? genDef.Name;

        MethodBase openMethod = null;
        try
        {
            int token = method.MetadataToken;
            const BindingFlags allDeclared = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var genMethods = genDef.GetMethods(allDeclared);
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
                var genCtors = genDef.GetConstructors(allDeclared);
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
        catch { }

        var sigSource = openMethod ?? method;
        ParameterInfo[] ps;
        try { ps = sigSource.GetParameters(); }
        catch { ps = Array.Empty<ParameterInfo>(); }

        if (ps.Length == 0)
        {
            return $"{defName}::{method.Name}()";
        }

        var sb = new StringBuilder(defName.Length + method.Name.Length + ps.Length * 24);
        sb.Append(defName).Append("::").Append(method.Name).Append('(');
        for (int i = 0; i < ps.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(FormatParamType(ps[i].ParameterType));
        }
        sb.Append(')');
        return sb.ToString();
    }

    private static string FormatParamType(Type pt)
    {
        if (pt == null) return "?";
        if (pt.IsGenericParameter) return $"!{pt.GenericParameterPosition}";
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
        var session = _activeSession;
        if (session == null || _inProbe || __originalMethod == null) return;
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
            StartQpc = Stopwatch.GetTimestamp(),
            ChildTicks = 0
        };
        __state = true;
    }

    private static void ProbeFinalizer(MethodBase __originalMethod, bool __state)
    {
        if (!__state || _inProbe || _tlsDepth <= 0) return;
        long endQpc = Stopwatch.GetTimestamp();
        var stack = _tlsStack;
        int topIdx = _tlsDepth - 1;
        if (!ReferenceEquals(stack[topIdx].Method, __originalMethod) &&
            !Equals(stack[topIdx].Method, __originalMethod))
        {
            return;
        }

        var slot = stack[topIdx];
        stack[topIdx] = default;
        _tlsDepth = topIdx;

        var session = _activeSession;
        if (session == null || session.Generation != slot.Generation) return;
        if (slot.BucketIndex < 0 || slot.BucketIndex >= session.Buckets.Length) return;

        long elapsed = Math.Max(0, endQpc - slot.StartQpc);
        long self = Math.Max(0, elapsed - slot.ChildTicks);

        if (_tlsDepth > 0 && stack[_tlsDepth - 1].Generation == slot.Generation)
        {
            stack[_tlsDepth - 1].ChildTicks += elapsed;
        }

        var bucket = session.Buckets[slot.BucketIndex];

        if (Thread.CurrentThread.ManagedThreadId != session.MainThreadId)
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
                _inProbe = true;
                try
                {
                    string caller = FindCaller();
                    bucket.Callers.TryGetValue(caller, out long prev);
                    bucket.Callers[caller] = prev + 1;
                }
                finally
                {
                    _inProbe = false;
                }
            }
            else
            {
                Interlocked.Decrement(ref session.StackWalks);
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
