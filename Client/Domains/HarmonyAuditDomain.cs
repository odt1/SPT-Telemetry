using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Bootstrap;
using HarmonyLib;
using OdtTelemetry.Core;

namespace OdtTelemetry.Domains;

internal sealed class HarmonyAuditDomain : ITelemetryDomain
{
    private const int InlineSuspectIlBytes = 48;

    public string Name => "harmony";

    public void Register(TelemetryRegistry registry)
    {
        registry.RegisterSnapshot("harmony", SnapshotHarmony);
    }

    public void OnTick2Hz(ref WorldScalars scalars)
    {
    }

    public void OnShutdown()
    {
    }

    private object SnapshotHarmony(Dictionary<string, string> query)
    {
        bool collisionsOnly = IsTruthy(query, "collisions_only");
        bool includeAll = IsTruthy(query, "all") && !collisionsOnly;

        var patchedMethods = Harmony.GetAllPatchedMethods()?.ToList() ?? new List<MethodBase>();
        var perOwnerCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var collisions = new List<(int OwnerCount, string Target, object Entry)>();
        var inlineSuspects = new List<(int IlSize, string Target, object Entry)>();
        var asyncTranspilerHazards = new List<object>();
        var genericTypeGroups = new Dictionary<(string OpenTypeDef, string TypeCanonShape, string MethodName, string ParamSig), GenericTypeGroup>();
        var genericMethodGroups = new Dictionary<(string OpenTypeDef, string TypeCanonShape, string MethodName, string MethodCanonShape, string ParamSig), GenericMethodGroup>();
        var allMethods = includeAll ? new List<object>(patchedMethods.Count) : null;
        int processedCount = 0;

