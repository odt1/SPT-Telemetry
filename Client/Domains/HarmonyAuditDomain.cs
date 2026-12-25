using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using Il2CppInterop.Common;
using Il2CppInterop.Common.Attributes;
using OdtTelemetry.Core;
using SPTushonka.Reflection.Patching;

namespace OdtTelemetry.Domains;

internal sealed class HarmonyAuditDomain : ITelemetryDomain
{
    private const int InlineSuspectIlBytes = 48;

    private static readonly Dictionary<MethodBase, string[]> PatchApiTouchCache = new();

    public string Name => "harmony";

    public void Register(TelemetryRegistry registry)
    {
        registry.RegisterSnapshot("harmony", SnapshotHarmony, "collisions_only", "all", "include_targets");
    }

    public void OnTick2Hz(ref WorldScalars scalars)
    {
    }

    public void OnShutdown()
    {
        PatchApiTouchCache.Clear();
    }

    private object SnapshotHarmony(Dictionary<string, string> query)
    {
        bool collisionsOnly = IsTruthy(query, "collisions_only");
        bool includeAll = IsTruthy(query, "all") && !collisionsOnly;
        bool includeTargets = !collisionsOnly && (!query.TryGetValue("include_targets", out string itRaw) || !string.Equals(itRaw, "false", StringComparison.OrdinalIgnoreCase));

        var patchedMethods = Harmony.GetAllPatchedMethods()?.ToList() ?? new List<MethodBase>();
        var perOwnerCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var collisions = new List<(int OwnerCount, string Target, object Entry)>();
        var inlineSuspects = new List<(int IlSize, string Target, object Entry)>();
        var sharedBodyPatched = new List<object>();
        var rvaToTargets = new Dictionary<ulong, List<(string Target, string[] Owners)>>();
        var asyncTranspilerHazards = new List<object>();
        var allTargets = includeTargets ? new Dictionary<string, string[]>(StringComparer.Ordinal) : null;
        var typeOwners = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        var subAgg = new Dictionary<string, (HashSet<string> Mods, int Methods, int Colls, int TypeOverlaps, HashSet<string> Apis)>(StringComparer.OrdinalIgnoreCase);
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

            // SPT 5.0 IL2CPP native audit: inspect [CallerCount], [InlinedInto], [SharedBody], and native GameAssembly RVA.
            int ilSize = 0;
            int? callerCount = null;
            string[] inlinedIntoCallers = null;
            int? sharedBodyCount = null;
            ulong nativeRva = 0;

            try
            {
                var ccAttr = method.GetCustomAttribute<CallerCountAttribute>();
                if (ccAttr != null) callerCount = ccAttr.Count;
            }
            catch { }

            try
            {
                var inlAttr = method.GetCustomAttribute<InlinedIntoAttribute>();
                if (inlAttr != null)
                {
                    inlinedIntoCallers = inlAttr.Callers ?? Array.Empty<string>();
                }
            }
            catch { }

            try
            {
                var sbAttr = method.GetCustomAttribute<SharedBodyAttribute>();
                if (sbAttr != null)
                {
                    sharedBodyCount = sbAttr.Count;
                    sharedBodyPatched.Add(new
                    {
                        target,
                        shared_count = sbAttr.Count,
                        sample_methods = sbAttr.Methods ?? Array.Empty<string>(),
                        owners
                    });
                }
            }
            catch { }

            nativeRva = TryReadNativeMethodRva(method);
            if (nativeRva != 0)
            {
                if (!rvaToTargets.TryGetValue(nativeRva, out var rvaList))
                {
                    rvaList = new List<(string, string[])>();
                    rvaToTargets[nativeRva] = rvaList;
                }
                rvaList.Add((target, owners));
            }

