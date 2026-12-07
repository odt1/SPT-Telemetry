using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace OdtTelemetry.Core;

// Resolves raw Mono JIT instruction pointers and known native code caves (e.g. EngineFixes
// NativePatchEngine and Smoothie EnginePatch / MonoPatch VirtualAlloc pages) extracted from
// WPR/xperf traces into exact symbol names on the live process. Works in Debug and Release builds.
internal static class JitResolver
{
    private const string MonoDll = "mono-2.0-bdwgc.dll";
    private const uint MemCommit = 0x1000;
    private const uint MemPrivate = 0x20000;
    private const uint PageExecMask = 0xF0; // PAGE_EXECUTE | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY

    [DllImport(MonoDll, ExactSpelling = true)]
    private static extern IntPtr mono_domain_get();

    [DllImport(MonoDll, ExactSpelling = true)]
    private static extern IntPtr mono_jit_info_table_find(IntPtr domain, IntPtr address);

    [DllImport(MonoDll, ExactSpelling = true)]
    private static extern IntPtr mono_jit_info_get_method(IntPtr info);

    [DllImport(MonoDll, ExactSpelling = true)]
    private static extern IntPtr mono_method_full_name(IntPtr method, int signature);

    [DllImport(MonoDll, ExactSpelling = true)]
    private static extern IntPtr mono_method_get_class(IntPtr method);

    [DllImport(MonoDll, ExactSpelling = true)]
    private static extern IntPtr mono_class_get_image(IntPtr klass);

    [DllImport(MonoDll, ExactSpelling = true)]
    private static extern IntPtr mono_image_get_name(IntPtr image);

    [DllImport(MonoDll, ExactSpelling = true)]
    private static extern void mono_free(IntPtr ptr);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public IntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern UIntPtr VirtualQuery(IntPtr lpAddress, out MemoryBasicInformation lpBuffer, UIntPtr dwLength);

    private readonly struct CodeCaveRange
    {
        public readonly ulong Start;
        public readonly ulong End;
        public readonly string Label;

        public CodeCaveRange(ulong start, ulong end, string label)
        {
            Start = start;
            End = end;
            Label = label;
        }
    }

    internal sealed class ResolveResult
    {
        public int Requested { get; set; }
        public int Found { get; set; }
        public Dictionary<string, string> Resolved { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        [Newtonsoft.Json.JsonIgnore]
        public Dictionary<string, string> Assemblies { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    internal static ResolveResult ResolveBatch(IEnumerable<string> hexAddresses, bool includeSignature = false)
    {
        var result = new ResolveResult();
        if (hexAddresses == null) return result;

        IntPtr domain;
        try
        {
            domain = mono_domain_get();
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"mono_domain_get failed: {ex.Message}", ex);
        }

        if (domain == IntPtr.Zero) return result;

        var caves = CollectCodeCaves();
        int sigFlag = includeSignature ? 1 : 0;
        foreach (string raw in hexAddresses)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string key = raw.Trim();
            if (result.Resolved.ContainsKey(key)) continue;

            result.Requested++;
            string hex = key.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? key.Substring(2) : key;
            if (!ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong addr) || addr == 0)
            {
                result.Resolved[key] = "?";
                continue;
            }

            string name = ResolveOne(domain, addr, sigFlag, out string asmName);
            if (!string.IsNullOrEmpty(name) && name != "?")
            {
                result.Found++;
                result.Resolved[key] = name;
                if (!string.IsNullOrEmpty(asmName))
                {
                    result.Assemblies[key] = asmName;
                }
                continue;
            }

            string caveName = ResolveCodeCave(caves, addr);
            if (!string.IsNullOrEmpty(caveName))
            {
                result.Found++;
                result.Resolved[key] = caveName;
                if (caveName.StartsWith("NativeCave!EngineFixes:", StringComparison.Ordinal))
                {
                    result.Assemblies[key] = "ODT-EngineFixes";
                }
                else if (caveName.StartsWith("NativeCave!Smoothie", StringComparison.Ordinal))
                {
                    result.Assemblies[key] = "Smoothie";
                }
                continue;
            }

            // Distinguish anonymous private RX/RWX pages (unregistered dynamic stubs) from totally unknown IPs
            // without falsely inflating Mono JIT `Found` count.
            string dynTag = DescribePrivateExecPage(addr);
            result.Resolved[key] = !string.IsNullOrEmpty(dynTag) ? dynTag : "?";
        }

