using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

namespace OdtTelemetry.Core;

// Emits native Windows ETW events directly via advapi32.dll so Unity's Mono runtime
// (where System.Diagnostics.Tracing.EventSource is unreliable/stubbed) still stamps exact
// QPC-synchronized markers into WPR/xperf .etl traces.
internal static class EtwEmitter
{
    // Provider GUID matched in tools/eft_cpu.wprp: {6B7E4F12-9C3A-4D88-B21E-0D77E1E00001}
    internal static readonly Guid ProviderGuid = new("6B7E4F12-9C3A-4D88-B21E-0D77E1E00001");

    private const int MaxKindLength = 128;
    private const int MaxDetailLength = 4096;

    private static readonly long WriteWarnIntervalTicks = QpcClock.Frequency * 10;
    private static readonly ReaderWriterLockSlim _rwLock = new(LockRecursionPolicy.NoRecursion);

    private static ulong _regHandle;
    private static volatile bool _registered;
    private static volatile int _cachedFrame;
    private static long _lastWriteWarnQpc;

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
    internal static int CachedFrame => _cachedFrame;
    internal static void SetFrame(int frame) => _cachedFrame = frame;

    internal static void Initialize()
    {
        if (_registered) return;

        string warnMessage = null;
        _rwLock.EnterWriteLock();
        try
        {
            if (_registered) return;
            var guid = ProviderGuid;
            uint status = EventRegister(ref guid, IntPtr.Zero, IntPtr.Zero, out ulong handle);
            if (status == 0)
            {
                _regHandle = handle;
                _registered = true;
            }
            else
            {
                warnMessage = $"[ODT-Telemetry] ETW EventRegister returned status {status}.";
            }
        }
        catch (Exception ex)
        {
            warnMessage = $"[ODT-Telemetry] ETW EventRegister unavailable: {ex.Message}";
        }
        finally
        {
            _rwLock.ExitWriteLock();
        }

        if (warnMessage != null)
        {
            Plugin.Log?.LogWarning(warnMessage);
        }
    }

    internal static void Emit(string kind, string detail = "", int phaseIdx = -1, bool isSettle = false, int frame = -1)
    {
        if (!_registered) return;

        try
        {
            long qpc = QpcClock.Now();
            int effectiveFrame = frame >= 0 ? frame : _cachedFrame;
            string safeKind = SanitizeField(kind, MaxKindLength);
            string safeDetail = SanitizeField(detail, MaxDetailLength);
            string msg = string.Format(
                CultureInfo.InvariantCulture,
                "ODT_ETW|kind={0}|qpc={1}|frame={2}|phase={3}|settle={4}|detail={5}",
                safeKind,
                qpc,
                effectiveFrame,
                phaseIdx,
                isSettle ? 1 : 0,
                safeDetail);

            uint status = 0;
            _rwLock.EnterReadLock();
            try
            {
                if (!_registered) return;
                ulong handle = _regHandle;
                if (handle == 0) return;
                status = EventWriteString(handle, 4, 1UL, msg);
            }
            finally
            {
                _rwLock.ExitReadLock();
            }

            if (status != 0)
            {
                long lastWarn = Interlocked.Read(ref _lastWriteWarnQpc);
                if ((lastWarn == 0 || qpc - lastWarn >= WriteWarnIntervalTicks) &&
                    Interlocked.CompareExchange(ref _lastWriteWarnQpc, qpc, lastWarn) == lastWarn)
                {
                    Plugin.Log?.LogWarning($"[ODT-Telemetry] ETW EventWriteString returned status {status} (kind={safeKind}).");
                }
            }
        }
        catch
        {
            // Never disrupt frame execution from an ETW marker write.
        }
    }

    internal static void Shutdown()
    {
        _rwLock.EnterWriteLock();
        try
        {
            if (!_registered) return;
            _registered = false;
            ulong handle = _regHandle;
            _regHandle = 0;
            if (handle == 0) return;
            try
            {
                EventUnregister(handle);
            }
            catch
            {
                // Ignore shutdown errors.
            }
        }
        finally
        {
            _rwLock.ExitWriteLock();
        }
    }

    private static string SanitizeField(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (value.Length > maxLength)
        {
            int cut = maxLength;
            if (cut > 0 && char.IsHighSurrogate(value[cut - 1])) cut--;
            value = value.Substring(0, cut);
        }
        if (value.IndexOf('\r') < 0 && value.IndexOf('\n') < 0 && value.IndexOf('|') < 0) return value;
        return value.Replace('\r', ' ').Replace('\n', ' ').Replace('|', '/');
    }
}
