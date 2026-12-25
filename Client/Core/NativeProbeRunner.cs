using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using OdtTelemetry.Shared.Contracts;
using UnityEngine;

namespace OdtTelemetry.Core;

// Managed lifecycle wrapper around OdtHangWatch.dll's time-boxed native counter/histogram probe
// (OdtNProbe_PeekMemory / OdtNProbe_Start / OdtNProbe_Stop / OdtNProbe_GetStatusJson).
//
// Strictly developer-gated:
// - PeekMemory requires Remote Control (or `telem.dev on`) and is 100% read-only via ReadProcessMemory.
// - Start requires the full triple-gate (`EnableLiveCSharpEval` + `EnableRemoteControl` or `telem.dev on`),
//   is hard-clamped to 0.25..15.0s, auto-reverts in Tick() on expiry, and unconditionally reverts on Shutdown().
internal sealed unsafe class NativeProbeRunner
{
    private const string NativeDllName = "OdtHangWatch.dll";
    private const int MaxSites = 8;

    [StructLayout(LayoutKind.Sequential, Pack = 1, Size = 224)]
    private struct OdtNProbeSiteConfigNative
    {
        public fixed byte Label[64];
        public fixed byte ModuleName[96];
        public ulong Rva;
        public uint PatchLen;
        public uint ExpectedLen;
        public fixed byte ExpectedBytes[32];
        public byte SampleKind;
        public byte RegIndex;
        public byte ValueType;
        public byte Flags;
        public int Offset1;
        public int Offset2;
        private uint _pad;
    }

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtNProbe_IsActive();

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtNProbe_PeekMemory(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string moduleUtf8,
        ulong rvaOrAddr,
        long[] chainOffsets,
        uint chainLen,
        uint readBytes,
        out IntPtr outJson);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtNProbe_Start(
        [In] OdtNProbeSiteConfigNative[] sites,
        uint siteCount,
        out IntPtr outJson);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtNProbe_Stop(out IntPtr outJson);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern int OdtNProbe_GetStatusJson(out IntPtr outJson);

