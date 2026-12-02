using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using UnityEngine;

namespace OdtTelemetry.Core;

// Emits native Windows ETW events directly via advapi32.dll so Unity's Mono runtime
// (where System.Diagnostics.Tracing.EventSource is unreliable/stubbed) still stamps exact
// QPC-synchronized markers into WPR/xperf .etl traces.
internal static class EtwEmitter
{
    // Provider GUID matched in tools/eft_cpu.wprp: {6B7E4F12-9C3A-4D88-B21E-0D77E1E00001}
    internal static readonly Guid ProviderGuid = new("6B7E4F12-9C3A-4D88-B21E-0D77E1E00001");

    private static ulong _regHandle;
    private static bool _registered;

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint EventRegister(
        ref Guid providerId,
        IntPtr enableCallback,
        IntPtr callbackContext,
        out ulong regHandle);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint EventUnregister(ulong regHandle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint EventWriteString(
        ulong regHandle,
        byte level,
        ulong keyword,
        string @string);

    internal static bool IsRegistered => _registered;

    internal static void Initialize()
    {
        if (_registered) return;
        try
        {
            var guid = ProviderGuid;
            uint status = EventRegister(ref guid, IntPtr.Zero, IntPtr.Zero, out _regHandle);
            if (status == 0)
            {
                _registered = true;
            }
            else
            {
                Plugin.Log?.LogWarning($"[ODT-Telemetry] ETW EventRegister returned status {status}.");
            }
        }
        catch (Exception ex)
        {
            Plugin.Log?.LogWarning($"[ODT-Telemetry] ETW EventRegister unavailable: {ex.Message}");
        }
    }

    internal static void Emit(string kind, string detail = "", int phaseIdx = -1, bool isSettle = false)
    {
        if (!_registered) return;
        try
        {
            long qpc = Stopwatch.GetTimestamp();
            int frame = Time.frameCount;
            string msg = string.Format(
                CultureInfo.InvariantCulture,
                "ODT_ETW|kind={0}|qpc={1}|frame={2}|phase={3}|settle={4}|detail={5}",
                kind ?? string.Empty,
                qpc,
                frame,
                phaseIdx,
                isSettle ? 1 : 0,
                detail ?? string.Empty);
            EventWriteString(_regHandle, 4, 1UL, msg);
        }
        catch
        {
            // Never disrupt frame execution from an ETW marker write.
        }
    }

    internal static void Shutdown()
    {
        if (!_registered) return;
        _registered = false;
        try
        {
            EventUnregister(_regHandle);
        }
        catch
        {
            // Ignore shutdown errors.
        }
        _regHandle = 0;
    }
}
