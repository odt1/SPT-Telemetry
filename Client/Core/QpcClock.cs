using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OdtTelemetry.Core;

// True Windows hardware QueryPerformanceCounter clock matching PresentMon (--qpc_time) and WPR ETW.
// Mono's System.Diagnostics.Stopwatch.GetTimestamp() returns process-relative 100ns ticks (~1e10)
// rather than raw hardware QPC (~1e13), which breaks direct QPC joins against PresentMon and ETW.
internal static class QpcClock
{
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool QueryPerformanceCounter(out long lpPerformanceCount);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool QueryPerformanceFrequency(out long lpFrequency);

    internal static readonly long Frequency = InitFrequency();
    internal static readonly double TicksToMs = 1000.0 / Frequency;
    internal static readonly double TicksToSec = 1.0 / Frequency;
    internal static readonly double TicksToUs = 1_000_000.0 / Frequency;

    private static long InitFrequency()
    {
        try
        {
            if (QueryPerformanceFrequency(out long freq) && freq > 0)
            {
                return freq;
            }
        }
        catch { }
        return Stopwatch.Frequency;
    }

    internal static long Now()
    {
        if (QueryPerformanceCounter(out long count))
        {
            return count;
        }
        return Stopwatch.GetTimestamp();
    }
}
