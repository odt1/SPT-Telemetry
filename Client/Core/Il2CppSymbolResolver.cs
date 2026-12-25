using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using EFT;
using Il2CppInterop.Common.Maps;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.Runtime;
using UnityEngine;
using UnityEngine.Profiling;

namespace OdtTelemetry.Core;

internal sealed class Il2CppResolveBatchResult
{
    public bool Ready { get; set; }
    public string Error { get; set; }
    public int TotalRequested { get; set; }
    public int ResolvedCount { get; set; }
    public int GameAssemblyHits { get; set; }
    public int CaveHits { get; set; }
    public double ElapsedMs { get; set; }
    public Dictionary<string, string> Resolved { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> Assemblies { get; } = new(StringComparer.OrdinalIgnoreCase);
}

// Zero-PDB GameAssembly.dll IP -> C# MethodBase symbolizer backed by BepInEx/interop/MethodAddressToToken.db,
// plus shared SPT 5.0 IL2CPP runtime helpers (Boehm GC stats, Il2CppObjectPool pressure, headless/raid checks).
internal static class Il2CppSymbolResolver
{
    private const ulong MaxMethodBodyDeltaBytes = 0x10000UL; // 64 KB cap avoids false matches across unmapped native/runtime gaps

    private readonly struct CaveRange
    {
        public readonly string Name;
        public readonly string AssemblyName;
        public readonly ulong Start;
        public readonly ulong End;

        public CaveRange(string name, string assemblyName, ulong start, ulong end)
        {
            Name = name;
            AssemblyName = assemblyName;
            Start = start;
            End = end;
        }
    }

    private static readonly object InitLock = new();
    private static readonly object CaveLock = new();
    private static readonly List<CaveRange> RegisteredCaves = new();
    private static readonly ConcurrentDictionary<(long BaseRva, bool IncludeSignature), (string Symbol, string AssemblyName)> MethodCache = new();
    private static readonly ConcurrentDictionary<string, Assembly> LoadedAssemblyCache = new(StringComparer.OrdinalIgnoreCase);

