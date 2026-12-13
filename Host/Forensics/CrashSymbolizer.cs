using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Iced.Intel;
using OdtTelemetry.Host.Commands;
using OdtTelemetry.Shared.Contracts;

namespace OdtTelemetry.Host.Forensics;

/// <summary>
/// Offline native crash forensic resolver (`telem crash <zip|crash_raw.json>`):
/// 1) Symbolizes module+RVA stack frames against local PDBs (C:\symbols) via P/Invoke dbghelp.dll.
/// 2) Disassembles the 64 code bytes around RIP in-process via Iced (NativeAOT-safe, works for JIT/code caves).
/// 3) Queries Windows System Event Log for Display Event 4101 (nvlddmkm/amdkmdag TDR GPU resets).
/// 4) Invokes gcdescr.exe (if present) when Mono GC frames (mono_add_process_object) appear with R14.
/// </summary>
internal static class CrashSymbolizer
{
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

        // 1. In-process x86-64 disassembly around RIP using Iced (works on PE, MonoJIT, and NativeCaves!)
        if (!string.IsNullOrWhiteSpace(crash.RipCodeHex) && string.IsNullOrEmpty(crash.Disassembly))
        {
            ulong rip = ParseHex(crash.Registers.GetValueOrDefault("rip") ?? crash.Stack.FirstOrDefault()?.IpHex);
            crash.Disassembly = DisassembleAroundRip(crash.RipCodeHex, rip, crash.RipCodeOffset);
        }

        // 2. Offline PDB symbolization via dbghelp.dll on Windows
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