        return result;
    }

    private static string ResolveCodeCave(List<CodeCaveRange> caves, ulong addr)
    {
        if (caves == null || caves.Count == 0) return null;
        for (int i = 0; i < caves.Count; i++)
        {
            var c = caves[i];
            if (addr >= c.Start && addr < c.End)
            {
                return c.Label;
            }
        }
        return null;
    }

    private static List<CodeCaveRange> CollectCodeCaves()
    {
        var ranges = new List<CodeCaveRange>();
        CollectEngineFixesCodeCaves(ranges);
        CollectSmoothieCodeCaves(ranges);
        return ranges;
    }

    private static void CollectEngineFixesCodeCaves(List<CodeCaveRange> ranges)
    {
        try
        {
            Assembly efAsm = null;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (string.Equals(asm.GetName().Name, "ODT-EngineFixes", StringComparison.OrdinalIgnoreCase))
                {
                    efAsm = asm;
                    break;
                }
            }
            if (efAsm == null) return;

            Type engineType = efAsm.GetType("EngineFixes.Core.NativePatchEngine", false);
            MethodInfo getCaves = engineType?.GetMethod("GetActiveCaves", BindingFlags.Public | BindingFlags.Static);
            if (getCaves == null) return;

            object raw = getCaves.Invoke(null, null);
            if (raw == null) return;

            if (raw is IEnumerable<(string Name, ulong Start, ulong End)> typed)
            {
                foreach (var item in typed)
                {
                    AddEngineFixesCave(ranges, item.Name, item.Start, item.End);
                }
                return;
            }

            if (raw is IEnumerable seq)
            {
                const BindingFlags InstFlags = BindingFlags.Instance | BindingFlags.Public;
                foreach (object elem in seq)
                {
                    if (elem == null) continue;
                    Type et = elem.GetType();
                    string name = et.GetField("Item1", InstFlags)?.GetValue(elem) as string;
                    object startObj = et.GetField("Item2", InstFlags)?.GetValue(elem);
                    object endObj = et.GetField("Item3", InstFlags)?.GetValue(elem);
                    ulong start = startObj is ulong su ? su : 0UL;
                    ulong end = endObj is ulong eu ? eu : 0UL;
                    AddEngineFixesCave(ranges, name, start, end);
                }
            }
        }
        catch
        {
            // Never break /jit/resolve if EngineFixes internals change.
        }
    }

    private static void AddEngineFixesCave(List<CodeCaveRange> ranges, string name, ulong start, ulong end)
    {
        if (start == 0UL) return;
        if (end <= start)
        {
            end = start + QueryRegionSizeOrDefault(start, 4096UL);
        }
        string label = !string.IsNullOrEmpty(name) ? name : $"0x{start:X}";
        ranges.Add(new CodeCaveRange(start, end, $"NativeCave!EngineFixes:{label}"));
    }

    private static void CollectSmoothieCodeCaves(List<CodeCaveRange> ranges)
    {
        try
        {
            Assembly smoothieAsm = null;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (string.Equals(asm.GetName().Name, "Smoothie", StringComparison.OrdinalIgnoreCase))
                {
                    smoothieAsm = asm;
                    break;
                }
            }
            if (smoothieAsm == null) return;

            CollectPatchTypeCaves(smoothieAsm.GetType("Smoothie.EnginePatch", false), "EnginePatch", "_memory", ranges);
            CollectPatchTypeCaves(smoothieAsm.GetType("Smoothie.MonoPatch", false), "MonoPatch", "_slowMemory", ranges);
            CollectHolderPatchCaves(smoothieAsm.GetType("Smoothie.UiNativePatches", false), "UiNativePatches", "_memory", ranges);
            CollectStaticSingleCave(smoothieAsm.GetType("Smoothie.LodLoopV2Patch", false), "LodLoopV2Patch", "_memory", "LodLoopV2", ranges);
        }
        catch
        {
            // Never break /jit/resolve if Smoothie internals change.
        }
    }

    private static void CollectPatchTypeCaves(Type patchType, string shortTypeName, string ptrFieldName, List<CodeCaveRange> outRanges)
    {
        if (patchType == null) return;
        const BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        const BindingFlags InstFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        var nameField = patchType.GetField("_name", InstFlags);
        var memField = patchType.GetField(ptrFieldName, InstFlags);
        if (memField == null) return;

        foreach (var field in patchType.GetFields(StaticFlags))
        {
            if (field.FieldType != patchType) continue;
            object inst;
            try { inst = field.GetValue(null); }
            catch { continue; }
            if (inst == null) continue;

            ulong baseAddr = ReadPointerField(memField, inst);
            if (baseAddr == 0) continue;

            string patchName = null;
            if (nameField != null)
            {
                try { patchName = nameField.GetValue(inst) as string; }
                catch { }
            }
            string labelName = !string.IsNullOrEmpty(patchName) ? $"{field.Name} ({patchName})" : field.Name;
            ulong size = QueryRegionSizeOrDefault(baseAddr, 4096UL);
            outRanges.Add(new CodeCaveRange(baseAddr, baseAddr + size, $"NativeCave!Smoothie.{shortTypeName}:{labelName}"));
        }
    }

    private static void CollectHolderPatchCaves(Type holderType, string shortTypeName, string ptrFieldName, List<CodeCaveRange> outRanges)
    {
        if (holderType == null) return;
        const BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        const BindingFlags InstFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        foreach (var field in holderType.GetFields(StaticFlags))
        {
            var ft = field.FieldType;
            if (ft == null || ft.IsPrimitive || ft == typeof(string) || ft.IsArray) continue;
            var memField = ft.GetField(ptrFieldName, InstFlags);
            if (memField == null) continue;

            object inst;
            try { inst = field.GetValue(null); }
            catch { continue; }
            if (inst == null) continue;

            ulong baseAddr = ReadPointerField(memField, inst);
            if (baseAddr == 0) continue;

            string patchName = null;
            var nameField = ft.GetField("_name", InstFlags);
            if (nameField != null)
            {
                try { patchName = nameField.GetValue(inst) as string; }
                catch { }
            }
            string labelName = !string.IsNullOrEmpty(patchName) ? $"{field.Name} ({patchName})" : field.Name;
            ulong size = QueryRegionSizeOrDefault(baseAddr, 4096UL);
            outRanges.Add(new CodeCaveRange(baseAddr, baseAddr + size, $"NativeCave!Smoothie.{shortTypeName}:{labelName}"));
        }
    }

    private static void CollectStaticSingleCave(Type staticType, string shortTypeName, string ptrFieldName, string defaultLabel, List<CodeCaveRange> outRanges)
    {
        if (staticType == null) return;
        const BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        var memField = staticType.GetField(ptrFieldName, StaticFlags);
        if (memField == null) return;

        ulong baseAddr = ReadPointerField(memField, null);
        if (baseAddr == 0) return;

        string detail = null;
        var noteField = staticType.GetField("_onNote", StaticFlags);
        if (noteField != null)
        {
            try { detail = noteField.GetValue(null) as string; }
            catch { }
        }
        if (!string.IsNullOrEmpty(detail) && detail.EndsWith(": on", StringComparison.Ordinal))
            detail = detail.Substring(0, detail.Length - 4);
        string labelName = !string.IsNullOrEmpty(detail) ? $"{defaultLabel} ({detail})" : defaultLabel;
        ulong size = QueryRegionSizeOrDefault(baseAddr, 4096UL);
        outRanges.Add(new CodeCaveRange(baseAddr, baseAddr + size, $"NativeCave!Smoothie.{shortTypeName}:{labelName}"));
    }

    private static unsafe ulong ReadPointerField(FieldInfo field, object instance)
    {
        try
        {
            object boxed = field.GetValue(instance);
            if (boxed == null) return 0UL;
            if (boxed is IntPtr ip) return unchecked((ulong)ip.ToInt64());
            if (boxed is UIntPtr up) return up.ToUInt64();
            if (boxed is Pointer)
            {
                void* p = Pointer.Unbox(boxed);
                return p == null ? 0UL : unchecked((ulong)(long)p);
            }
        }
        catch
        {
            // Ignore unexpected reflection types.
        }
        return 0UL;
    }

    private static ulong QueryRegionSizeOrDefault(ulong baseAddr, ulong fallback)
    {
        try
        {
            UIntPtr queried = VirtualQuery(
                unchecked((IntPtr)(long)baseAddr),
                out var mbi,
                (UIntPtr)Marshal.SizeOf(typeof(MemoryBasicInformation)));
            if (queried != UIntPtr.Zero && mbi.State == MemCommit)
            {
                ulong sz = unchecked((ulong)mbi.RegionSize.ToInt64());
                if (sz >= 64UL && sz <= 65536UL) return sz;
            }
        }
        catch { }
        return fallback;
    }

    private static string DescribePrivateExecPage(ulong addr)
    {
        try
        {
            UIntPtr queried = VirtualQuery(
                unchecked((IntPtr)(long)addr),
                out var mbi,
                (UIntPtr)Marshal.SizeOf(typeof(MemoryBasicInformation)));
            if (queried != UIntPtr.Zero &&
                mbi.State == MemCommit &&
                mbi.Type == MemPrivate &&
                (mbi.Protect & PageExecMask) != 0)
            {
                ulong pageBase = unchecked((ulong)mbi.BaseAddress.ToInt64());
                string perm = (mbi.Protect & 0x40u) != 0 ? "RWX" : "RX";
                return $"DynamicCode!{perm}_0x{pageBase:X}+0x{addr - pageBase:X}";
            }
        }
        catch { }
        return null;
    }

    private static string ResolveOne(IntPtr domain, ulong addr, int sigFlag, out string assemblyName)
    {
        assemblyName = null;
        try
        {
            IntPtr info = mono_jit_info_table_find(domain, unchecked((IntPtr)(long)addr));
            if (info == IntPtr.Zero) return "?";
            IntPtr method = mono_jit_info_get_method(info);
            if (method == IntPtr.Zero) return "?";

            try
            {
                IntPtr klass = mono_method_get_class(method);
                if (klass != IntPtr.Zero)
                {
                    IntPtr image = mono_class_get_image(klass);
                    if (image != IntPtr.Zero)
                    {
                        // mono_image_get_name returns an image-owned C string (do NOT mono_free).
                        IntPtr imgNamePtr = mono_image_get_name(image);
                        if (imgNamePtr != IntPtr.Zero)
                        {
                            string imgName = ReadUtf8CString(imgNamePtr);
                            if (!string.IsNullOrEmpty(imgName))
                            {
                                assemblyName = imgName;
                            }
                        }
                    }
                }
            }
            catch { }

            IntPtr namePtr = mono_method_full_name(method, sigFlag);
            if (namePtr == IntPtr.Zero) return "?";
            try
            {
                string decoded = ReadUtf8CString(namePtr);
                return string.IsNullOrEmpty(decoded) ? "?" : decoded;
            }
            finally
            {
                // mono_method_full_name allocates a C string via g_malloc/mono_free.
                try { mono_free(namePtr); } catch { }
            }
        }
        catch
        {
            return "?";
        }
    }

    private const int MaxMethodNameBytes = 4096;

    private static string ReadUtf8CString(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return null;
        int len = 0;
        while (len < MaxMethodNameBytes && Marshal.ReadByte(ptr, len) != 0)
        {
            len++;
        }
        if (len == 0) return string.Empty;
        byte[] buf = new byte[len];
        Marshal.Copy(ptr, buf, 0, len);
        return Encoding.UTF8.GetString(buf);
    }
}