        for (int i = 0; i < patchedMethods.Count; i++)
        {
            MethodBase method = patchedMethods[i];
            if (method == null) continue;

            Patches info;
            try { info = Harmony.GetPatchInfo(method); }
            catch { continue; }
            if (info == null) continue;

            int totalPatches = (info.Prefixes?.Count ?? 0)
                + (info.Postfixes?.Count ?? 0)
                + (info.Transpilers?.Count ?? 0)
                + (info.Finalizers?.Count ?? 0)
                + (info.ILManipulators?.Count ?? 0);
            if (totalPatches == 0) continue;

            var owners = info.Owners != null
                ? info.Owners.Where(o => !string.IsNullOrEmpty(o)).Distinct(StringComparer.Ordinal).OrderBy(o => o, StringComparer.Ordinal).ToArray()
                : Array.Empty<string>();
            if (owners.Length == 0) continue;

            processedCount++;
            string target = FormatTarget(method);

            for (int o = 0; o < owners.Length; o++)
            {
                perOwnerCounts.TryGetValue(owners[o], out int prev);
                perOwnerCounts[owners[o]] = prev + 1;
            }

            // Detect Mono gshared trampoline collision hazard:
            // 1) Closed generic declaring types with reference-type generic args sharing an open method body.
            // 2) Closed generic methods with reference-type generic args (checked independently of decl.IsGenericType).
            // Generic arg shapes preserve distinct value-type full names while collapsing reference types to "__Canon".
            Type decl = method.DeclaringType;
            string openParamSig = null;
            string declCanonShape = (decl != null && decl.IsGenericType && !decl.IsGenericTypeDefinition)
                ? CanonicalizeGenericArgs(decl.GetGenericArguments())
                : string.Empty;
            if (decl != null && decl.IsGenericType && !decl.IsGenericTypeDefinition && HasReferenceGenericArg(decl.GetGenericArguments()))
            {
                string openTypeDef = decl.GetGenericTypeDefinition().FullName ?? decl.Name;
                openParamSig = FormatOpenParamSig(method);
                var gKey = (openTypeDef, declCanonShape, method.Name, openParamSig);
                if (!genericTypeGroups.TryGetValue(gKey, out var group))
                {
                    group = new GenericTypeGroup();
                    genericTypeGroups[gKey] = group;
                }
                group.ClosedDeclaringTypes.Add(decl);
                group.Targets.Add((target, owners));
            }

            if (method is MethodInfo mi && mi.IsGenericMethod && !mi.IsGenericMethodDefinition && HasReferenceGenericArg(mi.GetGenericArguments()))
            {
                MethodInfo openMi = mi.GetGenericMethodDefinition();
                string openTypeDef = (decl != null && decl.IsGenericType)
                    ? (decl.GetGenericTypeDefinition().FullName ?? decl.Name)
                    : (decl?.FullName ?? decl?.Name ?? "(global)");
                int arity = openMi.GetGenericArguments().Length;
                string gMethodName = $"{openMi.Name}`{arity}";
                string methodCanonShape = CanonicalizeGenericArgs(mi.GetGenericArguments());
                openParamSig ??= FormatOpenParamSig(method);
                var mKey = (openTypeDef, declCanonShape, gMethodName, methodCanonShape, openParamSig);
                if (!genericMethodGroups.TryGetValue(mKey, out var group))
                {
                    group = new GenericMethodGroup();
                    genericMethodGroups[mKey] = group;
                }
                group.ClosedMethods.Add(mi);
                group.Targets.Add((target, owners));
            }

            // Detect Harmony Transpiler / ILManipulator on C# compiler-generated IAsyncStateMachine.MoveNext()
            int ilTransformPatchCount = (info.Transpilers?.Count ?? 0) + (info.ILManipulators?.Count ?? 0);
            if (decl != null &&
                (string.Equals(method.Name, "MoveNext", StringComparison.Ordinal) ||
                 method.Name.EndsWith(".MoveNext", StringComparison.Ordinal)) &&
                ilTransformPatchCount > 0 &&
                typeof(IAsyncStateMachine).IsAssignableFrom(decl))
            {
                var transpilerOwners = (info.Transpilers ?? Enumerable.Empty<Patch>())
                    .Concat(info.ILManipulators ?? Enumerable.Empty<Patch>())
                    .Where(p => p != null && !string.IsNullOrEmpty(p.owner))
                    .Select(p => p.owner)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(o => o, StringComparer.Ordinal)
                    .ToArray();
                asyncTranspilerHazards.Add(new
                {
                    target,
                    declaring_type = decl.FullName ?? decl.Name,
                    outer_type = decl.DeclaringType?.FullName,
                    owners = transpilerOwners,
                    transpilers = FormatPatches(info.Transpilers),
                    il_manipulators = FormatPatches(info.ILManipulators),
                    note = "Harmony Transpiler or ILManipulator targeting IAsyncStateMachine.MoveNext() can break compiler-generated locals/branches under Mono; verify IL carefully."
                });
            }

            // Detect Mono JIT inlining risk on small non-virtual, non-abstract methods (excluding NoInlining)
            int ilSize = 0;
            bool noInlining = false;
            try
            {
                noInlining = (method.GetMethodImplementationFlags() & MethodImplAttributes.NoInlining) != 0;
            }
            catch { }

            if (!method.IsVirtual && !method.IsAbstract)
            {
                try { ilSize = method.GetMethodBody()?.GetILAsByteArray()?.Length ?? 0; }
                catch { ilSize = 0; }

                if (!noInlining && ilSize > 0 && ilSize <= InlineSuspectIlBytes)
                {
                    inlineSuspects.Add((ilSize, target, new
                    {
                        target,
                        il_size = ilSize,
                        is_static = method.IsStatic,
                        owners
                    }));
                }
            }

            bool isCollision = owners.Length >= 2;
            if (isCollision)
            {
                var prefixes = FormatPrefixes(info.Prefixes);
                var postfixes = FormatPatches(info.Postfixes);
                var transpilers = FormatPatches(info.Transpilers);
                var finalizers = FormatPatches(info.Finalizers);
                var ilManipulators = FormatPatches(info.ILManipulators);

                int boolPrefixCount = 0;
                if (info.Prefixes != null)
                {
                    for (int p = 0; p < info.Prefixes.Count; p++)
                    {
                        if (info.Prefixes[p]?.PatchMethod?.ReturnType == typeof(bool))
                        {
                            boolPrefixCount++;
                        }
                    }
                }

                var riskFlags = new List<string>();
                if (boolPrefixCount >= 2) riskFlags.Add("multi_bool_prefix");
                int ilTransformCount = (info.Transpilers?.Count ?? 0) + (info.ILManipulators?.Count ?? 0);
                if (ilTransformCount >= 2) riskFlags.Add("multi_transpiler");

                collisions.Add((owners.Length, target, new
                {
                    target,
                    owners,
                    prefixes,
                    postfixes,
                    transpilers,
                    finalizers,
                    il_manipulators = ilManipulators,
                    risk_flags = riskFlags.ToArray()
                }));
            }

            if (allMethods != null)
            {
                allMethods.Add(new
                {
                    target,
                    owners,
                    il_size = ilSize,
                    is_virtual = method.IsVirtual,
                    prefixes = info.Prefixes?.Count ?? 0,
                    postfixes = info.Postfixes?.Count ?? 0,
                    transpilers = info.Transpilers?.Count ?? 0,
                    finalizers = info.Finalizers?.Count ?? 0,
                    il_manipulators = info.ILManipulators?.Count ?? 0
                });
            }
        }

        var gsharedHazards = new List<object>();
        var coveredTargetSets = new HashSet<string>(StringComparer.Ordinal);

