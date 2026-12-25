using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using BepInEx.Unity.IL2CPP;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Injection;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.Runtime;
using OdtTelemetry.Core;

namespace OdtTelemetry.Domains;

// SPT 5.0 IL2CPP + CoreCLR .NET 10 runtime diagnostics domain ("il2cpp").
// Surfaces Boehm vs CoreCLR heaps, Il2CppObjectPool wrapper pressure, ClassInjector injected types,
// MethodAddressToToken.db symbolizer status, live RVA resolution (`il2cpp/resolve_rva`),
// live IL2CPP class field-offset/vtable/RVA inspection (`il2cpp/dump_type`), UnityExplorerXDX detection,
// registered native code caves, and tushonka.log health.
internal sealed class Il2CppDiagDomain : ITelemetryDomain
{
    private const double BytesPerMb = 1048576.0;
    private static FieldInfo _injectedTypesField;
    private static bool _injectedTypesFieldChecked;

    private static readonly object TypeIndexSync = new();
    private static Il2CppTypeIndexEntry[] _typeIndex;
    private static Il2CppAssemblySummary[] _assemblySummaries;

    private sealed class Il2CppTypeIndexEntry
    {
        public IntPtr Klass;
        public string Assembly;
        public string Namespace;
        public string ShortName;
        public string FullName;
        public uint Token;
        public bool IsValueType;
        public bool IsGeneric;
    }

    private sealed class Il2CppAssemblySummary
    {
        public string Assembly;
        public int ClassCount;
        public int NamespacesCount;
    }

    public string Name => "il2cpp";

    public void Register(TelemetryRegistry registry)
    {
        registry.RegisterSnapshot("il2cpp", SnapshotIl2Cpp);
        registry.RegisterAction("il2cpp", "resolve_rva", ActionResolveRva, "rva", "addresses", "signature");
        registry.RegisterAction("il2cpp", "dump_type", ActionDumpType, "type", "include_inherited", "include_methods", "include_inherited_methods", "method_filter", "max_methods");
        registry.RegisterAction("il2cpp", "list_types", ActionListTypes, "query", "assembly", "namespace", "assemblies_only", "limit", "refresh");
    }

    public void OnTick2Hz(ref WorldScalars scalars)
    {
    }

    public void OnShutdown()
    {
    }