    [DllImport("OdtHangWatch.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern uint OdtHang_CaptureBacktrace(uint skipFrames, [Out] ulong[] outIps, uint maxFrames);

    private static bool _initialized;
    private static bool _ready;
    private static string _loadError;
    private static string _mapPath;
    private static ulong _gameAssemblyBase;
    private static ulong _gameAssemblyEnd;
    private static ulong _unityPlayerBase;
    private static ulong _unityPlayerEnd;
    private static long[] _sortedRvas = Array.Empty<long>();
    private static int[] _tokens = Array.Empty<int>();
    private static int[] _assemblyIndices = Array.Empty<int>();
    private static string[] _assemblyNames = Array.Empty<string>();

    // Cached reflection fields for Il2CppObjectPool live wrapper pressure inspection
    private static FieldInfo _poolCacheField;
    private static FieldInfo _poolDisplacedField;
    private static bool _poolFieldsResolved;
    private static bool? _cachedIsHeadless;

    internal static bool IsReady { get { EnsureInitialized(); return _ready; } }
    internal static string LoadError { get { EnsureInitialized(); return _loadError; } }
    internal static string MapPath { get { EnsureInitialized(); return _mapPath; } }
    internal static ulong GameAssemblyBase { get { EnsureInitialized(); return _gameAssemblyBase; } }
    internal static ulong GameAssemblySize { get { EnsureInitialized(); return _gameAssemblyEnd > _gameAssemblyBase ? _gameAssemblyEnd - _gameAssemblyBase : 0UL; } }
    internal static ulong UnityPlayerBase { get { EnsureInitialized(); return _unityPlayerBase; } }
    internal static ulong UnityPlayerSize { get { EnsureInitialized(); return _unityPlayerEnd > _unityPlayerBase ? _unityPlayerEnd - _unityPlayerBase : 0UL; } }
    internal static int MethodCount { get { EnsureInitialized(); return _sortedRvas.Length; } }
    internal static int AssemblyCount { get { EnsureInitialized(); return _assemblyNames.Length; } }

    internal static void RegisterCaveRange(string name, ulong start, ulong end, string assemblyName = null)
    {
        if (string.IsNullOrEmpty(name) || end <= start) return;
        lock (CaveLock)
        {
            for (int i = 0; i < RegisteredCaves.Count; i++)
            {
                if (RegisteredCaves[i].Start == start && RegisteredCaves[i].End == end)
                {
                    RegisteredCaves[i] = new CaveRange(name, assemblyName, start, end);
                    return;
                }
            }
            RegisteredCaves.Add(new CaveRange(name, assemblyName, start, end));
        }
    }

    internal static object[] GetRegisteredCavesSnapshot()
    {
        lock (CaveLock)
        {
            if (RegisteredCaves.Count == 0) return Array.Empty<object>();
            var arr = new object[RegisteredCaves.Count];
            for (int i = 0; i < RegisteredCaves.Count; i++)
            {
                var c = RegisteredCaves[i];
                arr[i] = new
                {
                    name = c.Name,
                    assembly = c.AssemblyName,
                    start_hex = $"0x{c.Start:X}",
                    end_hex = $"0x{c.End:X}",
                    size_bytes = c.End - c.Start
                };
            }
            return arr;
        }
    }

    internal static void EnsureInitialized()
    {
        if (_initialized) return;
        lock (InitLock)
        {
            if (_initialized) return;
            _initialized = true;

            try
            {
                ResolveGameAssemblyModule();
                string bepRoot = BepInEx.Paths.BepInExRootPath;
                if (string.IsNullOrEmpty(bepRoot))
                {
                    _loadError = "BepInEx.Paths.BepInExRootPath is empty.";
                    return;
                }

                string candidate = Path.Combine(bepRoot, "interop", MethodAddressToTokenMap.FileName);
                _mapPath = candidate;
                if (!File.Exists(candidate))
                {
                    _loadError = $"MethodAddressToToken.db not found at '{candidate}'.";
                    return;
                }

                LoadMapFile(candidate);
                _ready = _sortedRvas.Length > 0;
                if (!_ready && string.IsNullOrEmpty(_loadError))
                {
                    _loadError = "MethodAddressToToken.db contained zero method entries.";
                }
            }
            catch (Exception ex)
            {
                _loadError = ex.Message;
                _ready = false;
            }
        }
    }

    private static void ResolveGameAssemblyModule()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            foreach (ProcessModule m in proc.Modules)
            {
                if (m == null) continue;
                if (string.Equals(m.ModuleName, "GameAssembly.dll", StringComparison.OrdinalIgnoreCase))
                {
                    ulong baseAddr = unchecked((ulong)m.BaseAddress.ToInt64());
                    ulong size = unchecked((ulong)Math.Max(0, m.ModuleMemorySize));
                    _gameAssemblyBase = baseAddr;
                    _gameAssemblyEnd = baseAddr + size;
                }
                else if (string.Equals(m.ModuleName, "UnityPlayer.dll", StringComparison.OrdinalIgnoreCase))
                {
                    ulong baseAddr = unchecked((ulong)m.BaseAddress.ToInt64());
                    ulong size = unchecked((ulong)Math.Max(0, m.ModuleMemorySize));
                    _unityPlayerBase = baseAddr;
                    _unityPlayerEnd = baseAddr + size;
                }
                if (_gameAssemblyBase != 0 && _unityPlayerBase != 0)
                    return;
            }
        }
        catch { }
    }

    private static void LoadMapFile(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);

        int magic = br.ReadInt32();
        int version = br.ReadInt32();
        int numAssemblies = br.ReadInt32();
        int numMethods = br.ReadInt32();
        int dataOffset = br.ReadInt32();

        if (magic != MethodAddressToTokenMap.Magic)
            throw new InvalidDataException($"Invalid MethodAddressToToken.db magic 0x{magic:X8} (expected 0x{MethodAddressToTokenMap.Magic:X8}).");
        if (version != MethodAddressToTokenMap.Version)
            throw new InvalidDataException($"Unsupported MethodAddressToToken.db version {version} (expected {MethodAddressToTokenMap.Version}).");
        if (numAssemblies < 0 || numMethods < 0 || dataOffset < 20)
            throw new InvalidDataException($"Corrupt MethodAddressToToken.db header (assemblies={numAssemblies}, methods={numMethods}, dataOffset={dataOffset}).");