        foreach (var kv in genericTypeGroups)
        {
            if (kv.Value.ClosedDeclaringTypes.Count < 2) continue;
            string setSig = string.Join("|", kv.Value.Targets.Select(v => v.Target).OrderBy(s => s, StringComparer.Ordinal));
            coveredTargetSets.Add(setSig);
            gsharedHazards.Add(new
            {
                generic_type_definition = kv.Key.OpenTypeDef,
                method_name = kv.Key.MethodName,
                parameter_signature = kv.Key.ParamSig,
                distinct_closed_types = kv.Value.ClosedDeclaringTypes.Count,
                count = kv.Value.Targets.Count,
                closed_targets = kv.Value.Targets.Select(v => new { target = v.Target, owners = v.Owners }).ToArray()
            });
        }

        foreach (var kv in genericMethodGroups)
        {
            if (kv.Value.ClosedMethods.Count < 2) continue;
            string setSig = string.Join("|", kv.Value.Targets.Select(v => v.Target).OrderBy(s => s, StringComparer.Ordinal));
            if (!coveredTargetSets.Add(setSig)) continue;
            gsharedHazards.Add(new
            {
                generic_type_definition = kv.Key.OpenTypeDef,
                method_name = kv.Key.MethodName,
                parameter_signature = kv.Key.ParamSig,
                distinct_closed_methods = kv.Value.ClosedMethods.Count,
                count = kv.Value.Targets.Count,
                closed_targets = kv.Value.Targets.Select(v => new { target = v.Target, owners = v.Owners }).ToArray()
            });
        }

        var orderedOwners = perOwnerCounts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        var orderedCollisions = collisions
            .OrderByDescending(c => c.OwnerCount)
            .ThenBy(c => c.Target, StringComparer.Ordinal)
            .Select(c => c.Entry)
            .ToArray();

        var orderedInline = inlineSuspects
            .OrderBy(s => s.IlSize)
            .ThenBy(s => s.Target, StringComparer.Ordinal)
            .Select(s => s.Entry)
            .ToArray();

        string[] depErrors = Chainloader.DependencyErrors != null
            ? Chainloader.DependencyErrors.ToArray()
            : Array.Empty<string>();

        if (collisionsOnly)
        {
            return new
            {
                total_patched_methods = processedCount,
                total_collisions = orderedCollisions.Length,
                gshared_hazards_count = gsharedHazards.Count,
                async_transpiler_hazards_count = asyncTranspilerHazards.Count,
                inline_suspects_count = orderedInline.Length,
                per_owner_counts = orderedOwners,
                chainloader_dependency_errors = depErrors,
                collisions = orderedCollisions,
                async_transpiler_hazards = asyncTranspilerHazards
            };
        }

        if (includeAll)
        {
            return new
            {
                total_patched_methods = processedCount,
                total_collisions = orderedCollisions.Length,
                gshared_hazards_count = gsharedHazards.Count,
                async_transpiler_hazards_count = asyncTranspilerHazards.Count,
                inline_suspects_count = orderedInline.Length,
                per_owner_counts = orderedOwners,
                chainloader_dependency_errors = depErrors,
                collisions = orderedCollisions,
                gshared_hazards = gsharedHazards,
                async_transpiler_hazards = asyncTranspilerHazards,
                inline_suspects = orderedInline,
                all_methods = allMethods
            };
        }

        return new
        {
            total_patched_methods = processedCount,
            total_collisions = orderedCollisions.Length,
            gshared_hazards_count = gsharedHazards.Count,
            async_transpiler_hazards_count = asyncTranspilerHazards.Count,
            inline_suspects_count = orderedInline.Length,
            per_owner_counts = orderedOwners,
            chainloader_dependency_errors = depErrors,
            collisions = orderedCollisions,
            gshared_hazards = gsharedHazards,
            async_transpiler_hazards = asyncTranspilerHazards,
            inline_suspects = orderedInline
        };
    }