    internal static bool DetectUnityExplorer(out string guid, out string version)
    {
        guid = null;
        version = null;
        try
        {
            var plugins = IL2CPPChainloader.Instance?.Plugins;
            if (plugins == null) return false;
            foreach (var kv in plugins)
            {
                string g = kv.Key ?? string.Empty;
                string name = kv.Value?.Metadata?.Name ?? string.Empty;
                if (g.IndexOf("unityexplorer", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    name.IndexOf("UnityExplorer", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    guid = g;
                    version = kv.Value?.Metadata?.Version?.ToString() ?? "unknown";
                    return true;
                }
            }
        }
        catch { }
        return false;
    }

    private static object SnapshotIl2Cpp(Dictionary<string, string> query)
    {
        Il2CppSymbolResolver.EnsureInitialized();

        bool hasBoehm = Il2CppSymbolResolver.TryReadBoehmGcBytes(out long boehmUsed, out long boehmHeap, out bool boehmDisabled);
        bool hasPool = Il2CppSymbolResolver.TryReadObjectPoolStats(
            out int poolCached, out int poolLiveCached, out int poolDisplaced, out int poolLiveDisplaced);
        var gcInfo = GC.GetGCMemoryInfo();
        bool hasUe = DetectUnityExplorer(out string ueGuid, out string ueVersion);

        int interopLoaded = 0;
        int totalLoaded = 0;
        string interopDir = null;
        try
        {
            interopDir = Path.Combine(BepInEx.Paths.BepInExRootPath, "interop");
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                totalLoaded++;
                try
                {
                    if (!asm.IsDynamic && !string.IsNullOrEmpty(asm.Location) &&
                        !string.IsNullOrEmpty(interopDir) &&
                        asm.Location.StartsWith(interopDir, StringComparison.OrdinalIgnoreCase))
                    {
                        interopLoaded++;
                    }
                }
                catch { }
            }
        }
        catch { }

        object tushonkaLogs = InspectTushonkaLogs();
        var (injectedCount, injectedSample) = ReadClassInjectorStats();
        var caves = Il2CppSymbolResolver.GetRegisteredCavesSnapshot();

        return new
        {
            runtime = "IL2CPP + CoreCLR .NET 10",
            clr_version = Environment.Version.ToString(),
            boehm_gc = new
            {
                available = hasBoehm,
                used_mb = Math.Round(boehmUsed / BytesPerMb, 2),
                heap_mb = Math.Round(boehmHeap / BytesPerMb, 2),
                disabled = boehmDisabled
            },
            coreclr_gc = new
            {
                total_memory_mb = Math.Round(GC.GetTotalMemory(false) / BytesPerMb, 2),
                heap_size_mb = Math.Round(gcInfo.HeapSizeBytes / BytesPerMb, 2),
                committed_mb = Math.Round(gcInfo.TotalCommittedBytes / BytesPerMb, 2),
                fragmented_mb = Math.Round(gcInfo.FragmentedBytes / BytesPerMb, 2),
                pause_time_pct = Math.Round(gcInfo.PauseTimePercentage, 2),
                gen0 = GC.CollectionCount(0),
                gen1 = GC.CollectionCount(1),
                gen2 = GC.CollectionCount(2)
            },
            object_pool = new
            {
                available = hasPool,
                cached_entries = poolCached,
                live_cached_entries = poolLiveCached,
                displaced_entries = poolDisplaced,
                live_displaced_entries = poolLiveDisplaced
            },
            class_injector = new
            {
                injected_types_count = injectedCount,
                sample = injectedSample
            },
            symbol_resolver = new
            {
                ready = Il2CppSymbolResolver.IsReady,
                error = Il2CppSymbolResolver.LoadError,
                map_path = Il2CppSymbolResolver.MapPath,
                method_count = Il2CppSymbolResolver.MethodCount,
                assembly_count = Il2CppSymbolResolver.AssemblyCount,
                game_assembly_base = Il2CppSymbolResolver.GameAssemblyBase != 0 ? $"0x{Il2CppSymbolResolver.GameAssemblyBase:X}" : null,
                game_assembly_size_bytes = Il2CppSymbolResolver.GameAssemblySize,
                unity_player_base = Il2CppSymbolResolver.UnityPlayerBase != 0 ? $"0x{Il2CppSymbolResolver.UnityPlayerBase:X}" : null,
                unity_player_size_bytes = Il2CppSymbolResolver.UnityPlayerSize,
                registered_caves_count = caves.Length,
                registered_caves = caves
            },
            assemblies = new
            {
                total_loaded = totalLoaded,
                interop_loaded = interopLoaded
            },
            unity_explorer = new
            {
                detected = hasUe,
                guid = ueGuid,
                version = ueVersion,
                bridge_phase = "active (domain: ue)"
            },
            tushonka_logs = tushonkaLogs
        };
    }

    private static (int Count, string[] Sample) ReadClassInjectorStats()
    {
        try
        {
            if (!_injectedTypesFieldChecked)
            {
                _injectedTypesFieldChecked = true;
                _injectedTypesField = typeof(ClassInjector).GetField("InjectedTypes", BindingFlags.NonPublic | BindingFlags.Static);
            }
            if (_injectedTypesField?.GetValue(null) is HashSet<string> set)
            {
                lock (set)
                {
                    return (set.Count, set.OrderBy(s => s, StringComparer.Ordinal).Take(32).ToArray());
                }
            }
        }
        catch { }
        return (-1, Array.Empty<string>());
    }

    private static unsafe object ActionDumpType(JsonObject body)
    {
        string typeQuery = body.GetString("type")?.Trim();
        if (string.IsNullOrWhiteSpace(typeQuery))
            throw new ArgumentException("il2cpp/dump_type requires 'type' (type full name or live shorthand like '@camera', '@ue', '@player').");

        bool includeInherited = body.GetBool("include_inherited") ?? true;
        bool includeMethods = body.GetBool("include_methods") ?? true;
        bool includeInheritedMethods = body.GetBool("include_inherited_methods") ?? false;
        string methodFilter = body.GetString("method_filter")?.Trim();
        int maxMethods = Math.Clamp(body.GetInt("max_methods") ?? 200, 1, 1000);

        IntPtr klass = ResolveIl2CppClassPointer(typeQuery, out string resolvedFrom);
        if (klass == IntPtr.Zero && !typeQuery.StartsWith("@", StringComparison.Ordinal))
        {
            klass = ResolveFromLiveTypeIndex(typeQuery, out resolvedFrom, out var candidates, out int totalCandidates);
            if (klass == IntPtr.Zero)
            {
                return new
                {
                    found = false,
                    query = typeQuery,
                    error = totalCandidates > 0
                        ? $"Type '{typeQuery}' did not match a single live IL2CPP class ({totalCandidates} candidate(s) found)."
                        : $"Could not resolve live IL2CPP class '{typeQuery}'. Use `telem type --search <substr>` or `telem type --assemblies` to browse loaded types.",
                    candidates_count = totalCandidates,
                    candidates = candidates
                };
            }
        }
        else if (klass == IntPtr.Zero)
        {
            throw new TypeLoadException($"Could not resolve live IL2CPP class pointer for '{typeQuery}'.");
        }

        Il2CppSymbolResolver.EnsureInitialized();
        ulong gaBase = Il2CppSymbolResolver.GameAssemblyBase;
        ulong gaEnd = gaBase + Il2CppSymbolResolver.GameAssemblySize;

        string clsName = FormatIl2CppClassName(klass);
        string asmName = SafeIl2CppStr(() => IL2CPP.il2cpp_class_get_assemblyname_(klass));
        int instanceSize = 0;
        uint typeToken = 0;
        bool isValueType = false;
        bool isGeneric = false;
        bool isInflated = false;
        try { instanceSize = IL2CPP.il2cpp_class_instance_size(klass); } catch { }
        try { typeToken = IL2CPP.il2cpp_class_get_type_token(klass); } catch { }
        try { isValueType = IL2CPP.il2cpp_class_is_valuetype(klass); } catch { }
        try { isGeneric = IL2CPP.il2cpp_class_is_generic(klass); } catch { }
        try { isInflated = IL2CPP.il2cpp_class_is_inflated(klass); } catch { }

        var chain = new List<IntPtr>();
        var inheritance = new List<string>();
        IntPtr cur = klass;
        int guard = 0;
        while (cur != IntPtr.Zero && guard++ < 32)
        {
            chain.Add(cur);
            inheritance.Add(FormatIl2CppClassName(cur));
            IntPtr parent = IntPtr.Zero;
            try { parent = IL2CPP.il2cpp_class_get_parent(cur); } catch { }
            if (parent == cur) break;
            cur = parent;
        }

        // Collect fields (declared only or full hierarchy)
        var instanceFields = new List<(uint Offset, object Row)>();
        var staticFields = new List<object>();
        int fieldClassCount = includeInherited ? chain.Count : 1;
        for (int ci = 0; ci < fieldClassCount; ci++)
        {
            IntPtr cPtr = chain[ci];
            string declName = inheritance[ci];
            IntPtr iter = IntPtr.Zero;
            int fGuard = 0;
            while (fGuard++ < 2048)
            {
                IntPtr f = IL2CPP.il2cpp_class_get_fields(cPtr, ref iter);
                if (f == IntPtr.Zero) break;
                string fName = SafeIl2CppStr(() => IL2CPP.il2cpp_field_get_name_(f)) ?? "(unnamed)";
                uint offset = 0;
                int fFlags = 0;
                string fType = "?";
                try { offset = IL2CPP.il2cpp_field_get_offset(f); } catch { }
                try { fFlags = IL2CPP.il2cpp_field_get_flags(f); } catch { }
                try
                {
                    IntPtr ft = IL2CPP.il2cpp_field_get_type(f);
                    if (ft != IntPtr.Zero) fType = SafeIl2CppStr(() => IL2CPP.il2cpp_type_get_name_(ft)) ?? "?";
                }
                catch { }

                bool isStatic = (fFlags & (int)FieldAttributes.Static) != 0;
                bool isLiteral = (fFlags & (int)FieldAttributes.Literal) != 0;
                var row = new
                {
                    name = fName,
                    type = fType,
                    offset = offset,
                    offset_hex = $"0x{offset:X}",
                    is_static = isStatic,
                    is_const = isLiteral,
                    declaring_type = declName
                };
                if (isStatic) staticFields.Add(row);
                else instanceFields.Add((offset, row));
            }
        }

        var orderedInstanceFields = instanceFields
            .OrderBy(x => x.Offset)
            .Select(x => x.Row)
            .ToArray();

        // Collect methods with live native MethodPointer -> GameAssembly.dll+0xRVA and vtable Slot
        var methods = new List<object>();
        int totalMethodsMatched = 0;
        if (includeMethods)
        {
            int methodClassCount = includeInheritedMethods ? chain.Count : 1;
            for (int ci = 0; ci < methodClassCount; ci++)
            {
                IntPtr cPtr = chain[ci];
                string declName = inheritance[ci];
                IntPtr iter = IntPtr.Zero;
                int mGuard = 0;
                while (mGuard++ < 4096)
                {
                    IntPtr mPtr = IL2CPP.il2cpp_class_get_methods(cPtr, ref iter);
                    if (mPtr == IntPtr.Zero) break;

                    string mName = SafeIl2CppStr(() => IL2CPP.il2cpp_method_get_name_(mPtr)) ?? "(unnamed)";
                    if (!string.IsNullOrEmpty(methodFilter) &&
                        mName.IndexOf(methodFilter, StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    totalMethodsMatched++;
                    if (methods.Count >= maxMethods) continue;

                    string retType = "?";
                    try
                    {
                        IntPtr rt = IL2CPP.il2cpp_method_get_return_type(mPtr);
                        if (rt != IntPtr.Zero) retType = SafeIl2CppStr(() => IL2CPP.il2cpp_type_get_name_(rt)) ?? "?";
                    }
                    catch { }

                    uint pCount = 0;
                    try { pCount = IL2CPP.il2cpp_method_get_param_count(mPtr); } catch { }
                    var paramParts = new List<string>((int)Math.Min(pCount, 32u));
                    for (uint pi = 0; pi < pCount && pi < 32u; pi++)
                    {
                        string ptName = "?";
                        string pName = null;
                        try
                        {
                            IntPtr pt = IL2CPP.il2cpp_method_get_param(mPtr, pi);
                            if (pt != IntPtr.Zero) ptName = SafeIl2CppStr(() => IL2CPP.il2cpp_type_get_name_(pt)) ?? "?";
                            pName = SafeIl2CppStr(() => IL2CPP.il2cpp_method_get_param_name_(mPtr, pi));
                        }
                        catch { }
                        paramParts.Add(string.IsNullOrEmpty(pName) ? ptName : $"{ptName} {pName}");
                    }

                    bool isInstance = false;
                    uint mToken = 0;
                    try { isInstance = IL2CPP.il2cpp_method_is_instance(mPtr); } catch { }
                    try { mToken = IL2CPP.il2cpp_method_get_token(mPtr); } catch { }

                    ulong nativeAddr = 0;
                    string rvaHex = null;
                    int? vtableSlot = null;
                    bool mIsGeneric = false;
                    bool mIsInflated = false;
                    try
                    {
                        var wrapped = UnityVersionHandler.Wrap((Il2CppMethodInfo*)mPtr);
                        if (wrapped != null)
                        {
                            nativeAddr = unchecked((ulong)wrapped.MethodPointer.ToInt64());
                            if (nativeAddr != 0 && gaBase != 0 && nativeAddr >= gaBase && nativeAddr < gaEnd)
                                rvaHex = $"0x{(nativeAddr - gaBase):X}";
                            if (wrapped.Slot != ushort.MaxValue)
                                vtableSlot = wrapped.Slot;
                            mIsGeneric = wrapped.IsGeneric;
                            mIsInflated = wrapped.IsInflated;
                        }
                    }
                    catch { }

                    methods.Add(new
                    {
                        name = mName,
                        signature = $"{retType} {mName}({string.Join(", ", paramParts)})",
                        declaring_type = declName,
                        is_static = !isInstance,
                        is_generic = mIsGeneric,
                        is_inflated = mIsInflated,
                        token = mToken != 0 ? $"0x{mToken:X8}" : null,
                        rva = rvaHex,
                        native_ptr = nativeAddr != 0 ? $"0x{nativeAddr:X}" : null,
                        vtable_slot = vtableSlot
                    });
                }
            }
        }

        bool isEnum = inheritance.Any(n => string.Equals(n, "System.Enum", StringComparison.Ordinal));
        var enumValues = new List<object>();
        if (isEnum)
        {
            try
            {
                Type managedEnum = CoreDomain.ResolveType(clsName);
                if (managedEnum != null && managedEnum.IsEnum)
                {
                    string[] names = Enum.GetNames(managedEnum);
                    Array vals = Enum.GetValues(managedEnum);
                    for (int ei = 0; ei < names.Length && ei < vals.Length && ei < 512; ei++)
                    {
                        long numVal = 0;
                        try { numVal = Convert.ToInt64(vals.GetValue(ei)); } catch { }
                        enumValues.Add(new { name = names[ei], value = numVal, hex = $"0x{unchecked((ulong)numVal):X}" });
                    }
                }
            }
            catch { }
        }

        return new
        {
            found = true,
            query = typeQuery,
            resolved_from = resolvedFrom,
            class_name = clsName,
            assembly = asmName,
            class_ptr = $"0x{unchecked((ulong)klass.ToInt64()):X}",
            type_token = typeToken != 0 ? $"0x{typeToken:X8}" : null,
            instance_size = instanceSize,
            instance_size_hex = $"0x{instanceSize:X}",
            is_value_type = isValueType,
            is_enum = isEnum,
            is_generic = isGeneric,
            is_inflated = isInflated,
            inheritance,
            enum_values_count = enumValues.Count,
            enum_values = enumValues,
            instance_fields_count = orderedInstanceFields.Length,
            instance_fields = orderedInstanceFields,
            static_fields_count = staticFields.Count,
            static_fields = staticFields,
            methods_matched = totalMethodsMatched,
            methods_returned = methods.Count,
            methods_truncated = totalMethodsMatched > methods.Count,
            methods
        };
    }

    private static IntPtr ResolveIl2CppClassPointer(string query, out string resolvedFrom)
    {
        resolvedFrom = null;
        if (query.StartsWith("@", StringComparison.Ordinal))
        {
            if (LiveInspector.TryResolveTargetObject(new JsonObject { ["type"] = query }, out object target, out Type targetType, out string label))
            {
                resolvedFrom = label;
                if (target is Il2CppObjectBase ilObj && ilObj.Pointer != IntPtr.Zero)
                {
                    IntPtr cls = IL2CPP.il2cpp_object_get_class(ilObj.Pointer);
                    if (cls != IntPtr.Zero) return cls;
                }
                if (targetType != null)
                    return ResolveClassPtrFromManagedType(targetType);
            }
            return IntPtr.Zero;
        }

        Type managed = CoreDomain.ResolveType(query);
        if (managed != null)
        {
            resolvedFrom = managed.FullName;
            return ResolveClassPtrFromManagedType(managed);
        }

        return IntPtr.Zero;
    }

    private static IntPtr ResolveClassPtrFromManagedType(Type managed)
    {
        if (managed == null) return IntPtr.Zero;
        try
        {
            var ilType = Il2CppType.From(managed, throwOnFailure: false);
            if (ilType != null && ilType.Pointer != IntPtr.Zero)
            {
                IntPtr cls = IL2CPP.il2cpp_class_from_system_type(ilType.Pointer);
                if (cls != IntPtr.Zero) return cls;
            }
        }
        catch { }

        try
        {
            var storeType = typeof(Il2CppClassPointerStore<>).MakeGenericType(managed);
            var fld = storeType.GetField("NativeClassPtr", BindingFlags.Public | BindingFlags.Static);
            if (fld?.GetValue(null) is IntPtr ptr && ptr != IntPtr.Zero)
                return ptr;
        }
        catch { }

        return IntPtr.Zero;
    }

    private static string FormatIl2CppClassName(IntPtr klass)
    {
        if (klass == IntPtr.Zero) return "?";
        string nm = SafeIl2CppStr(() => IL2CPP.il2cpp_class_get_name_(klass)) ?? "?";
        var nest = new List<string>(2) { nm };
        IntPtr cur = klass;
        int guard = 0;
        while (guard++ < 8)
        {
            IntPtr decl = IntPtr.Zero;
            try { decl = IL2CPP.il2cpp_class_get_declaring_type(cur); } catch { }
            if (decl == IntPtr.Zero || decl == cur) break;
            string dName = SafeIl2CppStr(() => IL2CPP.il2cpp_class_get_name_(decl));
            if (string.IsNullOrEmpty(dName)) break;
            nest.Add(dName);
            cur = decl;
        }
        nest.Reverse();
        string ns = SafeIl2CppStr(() => IL2CPP.il2cpp_class_get_namespace_(cur));
        string joined = string.Join("+", nest);
        return string.IsNullOrEmpty(ns) ? joined : $"{ns}.{joined}";
    }

    private static unsafe void EnsureLiveTypeIndex(bool forceRefresh = false)
    {
        lock (TypeIndexSync)
        {
            if (!forceRefresh && _typeIndex != null && _assemblySummaries != null)
                return;

            var entries = new List<Il2CppTypeIndexEntry>(36000);
            var summaries = new List<Il2CppAssemblySummary>(160);

            IntPtr domain = IL2CPP.il2cpp_domain_get();
            if (domain != IntPtr.Zero)
            {
                uint asmCount = 0;
                IntPtr* assemblies = IL2CPP.il2cpp_domain_get_assemblies(domain, ref asmCount);
                if (assemblies != null && asmCount > 0)
                {
                    for (uint ai = 0; ai < asmCount; ai++)
                    {
                        IntPtr asm = assemblies[ai];
                        if (asm == IntPtr.Zero) continue;
                        IntPtr image = IntPtr.Zero;
                        try { image = IL2CPP.il2cpp_assembly_get_image(asm); } catch { }
                        if (image == IntPtr.Zero) continue;

                        string rawAsm = SafeIl2CppStr(() => IL2CPP.il2cpp_image_get_name_(image)) ?? "(unnamed)";
                        string asmName = rawAsm.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                            ? rawAsm.Substring(0, rawAsm.Length - 4)
                            : rawAsm;

                        uint clsCount = 0;
                        try { clsCount = IL2CPP.il2cpp_image_get_class_count(image); } catch { }
                        var nsSet = new HashSet<string>(StringComparer.Ordinal);
                        int validClasses = 0;

                        for (uint ci = 0; ci < clsCount; ci++)
                        {
                            IntPtr klass = IntPtr.Zero;
                            try { klass = IL2CPP.il2cpp_image_get_class(image, ci); } catch { }
                            if (klass == IntPtr.Zero) continue;

                            string shortName = SafeIl2CppStr(() => IL2CPP.il2cpp_class_get_name_(klass));
                            if (string.IsNullOrEmpty(shortName) || string.Equals(shortName, "<Module>", StringComparison.Ordinal))
                                continue;

                            string fullName = FormatIl2CppClassName(klass);
                            string ns = SafeIl2CppStr(() => IL2CPP.il2cpp_class_get_namespace_(klass)) ?? string.Empty;
                            if (string.IsNullOrEmpty(ns))
                            {
                                int dot = fullName.LastIndexOf('.');
                                if (dot > 0) ns = fullName.Substring(0, dot);
                            }
                            if (!string.IsNullOrEmpty(ns)) nsSet.Add(ns);

                            uint token = 0;
                            bool isVt = false;
                            bool isGen = false;
                            try { token = IL2CPP.il2cpp_class_get_type_token(klass); } catch { }
                            try { isVt = IL2CPP.il2cpp_class_is_valuetype(klass); } catch { }
                            try { isGen = IL2CPP.il2cpp_class_is_generic(klass); } catch { }

                            entries.Add(new Il2CppTypeIndexEntry
                            {
                                Klass = klass,
                                Assembly = asmName,
                                Namespace = ns,
                                ShortName = shortName,
                                FullName = fullName,
                                Token = token,
                                IsValueType = isVt,
                                IsGeneric = isGen
                            });
                            validClasses++;
                        }

                        summaries.Add(new Il2CppAssemblySummary
                        {
                            Assembly = asmName,
                            ClassCount = validClasses,
                            NamespacesCount = nsSet.Count
                        });
                    }
                }
            }

            _typeIndex = entries.ToArray();
            _assemblySummaries = summaries
                .OrderByDescending(s => s.ClassCount)
                .ThenBy(s => s.Assembly, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    private static object ActionListTypes(JsonObject body)
    {
        bool assembliesOnly = body.GetBool("assemblies_only") ?? false;
        bool refresh = body.GetBool("refresh") ?? false;
        string query = body.GetString("query")?.Trim() ?? string.Empty;
        string asmFilter = body.GetString("assembly")?.Trim() ?? string.Empty;
        string nsFilter = body.GetString("namespace")?.Trim() ?? string.Empty;
        int limit = Math.Clamp(body.GetInt("limit") ?? 80, 1, 5000);

        if (asmFilter.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            asmFilter = asmFilter.Substring(0, asmFilter.Length - 4);

        EnsureLiveTypeIndex(refresh);
        var index = _typeIndex ?? Array.Empty<Il2CppTypeIndexEntry>();
        var summaries = _assemblySummaries ?? Array.Empty<Il2CppAssemblySummary>();

        if (assembliesOnly)
        {
            var filteredAsm = string.IsNullOrEmpty(asmFilter) && string.IsNullOrEmpty(query)
                ? summaries
                : summaries.Where(s =>
                    (string.IsNullOrEmpty(asmFilter) || s.Assembly.IndexOf(asmFilter, StringComparison.OrdinalIgnoreCase) >= 0) &&
                    (string.IsNullOrEmpty(query) || s.Assembly.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)).ToArray();

            return new
            {
                assemblies_only = true,
                total_assemblies = summaries.Length,
                matched_assemblies = filteredAsm.Length,
                total_types = index.Length,
                assemblies = filteredAsm.Take(limit).Select(s => new
                {
                    assembly = s.Assembly,
                    class_count = s.ClassCount,
                    namespaces_count = s.NamespacesCount
                }).ToArray()
            };
        }

        string[] terms = string.IsNullOrWhiteSpace(query)
            ? Array.Empty<string>()
            : query.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);

        var matched = new List<(int Rank, Il2CppTypeIndexEntry Entry)>();
        for (int i = 0; i < index.Length; i++)
        {
            var e = index[i];
            if (!string.IsNullOrEmpty(asmFilter) && e.Assembly.IndexOf(asmFilter, StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            if (!string.IsNullOrEmpty(nsFilter) && !e.Namespace.StartsWith(nsFilter, StringComparison.OrdinalIgnoreCase) &&
                e.Namespace.IndexOf(nsFilter, StringComparison.OrdinalIgnoreCase) < 0)
                continue;

            if (terms.Length > 0)
            {
                bool allOk = true;
                for (int ti = 0; ti < terms.Length; ti++)
                {
                    if (e.FullName.IndexOf(terms[ti], StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        allOk = false;
                        break;
                    }
                }
                if (!allOk) continue;
            }

            int rank = ScoreTypeMatch(e, query);
            matched.Add((rank, e));
        }

        matched.Sort((a, b) =>
        {
            int c = a.Rank.CompareTo(b.Rank);
            if (c != 0) return c;
            c = a.Entry.FullName.Length.CompareTo(b.Entry.FullName.Length);
            if (c != 0) return c;
            return StringComparer.OrdinalIgnoreCase.Compare(a.Entry.FullName, b.Entry.FullName);
        });

        var items = matched.Take(limit).Select(x => new
        {
            full_name = x.Entry.FullName,
            name = x.Entry.ShortName,
            @namespace = x.Entry.Namespace,
            assembly = x.Entry.Assembly,
            token = x.Entry.Token != 0 ? $"0x{x.Entry.Token:X8}" : null,
            is_value_type = x.Entry.IsValueType,
            is_generic = x.Entry.IsGeneric
        }).ToArray();

        return new
        {
            assemblies_only = false,
            query,
            assembly_filter = asmFilter,
            namespace_filter = nsFilter,
            total_types_indexed = index.Length,
            total_matched = matched.Count,
            returned = items.Length,
            truncated = matched.Count > items.Length,
            types = items
        };
    }

    private static IntPtr ResolveFromLiveTypeIndex(
        string query,
        out string resolvedFrom,
        out object[] candidates,
        out int totalCandidates)
    {
        resolvedFrom = null;
        candidates = Array.Empty<object>();
        totalCandidates = 0;

        EnsureLiveTypeIndex(forceRefresh: false);
        var index = _typeIndex ?? Array.Empty<Il2CppTypeIndexEntry>();
        if (index.Length == 0) return IntPtr.Zero;

        // 1. Exact full-name match (case-insensitive)
        for (int i = 0; i < index.Length; i++)
        {
            if (string.Equals(index[i].FullName, query, StringComparison.OrdinalIgnoreCase))
            {
                resolvedFrom = $"live IL2CPP index -> {index[i].FullName} ({index[i].Assembly})";
                return index[i].Klass;
            }
        }

        // 2. Exact short-name matches: auto-resolve if unique, otherwise surface as top candidates
        var shortHits = new List<Il2CppTypeIndexEntry>();
        for (int i = 0; i < index.Length; i++)
        {
            if (string.Equals(index[i].ShortName, query, StringComparison.OrdinalIgnoreCase))
                shortHits.Add(index[i]);
        }

        if (shortHits.Count == 1)
        {
            resolvedFrom = $"unique short-name -> {shortHits[0].FullName} ({shortHits[0].Assembly})";
            return shortHits[0].Klass;
        }

        // 3. Gather ranked candidate suggestions ("Did you mean...")
        var ranked = new List<(int Rank, Il2CppTypeIndexEntry Entry)>();
        for (int i = 0; i < index.Length; i++)
        {
            var e = index[i];
            if (e.FullName.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                ranked.Add((ScoreTypeMatch(e, query), e));
        }

        ranked.Sort((a, b) =>
        {
            int c = a.Rank.CompareTo(b.Rank);
            if (c != 0) return c;
            c = a.Entry.FullName.Length.CompareTo(b.Entry.FullName.Length);
            if (c != 0) return c;
            return StringComparer.OrdinalIgnoreCase.Compare(a.Entry.FullName, b.Entry.FullName);
        });

        totalCandidates = ranked.Count;
        candidates = ranked.Take(20).Select(x => (object)new
        {
            full_name = x.Entry.FullName,
            assembly = x.Entry.Assembly,
            token = x.Entry.Token != 0 ? $"0x{x.Entry.Token:X8}" : null
        }).ToArray();
        return IntPtr.Zero;
    }

    private static int ScoreTypeMatch(Il2CppTypeIndexEntry e, string query)
    {
        if (string.IsNullOrEmpty(query))
            return IsPrimaryGameAssembly(e.Assembly) ? 0 : 1;

        int tier;
        if (string.Equals(e.FullName, query, StringComparison.OrdinalIgnoreCase)) tier = 0;
        else if (string.Equals(e.ShortName, query, StringComparison.OrdinalIgnoreCase)) tier = 1;
        else if (e.ShortName.StartsWith(query, StringComparison.OrdinalIgnoreCase)) tier = 2;
        else if (e.FullName.StartsWith(query, StringComparison.OrdinalIgnoreCase)) tier = 3;
        else tier = 4;

        return tier * 2 + (IsPrimaryGameAssembly(e.Assembly) ? 0 : 1);
    }

    private static bool IsPrimaryGameAssembly(string asm)
        => string.Equals(asm, "Assembly-CSharp", StringComparison.OrdinalIgnoreCase)
        || string.Equals(asm, "RenderStack", StringComparison.OrdinalIgnoreCase)
        || string.Equals(asm, "CoreServices", StringComparison.OrdinalIgnoreCase)
        || asm.StartsWith("UnityEngine", StringComparison.OrdinalIgnoreCase);

    private static string SafeIl2CppStr(Func<string> fn)
    {
        try { return fn(); }
        catch { return null; }
    }

    private static object ActionResolveRva(JsonObject body)
    {
        var list = new List<string>();
        string single = body.GetString("rva") ?? body.GetString("address");
        if (!string.IsNullOrWhiteSpace(single)) list.Add(single.Trim());

        if (body.GetArray("addresses") is JsonArray arr)
        {
            for (int i = 0; i < arr.Count && list.Count < 1024; i++)
            {
                string s = arr[i].AsString();
                if (!string.IsNullOrWhiteSpace(s)) list.Add(s.Trim());
            }
        }

        if (list.Count == 0)
        {
            throw new ArgumentException("il2cpp/resolve_rva requires 'rva', 'address', or 'addresses' array.");
        }

        bool sig = body.GetBool("signature") ?? true;
        return Il2CppSymbolResolver.ResolveBatch(list, sig, allowRawRva: true);
    }

    private static object InspectTushonkaLogs()
    {
        var dirs = new List<string>(2);
        try { if (!string.IsNullOrEmpty(BepInEx.Paths.BepInExRootPath)) dirs.Add(BepInEx.Paths.BepInExRootPath); } catch { }
        try { if (!string.IsNullOrEmpty(BepInEx.Paths.GameRootPath)) dirs.Add(BepInEx.Paths.GameRootPath); } catch { }

        string mainPath = null;
        long mainBytes = 0;
        var tailLines = new List<string>();
        var faultFiles = new List<object>();

        for (int i = 0; i < dirs.Count; i++)
        {
            string d = dirs[i];
            if (!Directory.Exists(d)) continue;
            if (mainPath == null)
            {
                string candidate = Path.Combine(d, "tushonka.log");
                if (File.Exists(candidate))
                {
                    mainPath = candidate;
                    try
                    {
                        var fi = new FileInfo(candidate);
                        mainBytes = fi.Length;
                        using var fs = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        const long maxTailBytes = 256L * 1024L;
                        bool sought = false;
                        if (fs.Length > maxTailBytes)
                        {
                            fs.Seek(-maxTailBytes, SeekOrigin.End);
                            sought = true;
                        }
                        using var sr = new StreamReader(fs);
                        if (sought) sr.ReadLine(); // discard partial leading line after seek
                        var ring = new Queue<string>(12);
                        string line;
                        while ((line = sr.ReadLine()) != null)
                        {
                            if (ring.Count >= 10) ring.Dequeue();
                            ring.Enqueue(line);
                        }
                        tailLines.AddRange(ring);
                    }
                    catch { }
                }
            }

            try
            {
                foreach (var f in new DirectoryInfo(d).GetFiles("tushonka.fault.*.log").OrderByDescending(x => x.LastWriteTimeUtc).Take(5))
                {
                    faultFiles.Add(new
                    {
                        name = f.Name,
                        size_bytes = f.Length,
                        mtime_utc = f.LastWriteTimeUtc.ToString("O")
                    });
                }
            }
            catch { }
        }

        return new
        {
            found = mainPath != null,
            path = mainPath,
            size_bytes = mainBytes,
            tail = tailLines,
            fault_logs = faultFiles
        };
    }
}