        var asmNames = new string[numAssemblies];
        for (int i = 0; i < numAssemblies; i++)
        {
            string rawName = br.ReadString();
            int comma = rawName.IndexOf(',');
            asmNames[i] = comma > 0 ? rawName.Substring(0, comma).Trim() : rawName;
        }

        fs.Seek(dataOffset, SeekOrigin.Begin);
        var rvas = new long[numMethods];
        for (int i = 0; i < numMethods; i++)
        {
            rvas[i] = br.ReadInt64();
        }

        var tokens = new int[numMethods];
        var asmIdx = new int[numMethods];
        for (int i = 0; i < numMethods; i++)
        {
            tokens[i] = br.ReadInt32();
            asmIdx[i] = br.ReadInt32();
        }

        _assemblyNames = asmNames;
        _sortedRvas = rvas;
        _tokens = tokens;
        _assemblyIndices = asmIdx;
    }

    internal static bool IsInsideGameAssembly(ulong ip)
    {
        EnsureInitialized();
        return _gameAssemblyBase != 0 && ip >= _gameAssemblyBase && ip < _gameAssemblyEnd;
    }

    internal static bool TryResolveVirtualAddress(ulong address, bool includeSignature, out string symbol, out string assemblyName)
        => TryResolveAddress(address, includeSignature, allowRawRva: false, out symbol, out assemblyName);

    internal static bool TryResolveAddress(ulong address, bool includeSignature, out string symbol, out string assemblyName)
        => TryResolveAddress(address, includeSignature, allowRawRva: false, out symbol, out assemblyName);

    internal static bool TryResolveAddress(ulong address, bool includeSignature, bool allowRawRva, out string symbol, out string assemblyName)
    {
        symbol = null;
        assemblyName = null;
        EnsureInitialized();

        // 1. Registered native code-cave ranges (e.g. future native engine fixes).
        // Uses the canonical "NativeCave!" prefix expected by Host WaitsAndExplainEngine.
        lock (CaveLock)
        {
            for (int i = 0; i < RegisteredCaves.Count; i++)
            {
                var c = RegisteredCaves[i];
                if (address >= c.Start && address < c.End)
                {
                    ulong delta = address - c.Start;
                    symbol = delta == 0 ? $"NativeCave!{c.Name}" : $"NativeCave!{c.Name}+0x{delta:X}";
                    assemblyName = c.AssemblyName;
                    return true;
                }
            }
        }

        // 2. GameAssembly.dll virtual address -> RVA floor lookup in MethodAddressToToken.db
        if (_ready && _gameAssemblyBase != 0 && address >= _gameAssemblyBase && address < _gameAssemblyEnd)
        {
            ulong rva = address - _gameAssemblyBase;
            return TryResolveRva(rva, includeSignature, out symbol, out assemblyName);
        }

        // 3. Direct RVA (small offset < GameAssemblySize) ONLY when caller explicitly allows raw RVAs
        // (e.g. il2cpp/resolve_rva). Never enabled for raw stack unwinds so garbage low pointers do not misresolve.
        if (allowRawRva && _ready && _gameAssemblyEnd > _gameAssemblyBase && address > 0 && address < (_gameAssemblyEnd - _gameAssemblyBase))
        {
            return TryResolveRva(address, includeSignature, out symbol, out assemblyName);
        }

        return false;
    }