    private static bool HasReferenceGenericArg(Type[] args)
    {
        if (args == null || args.Length == 0) return false;
        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == null || arg.IsGenericParameter) continue;
            if (!arg.IsValueType) return true;
            if (arg.IsGenericType && !arg.IsGenericTypeDefinition && HasReferenceGenericArg(arg.GetGenericArguments()))
            {
                return true;
            }
        }
        return false;
    }

    private static string CanonicalizeGenericArgs(Type[] args)
    {
        if (args == null || args.Length == 0) return string.Empty;
        return "[" + string.Join(",", args.Select(CanonicalizeGenericArg)) + "]";
    }

    private static string CanonicalizeGenericArg(Type t)
    {
        if (t == null) return "?";
        if (t.IsGenericParameter)
        {
            return t.DeclaringMethod != null ? $"!!{t.GenericParameterPosition}" : $"!{t.GenericParameterPosition}";
        }
        if (!t.IsValueType)
        {
            return "__Canon";
        }
        if (t.IsGenericType)
        {
            string defName = t.GetGenericTypeDefinition().FullName ?? t.Name;
            string args = string.Join(",", t.GetGenericArguments().Select(CanonicalizeGenericArg));
            return $"{defName}[{args}]";
        }
        return t.FullName ?? t.Name;
    }

    private static string FormatOpenParamSig(MethodBase method)
    {
        MethodBase sigSource = method is MethodInfo mi && mi.IsGenericMethod && !mi.IsGenericMethodDefinition
            ? mi.GetGenericMethodDefinition()
            : method;
        try
        {
            var resolved = method.Module?.ResolveMethod(method.MetadataToken);
            if (resolved != null) sigSource = resolved;
        }
        catch { }

        ParameterInfo[] ps;
        try { ps = sigSource.GetParameters(); }
        catch { ps = Array.Empty<ParameterInfo>(); }

        if (ps.Length == 0) return "()";
        return "(" + string.Join(", ", ps.Select(p => FormatParamTypeName(p.ParameterType))) + ")";
    }

    private static string FormatParamTypeName(Type t)
    {
        if (t == null) return "?";
        if (t.IsGenericParameter)
        {
            return t.DeclaringMethod != null ? $"!!{t.GenericParameterPosition}" : $"!{t.GenericParameterPosition}";
        }
        if (t.IsByRef) return FormatParamTypeName(t.GetElementType()) + "&";
        if (t.IsArray) return FormatParamTypeName(t.GetElementType()) + "[]";
        if (t.IsGenericType)
        {
            string defName = t.GetGenericTypeDefinition().FullName ?? t.Name;
            string args = string.Join(",", t.GetGenericArguments().Select(FormatParamTypeName));
            return $"{defName}[{args}]";
        }
        return t.FullName ?? t.Name;
    }

    private static string FormatTarget(MethodBase method)
    {
        Type decl = method.DeclaringType;
        string asmName = decl?.Assembly?.GetName()?.Name ?? "?";
        string typeName = decl?.FullName ?? decl?.Name ?? "(global)";
        string methodPart = method.Name;
        if (method is MethodInfo mi && mi.IsGenericMethod && !mi.IsGenericMethodDefinition)
        {
            try
            {
                Type[] gArgs = mi.GetGenericArguments();
                if (gArgs != null && gArgs.Length > 0)
                {
                    methodPart += "<" + string.Join(", ", gArgs.Select(a => a?.FullName ?? a?.Name ?? "?")) + ">";
                }
            }
            catch { }
        }
        ParameterInfo[] ps;
        try { ps = method.GetParameters(); }
        catch { ps = Array.Empty<ParameterInfo>(); }

        if (ps.Length == 0)
        {
            return $"{asmName}:{typeName}.{methodPart}";
        }
        string sig = string.Join(", ", ps.Select(p => p.ParameterType.Name));
        return $"{asmName}:{typeName}.{methodPart}({sig})";
    }

    private static object[] FormatPrefixes(IReadOnlyCollection<Patch> patches)
    {
        if (patches == null || patches.Count == 0) return Array.Empty<object>();
        return patches
            .Where(p => p != null)
            .OrderByDescending(p => p.priority)
            .ThenBy(p => p.index)
            .Select(p => (object)new
            {
                owner = p.owner,
                method = FormatPatchMethod(p.PatchMethod),
                priority = p.priority,
                index = p.index,
                returns_bool_skip_risk = p.PatchMethod?.ReturnType == typeof(bool)
            })
            .ToArray();
    }

    private static object[] FormatPatches(IReadOnlyCollection<Patch> patches)
    {
        if (patches == null || patches.Count == 0) return Array.Empty<object>();
        return patches
            .Where(p => p != null)
            .OrderByDescending(p => p.priority)
            .ThenBy(p => p.index)
            .Select(p => (object)new
            {
                owner = p.owner,
                method = FormatPatchMethod(p.PatchMethod),
                priority = p.priority,
                index = p.index
            })
            .ToArray();
    }

    private static string FormatPatchMethod(MethodInfo mi)
    {
        if (mi == null) return "(null)";
        string typeName = mi.DeclaringType?.FullName ?? mi.DeclaringType?.Name ?? "(global)";
        return $"{typeName}.{mi.Name}";
    }

    private static bool IsTruthy(Dictionary<string, string> query, string key)
    {
        if (query == null || !query.TryGetValue(key, out string val) || string.IsNullOrEmpty(val)) return false;
        return string.Equals(val, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(val, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(val, "yes", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class GenericTypeGroup
    {
        public readonly HashSet<Type> ClosedDeclaringTypes = new();
        public readonly List<(string Target, string[] Owners)> Targets = new();
    }

    private sealed class GenericMethodGroup
    {
        public readonly HashSet<MethodInfo> ClosedMethods = new();
        public readonly List<(string Target, string[] Owners)> Targets = new();
    }
}