            if (inlinedIntoCallers != null || (callerCount.HasValue && callerCount.Value == 0))
            {
                inlineSuspects.Add((callerCount ?? 0, target, new
                {
                    target,
                    caller_count = callerCount,
                    inlined_into = inlinedIntoCallers ?? Array.Empty<string>(),
                    native_rva = nativeRva != 0 ? $"0x{nativeRva:X}" : null,
                    is_static = method.IsStatic,
                    owners
                }));
            }
            else if (!method.IsVirtual && !method.IsAbstract && !IsIl2CppWrapperMethod(method))
            {
                bool noInlining = false;
                try { noInlining = (method.GetMethodImplementationFlags() & MethodImplAttributes.NoInlining) != 0; } catch { }
                try { ilSize = method.GetMethodBody()?.GetILAsByteArray()?.Length ?? 0; } catch { ilSize = 0; }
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

            // Resolve SPT ModulePatch class-name Harmony IDs back to friendly plugin / assembly names via ModOwnership.
            string[] friendlyMods = ResolveFriendlyPatchMods(info, owners);
            string declName = decl?.FullName ?? decl?.Name ?? string.Empty;
            string subsystem = OdtTelemetry.Shared.Analysis.DiagHeuristics.ClassifyHarmonySubsystem(declName, method.Name);

            bool isCollision = friendlyMods.Length >= 2 || owners.Length >= 2;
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

                collisions.Add((friendlyMods.Length, target, new
                {
                    target,
                    subsystem,
                    owners = friendlyMods,
                    raw_owners = owners,
                    prefixes,
                    postfixes,
                    transpilers,
                    finalizers,
                    il_manipulators = ilManipulators,
                    risk_flags = riskFlags.ToArray()
                }));
            }

            if (allTargets != null)
            {
                allTargets[target] = friendlyMods;
            }