    internal static bool TryResolveRva(ulong rva, bool includeSignature, out string symbol, out string assemblyName)
    {
        symbol = null;
        assemblyName = null;
        EnsureInitialized();
        if (!_ready || _sortedRvas.Length == 0 || rva > long.MaxValue) return false;

        long target = (long)rva;
        int idx = FloorBinarySearch(_sortedRvas, target);
        if (idx < 0) return false;

        long baseRva = _sortedRvas[idx];
        ulong delta = (ulong)(target - baseRva);
        if (delta > MaxMethodBodyDeltaBytes) return false;

        var cacheKey = (baseRva, includeSignature);
        if (!MethodCache.TryGetValue(cacheKey, out var cached))
        {
            // Count COMDAT-folded duplicate entries sharing the same baseRva in _sortedRvas
            int firstIdx = idx;
            while (firstIdx > 0 && _sortedRvas[firstIdx - 1] == baseRva) firstIdx--;
            int lastIdx = idx;
            while (lastIdx + 1 < _sortedRvas.Length && _sortedRvas[lastIdx + 1] == baseRva) lastIdx++;
            int sharedCount = (lastIdx - firstIdx) + 1;

            int token = _tokens[firstIdx];
            int asmIndex = _assemblyIndices[firstIdx];
            string asmName = (asmIndex >= 0 && asmIndex < _assemblyNames.Length) ? _assemblyNames[asmIndex] : null;
            string resolvedName = ResolveTokenToName(asmName, token, includeSignature, out int attrSharedCount);
            if (attrSharedCount > sharedCount) sharedCount = attrSharedCount;

            if (string.IsNullOrEmpty(resolvedName))
            {
                resolvedName = !string.IsNullOrEmpty(asmName)
                    ? $"{asmName}!token_0x{token:X8}"
                    : $"GameAssembly+0x{baseRva:X}";
            }
            if (sharedCount > 1)
            {
                resolvedName = $"{resolvedName} (+{sharedCount - 1} shared)";
            }
            cached = (resolvedName, asmName);
            MethodCache[cacheKey] = cached;
        }

        assemblyName = cached.AssemblyName;
        symbol = delta == 0 ? cached.Symbol : $"{cached.Symbol}+0x{delta:X}";
        return true;
    }

    internal static bool TryCaptureNativeCaller(out string symbol, out string assemblyName, int skipManagedNativeFrames = 2, int maxFrames = 32)
    {
        symbol = null;
        assemblyName = null;
        if (!HangWatchdog.IsNativeLoaded) return false;
        EnsureInitialized();
        if (!_ready) return false;

        try
        {
            int cap = Math.Clamp(maxFrames, 4, 64);
            var ips = new ulong[cap];
            uint n = OdtHang_CaptureBacktrace((uint)Math.Max(0, skipManagedNativeFrames), ips, (uint)cap);
            for (int i = 0; i < n; i++)
            {
                ulong ip = ips[i];
                if (ip == 0) continue;
                if (!TryResolveVirtualAddress(ip, includeSignature: false, out string sym, out string asm))
                    continue;
                // Skip thin UnityEngine / Il2CppInterop bridge stubs when searching for the EFT caller
                if (!string.IsNullOrEmpty(asm) &&
                    (asm.StartsWith("UnityEngine", StringComparison.OrdinalIgnoreCase) ||
                     asm.StartsWith("Il2Cppmscorlib", StringComparison.OrdinalIgnoreCase) ||
                     asm.Equals("mscorlib", StringComparison.OrdinalIgnoreCase)))
                {
                    // Remember as fallback in case no higher EFT frame is present
                    if (symbol == null)
                    {
                        symbol = sym;
                        assemblyName = asm;
                    }
                    continue;
                }
                symbol = sym;
                assemblyName = asm;
                return true;
            }
            return symbol != null;
        }
        catch
        {
            return false;
        }
    }

    internal static Il2CppResolveBatchResult ResolveBatch(IList<string> addresses, bool includeSignature, bool allowRawRva = false)
    {
        var sw = Stopwatch.StartNew();
        EnsureInitialized();
        var result = new Il2CppResolveBatchResult
        {
            Ready = _ready,
            Error = _loadError,
            TotalRequested = addresses?.Count ?? 0
        };

        if (addresses == null || addresses.Count == 0)
        {
            sw.Stop();
            result.ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 3);
            return result;
        }

