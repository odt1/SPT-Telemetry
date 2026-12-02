using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace OdtTelemetry.Core;

// Resolves raw Mono JIT instruction pointers extracted from WPR/xperf traces into exact
// managed method names on the live Mono domain. Works in both Debug and Release builds.
internal static class JitResolver
{
    private const string MonoDll = "mono-2.0-bdwgc.dll";

    [DllImport(MonoDll, ExactSpelling = true)]
    private static extern IntPtr mono_domain_get();

    [DllImport(MonoDll, ExactSpelling = true)]
    private static extern IntPtr mono_jit_info_table_find(IntPtr domain, IntPtr address);

    [DllImport(MonoDll, ExactSpelling = true)]
    private static extern IntPtr mono_jit_info_get_method(IntPtr info);

    [DllImport(MonoDll, ExactSpelling = true)]
    private static extern IntPtr mono_method_full_name(IntPtr method, int signature);

    [DllImport(MonoDll, ExactSpelling = true)]
    private static extern void mono_free(IntPtr ptr);

    internal sealed class ResolveResult
    {
        public int Requested { get; set; }
        public int Found { get; set; }
        public Dictionary<string, string> Resolved { get; set; } = new(StringComparer.OrdinalIgnoreCase);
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

            string name = ResolveOne(domain, addr, sigFlag);
            if (!string.IsNullOrEmpty(name) && name != "?")
            {
                result.Found++;
                result.Resolved[key] = name;
            }
            else
            {
                result.Resolved[key] = "?";
            }
        }

        return result;
    }

    private static string ResolveOne(IntPtr domain, ulong addr, int sigFlag)
    {
        try
        {
            IntPtr info = mono_jit_info_table_find(domain, unchecked((IntPtr)(long)addr));
            if (info == IntPtr.Zero) return "?";
            IntPtr method = mono_jit_info_get_method(info);
            if (method == IntPtr.Zero) return "?";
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