            // Universal 3-level subsystem ownership & IL side-effect map (zero mod cooperation needed)
            if (!subAgg.TryGetValue(subsystem, out var srec))
                srec = (new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0, 0, 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            srec.Methods++;
            if (friendlyMods.Length >= 2) srec.Colls++;
            for (int o = 0; o < friendlyMods.Length; o++) srec.Mods.Add(friendlyMods[o]);
            foreach (string api in ScanPatchesApiTouches(info)) srec.Apis.Add(api);
            subAgg[subsystem] = srec;

            if (!string.IsNullOrEmpty(declName))
            {
                if (!typeOwners.TryGetValue(declName, out var tset))
                {
                    tset = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    typeOwners[declName] = tset;
                }
                for (int o = 0; o < friendlyMods.Length; o++) tset.Add(friendlyMods[o]);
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

        string[] depErrors = IL2CPPChainloader.Instance?.DependencyErrors != null
            ? IL2CPPChainloader.Instance.DependencyErrors.ToArray()
            : Array.Empty<string>();
        string[] modulePatchMissing = ReadModulePatchMissing();
        object[] sharedBodyGuards = ReadSharedBodyGuards();
        var nativeRvaCollisions = rvaToTargets
            .Where(kv => kv.Value.Count >= 2)
            .OrderByDescending(kv => kv.Value.Count)
            .Select(kv => new
            {
                native_rva = $"0x{kv.Key:X}",
                count = kv.Value.Count,
                targets = kv.Value.Select(v => new { target = v.Target, owners = v.Owners }).ToArray()
            })
            .ToArray();

        if (collisionsOnly)
        {
            return new
            {
                total_patched_methods = processedCount,
                total_collisions = orderedCollisions.Length,
                native_rva_collisions_count = nativeRvaCollisions.Length,
                shared_body_patched_count = sharedBodyPatched.Count,
                shared_body_guards_count = sharedBodyGuards.Length,
                module_patch_missing_count = modulePatchMissing.Length,
                gshared_hazards_count = gsharedHazards.Count,
                async_transpiler_hazards_count = asyncTranspilerHazards.Count,
                inline_suspects_count = orderedInline.Length,
                per_owner_counts = orderedOwners,
                chainloader_dependency_errors = depErrors,
                module_patch_missing = modulePatchMissing,
                shared_body_guards = sharedBodyGuards,
                native_rva_collisions = nativeRvaCollisions,
                collisions = orderedCollisions,
                async_transpiler_hazards = asyncTranspilerHazards
            };
        }

        var sameTypeOverlaps = new List<object>();
        foreach (var kv in typeOwners.Where(x => x.Value.Count >= 2).OrderByDescending(x => x.Value.Count).ThenBy(x => x.Key, StringComparer.Ordinal))
        {
            string sub = OdtTelemetry.Shared.Analysis.DiagHeuristics.ClassifyHarmonySubsystem(kv.Key, string.Empty);
            if (subAgg.TryGetValue(sub, out var sr))
            {
                sr.TypeOverlaps++;
                subAgg[sub] = sr;
            }
            sameTypeOverlaps.Add(new
            {
                declaring_type = kv.Key,
                subsystem = sub,
                owners = kv.Value.OrderBy(o => o, StringComparer.OrdinalIgnoreCase).ToArray()
            });
        }

        var subsystemSuspects = subAgg
            .OrderBy(kv => string.Equals(kv.Key, "Other", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenByDescending(kv => kv.Value.Colls * 10 + kv.Value.TypeOverlaps * 3 + kv.Value.Mods.Count)
            .Select(kv => new
            {
                subsystem = kv.Key,
                mods = kv.Value.Mods.OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToArray(),
                patched_method_count = kv.Value.Methods,
                same_method_collisions = kv.Value.Colls,
                same_type_overlaps = kv.Value.TypeOverlaps,
                api_touches = kv.Value.Apis.OrderBy(a => a, StringComparer.OrdinalIgnoreCase).ToArray()
            })
            .ToArray();

        if (includeAll)
        {
            return new
            {
                total_patched_methods = processedCount,
                total_collisions = orderedCollisions.Length,
                native_rva_collisions_count = nativeRvaCollisions.Length,
                shared_body_patched_count = sharedBodyPatched.Count,
                shared_body_guards_count = sharedBodyGuards.Length,
                module_patch_missing_count = modulePatchMissing.Length,
                gshared_hazards_count = gsharedHazards.Count,
                async_transpiler_hazards_count = asyncTranspilerHazards.Count,
                inline_suspects_count = orderedInline.Length,
                per_owner_counts = orderedOwners,
                chainloader_dependency_errors = depErrors,
                module_patch_missing = modulePatchMissing,
                shared_body_guards = sharedBodyGuards,
                shared_body_patched = sharedBodyPatched,
                native_rva_collisions = nativeRvaCollisions,
                collisions = orderedCollisions,
                same_type_overlaps = sameTypeOverlaps,
                subsystem_suspects = subsystemSuspects,
                all_targets = allTargets,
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
            native_rva_collisions_count = nativeRvaCollisions.Length,
            shared_body_patched_count = sharedBodyPatched.Count,
            shared_body_guards_count = sharedBodyGuards.Length,
            module_patch_missing_count = modulePatchMissing.Length,
            gshared_hazards_count = gsharedHazards.Count,
            async_transpiler_hazards_count = asyncTranspilerHazards.Count,
            inline_suspects_count = orderedInline.Length,
            per_owner_counts = orderedOwners,
            chainloader_dependency_errors = depErrors,
            module_patch_missing = modulePatchMissing,
            shared_body_guards = sharedBodyGuards,
            shared_body_patched = sharedBodyPatched,
            native_rva_collisions = nativeRvaCollisions,
            collisions = orderedCollisions,
            same_type_overlaps = sameTypeOverlaps,
            subsystem_suspects = subsystemSuspects,
            all_targets = allTargets,
            gshared_hazards = gsharedHazards,
            async_transpiler_hazards = asyncTranspilerHazards,
            inline_suspects = orderedInline
        };
    }

    private static bool IsIl2CppWrapperMethod(MethodBase method)
    {
        try
        {
            return Il2CppInteropUtils.GetIl2CppMethodInfoPointerFieldForGeneratedMethod(method) != null;
        }
        catch
        {
            return false;
        }
    }

    private static unsafe ulong TryReadNativeMethodRva(MethodBase method)
    {
        try
        {
            FieldInfo ptrField = Il2CppInteropUtils.GetIl2CppMethodInfoPointerFieldForGeneratedMethod(method);
            if (ptrField == null) return 0;
            object raw = ptrField.GetValue(null);
            if (raw is not IntPtr methodInfoPtr || methodInfoPtr == IntPtr.Zero) return 0;
            // First field of Il2CppMethodInfo is Il2CppMethodPointer methodPointer
            IntPtr fnPtr = *(IntPtr*)methodInfoPtr;
            if (fnPtr == IntPtr.Zero) return 0;
            ulong va = unchecked((ulong)fnPtr.ToInt64());
            ulong gaBase = Il2CppSymbolResolver.GameAssemblyBase;
            ulong gaSize = Il2CppSymbolResolver.GameAssemblySize;
            if (gaBase != 0 && va >= gaBase && va < gaBase + gaSize)
            {
                return va - gaBase;
            }
        }
        catch { }
        return 0;
    }

    private static string[] ReadModulePatchMissing()
    {
        try
        {
            FieldInfo fi = typeof(ModulePatch).GetField("Missing", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (fi?.GetValue(null) is IEnumerable<string> list)
            {
                return list.ToArray();
            }
        }
        catch { }
        return Array.Empty<string>();
    }

    private static object[] ReadSharedBodyGuards()
    {
        var results = new List<object>();
        try
        {
            Type guardType = AccessTools.TypeByName("Il2CppInterop.HarmonySupport.SharedBodyGuard");
            if (guardType == null) return Array.Empty<object>();
            FieldInfo guardsField = guardType.GetField("_guards", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (guardsField?.GetValue(null) is not Array arr || arr.Length == 0) return Array.Empty<object>();

            const BindingFlags instFlags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            FieldInfo methodField = guardType.GetField("_method", instFlags);
            FieldInfo verdictsField = guardType.GetField("_verdicts", instFlags);
            PropertyInfo patchesProp = guardType.GetProperty("Patches", instFlags);
            PropertyInfo slotsProp = guardType.GetProperty("Slots", instFlags);

            for (int i = 0; i < arr.Length; i++)
            {
                object g = arr.GetValue(i);
                if (g == null) continue;
                string methodName = methodField?.GetValue(g) as string ?? "(unknown)";
                string patches = patchesProp?.GetValue(g) as string ?? string.Empty;
                int slotsCount = (slotsProp?.GetValue(g) as Array)?.Length ?? 0;

                int verdictsTotal = 0;
                int skippedCount = 0;
                if (verdictsField?.GetValue(g) is IEnumerable verdicts)
                {
                    foreach (object kv in verdicts)
                    {
                        verdictsTotal++;
                        var valProp = kv?.GetType().GetProperty("Value");
                        if (valProp?.GetValue(kv) is bool accepted && !accepted) skippedCount++;
                    }
                }

                results.Add(new
                {
                    method = methodName,
                    patches,
                    slots_count = slotsCount,
                    verdicts_total = verdictsTotal,
                    skipped_foreign_calls = skippedCount
                });
            }
        }
        catch { }
        return results.ToArray();
    }

    private static IEnumerable<string> ScanPatchesApiTouches(Patches info)
    {
        var allPatches = (info.Prefixes ?? Enumerable.Empty<Patch>())
            .Concat(info.Postfixes ?? Enumerable.Empty<Patch>())
            .Concat(info.Finalizers ?? Enumerable.Empty<Patch>());

        foreach (var p in allPatches)
        {
            var m = p?.PatchMethod;
            if (m == null) continue;
            string[] cached;
            lock (PatchApiTouchCache)
            {
                if (!PatchApiTouchCache.TryGetValue(m, out cached))
                {
                    cached = ScanMethodIlApiTouches(m);
                    PatchApiTouchCache[m] = cached;
                }
            }
            for (int i = 0; i < cached.Length; i++) yield return cached[i];
        }
    }

    private static string[] ScanMethodIlApiTouches(MethodBase method)
    {
        var hits = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var body = method.GetMethodBody();
            byte[] il = body?.GetILAsByteArray();
            Module mod = method.Module;
            if (il == null || mod == null || il.Length < 5) return Array.Empty<string>();

            for (int i = 0; i < il.Length - 4; i++)
            {
                byte op = il[i];
                // call (0x28), callvirt (0x6F), newobj (0x73), stfld (0x7D), stsfld (0x80)
                if (op != 0x28 && op != 0x6F && op != 0x73 && op != 0x7D && op != 0x80) continue;
                int token = BitConverter.ToInt32(il, i + 1);
                MemberInfo resolved = null;
                try { resolved = mod.ResolveMember(token); } catch { continue; }
                if (resolved == null) continue;
                string full = $"{resolved.DeclaringType?.Name}.{resolved.Name}";
                if (full.StartsWith("Rigidbody.AddForce", StringComparison.Ordinal) || full.StartsWith("Rigidbody.AddTorque", StringComparison.Ordinal))
                    hits.Add("Rigidbody.AddForce");
                else if (full == "Physics.Simulate" || full == "Physics.SyncTransforms")
                    hits.Add(full);
                else if (full.StartsWith("GarbageCollector.set_GCMode", StringComparison.Ordinal))
                    hits.Add("GarbageCollector.GCMode");
                else if (full.StartsWith("QualitySettings.set_", StringComparison.Ordinal))
                    hits.Add("QualitySettings.*");
                else if (full.StartsWith("Camera.set_cullingMask", StringComparison.Ordinal))
                    hits.Add("Camera.cullingMask");
                else if (full == "Object.Destroy" || full == "Object.DestroyImmediate")
                    hits.Add("Object.Destroy");
                else if (full == "Behaviour.set_enabled" || full == "Animator.set_enabled")
                    hits.Add("Behaviour.enabled");
                else if (full == "Time.set_fixedDeltaTime")
                    hits.Add("Time.fixedDeltaTime");
                i += 4;
            }
        }
        catch { }
        return hits.Count > 0 ? hits.ToArray() : Array.Empty<string>();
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

    private static string ResolveSinglePatchMod(Patch p)
    {
        if (p == null) return string.Empty;
        if (p.PatchMethod?.DeclaringType != null)
        {
            var mo = ModOwnership.ResolveType(p.PatchMethod.DeclaringType);
            if (mo.IsPlugin && !string.IsNullOrEmpty(mo.ModName)) return mo.ModName;
            if (mo.IsPlugin && !string.IsNullOrEmpty(mo.ModGuid)) return mo.ModGuid;
            if (!string.IsNullOrEmpty(mo.AssemblyName)) return mo.AssemblyName;
        }
        return p.owner ?? string.Empty;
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
                mod_name = ResolveSinglePatchMod(p),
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
                mod_name = ResolveSinglePatchMod(p),
                method = FormatPatchMethod(p.PatchMethod),
                priority = p.priority,
                index = p.index
            })
            .ToArray();
    }

    private static string[] ResolveFriendlyPatchMods(Patches info, string[] fallbackOwners)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddPatches(IReadOnlyCollection<Patch> list)
        {
            if (list == null) return;
            foreach (var p in list)
            {
                if (p == null) continue;
                string label = null;
                if (p.PatchMethod?.DeclaringType != null)
                {
                    var mo = ModOwnership.ResolveType(p.PatchMethod.DeclaringType);
                    if (mo.IsPlugin && !string.IsNullOrEmpty(mo.ModName))
                        label = mo.ModName;
                    else if (mo.IsPlugin && !string.IsNullOrEmpty(mo.ModGuid))
                        label = mo.ModGuid;
                    else if (!string.IsNullOrEmpty(mo.AssemblyName))
                        label = mo.AssemblyName;
                }
                if (string.IsNullOrEmpty(label))
                    label = p.owner;
                if (!string.IsNullOrEmpty(label))
                    names.Add(label);
            }
        }
        AddPatches(info.Prefixes);
        AddPatches(info.Postfixes);
        AddPatches(info.Transpilers);
        AddPatches(info.Finalizers);
        AddPatches(info.ILManipulators);
        if (names.Count == 0 && fallbackOwners != null)
        {
            for (int i = 0; i < fallbackOwners.Length; i++)
                if (!string.IsNullOrEmpty(fallbackOwners[i])) names.Add(fallbackOwners[i]);
        }
        return names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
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