        for (int i = 0; i < addresses.Count; i++)
        {
            string raw = addresses[i];
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (result.Resolved.ContainsKey(raw)) continue;

            if (!TryParseHexOrDec(raw, out ulong addr))
            {
                result.Resolved[raw] = "?";
                continue;
            }

            bool isGa = _gameAssemblyBase != 0 && addr >= _gameAssemblyBase && addr < _gameAssemblyEnd;
            if (TryResolveAddress(addr, includeSignature, allowRawRva, out string sym, out string asmName))
            {
                result.Resolved[raw] = sym;
                if (!string.IsNullOrEmpty(asmName)) result.Assemblies[raw] = asmName;
                result.ResolvedCount++;
                if (isGa || (allowRawRva && addr > 0 && addr < GameAssemblySize)) result.GameAssemblyHits++;
                else result.CaveHits++;
            }
            else
            {
                result.Resolved[raw] = "?";
            }
        }

        sw.Stop();
        result.ElapsedMs = Math.Round(sw.Elapsed.TotalMilliseconds, 3);
        return result;
    }

    private static int FloorBinarySearch(long[] sorted, long target)
    {
        int lo = 0;
        int hi = sorted.Length - 1;
        int ans = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (sorted[mid] <= target)
            {
                ans = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return ans;
    }

    private static string ResolveTokenToName(string asmName, int token, bool includeSignature, out int sharedBodyCount)
    {
        sharedBodyCount = 1;
        if (string.IsNullOrEmpty(asmName) || token == 0) return null;
        Assembly asm = FindLoadedAssembly(asmName);
        if (asm == null) return null;

        try
        {
            MethodBase mb = asm.ManifestModule.ResolveMethod(token);
            if (mb == null) return null;
            try
            {
                var sbAttr = mb.GetCustomAttribute<Il2CppInterop.Common.Attributes.SharedBodyAttribute>();
                if (sbAttr != null && sbAttr.Count > 1) sharedBodyCount = sbAttr.Count;
            }
            catch { }
            string typeName = mb.DeclaringType?.FullName ?? mb.DeclaringType?.Name ?? "(global)";
            if (!includeSignature)
            {
                return $"{typeName}.{mb.Name}";
            }
            var ps = mb.GetParameters();
            if (ps.Length == 0) return $"{typeName}.{mb.Name}()";
            var sb = new StringBuilder(typeName.Length + mb.Name.Length + 32);
            sb.Append(typeName).Append('.').Append(mb.Name).Append('(');
            for (int i = 0; i < ps.Length; i++)
            {
                if (i > 0) sb.Append(", ");
                sb.Append(ps[i].ParameterType.Name);
            }
            sb.Append(')');
            return sb.ToString();
        }
        catch
        {
            return null;
        }
    }

    private static Assembly FindLoadedAssembly(string asmName)
    {
        if (LoadedAssemblyCache.TryGetValue(asmName, out var cached)) return cached;

        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            try
            {
                string n = asm.GetName()?.Name;
                if (!string.IsNullOrEmpty(n))
                {
                    LoadedAssemblyCache.TryAdd(n, asm);
                    if (string.Equals(n, asmName, StringComparison.OrdinalIgnoreCase))
                        return asm;
                }
            }
            catch { }
        }

        try
        {
            var loaded = Assembly.Load(asmName);
            LoadedAssemblyCache[asmName] = loaded;
            return loaded;
        }
        catch
        {
            // Negative-cache misses so repeated RVA/method lookups never spam FirstChanceException.
            LoadedAssemblyCache[asmName] = null;
        }

        return null;
    }

    internal static bool TryParseHexOrDec(string raw, out ulong value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return ulong.TryParse(s.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }
        if (ulong.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }
        return ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    // -------------------------------------------------------------------------
    // Shared SPT 5.0 IL2CPP runtime helpers
    // -------------------------------------------------------------------------

    internal static bool TryReadBoehmGcBytes(out long usedBytes, out long heapBytes, out bool isDisabled)
    {
        usedBytes = 0;
        heapBytes = 0;
        isDisabled = false;
        try
        {
            usedBytes = IL2CPP.il2cpp_gc_get_used_size();
            heapBytes = IL2CPP.il2cpp_gc_get_heap_size();
            isDisabled = IL2CPP.il2cpp_gc_is_disabled();
            return heapBytes > 0 || usedBytes > 0;
        }
        catch
        {
            return false;
        }
    }

    internal static double GetBoehmUsedMb()
    {
        const double mb = 1048576.0;
        if (TryReadBoehmGcBytes(out long used, out _, out _) && used > 0)
        {
            return used / mb;
        }
        try { return Profiler.GetMonoUsedSizeLong() / mb; } catch { return 0.0; }
    }

    internal static double GetBoehmHeapMb()
    {
        const double mb = 1048576.0;
        if (TryReadBoehmGcBytes(out _, out long heap, out _) && heap > 0)
        {
            return heap / mb;
        }
        try { return Profiler.GetMonoHeapSizeLong() / mb; } catch { return 0.0; }
    }

    internal static bool TryReadObjectPoolStats(
        out int cachedEntries,
        out int liveCachedEntries,
        out int displacedEntries,
        out int liveDisplacedEntries)
    {
        cachedEntries = 0;
        liveCachedEntries = 0;
        displacedEntries = 0;
        liveDisplacedEntries = 0;

        try
        {
            if (!_poolFieldsResolved)
            {
                const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
                _poolCacheField = typeof(Il2CppObjectPool).GetField("s_cache", flags);
                _poolDisplacedField = typeof(Il2CppObjectPool).GetField("s_displaced", flags);
                _poolFieldsResolved = true;
            }

            if (_poolCacheField?.GetValue(null) is ConcurrentDictionary<IntPtr, WeakReference<Il2CppObjectBase>> cache)
            {
                cachedEntries = cache.Count;
                int live = 0;
                foreach (var kv in cache)
                {
                    if (kv.Value != null && kv.Value.TryGetTarget(out _)) live++;
                }
                liveCachedEntries = live;
            }

            if (_poolDisplacedField?.GetValue(null) is ConcurrentDictionary<WeakReference<Il2CppObjectBase>, IntPtr> displaced)
            {
                displacedEntries = displaced.Count;
                int live = 0;
                foreach (var kv in displaced)
                {
                    if (kv.Key != null && kv.Key.TryGetTarget(out _)) live++;
                }
                liveDisplacedEntries = live;
            }

            return _poolCacheField != null || _poolDisplacedField != null;
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsGameWorldInRaid(GameWorld gw)
    {
        if (gw == null) return false;
        if (gw.TryCast<HideoutGameWorld>() != null) return false;
        try
        {
            if (gw.MainPlayer != null || !string.IsNullOrEmpty(gw.LocationId))
                return true;
            if (gw.RegisteredPlayers != null && gw.RegisteredPlayers.Count > 0)
                return true;
            if (IsHeadlessRuntime())
            {
                var game = Comfort.Common.Singleton<AbstractGame>.Instance;
                if (game != null && (game.Status == GameStatus.Started || game.Status == GameStatus.Starting || game.Status == GameStatus.SoftStopping))
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsFikaHeadlessPluginLoaded()
    {
        try
        {
            var plugins = BepInEx.Unity.IL2CPP.IL2CPPChainloader.Instance?.Plugins;
            return plugins != null && plugins.ContainsKey("com.fika.headless");
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsHeadlessRuntime()
    {
        if (!_cachedIsHeadless.HasValue)
        {
            bool headless = false;
            try
            {
                headless = SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null
                    || Application.isBatchMode;
            }
            catch { }
            if (!headless)
            {
                try
                {
                    var args = Environment.GetCommandLineArgs();
                    for (int i = 0; i < args.Length; i++)
                    {
                        if (string.Equals(args[i], "-nographics", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(args[i], "-batchmode", StringComparison.OrdinalIgnoreCase))
                        {
                            headless = true;
                            break;
                        }
                    }
                }
                catch { }
            }
            _cachedIsHeadless = headless;
        }
        return _cachedIsHeadless.Value || IsFikaHeadlessPluginLoaded();
    }

    internal static string GetEffectiveGpuApiString()
    {
        try
        {
            var gdt = SystemInfo.graphicsDeviceType;
            if (IsHeadlessRuntime() && gdt != UnityEngine.Rendering.GraphicsDeviceType.Null)
            {
                return $"Null (spoofed as {gdt} by Fika.Headless)";
            }
            return gdt.ToString();
        }
        catch
        {
            return "Unknown";
        }
    }
}
