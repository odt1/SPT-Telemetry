using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Iced.Intel;
using OdtTelemetry.Host.Commands;
using OdtTelemetry.Shared.Contracts;

namespace OdtTelemetry.Host.Forensics;

/// <summary>
/// Offline native crash forensic resolver (`telem crash <zip|crash_raw.json>`):
/// 1) Symbolizes GameAssembly.dll+RVA IL2CPP frames offline via methods.tsv (zero PDB required).
/// 2) Symbolizes native module+RVA stack frames against local PDBs (C:\symbols) via P/Invoke dbghelp.dll.
/// 3) Disassembles the 64 code bytes around RIP in-process via Iced (NativeAOT-safe, works for IL2CPP/JIT/caves).
/// 4) Queries Windows System Event Log for Display Event 4101 (nvlddmkm/amdkmdag TDR GPU resets).
/// 5) Optionally invokes gcdescr.exe (if present) for legacy SPT 4.1 Mono GC crashes.
/// </summary>
internal static class CrashSymbolizer
{
    private const ulong MaxIl2CppBodyDeltaBytes = 0x10000UL;
    private const uint SYMOPT_UNDNAME = 0x00000002;
    private const uint SYMOPT_LOAD_LINES = 0x00000010;
    private const uint SYMOPT_FAVOR_COMPRESSED = 0x00800000;
    private static readonly Regex Hex64Rx = new(@"^(?:0x)?[0-9a-fA-F]{1,16}$", RegexOptions.Compiled);
    private static bool _resolverInstalled;
    private static IntPtr _wdkDbgHelpHandle;

    private static void EnsureWdkDbgHelpResolver()
    {
        if (_resolverInstalled || !OperatingSystem.IsWindows()) return;
        _resolverInstalled = true;
        string[] dirs =
        {
            @"C:\Program Files (x86)\Windows Kits\10\Debuggers\x64",
            @"C:\Program Files (x86)\Windows Kits\10\Windows Performance Toolkit"
        };
        foreach (string dir in dirs)
        {
            string symsrv = Path.Combine(dir, "symsrv.dll");
            string dbg = Path.Combine(dir, "dbghelp.dll");
            if (File.Exists(dbg))
            {
                if (File.Exists(symsrv)) NativeLibrary.TryLoad(symsrv, out _);
                if (NativeLibrary.TryLoad(dbg, out _wdkDbgHelpHandle)) break;
            }
        }
        if (_wdkDbgHelpHandle != IntPtr.Zero)
        {
            NativeLibrary.SetDllImportResolver(typeof(CrashSymbolizer).Assembly, (name, _, _) =>
                name.Equals("dbghelp.dll", StringComparison.OrdinalIgnoreCase) ? _wdkDbgHelpHandle : IntPtr.Zero);
        }
    }