    [DllImport(NativeDllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    private static extern void OdtHang_FreeString(IntPtr ptr);

    private bool _running;
    private bool _revertPending;
    private float _nextRevertRetryAt;
    private float _startAt;
    private float _endAt;
    private int _startFrame;
    private int _lastFramesElapsed;
    private double _lastDurationSec;
    private JsonObject _lastResult;

    internal bool IsRunning => _running || _revertPending || (HangWatchdog.IsNativeLoaded && OdtNProbe_IsActive() != 0);

    internal object PeekMemory(string targetSpec, string moduleOverride, string rvaOverride, long[] chainOffsets, uint readBytes)
    {
        if (!HangWatchdog.EnsureNativeLoaded())
            throw new InvalidOperationException("OdtHangWatch.dll is not loaded; native peek unavailable.");

        string mod;
        ulong rvaOrAddr;
        if (!string.IsNullOrWhiteSpace(targetSpec))
        {
            var parsed = NativeProbeSpecParser.ParseTarget(targetSpec);
            mod = parsed.Module;
            rvaOrAddr = parsed.RvaOrAddr;
        }
        else if (!string.IsNullOrWhiteSpace(rvaOverride))
        {
            mod = moduleOverride?.Trim() ?? string.Empty;
            rvaOrAddr = NativeProbeSpecParser.ParseUInt64HexOrDec(rvaOverride, "rva");
        }
        else
        {
            throw new ArgumentException("Provide 'target' (e.g. 'UnityPlayer.dll!0xF94950') or 'module' + 'rva'.");
        }

        uint clampedBytes = readBytes == 0 ? 64u : Math.Clamp(readBytes, 1u, 256u);
        long[] chain = chainOffsets ?? Array.Empty<long>();
        int rc = OdtNProbe_PeekMemory(
            string.IsNullOrEmpty(mod) ? null : mod,
            rvaOrAddr,
            chain.Length > 0 ? chain : null,
            (uint)chain.Length,
            clampedBytes,
            out IntPtr jsonPtr);

        string json = TakeNativeString(jsonPtr);
        JsonObject obj = !string.IsNullOrEmpty(json)
            ? TelemetryJson.ParseObject(json)
            : new JsonObject { ["ok"] = false, ["error"] = $"OdtNProbe_PeekMemory failed (rc={rc})" };

        // Enrich decoded pointer/address with module+RVA if it points inside a loaded module
        try
        {
            string addrHex = obj.GetString("address");
            if (!string.IsNullOrEmpty(addrHex) && TryParseHexAddr(addrHex, out ulong resolvedAddr))
                obj["symbol"] = ResolveCodeAddressLabel(resolvedAddr);
        }
        catch { }

        return obj;
    }

    internal object Start(JsonObject spec)
    {
        if (!HangWatchdog.EnsureNativeLoaded())
            throw new InvalidOperationException("OdtHangWatch.dll is not loaded; native probe unavailable.");
        if (_running || OdtNProbe_IsActive() != 0)
            throw new InvalidOperationException("A native probe is already active; wait for it to finish or call POST /nprobe/stop.");
        if (spec == null)
            throw new ArgumentException("Native probe spec JSON body is required.");

        float rawDur = spec.GetFloat("duration_sec") ?? 3.0f;
        if (float.IsNaN(rawDur) || float.IsInfinity(rawDur)) rawDur = 3.0f;
        float durSec = Math.Clamp(rawDur, 0.25f, 15.0f);

        JsonArray sitesArr = spec.GetArray("sites");
        if (sitesArr == null || sitesArr.Count == 0)
        {
            // Support single-site shorthand directly at top level ({ target, sample, ... })
            if (spec["target"] != null || spec["rva"] != null)
            {
                sitesArr = new JsonArray { spec.DeepClone() };
            }
            else
            {
                throw new ArgumentException("Native probe requires 'sites' array (1..8 items) or top-level 'target'.");
            }
        }
        if (sitesArr.Count > MaxSites)
            throw new ArgumentException($"Native probe supports at most {MaxSites} concurrent sites (got {sitesArr.Count}).");

        var nativeSites = new OdtNProbeSiteConfigNative[sitesArr.Count];
        for (int i = 0; i < sitesArr.Count; i++)
        {
            if (sitesArr[i] is not JsonObject sObj)
                throw new ArgumentException($"sites[{i}] must be a JSON object.");

            string targetStr = sObj.GetString("target");
            string mod;
            ulong rva;
            if (!string.IsNullOrWhiteSpace(targetStr))
            {
                var pt = NativeProbeSpecParser.ParseTarget(targetStr);
                mod = pt.Module;
                rva = pt.RvaOrAddr;
            }
            else
            {
                mod = sObj.GetString("module")?.Trim() ?? string.Empty;
                string rvaRaw = sObj.GetString("rva");
                if (string.IsNullOrWhiteSpace(rvaRaw))
                    throw new ArgumentException($"sites[{i}] requires 'target' or 'rva'.");
                rva = NativeProbeSpecParser.ParseUInt64HexOrDec(rvaRaw, $"sites[{i}].rva");
            }

            string label = sObj.GetString("label");
            if (string.IsNullOrWhiteSpace(label))
                label = string.IsNullOrEmpty(mod) ? $"0x{rva:X}" : $"{mod}!0x{rva:X}";

            string sampleExpr = sObj.GetString("sample") ?? "none";
            var parsedSample = NativeProbeSpecParser.ParseSampleExpr(sampleExpr);

            byte flags = parsedSample.Flags;
            if (sObj.GetBool("allow_jmp_entry") == true)
                flags |= ParsedNativeSampleExpr.FlagAllowJmp;

            uint patchLen = sObj.GetUInt("patch_len") ?? 0u;
            byte[] expBytes = NativeProbeSpecParser.ParseHexBytes(sObj.GetString("expected_hex"));

            var cfg = new OdtNProbeSiteConfigNative
            {
                Rva = rva,
                PatchLen = patchLen,
                ExpectedLen = (uint)expBytes.Length,
                SampleKind = parsedSample.SampleKind,
                RegIndex = parsedSample.RegIndex,
                ValueType = parsedSample.ValueType,
                Flags = flags,
                Offset1 = parsedSample.Offset1,
                Offset2 = parsedSample.Offset2,
            };

            CopyUtf8(label, cfg.Label, 64);
            CopyUtf8(mod, cfg.ModuleName, 96);
            for (int b = 0; b < expBytes.Length && b < 32; b++)
                cfg.ExpectedBytes[b] = expBytes[b];

            nativeSites[i] = cfg;
        }

        int rc = OdtNProbe_Start(nativeSites, (uint)nativeSites.Length, out IntPtr jsonPtr);
        string json = TakeNativeString(jsonPtr);
        JsonObject res = !string.IsNullOrEmpty(json)
            ? TelemetryJson.ParseObject(json)
            : new JsonObject { ["active"] = false, ["error"] = $"OdtNProbe_Start failed (rc={rc})" };

        if (rc != 0)
        {
            string err = res.GetString("error") ?? $"OdtNProbe_Start failed (rc={rc})";
            throw new ArgumentException(err);
        }

        _running = true;
        _startAt = Time.realtimeSinceStartup;
        _endAt = _startAt + durSec;
        _startFrame = Time.frameCount;
        _lastDurationSec = durSec;
        _lastFramesElapsed = 0;
        _lastResult = null;

        res["running"] = true;
        res["duration_sec"] = durSec;
        res["remaining_sec"] = durSec;
        Plugin.Log?.LogInfo($"[ODT-Telemetry] Native probe started ({nativeSites.Length} site(s), {durSec:0.00}s).");
        return res;
    }

    internal void Tick()
    {
        if (_running && Time.realtimeSinceStartup >= _endAt)
        {
            FinishInternal("completed");
            return;
        }
        if (_revertPending && Time.realtimeSinceStartup >= _nextRevertRetryAt)
        {
            FinishInternal("revert_retry");
        }
    }

    internal object StopEarly()
    {
        if (IsRunning)
            return FinishInternal("stopped_early");
        return GetStatus();
    }

    internal void Shutdown()
    {
        if (IsRunning)
        {
            try { FinishInternal("shutdown"); }
            catch { }
        }
    }

    internal object GetStatus()
    {
        if (_running || _revertPending || (HangWatchdog.IsNativeLoaded && OdtNProbe_IsActive() != 0))
        {
            float rem = _running ? Math.Max(0f, _endAt - Time.realtimeSinceStartup) : 0f;
            int rc = OdtNProbe_GetStatusJson(out IntPtr jsonPtr);
            string json = TakeNativeString(jsonPtr);
            JsonObject obj = (rc == 0 && !string.IsNullOrEmpty(json)) ? TelemetryJson.ParseObject(json) : new JsonObject();
            obj["running"] = true;
            obj["revert_pending"] = _revertPending || !_running;
            obj["remaining_sec"] = Math.Round(rem, 2);
            obj["frames_elapsed"] = Math.Max(0, Time.frameCount - _startFrame);
            return obj;
        }

        if (_lastResult != null)
            return _lastResult;

        return new
        {
            running = false,
            active = false,
            native_ready = HangWatchdog.EnsureNativeLoaded(),
            has_result = false,
        };
    }

    private JsonObject FinishInternal(string reason)
    {
        _running = false;
        int frames = Math.Max(1, Time.frameCount - _startFrame);
        _lastFramesElapsed = frames;

        int rc = OdtNProbe_Stop(out IntPtr jsonPtr);
        string json = TakeNativeString(jsonPtr);
        bool stillActive = rc != 0 || (HangWatchdog.IsNativeLoaded && OdtNProbe_IsActive() != 0);
        JsonObject obj = !string.IsNullOrEmpty(json)
            ? TelemetryJson.ParseObject(json)
            : new JsonObject { ["active"] = stillActive, ["error"] = $"OdtNProbe_Stop failed (rc={rc})" };

        obj["stop_reason"] = reason;
        obj["frames_elapsed"] = frames;

        if (stillActive)
        {
            _revertPending = true;
            _nextRevertRetryAt = Time.realtimeSinceStartup + 0.25f;
            obj["running"] = true;
            obj["revert_pending"] = true;
            obj["stop_rc"] = rc;
            Plugin.Log?.LogWarning($"[ODT-Telemetry] Native probe stop pending revert ({reason}, rc={rc}); will retry automatically.");
            return obj;
        }

        _revertPending = false;
        obj["running"] = false;
        obj["revert_pending"] = false;
        EnrichResult(obj, frames);
        _lastResult = obj;

        Plugin.Log?.LogInfo($"[ODT-Telemetry] Native probe finished ({reason}, frames={frames}, sites={obj.GetInt("site_count") ?? 0}).");
        return obj;
    }

    private static void EnrichResult(JsonObject root, int framesElapsed)
    {
        if (root.GetArray("sites") is not JsonArray sites) return;

        var retAddrsToResolve = new List<string>();
        foreach (JsonNode t in sites)
        {
            if (t is not JsonObject s) continue;
            long calls = s.GetLong("calls") ?? 0L;
            s["calls_per_frame"] = Math.Round((double)calls / Math.Max(1, framesElapsed), 3);

            if (s.GetBool("is_retaddr") == true && s.GetArray("top_values") is JsonArray tv)
            {
                foreach (JsonNode vt in tv)
                {
                    string hex = (vt as JsonObject).GetString("hex");
                    if (!string.IsNullOrEmpty(hex))
                        retAddrsToResolve.Add(hex);
                }
            }
        }

        if (retAddrsToResolve.Count == 0) return;

        // Resolve IL2CPP / NativeCave symbols first, then fall back to loaded native module+RVA
        Dictionary<string, string> il2cppMap = null;
        try
        {
            var batch = Il2CppSymbolResolver.ResolveBatch(retAddrsToResolve, includeSignature: false);
            il2cppMap = batch?.Resolved;
        }
        catch { }

        var modules = SnapshotProcessModules();
        foreach (JsonNode t in sites)
        {
            if (t is not JsonObject s || s.GetBool("is_retaddr") != true) continue;
            if (s.GetArray("top_values") is not JsonArray tv) continue;
            foreach (JsonNode vt in tv)
            {
                if (vt is not JsonObject vo) continue;
                string hex = vo.GetString("hex");
                if (string.IsNullOrEmpty(hex)) continue;

                if (il2cppMap != null && il2cppMap.TryGetValue(hex, out string sym) && !string.IsNullOrEmpty(sym) && sym != "?")
                {
                    vo["symbol"] = sym;
                    continue;
                }
                if (TryParseHexAddr(hex, out ulong addr))
                {
                    string modLabel = FormatModuleRva(addr, modules);
                    if (!string.IsNullOrEmpty(modLabel))
                        vo["symbol"] = modLabel;
                }
            }
        }
    }

    private static List<(string Name, ulong Base, ulong End)> SnapshotProcessModules()
    {
        var list = new List<(string, ulong, ulong)>();
        try
        {
            using Process proc = Process.GetCurrentProcess();
            foreach (ProcessModule m in proc.Modules)
            {
                try
                {
                    ulong b = unchecked((ulong)m.BaseAddress.ToInt64());
                    ulong e = b + (ulong)Math.Max(0, m.ModuleMemorySize);
                    list.Add((m.ModuleName ?? string.Empty, b, e));
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    private static string ResolveCodeAddressLabel(ulong addr)
    {
        try
        {
            string hex = $"0x{addr:X}";
            var batch = Il2CppSymbolResolver.ResolveBatch(new List<string> { hex }, includeSignature: false);
            if (batch?.Resolved != null && batch.Resolved.TryGetValue(hex, out string sym) && !string.IsNullOrEmpty(sym) && sym != "?")
                return sym;
        }
        catch { }
        return FormatModuleRva(addr, SnapshotProcessModules());
    }

    private static string FormatModuleRva(ulong addr, List<(string Name, ulong Base, ulong End)> modules)
    {
        for (int i = 0; i < modules.Count; i++)
        {
            var m = modules[i];
            if (addr >= m.Base && addr < m.End)
                return $"{m.Name}+0x{addr - m.Base:X}";
        }
        return null;
    }

    private static bool TryParseHexAddr(string hex, out ulong val)
    {
        val = 0;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        string s = hex.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
        return ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out val);
    }

    private static string TakeNativeString(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUTF8(ptr); }
        finally { OdtHang_FreeString(ptr); }
    }

    private static void CopyUtf8(string src, byte* dst, int cap)
    {
        if (dst == null || cap <= 0) return;
        if (string.IsNullOrEmpty(src)) { dst[0] = 0; return; }
        byte[] bytes = Encoding.UTF8.GetBytes(src);
        int take = Math.Min(bytes.Length, cap - 1);
        for (int i = 0; i < take; i++) dst[i] = bytes[i];
        dst[take] = 0;
    }
}
