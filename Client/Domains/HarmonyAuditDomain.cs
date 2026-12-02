using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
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
        var genericGroups = new Dictionary<string, List<(string Target, string[] Owners)>>(StringComparer.Ordinal);
        var allMethods = includeAll ? new List<object>(patchedMethods.Count) : null;

        for (int i = 0; i < patchedMethods.Count; i++)
        {
            MethodBase method = patchedMethods[i];
            if (method == null) continue;

            Patches info;
            try { info = Harmony.GetPatchInfo(method); }
            catch { continue; }
            if (info == null) continue;

            string target = FormatTarget(method);
            var owners = info.Owners != null
                ? info.Owners.Where(o => !string.IsNullOrEmpty(o)).Distinct(StringComparer.Ordinal).OrderBy(o => o, StringComparer.Ordinal).ToArray()
                : Array.Empty<string>();

            for (int o = 0; o < owners.Length; o++)
            {
                perOwnerCounts.TryGetValue(owners[o], out int prev);
                perOwnerCounts[owners[o]] = prev + 1;
            }

            // Detect Mono gshared trampoline collision hazard: closed generic types/methods sharing the same generic body
            Type decl = method.DeclaringType;
            if (decl != null && decl.IsGenericType)
            {
                string gDef = decl.GetGenericTypeDefinition().FullName ?? decl.Name;
                string gKey = $"{gDef}::{method.Name}";
                if (!genericGroups.TryGetValue(gKey, out var gList))
                {
                    gList = new List<(string, string[])>();
                    genericGroups[gKey] = gList;
                }
                gList.Add((target, owners));
            }
            else if (method is MethodInfo mi && mi.IsGenericMethod)
            {
                string gDef = decl?.FullName ?? decl?.Name ?? "(global)";
                string gName = mi.GetGenericMethodDefinition().Name + "<>";
                string gKey = $"{gDef}::{gName}";
                if (!genericGroups.TryGetValue(gKey, out var gList))
                {
                    gList = new List<(string, string[])>();
                    genericGroups[gKey] = gList;
                }
                gList.Add((target, owners));
            }

            // Detect Mono JIT inlining risk on small non-virtual, non-abstract methods
            int ilSize = 0;
            if (!method.IsVirtual && !method.IsAbstract)
            {
                try { ilSize = method.GetMethodBody()?.GetILAsByteArray()?.Length ?? 0; }
                catch { ilSize = 0; }

                if (ilSize > 0 && ilSize <= InlineSuspectIlBytes)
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
                if (info.Transpilers != null && info.Transpilers.Count >= 2) riskFlags.Add("multi_transpiler");

                collisions.Add((owners.Length, target, new
                {
                    target,
                    owners,
                    prefixes,
                    postfixes,
                    transpilers,
                    finalizers,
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
                    finalizers = info.Finalizers?.Count ?? 0
                });
            }
        }

        var gsharedHazards = new List<object>();
        foreach (var kv in genericGroups)
        {
            if (kv.Value.Count < 2) continue;
            int sep = kv.Key.IndexOf("::", StringComparison.Ordinal);
            string gDef = sep >= 0 ? kv.Key.Substring(0, sep) : kv.Key;
            string mName = sep >= 0 ? kv.Key.Substring(sep + 2) : string.Empty;
            gsharedHazards.Add(new
            {
                generic_type_definition = gDef,
                method_name = mName,
                count = kv.Value.Count,
                closed_targets = kv.Value.Select(v => new { target = v.Target, owners = v.Owners }).ToArray()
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
                total_patched_methods = patchedMethods.Count,
                total_collisions = orderedCollisions.Length,
                gshared_hazards_count = gsharedHazards.Count,
                inline_suspects_count = orderedInline.Length,
                per_owner_counts = orderedOwners,
                chainloader_dependency_errors = depErrors,
                collisions = orderedCollisions
            };
        }

        if (includeAll)
        {
            return new
            {
                total_patched_methods = patchedMethods.Count,
                total_collisions = orderedCollisions.Length,
                gshared_hazards_count = gsharedHazards.Count,
                inline_suspects_count = orderedInline.Length,
                per_owner_counts = orderedOwners,
                chainloader_dependency_errors = depErrors,
                collisions = orderedCollisions,
                gshared_hazards = gsharedHazards,
                inline_suspects = orderedInline,
                all_methods = allMethods
            };
        }

        return new
        {
            total_patched_methods = patchedMethods.Count,
            total_collisions = orderedCollisions.Length,
            gshared_hazards_count = gsharedHazards.Count,
            inline_suspects_count = orderedInline.Length,
            per_owner_counts = orderedOwners,
            chainloader_dependency_errors = depErrors,
            collisions = orderedCollisions,
            gshared_hazards = gsharedHazards,
            inline_suspects = orderedInline
        };
    }

    private static string FormatTarget(MethodBase method)
    {
        Type decl = method.DeclaringType;
        string asmName = decl?.Assembly?.GetName()?.Name ?? "?";
        string typeName = decl?.FullName ?? decl?.Name ?? "(global)";
        ParameterInfo[] ps;
        try { ps = method.GetParameters(); }
        catch { ps = Array.Empty<ParameterInfo>(); }

        if (ps.Length == 0)
        {
            return $"{asmName}:{typeName}.{method.Name}";
        }
        string sig = string.Join(", ", ps.Select(p => p.ParameterType.Name));
        return $"{asmName}:{typeName}.{method.Name}({sig})";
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
}