    [DllImport("dbghelp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint SymSetOptions(uint symOptions);

    [DllImport("dbghelp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SymInitializeW(IntPtr hProcess, string userSearchPath, [MarshalAs(UnmanagedType.Bool)] bool fInvadeProcess);

    [DllImport("dbghelp.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SymCleanup(IntPtr hProcess);

    [DllImport("dbghelp.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ulong SymLoadModuleExW(
        IntPtr hProcess,
        IntPtr hFile,
        string imageName,
        string moduleName,
        ulong baseOfDll,
        uint dllSize,
        IntPtr data,
        uint flags);

    [DllImport("dbghelp.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SymFromAddrW(IntPtr hProcess, ulong address, out ulong displacement, byte[] symbolBuffer);

    private static bool TrySymFromAddr(IntPtr hProcess, ulong address, out string name, out ulong displacement)
    {
        name = null;
        displacement = 0;
        byte[] buf = new byte[88 + 1024];
        BitConverter.TryWriteBytes(buf.AsSpan(0, 4), 88u);    // SizeOfStruct = sizeof(SYMBOL_INFOW)
        BitConverter.TryWriteBytes(buf.AsSpan(80, 4), 511u);  // MaxNameLen
        if (!SymFromAddrW(hProcess, address, out displacement, buf)) return false;
        int len = (int)BitConverter.ToUInt32(buf, 76); // NameLen
        if (len <= 0 || len > 511)
        {
            string full = Encoding.Unicode.GetString(buf, 84, buf.Length - 84);
            int nul = full.IndexOf('\0');
            name = nul >= 0 ? full.Substring(0, nul) : full;
        }
        else
        {
            name = Encoding.Unicode.GetString(buf, 84, len * 2);
        }
        return !string.IsNullOrEmpty(name);
    }

    public static void Enrich(CrashRawRecord crash, string symbolsPath = null, string sptRoot = null)
    {
        if (crash == null) return;
        crash.Registers ??= new Dictionary<string, string>();
        crash.Stack ??= new List<CrashFrameDto>();
        crash.Modules ??= new List<CrashModuleDto>();
        crash.BlackBoxBreadcrumbs ??= new List<string>();
        crash.TdrEvents ??= new List<string>();

        string symPath = string.IsNullOrWhiteSpace(symbolsPath) ? HostPaths.ResolveSymbolsPath() : symbolsPath;
        string root = string.IsNullOrWhiteSpace(sptRoot) ? HostPaths.ResolveSptRoot() : sptRoot;

        // 1. In-process x86-64 disassembly around RIP using Iced (works on IL2CPP, PE, MonoJIT, and NativeCaves!)
        if (!string.IsNullOrWhiteSpace(crash.RipCodeHex) && string.IsNullOrEmpty(crash.Disassembly))
        {
            ulong rip = ParseHex(crash.Registers.GetValueOrDefault("rip") ?? crash.Stack.FirstOrDefault()?.IpHex);
            crash.Disassembly = DisassembleAroundRip(crash.RipCodeHex, rip, crash.RipCodeOffset);
        }

        // 2. Offline SPT 5.0 IL2CPP GameAssembly.dll+RVA symbolization (methods.tsv OR BepInEx/interop/MethodAddressToToken.db)
        if (crash.Stack.Count > 0)
        {
            string methodsTsv = HostPaths.FindIl2CppMethodsTsv();
            if (!string.IsNullOrEmpty(methodsTsv))
                SymbolizeGameAssemblyFramesFromTsv(crash.Stack, methodsTsv);

            string methodDb = HostPaths.FindMethodAddressToTokenDb(root);
            if (!string.IsNullOrEmpty(methodDb))
                SymbolizeGameAssemblyFramesFromDb(crash.Stack, methodDb);
        }

        // 3. Offline PDB symbolization via dbghelp.dll on Windows (for UnityPlayer, OS, drivers, native plugins)
        if (OperatingSystem.IsWindows() && crash.Stack.Count > 0 && crash.Modules.Count > 0)
            SymbolizeStackWithDbgHelp(crash, symPath, root);

        // 3. Optional Mono GC bitmap descriptor lookup ONLY when a BDWGC mark/traverse function is near top of stack
        bool isMonoGcCrash = crash.Stack.Take(6).Any(f =>
            (f.Symbol ?? "").IndexOf("mono_add_process_object", StringComparison.OrdinalIgnoreCase) >= 0
            || (f.Symbol ?? "").IndexOf("mono_traverse_objects", StringComparison.OrdinalIgnoreCase) >= 0
            || (f.Symbol ?? "").IndexOf("GC_mark_from", StringComparison.OrdinalIgnoreCase) >= 0);

        if (isMonoGcCrash && crash.Registers.TryGetValue("r14", out string r14Hex) && IsValidHex64(r14Hex))
            TryLookupMonoGcDescriptor(crash, r14Hex.Trim(), root);

        // 4. Windows Display TDR Event 4101 check within +/- 10 minutes of crash timestamp
        if (OperatingSystem.IsWindows() && crash.TdrEvents.Count == 0)
        {
            DateTime? crashUtc = DateTime.TryParse(crash.CapturedUtc, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
                ? parsed : null;
            crash.TdrEvents = QueryRecentTdrEvents(crashUtc);
        }
    }

    internal static bool IsValidHex64(string raw) =>
        !string.IsNullOrWhiteSpace(raw) && Hex64Rx.IsMatch(raw.Trim());

    internal static bool IsSafeModuleFileName(string moduleName)
    {
        if (string.IsNullOrWhiteSpace(moduleName)) return false;
        if (moduleName.IndexOfAny(new[] { '\\', '/', ':' }) >= 0) return false;
        if (moduleName.Contains("..", StringComparison.Ordinal)) return false;
        return string.Equals(Path.GetFileName(moduleName), moduleName, StringComparison.Ordinal);
    }

    public static string DisassembleAroundRip(string hexBytes, ulong rip, int ripOffset)
    {
        byte[] bytes = ParseHexBytes(hexBytes);
        if (bytes.Length == 0) return string.Empty;

        ulong startIp = rip >= (ulong)Math.Max(0, ripOffset) ? rip - (ulong)Math.Max(0, ripOffset) : 0UL;
        // Start decoding directly at ripOffset so instruction alignment at RIP is always exact
        int decodeStart = Math.Clamp(ripOffset, 0, bytes.Length - 1);
        byte[] slice = new byte[bytes.Length - decodeStart];
        Buffer.BlockCopy(bytes, decodeStart, slice, 0, slice.Length);

        var codeReader = new ByteArrayCodeReader(slice);
        var decoder = Iced.Intel.Decoder.Create(64, codeReader);
        decoder.IP = startIp + (ulong)decodeStart;

        var formatter = new IntelFormatter();
        var output = new StringOutput();
        var sb = new StringBuilder();
        int count = 0;
        while (codeReader.CanReadByte && count < 12)
        {
            decoder.Decode(out var instr);
            formatter.Format(instr, output);
            string marker = instr.IP == rip ? "=>" : "  ";
            sb.Append(marker).Append(" 0x").Append(instr.IP.ToString("X16")).Append("  ").AppendLine(output.ToStringAndReset());
            count++;
        }
        return sb.ToString().TrimEnd();
    }

    public static Dictionary<string, string> ResolveModuleRvasBatch(
        IEnumerable<(string Module, string RvaHex)> items,
        string symbolsPath = null,
        string sptRoot = null)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!OperatingSystem.IsWindows()) return map;
        var unique = items.Where(x => !string.IsNullOrWhiteSpace(x.Module) && !string.IsNullOrWhiteSpace(x.RvaHex)).Distinct().ToList();
        if (unique.Count == 0) return map;

        // First resolve any GameAssembly.dll+RVA entries offline via methods.tsv or MethodAddressToToken.db
        var gaEntries = unique.Where(u => u.Module.Equals("GameAssembly.dll", StringComparison.OrdinalIgnoreCase)).ToList();
        if (gaEntries.Count > 0)
        {
            string rootForDb = string.IsNullOrWhiteSpace(sptRoot) ? HostPaths.ResolveSptRoot() : sptRoot;
            foreach (var (mod, rvaHex) in gaEntries)
            {
                ulong rva = ParseHex(rvaHex);
                if (rva == 0) continue;
                if (TryResolveOfflineIl2CppRva(rva, rootForDb, out string sym, out _))
                    map[$"{mod}+{rvaHex}"] = sym;
            }
        }

        EnsureWdkDbgHelpResolver();
        string root = string.IsNullOrWhiteSpace(sptRoot) ? HostPaths.ResolveSptRoot() : sptRoot;
        string symPath = string.IsNullOrWhiteSpace(symbolsPath) ? HostPaths.ResolveSymbolsPath() : symbolsPath;
        IntPtr fakeProc = new(0x0000BEF1);
        try
        {
            SymSetOptions(SYMOPT_UNDNAME | SYMOPT_LOAD_LINES | SYMOPT_FAVOR_COMPRESSED);
            if (!SymInitializeW(fakeProc, symPath, false)) return map;

            var modBases = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
            ulong nextBase = 0x180000000UL;
            foreach (string mod in unique.Select(u => u.Module).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string diskPath = ResolveLocalPeImage(mod, root);
                if (string.IsNullOrEmpty(diskPath)) continue;
                ulong loaded = SymLoadModuleExW(fakeProc, IntPtr.Zero, diskPath, mod, nextBase, 0, IntPtr.Zero, 0);
                if (loaded != 0)
                {
                    modBases[mod] = loaded;
                    nextBase += 0x10000000UL;
                }
            }

            foreach (var (mod, rvaHex) in unique)
            {
                if (!modBases.TryGetValue(mod, out ulong b)) continue;
                ulong rva = ParseHex(rvaHex);
                if (rva == 0) continue;
                if (TrySymFromAddr(fakeProc, b + rva, out string name, out ulong disp))
                    map[$"{mod}+{rvaHex}"] = $"{mod}!{name}+0x{disp:X}";
            }
        }
        catch { }
        finally { try { SymCleanup(fakeProc); } catch { } }
        return map;
    }

    private static void SymbolizeStackWithDbgHelp(CrashRawRecord crash, string symPath, string sptRoot)
    {
        EnsureWdkDbgHelpResolver();
        IntPtr fakeProc = new(0x0000BEEF);
        try
        {
            SymSetOptions(SYMOPT_UNDNAME | SYMOPT_LOAD_LINES | SYMOPT_FAVOR_COMPRESSED);
            if (!SymInitializeW(fakeProc, symPath, false)) return;

            foreach (var mod in crash.Modules)
            {
                ulong modBase = ParseHex(mod.BaseHex);
                if (modBase == 0) continue;
                string diskPath = ResolveLocalPeImage(mod.Name, sptRoot);
                if (string.IsNullOrEmpty(diskPath)) continue;
                SymLoadModuleExW(fakeProc, IntPtr.Zero, diskPath, mod.Name, modBase, mod.ImageSize, IntPtr.Zero, 0);
            }

            foreach (var frame in crash.Stack)
            {
                if (!string.IsNullOrEmpty(frame.Symbol)) continue;
                ulong ip = ParseHex(frame.IpHex);
                if (ip == 0) continue;
                if (TrySymFromAddr(fakeProc, ip, out string symName, out ulong disp))
                    frame.Symbol = $"{frame.Module}!{symName}+0x{disp:X}";
            }
        }
        catch { }
        finally
        {
            try { SymCleanup(fakeProc); } catch { }
        }
    }

    internal static string ResolveLocalPeImage(string moduleName, string sptRoot)
    {
        if (!IsSafeModuleFileName(moduleName)) return null;
        string[] searchDirs =
        {
            sptRoot,
            Path.Combine(sptRoot, "dotnet"),
            Path.Combine(sptRoot, "EscapeFromTarkov_Data", "Plugins", "x86_64"),
            Path.Combine(sptRoot, "MonoBleedingEdge", "EmbedRuntime"),
            Path.Combine(sptRoot, "BepInEx", "plugins", "ODT-Telemetry"),
            Path.Combine(sptRoot, "BepInEx", "plugins", "ODT-EngineFixes"),
            Environment.SystemDirectory
        };
        foreach (string dir in searchDirs)
        {
            if (string.IsNullOrEmpty(dir)) continue;
            string cand = Path.Combine(dir, moduleName);
            if (File.Exists(cand)) return cand;
        }
        return null;
    }

    internal readonly struct Il2CppMethodEntry
    {
        public readonly ulong Rva;
        public readonly string Name;
        public readonly int SharedCount;

        public Il2CppMethodEntry(ulong rva, string name, int sharedCount)
        {
            Rva = rva;
            Name = name;
            SharedCount = sharedCount;
        }
    }

    private static readonly object Il2CppTsvLock = new();
    private static string _cachedTsvPath;
    private static Il2CppMethodEntry[] _cachedTsvEntries = Array.Empty<Il2CppMethodEntry>();

    internal static Il2CppMethodEntry[] LoadIl2CppTsvCached(string tsvPath)
    {
        if (string.IsNullOrWhiteSpace(tsvPath) || !File.Exists(tsvPath)) return Array.Empty<Il2CppMethodEntry>();
        lock (Il2CppTsvLock)
        {
            if (string.Equals(_cachedTsvPath, tsvPath, StringComparison.OrdinalIgnoreCase))
                return _cachedTsvEntries;

            var entries = ParseIl2CppMethodsTsv(tsvPath);
            _cachedTsvPath = tsvPath;
            _cachedTsvEntries = entries;
            return entries;
        }
    }

    internal static Il2CppMethodEntry[] ParseIl2CppMethodsTsv(string tsvPath)
    {
        var raw = new List<(ulong Rva, string Name)>(16384);
        try
        {
            foreach (string line in File.ReadLines(tsvPath, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                int tab = line.IndexOf('\t');
                if (tab <= 0 || tab >= line.Length - 1) continue;
                ulong rva = ParseHex(line.Substring(0, tab));
                if (rva == 0) continue;
                string name = line.Substring(tab + 1).Trim();
                if (name.Length == 0) continue;
                raw.Add((rva, name));
            }
        }
        catch
        {
            return Array.Empty<Il2CppMethodEntry>();
        }

        if (raw.Count == 0) return Array.Empty<Il2CppMethodEntry>();
        raw.Sort((a, b) => a.Rva.CompareTo(b.Rva));

        var collapsed = new List<Il2CppMethodEntry>(raw.Count);
        int i = 0;
        while (i < raw.Count)
        {
            ulong rva = raw[i].Rva;
            string firstName = raw[i].Name;
            int count = 1;
            int j = i + 1;
            while (j < raw.Count && raw[j].Rva == rva)
            {
                count++;
                j++;
            }
            collapsed.Add(new Il2CppMethodEntry(rva, firstName, count));
            i = j;
        }
        return collapsed.ToArray();
    }

    internal static bool TryResolveIl2CppRva(Il2CppMethodEntry[] sortedEntries, ulong targetRva, out string symbol)
    {
        symbol = null;
        if (sortedEntries == null || sortedEntries.Length == 0 || targetRva == 0) return false;

        int lo = 0;
        int hi = sortedEntries.Length - 1;
        int ans = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (sortedEntries[mid].Rva <= targetRva)
            {
                ans = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        if (ans < 0) return false;

        var entry = sortedEntries[ans];
        ulong delta = targetRva - entry.Rva;
        if (delta > MaxIl2CppBodyDeltaBytes) return false;

        string sharedTag = entry.SharedCount > 1 ? $" (+{entry.SharedCount - 1} shared)" : string.Empty;
        symbol = $"GameAssembly.dll!{entry.Name}{sharedTag}+0x{delta:X}";
        return true;
    }

    internal static void SymbolizeGameAssemblyFramesFromTsv(List<CrashFrameDto> stack, string tsvPath)
    {
        if (stack == null || stack.Count == 0) return;
        bool anyGa = stack.Any(f => string.IsNullOrEmpty(f.Symbol) &&
            string.Equals(f.Module, "GameAssembly.dll", StringComparison.OrdinalIgnoreCase));
        if (!anyGa) return;

        var entries = LoadIl2CppTsvCached(tsvPath);
        if (entries.Length == 0) return;

        foreach (var frame in stack)
        {
            if (!string.IsNullOrEmpty(frame.Symbol)) continue;
            if (!string.Equals(frame.Module, "GameAssembly.dll", StringComparison.OrdinalIgnoreCase)) continue;
            ulong rva = ParseHex(frame.RvaHex);
            if (rva == 0) continue;
            if (TryResolveIl2CppRva(entries, rva, out string sym))
                frame.Symbol = sym;
        }
    }

    // NativeAOT-safe offline MethodAddressToToken.db + System.Reflection.Metadata reader (works on any player SPT 5.0 install)
    private sealed class MethodTokenDbCache
    {
        public string DbPath;
        public string InteropDir;
        public string[] AssemblyNames = Array.Empty<string>();
        public long[] SortedRvas = Array.Empty<long>();
        public int[] Tokens = Array.Empty<int>();
        public int[] AssemblyIndices = Array.Empty<int>();
        public readonly Dictionary<string, Dictionary<int, string>> MethodNameCacheByAsm = new(StringComparer.OrdinalIgnoreCase);
    }

    private static readonly object MethodDbLock = new();
    private static MethodTokenDbCache _cachedMethodDb;

    private static MethodTokenDbCache LoadMethodTokenDbCached(string dbPath)
    {
        if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath)) return null;
        lock (MethodDbLock)
        {
            if (_cachedMethodDb != null && string.Equals(_cachedMethodDb.DbPath, dbPath, StringComparison.OrdinalIgnoreCase))
                return _cachedMethodDb;

            try
            {
                using var fs = new FileStream(dbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);
                int magic = br.ReadInt32();
                int version = br.ReadInt32();
                int numAssemblies = br.ReadInt32();
                int numMethods = br.ReadInt32();
                int dataOffset = br.ReadInt32();
                if (magic != 0x4D544D55 || version != 1 || numAssemblies < 0 || numMethods <= 0 || dataOffset < 20)
                    return null;

                var asmNames = new string[numAssemblies];
                for (int i = 0; i < numAssemblies; i++)
                {
                    string raw = br.ReadString();
                    int comma = raw.IndexOf(',');
                    asmNames[i] = comma > 0 ? raw.Substring(0, comma).Trim() : raw;
                }

                fs.Seek(dataOffset, SeekOrigin.Begin);
                var rvas = new long[numMethods];
                for (int i = 0; i < numMethods; i++) rvas[i] = br.ReadInt64();
                var tokens = new int[numMethods];
                var asmIdx = new int[numMethods];
                for (int i = 0; i < numMethods; i++)
                {
                    tokens[i] = br.ReadInt32();
                    asmIdx[i] = br.ReadInt32();
                }

                _cachedMethodDb = new MethodTokenDbCache
                {
                    DbPath = dbPath,
                    InteropDir = Path.GetDirectoryName(dbPath) ?? string.Empty,
                    AssemblyNames = asmNames,
                    SortedRvas = rvas,
                    Tokens = tokens,
                    AssemblyIndices = asmIdx
                };
                return _cachedMethodDb;
            }
            catch
            {
                return null;
            }
        }
    }

    private static Dictionary<int, string> LoadInteropAssemblyMethodNames(MethodTokenDbCache cache, string asmName)
    {
        if (cache == null || string.IsNullOrWhiteSpace(asmName)) return null;
        lock (MethodDbLock)
        {
            if (cache.MethodNameCacheByAsm.TryGetValue(asmName, out var existing))
                return existing;
        }

        var map = new Dictionary<int, string>();
        try
        {
            string dllPath = Path.Combine(cache.InteropDir, asmName + ".dll");
            if (File.Exists(dllPath))
            {
                using var fs = new FileStream(dllPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var pe = new PEReader(fs);
                if (pe.HasMetadata)
                {
                    var mr = pe.GetMetadataReader();
                    foreach (var tdHandle in mr.TypeDefinitions)
                    {
                        var td = mr.GetTypeDefinition(tdHandle);
                        string ns = mr.GetString(td.Namespace);
                        string tn = mr.GetString(td.Name);
                        string fullType = string.IsNullOrEmpty(ns) ? tn : $"{ns}.{tn}";
                        foreach (var mdHandle in td.GetMethods())
                        {
                            var md = mr.GetMethodDefinition(mdHandle);
                            int tok = MetadataTokens.GetToken(mdHandle);
                            string mn = mr.GetString(md.Name);
                            map[tok] = $"{fullType}.{mn}";
                        }
                    }
                }
            }
        }
        catch { }

        lock (MethodDbLock)
        {
            cache.MethodNameCacheByAsm[asmName] = map;
        }
        return map;
    }

    internal static bool TryResolveFromMethodTokenDb(string dbPath, ulong targetRva, out string symbol, out string assemblyName)
    {
        symbol = null;
        assemblyName = null;
        if (targetRva == 0 || targetRva > long.MaxValue) return false;
        var db = LoadMethodTokenDbCached(dbPath);
        if (db == null || db.SortedRvas.Length == 0) return false;

        long target = (long)targetRva;
        int lo = 0, hi = db.SortedRvas.Length - 1, ans = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (db.SortedRvas[mid] <= target) { ans = mid; lo = mid + 1; }
            else hi = mid - 1;
        }
        if (ans < 0) return false;

        long baseRva = db.SortedRvas[ans];
        ulong delta = (ulong)(target - baseRva);
        if (delta > MaxIl2CppBodyDeltaBytes) return false;

        int firstIdx = ans;
        while (firstIdx > 0 && db.SortedRvas[firstIdx - 1] == baseRva) firstIdx--;
        int lastIdx = ans;
        while (lastIdx + 1 < db.SortedRvas.Length && db.SortedRvas[lastIdx + 1] == baseRva) lastIdx++;
        int sharedCount = (lastIdx - firstIdx) + 1;

        int tok = db.Tokens[firstIdx];
        int aIdx = db.AssemblyIndices[firstIdx];
        string asmName = (aIdx >= 0 && aIdx < db.AssemblyNames.Length) ? db.AssemblyNames[aIdx] : null;
        assemblyName = asmName;

        string name = null;
        if (!string.IsNullOrEmpty(asmName))
        {
            var mMap = LoadInteropAssemblyMethodNames(db, asmName);
            if (mMap != null) mMap.TryGetValue(tok, out name);
        }
        if (string.IsNullOrEmpty(name))
            name = !string.IsNullOrEmpty(asmName) ? $"{asmName}!token_0x{tok:X8}" : $"sub_{baseRva:X}";

        string sharedTag = sharedCount > 1 ? $" (+{sharedCount - 1} shared)" : string.Empty;
        symbol = $"GameAssembly.dll!{name}{sharedTag}+0x{delta:X}";
        return true;
    }

    internal static bool TryResolveGameAssemblyRvaOffline(
        ulong targetRva,
        out string cleanSymbol,
        out string assemblyName,
        string sptRoot = null)
    {
        cleanSymbol = null;
        assemblyName = null;
        if (targetRva == 0) return false;

        string root = string.IsNullOrWhiteSpace(sptRoot) ? HostPaths.ResolveSptRoot() : sptRoot;
        string methodDb = HostPaths.FindMethodAddressToTokenDb(root);
        if (!string.IsNullOrEmpty(methodDb) && TryResolveFromMethodTokenDb(methodDb, targetRva, out string dbSym, out string dbAsm))
        {
            const string prefix = "GameAssembly.dll!";
            cleanSymbol = dbSym.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                ? dbSym.Substring(prefix.Length)
                : dbSym;
            assemblyName = dbAsm;
            return true;
        }

        string methodsTsv = HostPaths.FindIl2CppMethodsTsv();
        if (!string.IsNullOrEmpty(methodsTsv))
        {
            var entries = LoadIl2CppTsvCached(methodsTsv);
            if (TryResolveIl2CppRva(entries, targetRva, out string tsvSym))
            {
                const string prefix = "GameAssembly.dll!";
                cleanSymbol = tsvSym.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    ? tsvSym.Substring(prefix.Length)
                    : tsvSym;
                assemblyName = null;
                return true;
            }
        }

        return false;
    }

    internal static void SymbolizeGameAssemblyFramesFromDb(List<CrashFrameDto> stack, string dbPath)
    {
        if (stack == null || stack.Count == 0 || string.IsNullOrWhiteSpace(dbPath)) return;
        bool anyGa = stack.Any(f => string.IsNullOrEmpty(f.Symbol) &&
            string.Equals(f.Module, "GameAssembly.dll", StringComparison.OrdinalIgnoreCase));
        if (!anyGa) return;

        foreach (var frame in stack)
        {
            if (!string.IsNullOrEmpty(frame.Symbol)) continue;
            if (!string.Equals(frame.Module, "GameAssembly.dll", StringComparison.OrdinalIgnoreCase)) continue;
            ulong rva = ParseHex(frame.RvaHex);
            if (rva == 0) continue;
            if (TryResolveFromMethodTokenDb(dbPath, rva, out string sym, out _))
                frame.Symbol = sym;
        }
    }

    public static bool TryResolveOfflineIl2CppRva(ulong rva, string sptRoot, out string symbol, out string source)
    {
        symbol = null;
        source = null;
        if (rva == 0) return false;

        string methodsTsv = HostPaths.FindIl2CppMethodsTsv();
        if (!string.IsNullOrEmpty(methodsTsv))
        {
            var table = LoadIl2CppTsvCached(methodsTsv);
            if (TryResolveIl2CppRva(table, rva, out symbol))
            {
                source = "methods.tsv";
                return true;
            }
        }

        string dbPath = HostPaths.FindMethodAddressToTokenDb(sptRoot);
        if (!string.IsNullOrEmpty(dbPath) && TryResolveFromMethodTokenDb(dbPath, rva, out symbol, out _))
        {
            source = "MethodAddressToToken.db";
            return true;
        }

        return false;
    }

    private static void TryLookupMonoGcDescriptor(CrashRawRecord crash, string r14Hex, string sptRoot)
    {
        if (!IsValidHex64(r14Hex)) return;
        string gcdescr = HostPaths.FindMonoGcExe();
        if (string.IsNullOrEmpty(gcdescr)) return;
        string managedDir = Path.Combine(sptRoot, "EscapeFromTarkov_Data", "Managed");
        if (!Directory.Exists(managedDir)) return;
        try
        {
            string outText = WaitsAndExplainEngine.RunProcessUtf8Safe(gcdescr, $"\"{managedDir}\" {r14Hex.Trim()}");
            string first = outText?.Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(first) && !first.StartsWith("usage:", StringComparison.OrdinalIgnoreCase))
                crash.MonoGcDescriptorMatch = first;
        }
        catch { }
    }

    private static List<string> QueryRecentTdrEvents(DateTime? crashUtc = null)
    {
        var list = new List<string>();
        try
        {
            // Lightweight wevtutil query for last 5 Display Event 4101 (nvlddmkm / amdkmdag TDR resets)
            string raw = WaitsAndExplainEngine.RunProcessUtf8Safe(
                "wevtutil.exe",
                "qe System /q:\"*[System[Provider[@Name='Display'] and EventID=4101]]\" /c:5 /rd:true /f:text");
            if (string.IsNullOrWhiteSpace(raw)) return list;
            string curDate = string.Empty;
            DateTime? curUtc = null;
            foreach (string line in raw.Split('\n'))
            {
                string t = line.Trim();
                if (t.StartsWith("Date:", StringComparison.OrdinalIgnoreCase))
                {
                    curDate = t.Substring(5).Trim();
                    curUtc = DateTime.TryParse(curDate, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeLocal | DateTimeStyles.AdjustToUniversal, out var parsed)
                        ? parsed : null;
                }
                else if (t.IndexOf("stopped responding", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    if (crashUtc.HasValue && curUtc.HasValue && Math.Abs((curUtc.Value - crashUtc.Value).TotalMinutes) > 10.0)
                        continue;
                    list.Add($"{curDate}: {t}");
                }
            }
        }
        catch { }
        return list;
    }

    public static string RenderMarkdown(CrashRawRecord c)
    {
        if (c == null) return "# ODT-Telemetry Native Crash Forensic Report\n\n*(No crash record available.)*\n";
        var regs = c.Registers ?? new Dictionary<string, string>();
        var stack = c.Stack ?? new List<CrashFrameDto>();
        var crumbs = c.BlackBoxBreadcrumbs ?? new List<string>();
        var tdrs = c.TdrEvents ?? new List<string>();

        var sb = new StringBuilder(2048);
        sb.Append("# ODT-Telemetry Native Crash Forensic Report\n\n");
        sb.Append($"- **Captured (UTC)**: {c.CapturedUtc} | **PID**: {c.Pid} | **TID**: {c.Tid} (`{c.ThreadRole}`)\n");
        sb.Append($"- **Exception**: `{c.ExceptionCodeHex}` ({c.ExceptionName}) | **Fault**: `{c.FaultAddressHex}` ({c.AccessKind})\n");
        sb.Append($"- **Phase / Active Plugin**: `{c.Phase}` / `{c.ActivePlugin}` | **RIP Region**: `{c.RipRegionKind}`\n");
        if (!string.IsNullOrEmpty(c.WineProton)) sb.Append($"- **Wine / Proton**: `{c.WineProton}`\n");
        if (!string.IsNullOrEmpty(c.DeviceRemovedReasonHex) && c.DeviceRemovedReasonHex != "0x0")
            sb.Append($"- **D3D11 DeviceRemovedReason**: `{c.DeviceRemovedReasonHex}`\n");
        if (!string.IsNullOrEmpty(c.MonoGcDescriptorMatch))
            sb.Append($"- **Mono GC Bitmap (`R14`) Match**: `{c.MonoGcDescriptorMatch}`\n");

        if (regs.Count > 0)
        {
            sb.Append("\n## Registers\n```text\n");
            int col = 0;
            foreach (var kv in regs)
            {
                sb.Append($"{kv.Key.ToUpperInvariant(),-4}= {kv.Value,-18} ");
                if (++col % 4 == 0) sb.Append('\n');
            }
            if (col % 4 != 0) sb.Append('\n');
            sb.Append("```\n");
        }

        if (!string.IsNullOrEmpty(c.Disassembly))
            sb.Append("\n## Disassembly Around RIP\n```asm\n").Append(c.Disassembly).Append("\n```\n");

        if (stack.Count > 0)
        {
            sb.Append("\n## Unwound Stack\n\n| # | Symbol / Module+RVA | IP | Region |\n|---:|---|---|---|\n");
            foreach (var f in stack)
            {
                string sym = !string.IsNullOrEmpty(f.Symbol) ? f.Symbol : $"{f.Module}+{f.RvaHex}";
                sb.Append($"| {f.Index} | `{sym}` | `{f.IpHex}` | {(f.IsJitOrCave ? "JIT/Cave" : "PE")} |\n");
            }
        }

        if (crumbs.Count > 0)
        {
            sb.Append("\n## Black Box Last Breadcrumbs\n```text\n");
            foreach (string b in crumbs.TakeLast(25)) sb.AppendLine(b);
            sb.Append("```\n");
        }

        if (tdrs.Count > 0)
        {
            sb.Append("\n## Recent Windows Display TDR Events (`EventID 4101`)\n");
            foreach (string t in tdrs) sb.Append("- ").Append(t).Append('\n');
        }
        return sb.ToString();
    }

    private static ulong ParseHex(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 0;
        string s = raw.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
        return ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong v) ? v : 0;
    }

    private static byte[] ParseHexBytes(string hex)
    {
        string clean = new string(hex.Where(c => Uri.IsHexDigit(c)).ToArray());
        if (clean.Length < 2) return Array.Empty<byte>();
        byte[] buf = new byte[clean.Length / 2];
        for (int i = 0; i < buf.Length; i++)
            buf[i] = byte.Parse(clean.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return buf;
    }
}
