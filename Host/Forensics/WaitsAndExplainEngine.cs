using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using OdtTelemetry.Host.Commands;
using OdtTelemetry.Host.Store;
using OdtTelemetry.Shared.Contracts;

namespace OdtTelemetry.Host.Forensics;

internal sealed class OffCpuWaitGap
{
    public double StartUs { get; set; }
    public double DurationMs { get; set; }
    public string WaitReason { get; set; } = string.Empty;
    public string BlockingProcess { get; set; } = string.Empty;
    public int BlockingTid { get; set; }
}

internal sealed class OffCpuWakerSummary
{
    public string Process { get; set; } = string.Empty;
    public int Tid { get; set; }
    public double TotalOffCpuMs { get; set; }
    public double PctOfWindow { get; set; }
    public int WakeCount { get; set; }
    public double AvgWaitUs { get; set; }
    public double MaxGapMs { get; set; }
}

internal sealed class OffCpuWaitAnalysis
{
    public int TargetTid { get; set; }
    public double AnalyzedWindowMs { get; set; }
    public double TotalOffCpuMs { get; set; }
    public int TotalIntervals { get; set; }
    public long? MinTsUs { get; set; }
    public long? MaxTsUs { get; set; }
    public List<OffCpuWakerSummary> Wakers { get; set; } = new();
    public List<OffCpuWaitGap> TopGaps { get; set; } = new();
    public string DiagnosticError { get; set; }
}

internal sealed class EtwThreadCpuEntry
{
    public string ProcessName { get; set; } = string.Empty;
    public int Pid { get; set; }
    public int Tid { get; set; }
    public long CpuUs { get; set; }
    public double CpuMs { get; set; }
    public double PctOfProcess { get; set; }
}

internal sealed class ButterflyModuleEntry
{
    public string Module { get; set; } = string.Empty;
    public double Samples { get; set; }
    public double Pct { get; set; }
}

internal sealed class ButterflyNeighborEntry
{
    public string Name { get; set; } = string.Empty;
    public double Hits { get; set; }
    public double Pct { get; set; }
}

internal sealed class ButterflyFunctionEntry
{
    public string Name { get; set; } = string.Empty;
    public string Module { get; set; } = string.Empty;
    public string Symbol { get; set; } = string.Empty;
    public double Inclusive { get; set; }
    public double Pct { get; set; }
    public double Exclusive { get; set; }
    public List<ButterflyNeighborEntry> Callers { get; set; } = new();
    public List<ButterflyNeighborEntry> Callees { get; set; } = new();
}

internal sealed class ParsedXperfButterfly
{
    public double TotalSamples { get; set; }
    public List<ButterflyModuleEntry> ModulesExcl { get; set; } = new();
    public List<ButterflyModuleEntry> ModulesIncl { get; set; } = new();
    public List<ButterflyFunctionEntry> Functions { get; set; } = new();
    public List<ButterflyFunctionEntry> FunctionsExcl { get; set; } = new();
}

/// <summary>
/// Bounded streaming xperf -quiet CSwitch/ReadyThread off-CPU wait forensics, ETW butterfly
/// generator + offline query, unified Explain/Spikes causal joiner, and raw-CSV/DuckDB SQL runner.
/// </summary>
internal static class WaitsAndExplainEngine
{
    private const string KernelThreadProviderGuid = "{3d6fa8d1-fe05-11d0-9dda-00c04fd7ba7c}";
    private const string KernelPerfInfoProviderGuid = "{ce1dbfb4-137e-4da6-87b0-3f59aa102cbc}";
    private static readonly TimeSpan UserRegexTimeout = TimeSpan.FromSeconds(2);
    private static readonly Regex HtmlTagRx = new("<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex TdCellRx = new("<td[^>]*>(.*?)</td>", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private static readonly Regex TrRowRx = new("<tr\\b([^>]*)>(.*?)</tr>", RegexOptions.Compiled | RegexOptions.Singleline | RegexOptions.IgnoreCase);
    private static readonly Regex ClassAttrRx = new("class=['\"]([^'\"]+)['\"]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SnIdAttrRx = new("\\bid=['\"]#?(SN[0-9a-fA-F]+)['\"]", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SnHrefAttrRx = new("\\bhref=['\"]#(SN[0-9a-fA-F]+)['\"]", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static (long OffsetUs, long QpcFreq, int MainTid, int RenderTid) ReadEtwAlignment(CaptureHandle cap)
    {
        long off = 0;
        long freq = 0;
        int mainTid = 0;
        int renderTid = 0;

        static void ReadAlignmentDoc(JsonElement r, ref long off, ref long freq, ref int mainTid, ref int renderTid)
        {
            if (r.ValueKind != JsonValueKind.Object) return;
            if (off == 0)
            {
                if (r.TryGetProperty("etw_qpc_offset_us", out var o) && o.ValueKind == JsonValueKind.Number && o.TryGetInt64(out long ol) && ol != 0) off = ol;
                else if (r.TryGetProperty("qpc_offset_us", out var o2) && o2.ValueKind == JsonValueKind.Number && o2.TryGetInt64(out long ol2) && ol2 != 0) off = ol2;
            }
            if (freq == 0)
            {
                if (r.TryGetProperty("etw_qpc_freq", out var fq) && fq.ValueKind == JsonValueKind.Number && fq.TryGetInt64(out long fl) && fl > 0) freq = fl;
                else if (r.TryGetProperty("qpc_freq", out var fq2) && fq2.ValueKind == JsonValueKind.Number && fq2.TryGetInt64(out long fl2) && fl2 > 0) freq = fl2;
            }
            if (mainTid == 0)
            {
                if (r.TryGetProperty("etw_main_tid", out var mt) && mt.ValueKind == JsonValueKind.Number && mt.TryGetInt32(out int m) && m > 0) mainTid = m;
                else if (r.TryGetProperty("main_tid", out var mt2) && mt2.ValueKind == JsonValueKind.Number && mt2.TryGetInt32(out int m2) && m2 > 0) mainTid = m2;
            }
            if (renderTid == 0)
            {
                if (r.TryGetProperty("etw_render_tid", out var rt) && rt.ValueKind == JsonValueKind.Number && rt.TryGetInt32(out int ri) && ri > 0) renderTid = ri;
                else if (r.TryGetProperty("render_tid", out var rt2) && rt2.ValueKind == JsonValueKind.Number && rt2.TryGetInt32(out int ri2) && ri2 > 0) renderTid = ri2;
            }
        }

        using (var mdoc = cap.ReadJson("manifest.json"))
            if (mdoc != null) ReadAlignmentDoc(mdoc.RootElement, ref off, ref freq, ref mainTid, ref renderTid);

        using (var adoc = cap.ReadJson("etw_alignment.json"))
            if (adoc != null) ReadAlignmentDoc(adoc.RootElement, ref off, ref freq, ref mainTid, ref renderTid);

        using (var sdoc = cap.ReadJson("status.json"))
        {
            if (sdoc != null)
            {
                var r = sdoc.RootElement;
                ReadAlignmentDoc(r, ref off, ref freq, ref mainTid, ref renderTid);
                if (r.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.Object)
                    ReadAlignmentDoc(st, ref off, ref freq, ref mainTid, ref renderTid);
                if (r.TryGetProperty("system", out var sys) && sys.ValueKind == JsonValueKind.Object)
                    ReadAlignmentDoc(sys, ref off, ref freq, ref mainTid, ref renderTid);
            }
        }

        if (freq <= 0) freq = HostPaths.GetQpcFrequency();
        return (off, freq, mainTid, renderTid);
    }

    internal static int ReadCapturePid(CaptureHandle cap)
    {
        static int TryPid(JsonElement r)
        {
            if (r.ValueKind != JsonValueKind.Object) return 0;
            if (r.TryGetProperty("pid", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int pv) && pv > 0) return pv;
            if (r.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.Object
                && st.TryGetProperty("pid", out var sp) && sp.ValueKind == JsonValueKind.Number && sp.TryGetInt32(out int spv) && spv > 0) return spv;
            if (r.TryGetProperty("system", out var sys) && sys.ValueKind == JsonValueKind.Object
                && sys.TryGetProperty("pid", out var syp) && syp.ValueKind == JsonValueKind.Number && syp.TryGetInt32(out int sypv) && sypv > 0) return sypv;
            return 0;
        }

        using (var sdoc = cap.ReadJson("status.json"))
            if (sdoc != null) { int pid = TryPid(sdoc.RootElement); if (pid > 0) return pid; }
        using (var mdoc = cap.ReadJson("manifest.json"))
            if (mdoc != null) { int pid = TryPid(mdoc.RootElement); if (pid > 0) return pid; }
        return 0;
    }

    internal static List<EtwThreadCpuEntry> ParseCswitchThreadLines(
        IEnumerable<string> lines,
        string processPrefix = "EscapeFromTarkov",
        int? pidFilter = null)
    {
        var list = new List<EtwThreadCpuEntry>();
        foreach (string rawLine in lines)
        {
            if (string.IsNullOrWhiteSpace(rawLine)) continue;
            string[] cols = rawLine.Split(',');
            if (cols.Length < 3) continue;
            if (!long.TryParse(cols[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long cpuUs)) continue;
            if (!int.TryParse(cols[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int tid)) continue;

            string procField = cols[1].Trim();
            string procName = procField;
            int pid = 0;
            int openParen = procField.LastIndexOf('(');
            int closeParen = procField.LastIndexOf(')');
            if (openParen > 0 && closeParen > openParen)
            {
                procName = procField.Substring(0, openParen).Trim();
                int.TryParse(procField.Substring(openParen + 1, closeParen - openParen - 1).Trim(),
                    NumberStyles.Integer, CultureInfo.InvariantCulture, out pid);
            }

            if (!string.IsNullOrEmpty(processPrefix)
                && !procName.StartsWith(processPrefix, StringComparison.OrdinalIgnoreCase))
                continue;
            if (pidFilter.HasValue && pidFilter.Value > 0 && pid != pidFilter.Value)
                continue;

            list.Add(new EtwThreadCpuEntry
            {
                ProcessName = procName,
                Pid = pid,
                Tid = tid,
                CpuUs = cpuUs,
                CpuMs = Math.Round(cpuUs / 1000.0, 2)
            });
        }

        list.Sort((a, b) => b.CpuUs.CompareTo(a.CpuUs));
        long totalUs = 0;
        foreach (var item in list) totalUs += item.CpuUs;
        if (totalUs > 0)
        {
            foreach (var item in list)
                item.PctOfProcess = Math.Round(item.CpuUs * 100.0 / totalUs, 2);
        }
        return list;
    }

    internal static List<EtwThreadCpuEntry> QueryEtwThreadCpu(string etlPath, int? pidFilter, out string diagnosticError)
    {
        diagnosticError = null;
        string xperf = HostPaths.FindXperfExe();
        if (string.IsNullOrEmpty(xperf) || !File.Exists(etlPath))
            return new List<EtwThreadCpuEntry>();

        var lines = new List<string>(256);
        string args = $"-quiet -tle -i \"{etlPath}\" -a cswitch -thread";
        var (exitCode, stderr) = RunProcessStreamingUtf8Safe(xperf, args, line =>
        {
            if (line.IndexOf("EscapeFromTarkov", StringComparison.OrdinalIgnoreCase) >= 0)
                lines.Add(line);
        });

        if (exitCode != 0 && lines.Count == 0)
        {
            diagnosticError = $"xperf cswitch -thread exited with code {exitCode}: {(stderr ?? string.Empty).Trim()}";
            return new List<EtwThreadCpuEntry>();
        }

        var filtered = ParseCswitchThreadLines(lines, "EscapeFromTarkov", pidFilter);
        if (filtered.Count == 0 && pidFilter.HasValue && pidFilter.Value > 0)
            filtered = ParseCswitchThreadLines(lines, "EscapeFromTarkov", null);
        return filtered;
    }

    private sealed class WaitDumperAggregator
    {
        private int _targetTid;
        private readonly double _minGapMs;
        private long? _switchedOutUs;
        private string _lastWaitReason = string.Empty;
        private string _lastSwitchInProc = string.Empty;
        private int _lastSwitchInTid;
        private string _wakerProc;
        private int _wakerTid;
        private long? _minTsUs;
        private long? _maxTsUs;
        private double _totalOffCpuMs;
        private int _totalIntervals;
        private readonly Dictionary<(string Proc, int Tid), (double TotalMs, int Count, double MaxMs)> _wakers = new();
        private readonly List<OffCpuWaitGap> _gaps = new();

        public WaitDumperAggregator(int targetTid, double minGapMs)
        {
            _targetTid = targetTid;
            _minGapMs = minGapMs;
        }

        public void FeedLine(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            ReadOnlySpan<char> trimmed = line.AsSpan().TrimStart();
            bool isReady = trimmed.StartsWith("ReadyThread,", StringComparison.Ordinal);
            bool isCswitch = !isReady && trimmed.StartsWith("CSwitch,", StringComparison.Ordinal);
            if (!isReady && !isCswitch) return;

            string[] cols = trimmed.ToString().Split(',');
            if (isReady)
            {
                // 0:ReadyThread, 1:TimeStamp, 2:ReadyingProcess, 3:ReadyingTID, 4:RdyProcess, 5:RdyTID, ...
                if (cols.Length < 6 || _targetTid <= 0) return;
                if (!int.TryParse(cols[5].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int rdyTid)) return;
                if (rdyTid != _targetTid) return;

                _wakerProc = cols[2].Trim();
                int.TryParse(cols[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out _wakerTid);
                return;
            }

            // 0:CSwitch, 1:TimeStamp, 2:NewProcess, 3:NewTid, 4:NPri, 5:NQnt, 6:TmSinceLast, 7:WaitTime,
            // 8:OldProcess, 9:OldTid, 10:OPri, 11:OQnt, 12:OldState, 13:WaitReason
            if (cols.Length < 14) return;
            if (!long.TryParse(cols[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long tsUs)) return;
            if (!_minTsUs.HasValue || tsUs < _minTsUs.Value) _minTsUs = tsUs;
            if (!_maxTsUs.HasValue || tsUs > _maxTsUs.Value) _maxTsUs = tsUs;

            if (!int.TryParse(cols[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int newTid)) return;
            if (!int.TryParse(cols[9].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int oldTid)) return;

            if (_targetTid <= 0)
            {
                string oldProc = cols[8].Trim();
                if (oldProc.StartsWith("EscapeFromTarkov", StringComparison.OrdinalIgnoreCase))
                    _targetTid = oldTid;
                else
                    return;
            }

            if (oldTid == _targetTid)
            {
                _switchedOutUs = tsUs;
                _lastWaitReason = cols[13].Trim();
                _lastSwitchInProc = cols[2].Trim();
                _lastSwitchInTid = newTid;
                _wakerProc = null;
                _wakerTid = 0;
            }
            else if (newTid == _targetTid && _switchedOutUs.HasValue)
            {
                double durMs = (tsUs - _switchedOutUs.Value) / 1000.0;
                if (durMs >= 0.0)
                {
                    bool hadReady = !string.IsNullOrEmpty(_wakerProc);
                    string attrProc = hadReady
                        ? _wakerProc
                        : (!string.IsNullOrEmpty(_lastSwitchInProc) ? $"(preempted by {_lastSwitchInProc})" : "(unknown)");
                    int attrTid = hadReady ? _wakerTid : _lastSwitchInTid;

                    _totalOffCpuMs += durMs;
                    _totalIntervals++;

                    var wKey = (attrProc, attrTid);
                    if (_wakers.TryGetValue(wKey, out var agg))
                        _wakers[wKey] = (agg.TotalMs + durMs, agg.Count + 1, durMs > agg.MaxMs ? durMs : agg.MaxMs);
                    else
                        _wakers[wKey] = (durMs, 1, durMs);

                    if (durMs >= _minGapMs)
                    {
                        _gaps.Add(new OffCpuWaitGap
                        {
                            StartUs = _switchedOutUs.Value,
                            DurationMs = Math.Round(durMs, 2),
                            WaitReason = string.IsNullOrWhiteSpace(_lastWaitReason) ? "OffCPU" : _lastWaitReason,
                            BlockingProcess = attrProc,
                            BlockingTid = attrTid
                        });
                    }
                }
                _switchedOutUs = null;
                _wakerProc = null;
                _wakerTid = 0;
            }
        }

        public OffCpuWaitAnalysis Build(int topN)
        {
            double winMs = (_minTsUs.HasValue && _maxTsUs.HasValue && _maxTsUs.Value > _minTsUs.Value)
                ? (_maxTsUs.Value - _minTsUs.Value) / 1000.0
                : 0.0;

            var wakers = _wakers
                .OrderByDescending(kv => kv.Value.TotalMs)
                .Take(Math.Max(1, topN))
                .Select(kv => new OffCpuWakerSummary
                {
                    Process = kv.Key.Proc,
                    Tid = kv.Key.Tid,
                    TotalOffCpuMs = Math.Round(kv.Value.TotalMs, 2),
                    PctOfWindow = winMs > 0.0 ? Math.Round(kv.Value.TotalMs * 100.0 / winMs, 2) : 0.0,
                    WakeCount = kv.Value.Count,
                    AvgWaitUs = kv.Value.Count > 0 ? Math.Round(kv.Value.TotalMs * 1000.0 / kv.Value.Count, 1) : 0.0,
                    MaxGapMs = Math.Round(kv.Value.MaxMs, 2)
                })
                .ToList();

            var topGaps = _gaps
                .OrderByDescending(g => g.DurationMs)
                .Take(Math.Max(1, topN))
                .ToList();

            return new OffCpuWaitAnalysis
            {
                TargetTid = _targetTid,
                AnalyzedWindowMs = Math.Round(winMs, 1),
                TotalOffCpuMs = Math.Round(_totalOffCpuMs, 2),
                TotalIntervals = _totalIntervals,
                MinTsUs = _minTsUs,
                MaxTsUs = _maxTsUs,
                Wakers = wakers,
                TopGaps = topGaps
            };
        }
    }

    internal static OffCpuWaitAnalysis ParseWaitDumperLines(
        IEnumerable<string> lines,
        int targetTid,
        double minGapMs = 5.0,
        int topN = 15)
    {
        var agg = new WaitDumperAggregator(targetTid, minGapMs);
        foreach (string line in lines) agg.FeedLine(line);
        return agg.Build(topN);
    }

    internal static OffCpuWaitAnalysis AnalyzeOffCpuWaits(
        string etlPath,
        int targetTid,
        long? rangeStartUs,
        long? rangeEndUs,
        double minGapMs = 5.0,
        int topN = 15)
    {
        var empty = new OffCpuWaitAnalysis { TargetTid = targetTid };
        string xperf = HostPaths.FindXperfExe();
        if (string.IsNullOrEmpty(xperf) || !File.Exists(etlPath))
            return empty;

        var args = new StringBuilder();
        args.Append("-quiet -tle -i \"").Append(etlPath).Append("\" -a dumper");
        if (rangeStartUs.HasValue && rangeEndUs.HasValue && rangeEndUs.Value > rangeStartUs.Value)
            args.Append(" -range ").Append(rangeStartUs.Value).Append(' ').Append(rangeEndUs.Value);
        // Restrict dump to NT Kernel Thread provider (CSwitch + ReadyThread) so Stack events are never serialized.
        args.Append(" -provider ").Append(KernelThreadProviderGuid);

        var agg = new WaitDumperAggregator(targetTid, minGapMs);
        var (exitCode, stderr) = RunProcessStreamingUtf8Safe(xperf, args.ToString(), agg.FeedLine);
        var result = agg.Build(topN);
        if (exitCode != 0 && result.TotalIntervals == 0)
            result.DiagnosticError = $"xperf exited with code {exitCode}: {(stderr ?? string.Empty).Trim()}";
        return result;
    }

    public static List<OffCpuWaitGap> ExtractOffCpuWaits(
        string etlPath,
        int targetTid,
        long? rangeStartUs,
        long? rangeEndUs,
        double minGapMs = 5.0,
        int topN = 15)
        => ExtractOffCpuWaits(etlPath, targetTid, rangeStartUs, rangeEndUs, minGapMs, topN, out _);

    public static List<OffCpuWaitGap> ExtractOffCpuWaits(
        string etlPath,
        int targetTid,
        long? rangeStartUs,
        long? rangeEndUs,
        double minGapMs,
        int topN,
        out string diagnosticError)
    {
        var analysis = AnalyzeOffCpuWaits(etlPath, targetTid, rangeStartUs, rangeEndUs, minGapMs, topN);
        diagnosticError = analysis.DiagnosticError;
        return analysis.TopGaps;
    }

    internal static (long? StartUs, long? EndUs, string Label) ComputeSteadyStateWindow(double captureDurationSec, double windowSec)
    {
        if (windowSec <= 0.0)
            return (null, null, "full trace");

        long winUs = (long)(windowSec * 1_000_000.0);
        if (captureDurationSec > windowSec + 0.5)
        {
            long durUs = (long)(captureDurationSec * 1_000_000.0);
            long startUs = Math.Max(0L, (durUs - winUs) / 2L);
            long endUs = startUs + winUs;
            return (startUs, endUs, $"{windowSec:F1}s centered steady-state ({startUs}..{endUs} us)");
        }

        if (captureDurationSec > 0.1)
            return (null, null, $"full trace ({captureDurationSec:F1}s <= {windowSec:F1}s window)");

        long fbStart = 3_000_000L;
        long fbEnd = fbStart + winUs;
        return (fbStart, fbEnd, $"{windowSec:F1}s default fallback ({fbStart}..{fbEnd} us)");
    }

    public static string RenderWaitsReport(
        CaptureHandle cap,
        string tidMode,
        double minGapMs,
        int? frameFilter,
        int topN,
        double windowSec = 5.0)
    {
        if (cap.IsZip || !File.Exists(Path.Combine(cap.DirectoryPath ?? "", "trace.etl")))
            return $"No trace.etl found in '{cap.CaptureId}' (off-CPU wait analysis requires an ETW capture).\n";

        string etlPath = Path.Combine(cap.DirectoryPath, "trace.etl");
        var (offUs, freq, mainTid, renderTid) = ReadEtwAlignment(cap);
        int pid = ReadCapturePid(cap);
        string mode = (tidMode ?? "main").Trim().ToLowerInvariant();
        string tidSource = "alignment/status";
        int tid;

        if (mode == "render")
        {
            tid = renderTid;
            if (tid <= 0)
            {
                var threads = QueryEtwThreadCpu(etlPath, pid > 0 ? pid : null, out string thErr);
                var sbMiss = new StringBuilder();
                sbMiss.Append("# Off-CPU Wait Forensics (`CSwitch` + `ReadyThread`): `").Append(cap.CaptureId).Append("`\n\n");
                sbMiss.Append("Render thread TID is not recorded in `status.json` / `manifest.json` for this capture.\n");
                if (!string.IsNullOrEmpty(thErr)) sbMiss.Append("> **[WARN]** ").Append(thErr).Append('\n');
                if (threads.Count > 0)
                {
                    sbMiss.Append("\nTop `EscapeFromTarkov.exe` threads from `cswitch -thread` (re-run with `--tid <TID>`):\n\n");
                    sbMiss.Append("| TID | CPU ms | % Process |\n|---:|---:|---:|\n");
                    foreach (var th in threads.Take(10))
                        sbMiss.Append("| ").Append(th.Tid).Append(" | ").Append(th.CpuMs.ToString("F1")).Append(" | ").Append(th.PctOfProcess.ToString("F1")).Append("% |\n");
                }
                return sbMiss.ToString();
            }
        }
        else if (mode == "main" || string.IsNullOrEmpty(mode))
        {
            tid = mainTid;
            if (tid <= 0)
            {
                var threads = QueryEtwThreadCpu(etlPath, pid > 0 ? pid : null, out _);
                if (threads.Count > 0)
                {
                    tid = threads[0].Tid;
                    tidSource = $"cswitch -thread top CPU ({threads[0].CpuMs:F0} ms)";
                }
            }
        }
        else if (int.TryParse(mode, NumberStyles.Integer, CultureInfo.InvariantCulture, out int customTid) && customTid > 0)
        {
            tid = customTid;
            tidSource = "explicit --tid";
        }
        else
        {
            tid = mainTid;
        }

        long? startUs = null, endUs = null;
        string windowLabel;
        var frames = cap.ReadFrames();
        double capDurSec = frames.Count >= 2 ? Math.Max(0.0, frames[frames.Count - 1].TimeS - frames[0].TimeS) : 0.0;

        if (frameFilter.HasValue)
        {
            int idx = frames.FindIndex(f => f.Frame == frameFilter.Value);
            if (idx >= 0 && offUs != 0)
            {
                long qEnd = frames[idx].QpcTicks;
                long qStart = idx > 0 ? frames[idx - 1].QpcTicks : qEnd - (long)(frames[idx].DtMs * freq / 1000.0);
                startUs = Math.Max(0L, (long)((qStart * 1_000_000.0 / freq) - offUs) - 5000);
                endUs = (long)((qEnd * 1_000_000.0 / freq) - offUs) + 5000;
                windowLabel = $"frame {frameFilter.Value} QPC-aligned ({startUs}..{endUs} us)";
            }
            else if (idx >= 0 && frames.Count > 0)
            {
                long approxUs = Math.Max(0L, (long)((frames[idx].TimeS - frames[0].TimeS) * 1_000_000.0));
                startUs = Math.Max(0L, approxUs - 500_000L);
                endUs = approxUs + 500_000L;
                windowLabel = $"frame {frameFilter.Value} approx +/-500ms ({startUs}..{endUs} us, no QPC alignment offset)";
            }
            else
            {
                (startUs, endUs, windowLabel) = ComputeSteadyStateWindow(capDurSec, windowSec);
                windowLabel = $"frame {frameFilter.Value} not found; fell back to {windowLabel}";
            }
        }
        else
        {
            (startUs, endUs, windowLabel) = ComputeSteadyStateWindow(capDurSec, windowSec);
        }

        var analysis = AnalyzeOffCpuWaits(etlPath, tid, startUs, endUs, minGapMs, topN);
        int resolvedTid = analysis.TargetTid > 0 ? analysis.TargetTid : tid;

        var sb = new StringBuilder(2048);
        sb.Append("# Off-CPU Wait Forensics (`CSwitch` + `ReadyThread`): `").Append(cap.CaptureId)
          .Append("` (TID=").Append(resolvedTid).Append(", ").Append(tidSource).Append(")\n\n");
        double offPct = analysis.AnalyzedWindowMs > 0.0 ? (analysis.TotalOffCpuMs * 100.0 / analysis.AnalyzedWindowMs) : 0.0;
        sb.Append("- **Window**: ").Append(windowLabel)
          .Append(" | **Observed Span**: ").Append(analysis.AnalyzedWindowMs.ToString("F1")).Append(" ms")
          .Append(" | **Total Off-CPU**: **").Append(analysis.TotalOffCpuMs.ToString("F2")).Append(" ms** (")
          .Append(offPct.ToString("F2")).Append("% across ").Append(analysis.TotalIntervals).Append(" interval(s))\n\n");

        if (!string.IsNullOrEmpty(analysis.DiagnosticError))
            sb.Append("> **[WARN]** ").Append(analysis.DiagnosticError).Append("\n\n");

        if (analysis.Wakers.Count > 0 && resolvedTid == mainTid)
        {
            var topWaker = analysis.Wakers[0];
            bool isKnownRender = renderTid > 0 && topWaker.Tid == renderTid;
            bool isDominantEftThread = topWaker.Tid > 0 && topWaker.Tid != resolvedTid
                && topWaker.Process.IndexOf("EscapeFromTarkov", StringComparison.OrdinalIgnoreCase) >= 0
                && topWaker.PctOfWindow >= 15.0;
            if (isKnownRender || isDominantEftThread)
            {
                string roleNote = isKnownRender
                    ? "Unity RenderThread"
                    : "likely Unity RenderThread / GfxDeviceWorker driving PresentWait";
                sb.Append("> **[BOTTLENECK]** MainThread spent **").Append(topWaker.PctOfWindow.ToString("F2"))
                  .Append("%** of the window (").Append(topWaker.TotalOffCpuMs.ToString("F2"))
                  .Append(" ms across ").Append(topWaker.WakeCount).Append(" wakes, avg ")
                  .Append(topWaker.AvgWaitUs.ToString("F1")).Append(" us, max ")
                  .Append(topWaker.MaxGapMs.ToString("F2")).Append(" ms) blocked on `")
                  .Append(topWaker.Process).Append("` TID ").Append(topWaker.Tid)
                  .Append(" (").Append(roleNote).Append(").\n\n");
            }
        }

        if (analysis.Wakers.Count > 0)
        {
            sb.Append("## Top Wakers by Total Off-CPU Time (All Intervals)\n\n");
            sb.Append("| Waker Process | Waker TID | Total Off-CPU ms | % Window | Wakes | Avg Wait us | Max ms |\n");
            sb.Append("|---|---:|---:|---:|---:|---:|---:|\n");
            foreach (var w in analysis.Wakers)
            {
                sb.Append("| `").Append(w.Process).Append("` | ").Append(w.Tid)
                  .Append(" | **").Append(w.TotalOffCpuMs.ToString("F2")).Append("** | ")
                  .Append(w.PctOfWindow.ToString("F2")).Append("% | ")
                  .Append(w.WakeCount).Append(" | ")
                  .Append(w.AvgWaitUs.ToString("F1")).Append(" | ")
                  .Append(w.MaxGapMs.ToString("F2")).Append(" |\n");
            }
            sb.Append('\n');
        }
        else
        {
            sb.Append("No `CSwitch` off-CPU intervals observed for TID ").Append(resolvedTid)
              .Append(" in this window (or xperf.exe not installed).\n\n");
        }

        sb.Append("## Top Individual Off-CPU Wait Gaps (>= ").Append(minGapMs.ToString("F1")).Append(" ms)\n\n");
        if (analysis.TopGaps.Count == 0)
        {
            sb.Append(analysis.Wakers.Count > 0
                ? $"No individual off-CPU gaps >= {minGapMs:F1} ms in this window (all {analysis.TotalIntervals} wait(s) were sub-threshold; see Top Wakers above).\n"
                : $"No off-CPU gaps >= {minGapMs:F1} ms found.\n");
            return sb.ToString();
        }

        sb.Append("| Start us | Gap ms | WaitReason | Waker / Blocking Process | TID |\n|---:|---:|---|---|---:|\n");
        foreach (var g in analysis.TopGaps)
            sb.Append("| ").Append(g.StartUs.ToString("F0")).Append(" | **").Append(g.DurationMs.ToString("F2"))
              .Append("** | `").Append(g.WaitReason).Append("` | `").Append(g.BlockingProcess).Append("` | ").Append(g.BlockingTid).Append(" |\n");
        return sb.ToString();
    }

    // --- ETW Butterfly Generator (Live JIT/Cave + Native PDB Symbols) ---

    internal static ParsedXperfButterfly ParseXperfButterflyHtml(string html)
    {
        var parsed = new ParsedXperfButterfly();
        if (string.IsNullOrWhiteSpace(html)) return parsed;

        static string ExtractTable(string doc, string anchorId)
        {
            int idx = doc.IndexOf($"id='{anchorId}'", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) idx = doc.IndexOf($"id=\"{anchorId}\"", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return string.Empty;
            int tb = doc.IndexOf("<table", idx, StringComparison.OrdinalIgnoreCase);
            if (tb < 0) return string.Empty;
            int te = doc.IndexOf("</table>", tb, StringComparison.OrdinalIgnoreCase);
            return te > tb ? doc.Substring(tb, te - tb) : string.Empty;
        }

        static string CleanCell(string raw) =>
            WebUtility.HtmlDecode(HtmlTagRx.Replace(raw ?? string.Empty, string.Empty)).Replace('\u00A0', ' ').Trim();

        static List<string> ReadCells(string rowHtml)
        {
            var list = new List<string>(8);
            foreach (Match m in TdCellRx.Matches(rowHtml))
                list.Add(CleanCell(m.Groups[1].Value));
            return list;
        }

        static double ParsePct(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return 0.0;
            string clean = s.Trim().TrimEnd('%');
            return double.TryParse(clean, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0.0;
        }

        static double ParseNum(string s) =>
            double.TryParse((s ?? string.Empty).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0.0;

        static void ParseModuleTable(string tableHtml, List<ButterflyModuleEntry> dest)
        {
            if (string.IsNullOrEmpty(tableHtml)) return;
            foreach (Match m in TrRowRx.Matches(tableHtml))
            {
                var tds = ReadCells(m.Groups[2].Value);
                if (tds.Count < 3 || string.IsNullOrEmpty(tds[0])) continue;
                double hits = ParseNum(tds[1]);
                if (hits <= 0) continue;
                dest.Add(new ButterflyModuleEntry
                {
                    Module = tds[0],
                    Samples = hits,
                    Pct = ParsePct(tds[2])
                });
            }
        }

        ParseModuleTable(ExtractTable(html, "TblME"), parsed.ModulesExcl);
        ParseModuleTable(ExtractTable(html, "TblMI"), parsed.ModulesIncl);
        parsed.TotalSamples = parsed.ModulesExcl.Sum(m => m.Samples);

        static ulong TryParseRvaCell(List<string> tds, int idx)
        {
            if (idx < 0 || idx >= tds.Count) return 0UL;
            string s = tds[idx].Trim();
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
            return ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong v) ? v : 0UL;
        }

        static void NormalizeFunctionIdentity(string rawName, ulong rva, out string normName, out string mod, out string sym)
        {
            SplitModuleSymbol(rawName, out mod, out sym);
            if (rva > 0 && (string.Equals(sym, "***unknown***", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(sym)))
            {
                if (string.Equals(mod, "GameAssembly.dll", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(mod, "GameAssembly", StringComparison.OrdinalIgnoreCase))
                {
                    if (CrashSymbolizer.TryResolveGameAssemblyRvaOffline(rva, out string ilSym, out string ilAsm))
                    {
                        mod = !string.IsNullOrEmpty(ilAsm) ? $"IL2CPP:{ilAsm}" : "IL2CPP";
                        sym = ilSym;
                        normName = $"{mod}!{sym}";
                        return;
                    }
                    mod = "GameAssembly.dll";
                    sym = $"+0x{rva:X}";
                    normName = $"{mod}!{sym}";
                    return;
                }
                if (!string.IsNullOrEmpty(mod) && !string.Equals(mod, "***unknown***", StringComparison.OrdinalIgnoreCase))
                {
                    sym = $"+0x{rva:X}";
                    normName = $"{mod}!{sym}";
                    return;
                }
            }
            normName = rawName;
        }

        // Parse TblSI (uni-inclusive non-inflated function totals; col 4 is base RVA hex)
        var byName = new Dictionary<string, ButterflyFunctionEntry>(StringComparer.OrdinalIgnoreCase);
        string siTable = ExtractTable(html, "TblSI");
        if (!string.IsNullOrEmpty(siTable))
        {
            foreach (Match m in TrRowRx.Matches(siTable))
            {
                var tds = ReadCells(m.Groups[2].Value);
                if (tds.Count < 4 || string.IsNullOrEmpty(tds[0])) continue;
                double incl = ParseNum(tds[1]);
                if (incl <= 0) continue;
                ulong rva = TryParseRvaCell(tds, 4);
                NormalizeFunctionIdentity(tds[0], rva, out string normName, out string mod, out string sym);
                if (!byName.TryGetValue(normName, out var existing))
                {
                    var fn = new ButterflyFunctionEntry
                    {
                        Name = normName,
                        Module = mod,
                        Symbol = sym,
                        Inclusive = incl,
                        Pct = ParsePct(tds[2]),
                        Exclusive = ParseNum(tds[3])
                    };
                    byName[normName] = fn;
                    parsed.Functions.Add(fn);
                }
                else
                {
                    if (incl > existing.Inclusive)
                    {
                        existing.Inclusive = incl;
                        existing.Pct = ParsePct(tds[2]);
                    }
                    existing.Exclusive += ParseNum(tds[3]);
                }
            }
        }

        // Parse TblSN (multi-inclusive callers & callees; note xperf nests <tr><tr class='fi'> without closing outer <tr>!)
        // Two-pass over TblSN:
        //   Pass 1 maps every header row's SN anchor (e.g. id='#SNf2d4540') to its normalized Module!+0xRVA / IL2CPP identity.
        //   Pass 2 resolves fu/fd neighbor href='#SN...' links through that map so stripped native / IL2CPP callers & callees
        //   never degrade to 'UnityPlayer.dll!***unknown***' or 'GameAssembly.dll!***unknown***'.
        string snTable = ExtractTable(html, "TblSN");
        if (!string.IsNullOrEmpty(snTable))
        {
            string[] trParts = Regex.Split(snTable, "<tr\\b", RegexOptions.IgnoreCase);
            var snAnchorToName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            for (int i = 1; i < trParts.Length; i++)
            {
                string part = trParts[i];
                int endIdx = part.IndexOf("</tr>", StringComparison.OrdinalIgnoreCase);
                string seg = endIdx >= 0 ? part.Substring(0, endIdx) : part;
                int gt = seg.IndexOf('>');
                if (gt < 0) continue;
                string attrs = seg.Substring(0, gt);
                string inner = seg.Substring(gt + 1);
                var cm = ClassAttrRx.Match(attrs);
                if (cm.Success && !string.IsNullOrWhiteSpace(cm.Groups[1].Value)) continue;

                var idm = SnIdAttrRx.Match(inner);
                if (!idm.Success) continue;
                var tds = ReadCells(inner);
                if (tds.Count < 6 || string.IsNullOrEmpty(tds[0])) continue;
                ulong rva = TryParseRvaCell(tds, 5);
                NormalizeFunctionIdentity(tds[0], rva, out string normName, out _, out _);
                if (!string.IsNullOrEmpty(normName))
                    snAnchorToName[idm.Groups[1].Value] = normName;
            }

            static void AddOrMergeNeighbor(List<ButterflyNeighborEntry> list, string name, double hits, double pct, int maxEntries)
            {
                for (int k = 0; k < list.Count; k++)
                {
                    if (string.Equals(list[k].Name, name, StringComparison.OrdinalIgnoreCase))
                    {
                        list[k].Hits += hits;
                        list[k].Pct = Math.Round(list[k].Pct + pct, 2);
                        return;
                    }
                }
                if (list.Count < maxEntries)
                    list.Add(new ButterflyNeighborEntry { Name = name, Hits = hits, Pct = pct });
            }

            ButterflyFunctionEntry cur = null;
            for (int i = 1; i < trParts.Length; i++)
            {
                string part = trParts[i];
                int endIdx = part.IndexOf("</tr>", StringComparison.OrdinalIgnoreCase);
                string seg = endIdx >= 0 ? part.Substring(0, endIdx) : part;
                int gt = seg.IndexOf('>');
                if (gt < 0) continue;
                string attrs = seg.Substring(0, gt);
                string inner = seg.Substring(gt + 1);
                var cm = ClassAttrRx.Match(attrs);
                string cls = cm.Success ? cm.Groups[1].Value.Trim().ToLowerInvariant() : string.Empty;

                var tds = ReadCells(inner);
                if (tds.Count == 0) continue;

                if (cls == string.Empty && tds.Count >= 5)
                {
                    double incl = ParseNum(tds[1]);
                    if (incl <= 0 || string.IsNullOrEmpty(tds[0])) { cur = null; continue; }
                    ulong rva = TryParseRvaCell(tds, 5);
                    NormalizeFunctionIdentity(tds[0], rva, out string normName, out string mod, out string sym);
                    if (!byName.TryGetValue(normName, out cur))
                    {
                        cur = new ButterflyFunctionEntry
                        {
                            Name = normName,
                            Module = mod,
                            Symbol = sym,
                            Inclusive = incl,
                            Pct = ParsePct(tds[2]),
                            Exclusive = ParseNum(tds[4])
                        };
                        byName[normName] = cur;
                        parsed.Functions.Add(cur);
                    }
                }
                else if ((cls == "fu" || cls == "fd") && cur != null && tds.Count >= 3)
                {
                    string nm = tds[0];
                    if (cls == "fu" && nm.StartsWith("<--", StringComparison.Ordinal)) nm = nm.Substring(3).Trim();
                    else if (cls == "fd" && nm.StartsWith("-->", StringComparison.Ordinal)) nm = nm.Substring(3).Trim();

                    var hm = SnHrefAttrRx.Match(inner);
                    if (hm.Success && snAnchorToName.TryGetValue(hm.Groups[1].Value, out string resolvedNeighbor))
                        nm = resolvedNeighbor;

                    var targetList = cls == "fu" ? cur.Callers : cur.Callees;
                    AddOrMergeNeighbor(targetList, nm, ParseNum(tds[1]), ParsePct(tds[2]), maxEntries: 8);
                }
            }
        }

        // Parse TblSE (Functions by Exclusive Hits; cols: 0=name, 1=excl, 2=pct, 3=incl, 4=base RVA hex)
        string seTable = ExtractTable(html, "TblSE");
        if (!string.IsNullOrEmpty(seTable))
        {
            var exclByName = new Dictionary<string, ButterflyFunctionEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in TrRowRx.Matches(seTable))
            {
                var tds = ReadCells(m.Groups[2].Value);
                if (tds.Count < 4 || string.IsNullOrEmpty(tds[0])) continue;
                double excl = ParseNum(tds[1]);
                if (excl <= 0) continue;
                ulong rva = TryParseRvaCell(tds, 4);
                NormalizeFunctionIdentity(tds[0], rva, out string normName, out string mod, out string sym);
                if (!exclByName.TryGetValue(normName, out var exFn))
                {
                    exFn = new ButterflyFunctionEntry
                    {
                        Name = normName,
                        Module = mod,
                        Symbol = sym,
                        Exclusive = excl,
                        Pct = ParsePct(tds[2]),
                        Inclusive = ParseNum(tds[3])
                    };
                    exclByName[normName] = exFn;
                    parsed.FunctionsExcl.Add(exFn);
                }
                else
                {
                    exFn.Exclusive += excl;
                    exFn.Pct = Math.Round(exFn.Pct + ParsePct(tds[2]), 2);
                    if (ParseNum(tds[3]) > exFn.Inclusive) exFn.Inclusive = ParseNum(tds[3]);
                }
            }
            parsed.FunctionsExcl.Sort((a, b) => b.Exclusive.CompareTo(a.Exclusive));
        }

        parsed.Functions.Sort((a, b) => b.Inclusive.CompareTo(a.Inclusive));
        return parsed;
    }

    internal static (
        int TotalMainSamples,
        int UnknownSamples,
        int GameAsmSamples,
        Dictionary<string, int> UnknownIpCounts,
        Dictionary<string, int> GameAsmIpCounts,
        Dictionary<string, int> KnownModuleCounts)
        CollectSampledProfileCounts(string etlPath, int targetTid, long? startUs, long? endUs, out string diagnosticError)
    {
        diagnosticError = null;
        var unknownIps = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var gameAsmIps = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var knownMods = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int totalMain = 0;
        int unknownTotal = 0;
        int gameAsmTotal = 0;

        string xperf = HostPaths.FindXperfExe();
        if (string.IsNullOrEmpty(xperf) || !File.Exists(etlPath) || targetTid <= 0)
            return (0, 0, 0, unknownIps, gameAsmIps, knownMods);

        var args = new StringBuilder();
        args.Append("-quiet -tle -i \"").Append(etlPath).Append("\" -a dumper");
        if (startUs.HasValue && endUs.HasValue && endUs.Value > startUs.Value)
            args.Append(" -range ").Append(startUs.Value).Append(' ').Append(endUs.Value);
        args.Append(" -provider ").Append(KernelPerfInfoProviderGuid);

        var (exitCode, stderr) = RunProcessStreamingUtf8Safe(xperf, args.ToString(), line =>
        {
            ReadOnlySpan<char> trimmed = line.AsSpan().TrimStart();
            if (!trimmed.StartsWith("SampledProfile,", StringComparison.Ordinal)) return;
            string[] cols = trimmed.ToString().Split(',');
            // 0:SampledProfile, 1:TimeStamp, 2:Process (PID), 3:ThreadID, 4:PrgrmCtr, 5:CPU, 6:Start, 7:Image!Func, 8:Count
            if (cols.Length < 8) return;
            if (!int.TryParse(cols[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int tid) || tid != targetTid)
                return;

            int weight = (cols.Length > 8 && int.TryParse(cols[8].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int c) && c > 0) ? c : 1;
            totalMain += weight;

            string pc = cols[4].Trim();
            string imgFunc = cols[7].Trim();
            int bang = imgFunc.IndexOf('!');
            string modPart = (bang > 0 ? imgFunc.Substring(0, bang) : imgFunc).Trim().Trim('"');
            bool isGameAssembly = modPart.Equals("GameAssembly.dll", StringComparison.OrdinalIgnoreCase)
                || modPart.Equals("GameAssembly", StringComparison.OrdinalIgnoreCase);
            bool isUnknown = bang <= 0
                || modPart.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
                || modPart == "?"
                || modPart.Equals("***unknown***", StringComparison.OrdinalIgnoreCase);

            // Keep ***unknown*** (CoreCLR/Mono JIT/caves) and GameAssembly.dll (IL2CPP) in separate buckets
            // so each scales accurately against its own xperf -a stack -butterfly denominator without double-counting.
            if (isGameAssembly && !string.IsNullOrEmpty(pc))
            {
                gameAsmTotal += weight;
                gameAsmIps[pc] = gameAsmIps.TryGetValue(pc, out int gcur) ? gcur + weight : weight;
                knownMods["GameAssembly.dll"] = knownMods.TryGetValue("GameAssembly.dll", out int gmcur) ? gmcur + weight : weight;
            }
            else if (isUnknown && !string.IsNullOrEmpty(pc))
            {
                unknownTotal += weight;
                unknownIps[pc] = unknownIps.TryGetValue(pc, out int cur) ? cur + weight : weight;
            }
            else if (!string.IsNullOrEmpty(modPart))
            {
                knownMods[modPart] = knownMods.TryGetValue(modPart, out int cur) ? cur + weight : weight;
            }
        });

        if (exitCode != 0 && totalMain == 0)
            diagnosticError = $"xperf SampledProfile dump exited with code {exitCode}: {(stderr ?? string.Empty).Trim()}";

        return (totalMain, unknownTotal, gameAsmTotal, unknownIps, gameAsmIps, knownMods);
    }

    internal static bool GenerateEtwButterflyJson(
        string etlPath,
        string outJsonPath,
        int pid,
        int mainTid,
        double captureDurationSec,
        Func<List<string>, (Dictionary<string, string> Resolved, Dictionary<string, string> Assemblies)> liveJitResolver,
        out string summaryNote)
    {
        summaryNote = string.Empty;
        string xperf = HostPaths.FindXperfExe();
        if (string.IsNullOrEmpty(xperf) || !File.Exists(etlPath))
        {
            summaryNote = "xperf.exe or trace.etl not found";
            return false;
        }

        // 1. Per-thread CPU rollup (also resolves mainTid/pid if missing)
        var threads = QueryEtwThreadCpu(etlPath, pid > 0 ? pid : null, out _);
        if (mainTid <= 0 && threads.Count > 0) mainTid = threads[0].Tid;
        if (pid <= 0 && threads.Count > 0) pid = threads[0].Pid;
        if (mainTid <= 0)
        {
            summaryNote = "could not determine MainThread TID from status.json or cswitch -thread";
            return false;
        }

        // 2. Fast 5s steady-state SampledProfile scan (no -symbols) for live IL2CPP / JIT / cave IPs
        var (winStart, winEnd, _) = ComputeSteadyStateWindow(captureDurationSec, windowSec: 5.0);
        var (winMainSamples, winUnkSamples, winGameAsmSamples, unkIps, gameAsmIps, knownModsFallback) =
            CollectSampledProfileCounts(etlPath, mainTid, winStart, winEnd, out _);
        if (winMainSamples == 0 && winStart.HasValue)
            (winMainSamples, winUnkSamples, winGameAsmSamples, unkIps, gameAsmIps, knownModsFallback) =
                CollectSampledProfileCounts(etlPath, mainTid, null, null, out _);

        int jitRequested = unkIps.Count + gameAsmIps.Count;
        int jitResolvedCount = 0;
        var unkModCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var gameAsmModCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var unkSymCounts = new Dictionary<(string Mod, string Sym), int>();
        var gameAsmSymCounts = new Dictionary<(string Mod, string Sym), int>();

        if (jitRequested > 0 && liveJitResolver != null)
        {
            var allAddrs = new List<string>(jitRequested);
            allAddrs.AddRange(unkIps.Keys);
            foreach (string addr in gameAsmIps.Keys)
            {
                if (!unkIps.ContainsKey(addr)) allAddrs.Add(addr);
            }

            var resolvedAll = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var asmAll = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            const int chunkSize = 4096;
            for (int offset = 0; offset < allAddrs.Count; offset += chunkSize)
            {
                var chunk = allAddrs.GetRange(offset, Math.Min(chunkSize, allAddrs.Count - offset));
                try
                {
                    var (res, asms) = liveJitResolver(chunk);
                    if (res != null)
                        foreach (var kv in res) resolvedAll[kv.Key] = kv.Value;
                    if (asms != null)
                        foreach (var kv in asms) asmAll[kv.Key] = kv.Value;
                }
                catch { }
            }

            void ClassifyBucket(
                Dictionary<string, int> ipMap,
                bool isGameAsmBucket,
                Dictionary<string, int> modTotals,
                Dictionary<(string Mod, string Sym), int> symTotals)
            {
                string unresolvedLabel = isGameAsmBucket ? "GameAssembly.dll (unresolved)" : "***unknown***";
                string resolvedPrefix = isGameAsmBucket ? "IL2CPP" : "MonoJIT";
                foreach (var kv in ipMap)
                {
                    string addr = kv.Key;
                    int hits = kv.Value;
                    resolvedAll.TryGetValue(addr, out string symRaw);
                    asmAll.TryGetValue(addr, out string asmName);

                    string mod;
                    string sym;
                    if (string.IsNullOrWhiteSpace(symRaw) || symRaw == "?")
                    {
                        mod = unresolvedLabel;
                        sym = addr;
                    }
                    else if (symRaw.StartsWith("NativeCave!", StringComparison.Ordinal))
                    {
                        jitResolvedCount++;
                        mod = !string.IsNullOrEmpty(asmName) ? $"NativeCave:{asmName}" : "NativeCave";
                        sym = symRaw.Substring("NativeCave!".Length);
                    }
                    else if (symRaw.StartsWith("[Cave] ", StringComparison.Ordinal))
                    {
                        jitResolvedCount++;
                        mod = !string.IsNullOrEmpty(asmName) ? $"NativeCave:{asmName}" : "NativeCave";
                        sym = symRaw.Substring("[Cave] ".Length);
                    }
                    else if (symRaw.StartsWith("DynamicCode!", StringComparison.Ordinal))
                    {
                        mod = "DynamicCode";
                        sym = symRaw.Substring("DynamicCode!".Length);
                    }
                    else
                    {
                        jitResolvedCount++;
                        mod = !string.IsNullOrEmpty(asmName) ? $"{resolvedPrefix}:{asmName}" : resolvedPrefix;
                        sym = symRaw;
                    }

                    modTotals[mod] = modTotals.TryGetValue(mod, out int curM) ? curM + hits : hits;
                    if (mod != unresolvedLabel)
                    {
                        var sk = (mod, sym);
                        symTotals[sk] = symTotals.TryGetValue(sk, out int curS) ? curS + hits : hits;
                    }
                }
            }

            ClassifyBucket(unkIps, isGameAsmBucket: false, unkModCounts, unkSymCounts);
            ClassifyBucket(gameAsmIps, isGameAsmBucket: true, gameAsmModCounts, gameAsmSymCounts);
        }

        // 3. Offline PDB-symbolized native stack butterfly on MainThread
        var bfArgs = new StringBuilder();
        bfArgs.Append("-quiet -tle -i \"").Append(etlPath).Append("\" -symbols -a stack -butterfly 5");
        if (pid > 0) bfArgs.Append(" -pid ").Append(pid);
        bfArgs.Append(" -tid ").Append(mainTid).Append(" -event Profile");

        var (_, bfHtml, _) = RunProcessDetailedUtf8Safe(xperf, bfArgs.ToString(), extraEnv: new Dictionary<string, string>
        {
            ["_NT_SYMBOL_PATH"] = HostPaths.ResolveSymbolsPath()
        });
        var parsed = ParseXperfButterflyHtml(bfHtml);

        // Fallback if stack -butterfly failed/empty: populate modules_excl from 5s SampledProfile
        if (parsed.ModulesExcl.Count == 0 && winMainSamples > 0)
        {
            parsed.TotalSamples = winMainSamples;
            foreach (var kv in knownModsFallback)
            {
                parsed.ModulesExcl.Add(new ButterflyModuleEntry
                {
                    Module = kv.Key,
                    Samples = kv.Value,
                    Pct = Math.Round(kv.Value * 100.0 / winMainSamples, 2)
                });
            }
            if (winUnkSamples > 0)
            {
                parsed.ModulesExcl.Add(new ButterflyModuleEntry
                {
                    Module = "***unknown***",
                    Samples = winUnkSamples,
                    Pct = Math.Round(winUnkSamples * 100.0 / winMainSamples, 2)
                });
            }
        }

        // Offline GameAssembly.dll IL2CPP fallback from TblSE when live /jit/resolve was unavailable or skipped
        bool usedOfflineGameAsmExcl = false;
        if (gameAsmModCounts.Count == 0 && parsed.FunctionsExcl.Count > 0)
        {
            foreach (var ef in parsed.FunctionsExcl)
            {
                bool isIl2Cpp = ef.Module.StartsWith("IL2CPP", StringComparison.OrdinalIgnoreCase);
                bool isRawGa = ef.Module.Equals("GameAssembly.dll", StringComparison.OrdinalIgnoreCase)
                    || ef.Module.Equals("GameAssembly", StringComparison.OrdinalIgnoreCase);
                if (!isIl2Cpp && !isRawGa) continue;

                int hits = Math.Max(1, (int)Math.Round(ef.Exclusive));
                string modBucket = isIl2Cpp ? ef.Module : "GameAssembly.dll (runtime/native)";
                gameAsmModCounts[modBucket] = gameAsmModCounts.TryGetValue(modBucket, out int cm) ? cm + hits : hits;
                var sk = (modBucket, ef.Symbol);
                gameAsmSymCounts[sk] = gameAsmSymCounts.TryGetValue(sk, out int cs) ? cs + hits : hits;
                if (isIl2Cpp) jitResolvedCount++;
                usedOfflineGameAsmExcl = true;
            }
        }

        // 4. Split ***unknown*** and GameAssembly.dll exclusive buckets independently so neither double-counts or cross-scales
        double totalMainSamples = parsed.TotalSamples > 0 ? parsed.TotalSamples : winMainSamples;
        var mergedModExcl = new List<ButterflyModuleEntry>();
        double unknownBucketSamples = 0.0;
        double gameAsmBucketSamples = 0.0;
        foreach (var m in parsed.ModulesExcl)
        {
            if (m.Module.Equals("***unknown***", StringComparison.OrdinalIgnoreCase))
                unknownBucketSamples += m.Samples;
            else if (gameAsmModCounts.Count > 0 &&
                (m.Module.Equals("GameAssembly.dll", StringComparison.OrdinalIgnoreCase)
                 || m.Module.Equals("GameAssembly", StringComparison.OrdinalIgnoreCase)))
                gameAsmBucketSamples += m.Samples;
            else
                mergedModExcl.Add(m);
        }

        double unkScale = (unknownBucketSamples > 0.0 && winUnkSamples > 0)
            ? unknownBucketSamples / winUnkSamples
            : (winMainSamples > 0 && totalMainSamples > 0 ? totalMainSamples / winMainSamples : 1.0);
        double gameAsmScale = usedOfflineGameAsmExcl
            ? 1.0
            : ((gameAsmBucketSamples > 0.0 && winGameAsmSamples > 0)
                ? gameAsmBucketSamples / winGameAsmSamples
                : (winMainSamples > 0 && totalMainSamples > 0 ? totalMainSamples / winMainSamples : 1.0));

        void AppendScaledModules(Dictionary<string, int> modTotals, double scale, double fallbackBucket, string fallbackLabel)
        {
            if (modTotals.Count > 0)
            {
                foreach (var kv in modTotals.OrderByDescending(x => x.Value))
                {
                    double scaled = Math.Round(kv.Value * scale, 1);
                    double pct = totalMainSamples > 0 ? Math.Round(scaled * 100.0 / totalMainSamples, 2) : 0.0;
                    mergedModExcl.Add(new ButterflyModuleEntry { Module = kv.Key, Samples = scaled, Pct = pct });
                }
            }
            else if (fallbackBucket > 0.0)
            {
                mergedModExcl.Add(new ButterflyModuleEntry
                {
                    Module = fallbackLabel,
                    Samples = fallbackBucket,
                    Pct = totalMainSamples > 0 ? Math.Round(fallbackBucket * 100.0 / totalMainSamples, 2) : 0.0
                });
            }
        }

        AppendScaledModules(unkModCounts, unkScale, unknownBucketSamples, "***unknown***");
        AppendScaledModules(gameAsmModCounts, gameAsmScale, gameAsmBucketSamples, "GameAssembly.dll");
        mergedModExcl.Sort((a, b) => b.Samples.CompareTo(a.Samples));

        var combinedJitSyms = new List<ButterflyFunctionEntry>(unkSymCounts.Count + gameAsmSymCounts.Count);
        foreach (var kv in unkSymCounts)
        {
            double scaled = Math.Round(kv.Value * unkScale, 1);
            double pct = totalMainSamples > 0 ? Math.Round(scaled * 100.0 / totalMainSamples, 2) : 0.0;
            combinedJitSyms.Add(new ButterflyFunctionEntry
            {
                Name = $"{kv.Key.Mod}!{kv.Key.Sym}",
                Module = kv.Key.Mod,
                Symbol = kv.Key.Sym,
                Exclusive = scaled,
                Inclusive = scaled,
                Pct = pct
            });
        }
        foreach (var kv in gameAsmSymCounts)
        {
            double scaled = Math.Round(kv.Value * gameAsmScale, 1);
            double pct = totalMainSamples > 0 ? Math.Round(scaled * 100.0 / totalMainSamples, 2) : 0.0;
            combinedJitSyms.Add(new ButterflyFunctionEntry
            {
                Name = $"{kv.Key.Mod}!{kv.Key.Sym}",
                Module = kv.Key.Mod,
                Symbol = kv.Key.Sym,
                Exclusive = scaled,
                Inclusive = scaled,
                Pct = pct
            });
        }

        var topJitExcl = combinedJitSyms
            .OrderByDescending(e => e.Exclusive)
            .Take(60)
            .ToList();

        WriteButterflyJson(
            outJsonPath,
            pid,
            mainTid,
            totalMainSamples,
            jitResolvedCount,
            jitRequested,
            threads.Take(15).ToList(),
            mergedModExcl.Take(30).ToList(),
            parsed.ModulesIncl.Take(30).ToList(),
            parsed.Functions.Take(150).ToList(),
            topJitExcl,
            parsed.FunctionsExcl.Take(80).ToList());

        summaryNote = $"PID={pid}, MainTID={mainTid}, native={parsed.Functions.Count} funcs, excl={parsed.FunctionsExcl.Count}, jit={jitResolvedCount}/{jitRequested} IPs resolved, threads={threads.Count}";
        return true;
    }

    internal static void WriteButterflyJson(
        string outPath,
        int pid,
        int mainTid,
        double totalMainSamples,
        int jitResolvedCount,
        int jitRequestedCount,
        List<EtwThreadCpuEntry> threads,
        List<ButterflyModuleEntry> modulesExcl,
        List<ButterflyModuleEntry> modulesIncl,
        List<ButterflyFunctionEntry> topInclusive,
        List<ButterflyFunctionEntry> topJitExclusive,
        List<ButterflyFunctionEntry> topExclusive = null)
    {
        using var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var w = new Utf8JsonWriter(fs, new JsonWriterOptions { Indented = true });
        w.WriteStartObject();
        w.WriteNumber("schema_version", TelemetrySchema.CurrentVersion);
        w.WriteString("generated_utc", DateTime.UtcNow.ToString("O"));
        w.WriteNumber("pid", pid);
        w.WriteNumber("main_tid", mainTid);
        w.WriteNumber("total_main_samples", totalMainSamples);
        w.WriteNumber("jit_resolved_count", jitResolvedCount);
        w.WriteNumber("jit_requested_count", jitRequestedCount);

        w.WritePropertyName("threads");
        w.WriteStartArray();
        foreach (var th in threads ?? Enumerable.Empty<EtwThreadCpuEntry>())
        {
            w.WriteStartObject();
            w.WriteNumber("tid", th.Tid);
            w.WriteString("role", th.Tid == mainTid ? "MainThread" : "Worker");
            w.WriteNumber("cpu_ms", th.CpuMs);
            w.WriteNumber("pct_of_process", th.PctOfProcess);
            w.WriteEndObject();
        }
        w.WriteEndArray();

        static void WriteModules(Utf8JsonWriter writer, string prop, List<ButterflyModuleEntry> mods)
        {
            writer.WritePropertyName(prop);
            writer.WriteStartArray();
            foreach (var m in mods ?? Enumerable.Empty<ButterflyModuleEntry>())
            {
                writer.WriteStartObject();
                writer.WriteString("module", m.Module);
                writer.WriteNumber("samples", m.Samples);
                writer.WriteNumber("pct", m.Pct);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        static void WriteFunctions(Utf8JsonWriter writer, string prop, List<ButterflyFunctionEntry> fns)
        {
            writer.WritePropertyName(prop);
            writer.WriteStartArray();
            foreach (var f in fns ?? Enumerable.Empty<ButterflyFunctionEntry>())
            {
                writer.WriteStartObject();
                writer.WriteString("name", f.Name);
                writer.WriteString("module", f.Module);
                writer.WriteString("symbol", f.Symbol);
                writer.WriteNumber("inclusive", f.Inclusive);
                writer.WriteNumber("excl_hits", f.Exclusive);
                writer.WriteNumber("pct", f.Pct);
                if (f.Callers != null && f.Callers.Count > 0)
                {
                    writer.WritePropertyName("callers");
                    writer.WriteStartArray();
                    foreach (var c in f.Callers)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("name", c.Name);
                        writer.WriteNumber("hits", c.Hits);
                        writer.WriteNumber("pct", c.Pct);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }
                if (f.Callees != null && f.Callees.Count > 0)
                {
                    writer.WritePropertyName("callees");
                    writer.WriteStartArray();
                    foreach (var c in f.Callees)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("name", c.Name);
                        writer.WriteNumber("hits", c.Hits);
                        writer.WriteNumber("pct", c.Pct);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        WriteModules(w, "modules_excl", modulesExcl);
        WriteModules(w, "modules_incl", modulesIncl);
        WriteFunctions(w, "top_inclusive", topInclusive);
        if (topExclusive != null && topExclusive.Count > 0)
            WriteFunctions(w, "top_exclusive", topExclusive);
        WriteFunctions(w, "top_jit_exclusive", topJitExclusive);

        w.WriteEndObject();
        w.Flush();
    }

    private static void SplitModuleSymbol(string rawName, out string module, out string symbol)
    {
        if (string.IsNullOrEmpty(rawName)) { module = string.Empty; symbol = string.Empty; return; }
        int bang = rawName.IndexOf('!');
        if (bang > 0)
        {
            module = rawName.Substring(0, bang);
            symbol = rawName.Substring(bang + 1);
        }
        else
        {
            module = string.Empty;
            symbol = rawName;
        }
    }

    public static string QueryButterfly(CaptureHandle cap, string symbolRegex, string moduleFilter, bool callers, bool callees, int topN = 20, bool regenerate = false, string tidSelector = null)
    {
        if (!string.IsNullOrWhiteSpace(tidSelector) && !tidSelector.Equals("main", StringComparison.OrdinalIgnoreCase))
            return QueryButterflyForTid(cap, tidSelector, symbolRegex, moduleFilter, topN);

        string tempRegenPath = null;
        string regenNote = null;
        JsonDocument doc = null;
        try
        {
            if (!regenerate)
                doc = cap.ReadJson("etw_butterfly.json");

            bool isEmpty = doc == null || (doc.RootElement.TryGetProperty("total_main_samples", out var tms) && tms.ValueKind == JsonValueKind.Number && tms.TryGetDouble(out double tv) && tv <= 0.0);
            if ((regenerate || isEmpty) && cap.FileExists("trace.etl"))
            {
                doc?.Dispose();
                doc = null;
                string etlPath = cap.MaterializeFileToDisk("trace.etl");
                if (!string.IsNullOrEmpty(etlPath) && File.Exists(etlPath))
                {
                    var (_, _, mainTid, _) = ReadEtwAlignment(cap);
                    int pid = ReadCapturePid(cap);
                    var frames = cap.ReadFrames();
                    double durSec = frames.Count >= 2 ? Math.Max(0.0, frames[frames.Count - 1].TimeS - frames[0].TimeS) : 0.0;
                    string outPath = !string.IsNullOrEmpty(cap.DirectoryPath)
                        ? Path.Combine(cap.DirectoryPath, "etw_butterfly.json")
                        : (tempRegenPath = Path.Combine(Path.GetTempPath(), $"odt_bf_{Guid.NewGuid():N}.json"));
                    if (GenerateEtwButterflyJson(etlPath, outPath, pid, mainTid, durSec, liveJitResolver: null, out regenNote)
                        && File.Exists(outPath))
                    {
                        doc = JsonDocument.Parse(File.ReadAllText(outPath, Encoding.UTF8));
                    }
                }
            }

            if (doc == null)
                return $"No etw_butterfly.json found in '{cap.CaptureId}'{(regenNote != null ? $" ({regenNote})" : string.Empty)}.\n";

            var sb = new StringBuilder(2048);
            sb.Append("# ETW Butterfly: `").Append(cap.CaptureId).Append("`\n\n");
            if (!string.IsNullOrEmpty(regenNote))
                sb.Append("_Regenerated offline from `trace.etl`: ").Append(regenNote).Append("_\n\n");

            var r = doc.RootElement;
            var symRx = !string.IsNullOrEmpty(symbolRegex) ? new Regex(symbolRegex, RegexOptions.IgnoreCase | RegexOptions.Compiled, UserRegexTimeout) : null;

            if (symRx == null && string.IsNullOrEmpty(moduleFilter)
                && r.TryGetProperty("threads", out var thArr) && thArr.ValueKind == JsonValueKind.Array && thArr.GetArrayLength() > 0)
            {
                int frameCount = cap.ReadFrames().Count;
                RenderThreadCpuTable(sb, thArr, Math.Min(topN, 15), frameCount);
            }

            // Safely support BOTH list and dict schemas for modules_excl / modules_incl!
            if (!string.IsNullOrEmpty(moduleFilter) || (symRx == null && !callers && !callees))
            {
                RenderModuleTable(sb, r, "modules_excl", "Exclusive by Module", moduleFilter, topN);
                RenderModuleTable(sb, r, "modules_incl", "Inclusive by Module", moduleFilter, topN);
            }

            if (r.TryGetProperty("top_exclusive", out var topExcl) && topExcl.ValueKind == JsonValueKind.Array && topExcl.GetArrayLength() > 0)
                RenderSymbolList(sb, topExcl, "Top Exclusive Hotspots (All Modules)", symRx, moduleFilter, false, false, topN);

            if (r.TryGetProperty("top_inclusive", out var topIncl) && topIncl.ValueKind == JsonValueKind.Array)
                RenderSymbolList(sb, topIncl, "Top Inclusive Symbols", symRx, moduleFilter, callers, callees, topN);
            else if (r.TryGetProperty("symbols", out var syms) && syms.ValueKind == JsonValueKind.Array)
                RenderSymbolList(sb, syms, "Symbols", symRx, moduleFilter, callers, callees, topN);

            if (r.TryGetProperty("top_jit_exclusive", out var topJit) && topJit.ValueKind == JsonValueKind.Array && topJit.GetArrayLength() > 0)
                RenderSymbolList(sb, topJit, "Top IL2CPP / JIT & Native Cave Hotspots (Exclusive)", symRx, moduleFilter, false, false, topN);

            return sb.ToString();
        }
        finally
        {
            doc?.Dispose();
            if (!string.IsNullOrEmpty(tempRegenPath))
            {
                try { File.Delete(tempRegenPath); } catch { }
            }
        }
    }

    internal sealed class MultiThreadSampledProfileResult
    {
        public int TotalSamples { get; set; }
        public Dictionary<int, int> PerTidSamples { get; } = new();
        public Dictionary<int, string> PerTidStartModule { get; } = new();
        public Dictionary<string, int> ModuleCounts { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<(string Mod, string Sym), int> SymbolCounts { get; } = new();
        public Dictionary<(string Mod, string Sym), HashSet<int>> SymbolTids { get; } = new();
    }

    internal static bool TryParseProcessPidField(string procField, out string procName, out int pid)
    {
        procName = string.Empty;
        pid = 0;
        if (string.IsNullOrWhiteSpace(procField)) return false;
        string s = procField.Trim();
        int openParen = s.LastIndexOf('(');
        int closeParen = s.LastIndexOf(')');
        if (openParen > 0 && closeParen > openParen)
        {
            procName = s.Substring(0, openParen).Trim();
            return int.TryParse(s.Substring(openParen + 1, closeParen - openParen - 1).Trim(),
                NumberStyles.Integer, CultureInfo.InvariantCulture, out pid);
        }
        procName = s;
        return false;
    }

    internal static void FeedSampledProfileLine(
        string line,
        MultiThreadSampledProfileResult result,
        Func<int, string, int, bool> includePredicate,
        ulong upBase,
        ulong upEnd,
        ulong gaBase,
        ulong gaEnd,
        List<(ulong Start, ulong End, string Name)> caves,
        bool trackPerSymbolThreads)
    {
        if (string.IsNullOrEmpty(line)) return;
        ReadOnlySpan<char> trimmed = line.AsSpan().TrimStart();
        if (!trimmed.StartsWith("SampledProfile,", StringComparison.Ordinal)) return;
        string[] cols = trimmed.ToString().Split(',');
        // 0:SampledProfile, 1:TimeStamp, 2:Process Name (PID), 3:ThreadID, 4:PrgrmCtr, 5:CPU, 6:ThreadStartImage!Function, 7:Image!Function, 8:Count
        if (cols.Length < 8) return;
        if (!int.TryParse(cols[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int tid) || tid <= 0) return;
        TryParseProcessPidField(cols[2], out string procName, out int rowPid);
        if (!includePredicate(tid, procName, rowPid)) return;
        if (!TryParseHexU64(cols[4].Trim(), out ulong ip)) return;

        int weight = (cols.Length >= 9 && int.TryParse(cols[8].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) && w > 0) ? w : 1;
        result.TotalSamples += weight;
        result.PerTidSamples[tid] = result.PerTidSamples.TryGetValue(tid, out int tc) ? tc + weight : weight;

        if (!result.PerTidStartModule.ContainsKey(tid))
        {
            string startImg = cols[6].Trim();
            int sbang = startImg.IndexOf('!');
            string startMod = (sbang > 0 ? startImg.Substring(0, sbang) : startImg).Trim().Trim('"');
            if (!string.IsNullOrEmpty(startMod) && !startMod.Equals("Unknown", StringComparison.OrdinalIgnoreCase) && !startMod.Equals("***unknown***", StringComparison.OrdinalIgnoreCase))
                result.PerTidStartModule[tid] = startMod;
        }

        string imgFunc = cols[7].Trim();
        string mod = null;
        string sym = null;

        if (caves != null)
        {
            for (int i = 0; i < caves.Count; i++)
            {
                if (ip >= caves[i].Start && ip < caves[i].End)
                {
                    mod = "NativeCaves";
                    sym = caves[i].Name;
                    break;
                }
            }
        }

        if (mod == null)
        {
            if (upBase != 0 && ip >= upBase && ip < upEnd)
            {
                ulong rvaBucket = (ip - upBase) & ~0xFFUL;
                mod = "UnityPlayer.dll";
                sym = $"0x{rvaBucket:X7}";
            }
            else if (gaBase != 0 && ip >= gaBase && ip < gaEnd)
            {
                ulong rva = ip - gaBase;
                mod = "GameAssembly.dll";
                sym = CrashSymbolizer.TryResolveOfflineIl2CppRva(rva, null, out string resolved, out _) && !string.IsNullOrEmpty(resolved)
                    ? resolved
                    : $"0x{rva & ~0xFFUL:X7}";
            }
            else
            {
                int bang = imgFunc.IndexOf('!');
                mod = (bang > 0 ? imgFunc.Substring(0, bang) : imgFunc).Trim().Trim('"');
                if (string.IsNullOrEmpty(mod) || mod.Equals("Unknown", StringComparison.OrdinalIgnoreCase) || mod == "***unknown***")
                    mod = ip >= 0xFFFF000000000000UL ? "Kernel" : "***unknown***";
                string fn = bang > 0 && bang + 1 < imgFunc.Length ? imgFunc.Substring(bang + 1).Trim().Trim('"') : "";
                sym = (!string.IsNullOrEmpty(fn) && fn != "***unknown***" && !fn.Equals("Unknown", StringComparison.OrdinalIgnoreCase))
                    ? fn
                    : $"0x{ip & ~0xFFFUL:X}";
            }
        }

        result.ModuleCounts[mod] = result.ModuleCounts.TryGetValue(mod, out int mc) ? mc + weight : weight;
        var key = (mod, sym);
        result.SymbolCounts[key] = result.SymbolCounts.TryGetValue(key, out int sc) ? sc + weight : weight;
        if (trackPerSymbolThreads)
        {
            if (!result.SymbolTids.TryGetValue(key, out var set))
            {
                set = new HashSet<int>();
                result.SymbolTids[key] = set;
            }
            set.Add(tid);
        }
    }

    internal static MultiThreadSampledProfileResult AggregateSampledProfileLines(
        IEnumerable<string> lines,
        Func<int, string, int, bool> includePredicate,
        ulong upBase,
        ulong upEnd,
        ulong gaBase,
        ulong gaEnd,
        List<(ulong Start, ulong End, string Name)> caves,
        bool trackPerSymbolThreads)
    {
        var result = new MultiThreadSampledProfileResult();
        foreach (string line in lines)
            FeedSampledProfileLine(line, result, includePredicate, upBase, upEnd, gaBase, gaEnd, caves, trackPerSymbolThreads);
        return result;
    }

    internal static string RenderMultiThreadProfileMarkdown(
        string captureId,
        string tidLabel,
        bool isMultiThread,
        int frameCountRaw,
        int mainTid,
        int renderTid,
        List<EtwThreadCpuEntry> allProcessThreads,
        HashSet<int> selectedTidsForCpu,
        MultiThreadSampledProfileResult agg,
        string symbolRegex,
        string moduleFilter,
        int topN)
    {
        int frameCount = Math.Max(1, frameCountRaw);
        var cpuByTid = new Dictionary<int, EtwThreadCpuEntry>();
        double totalProcCpuMs = 0.0;
        if (allProcessThreads != null)
        {
            foreach (var th in allProcessThreads)
            {
                cpuByTid[th.Tid] = th;
                totalProcCpuMs += th.CpuMs;
            }
        }

        double selectedCpuMs = 0.0;
        if (selectedTidsForCpu != null)
        {
            foreach (int tid in selectedTidsForCpu)
            {
                if (cpuByTid.TryGetValue(tid, out var th))
                    selectedCpuMs += th.CpuMs;
            }
        }
        else
        {
            foreach (int tid in agg.PerTidSamples.Keys)
            {
                if (cpuByTid.TryGetValue(tid, out var th))
                    selectedCpuMs += th.CpuMs;
            }
        }

        var sb = new StringBuilder(3072);
        sb.Append($"# ETW Thread Profile: `{captureId}` - {tidLabel}\n\n");
        if (isMultiThread)
        {
            int activeThreads = Math.Max(agg.PerTidSamples.Count, selectedTidsForCpu?.Count ?? 0);
            sb.Append($"- **Active Threads**: `{activeThreads}` | **Frames**: `{frameCountRaw:N0}` | **Total Samples**: `{agg.TotalSamples:N0}` (`{(double)agg.TotalSamples / frameCount:F3}/fr`)\n");
            if (totalProcCpuMs > 0)
            {
                double selPct = selectedCpuMs * 100.0 / totalProcCpuMs;
                sb.Append($"- **Selected CSwitch CPU**: `{selectedCpuMs:F1} ms` (`{selectedCpuMs / frameCount:F3} ms/fr`, `{selPct:F1}%` of process) | **Total Process CPU**: `{totalProcCpuMs:F1} ms` (`{totalProcCpuMs / frameCount:F3} ms/fr`)\n");
            }
            sb.Append('\n');
        }
        else
        {
            sb.Append($"- **Total Samples**: `{agg.TotalSamples:N0}` | **Frames**: `{frameCountRaw:N0}` | **Samples/frame**: `{(double)agg.TotalSamples / frameCount:F3}`");
            if (selectedCpuMs > 0)
                sb.Append($" | **CSwitch CPU**: `{selectedCpuMs:F1} ms` (`{selectedCpuMs / frameCount:F3} ms/fr`)");
            sb.Append("\n\n");
        }

        if (agg.TotalSamples == 0)
        {
            sb.Append("_No SampledProfile events found for the selected thread(s) in trace.etl._\n");
            return sb.ToString();
        }

        if (isMultiThread)
        {
            var allTids = new HashSet<int>(agg.PerTidSamples.Keys);
            if (selectedTidsForCpu != null)
            {
                foreach (int t in selectedTidsForCpu)
                    if (cpuByTid.TryGetValue(t, out var ce) && ce.CpuMs >= 1.0)
                        allTids.Add(t);
            }

            var threadRows = allTids.Select(tid =>
            {
                cpuByTid.TryGetValue(tid, out var csw);
                agg.PerTidSamples.TryGetValue(tid, out int smp);
                agg.PerTidStartModule.TryGetValue(tid, out string startMod);
                string role = tid == mainTid ? "MainThread"
                    : tid == renderTid ? "RenderThread"
                    : (!string.IsNullOrEmpty(startMod) ? $"Worker ({startMod})" : "Worker");
                return (Tid: tid, Role: role, CpuMs: csw?.CpuMs ?? 0.0, Pct: csw?.PctOfProcess ?? 0.0, Samples: smp);
            })
            .OrderByDescending(x => x.CpuMs > 0 ? x.CpuMs : x.Samples)
            .ToList();

            int threadLimit = Math.Max(topN, 16);
            sb.Append("## Per-Thread CPU & Sample Breakdown\n\n| TID | Role | CSwitch CPU ms | ms/fr | % Process | Samples | Samples/fr |\n|---:|---|---:|---:|---:|---:|---:|\n");
            foreach (var r in threadRows.Take(threadLimit))
            {
                sb.Append($"| {r.Tid} | {r.Role} | {r.CpuMs:F1} | {r.CpuMs / frameCount:F3} | {r.Pct:F1}% | {r.Samples:N0} | {(double)r.Samples / frameCount:F3} |\n");
            }
            double sumCpu = threadRows.Sum(x => x.CpuMs);
            double sumPct = totalProcCpuMs > 0 ? sumCpu * 100.0 / totalProcCpuMs : 0.0;
            sb.Append($"| **Total ({threadRows.Count} threads)** | | **{sumCpu:F1}** | **{sumCpu / frameCount:F3}** | **{sumPct:F1}%** | **{agg.TotalSamples:N0}** | **{(double)agg.TotalSamples / frameCount:F3}** |\n\n");
        }

        var symRx = !string.IsNullOrEmpty(symbolRegex) ? new Regex(symbolRegex, RegexOptions.IgnoreCase | RegexOptions.Compiled, UserRegexTimeout) : null;
        string pctColHeader = isMultiThread ? "% Selected" : "% Thread";

        sb.Append($"## Exclusive by Module\n\n| Module | Samples | Samples/fr | {pctColHeader} |\n|---|---:|---:|---:|\n");
        int modsShown = 0;
        int modLimit = Math.Max(topN, 20);
        foreach (var kv in agg.ModuleCounts.OrderByDescending(x => x.Value))
        {
            if (!string.IsNullOrEmpty(moduleFilter) && kv.Key.IndexOf(moduleFilter, StringComparison.OrdinalIgnoreCase) < 0) continue;
            sb.Append($"| `{kv.Key}` | {kv.Value:N0} | {(double)kv.Value / frameCount:F3} | {kv.Value * 100.0 / agg.TotalSamples:F2}% |\n");
            if (++modsShown >= modLimit) break;
        }

        if (isMultiThread)
            sb.Append($"\n## Top Exclusive Hotspots (256B RVA Buckets / Caves / IL2CPP)\n\n| Module!Symbol | Samples | Samples/fr | {pctColHeader} | Threads |\n|---|---:|---:|---:|---:|\n");
        else
            sb.Append($"\n## Top Exclusive Hotspots (256B RVA Buckets / Caves / IL2CPP)\n\n| Module!Symbol | Samples | Samples/fr | {pctColHeader} |\n|---|---:|---:|---:|\n");

        int shown = 0;
        foreach (var kv in agg.SymbolCounts.OrderByDescending(x => x.Value))
        {
            if (!string.IsNullOrEmpty(moduleFilter) && kv.Key.Mod.IndexOf(moduleFilter, StringComparison.OrdinalIgnoreCase) < 0) continue;
            string full = $"{kv.Key.Mod}!{kv.Key.Sym}";
            if (symRx != null && !symRx.IsMatch(full)) continue;
            if (isMultiThread)
            {
                int tCount = agg.SymbolTids.TryGetValue(kv.Key, out var tset) ? tset.Count : 0;
                sb.Append($"| `{full}` | {kv.Value:N0} | {(double)kv.Value / frameCount:F3} | {kv.Value * 100.0 / agg.TotalSamples:F2}% | {tCount} |\n");
            }
            else
            {
                sb.Append($"| `{full}` | {kv.Value:N0} | {(double)kv.Value / frameCount:F3} | {kv.Value * 100.0 / agg.TotalSamples:F2}% |\n");
            }
            if (++shown >= topN) break;
        }
        return sb.ToString();
    }

    private static string QueryButterflyForTid(CaptureHandle cap, string tidSelector, string symbolRegex, string moduleFilter, int topN)
    {
        string xperf = HostPaths.FindXperfExe();
        if (string.IsNullOrEmpty(xperf))
            return $"Cannot query --tid '{tidSelector}' for '{cap.CaptureId}': xperf.exe not found.\n";
        if (!cap.FileExists("trace.etl"))
            return $"Cannot query --tid '{tidSelector}' for '{cap.CaptureId}': capture has no trace.etl.\n";

        string etlPath = cap.MaterializeFileToDisk("trace.etl");
        if (string.IsNullOrEmpty(etlPath) || !File.Exists(etlPath))
            return $"Cannot query --tid '{tidSelector}' for '{cap.CaptureId}': failed to materialize trace.etl.\n";

        var (_, _, mainTid, renderTid) = ReadEtwAlignment(cap);
        int pid = ReadCapturePid(cap);
        var allProcessThreads = QueryEtwThreadCpu(etlPath, pid > 0 ? pid : null, out _);
        if (pid <= 0 && allProcessThreads.Count > 0) pid = allProcessThreads[0].Pid;
        if (mainTid <= 0 && allProcessThreads.Count > 0) mainTid = allProcessThreads[0].Tid;

        // Resolve RenderThread TID if not recorded in alignment/status (needed for 'render' and 'workers')
        if (renderTid <= 0)
        {
            using var bfDoc = cap.ReadJson("etw_butterfly.json");
            if (bfDoc != null && bfDoc.RootElement.TryGetProperty("threads", out var thArr) && thArr.ValueKind == JsonValueKind.Array)
            {
                double bestCpu = -1;
                foreach (var item in thArr.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    int tid = item.TryGetProperty("tid", out var tp) && tp.TryGetInt32(out int tv) ? tv : 0;
                    string role = item.TryGetProperty("role", out var rp) ? (rp.GetString() ?? "") : "";
                    double cpu = TryReadNum(item, "cpu_ms", "total_ms");
                    if (tid <= 0 || tid == mainTid || role.Equals("MainThread", StringComparison.OrdinalIgnoreCase)) continue;
                    if (role.Contains("Render", StringComparison.OrdinalIgnoreCase)) { renderTid = tid; break; }
                    if (cpu > bestCpu) { bestCpu = cpu; renderTid = tid; }
                }
            }
            if (renderTid <= 0)
            {
                var cand = allProcessThreads.FirstOrDefault(t => t.Tid != mainTid);
                if (cand != null) renderTid = cand.Tid;
            }
        }

        bool isAll = tidSelector.Equals("all", StringComparison.OrdinalIgnoreCase);
        bool isWorkers = tidSelector.Equals("workers", StringComparison.OrdinalIgnoreCase);
        bool isRender = tidSelector.Equals("render", StringComparison.OrdinalIgnoreCase);
        var explicitTids = new HashSet<int>();
        string tidLabel;
        bool isMultiThread;

        if (isAll)
        {
            tidLabel = pid > 0 ? $"All Process Threads (PID {pid})" : "All Process Threads";
            isMultiThread = true;
        }
        else if (isWorkers)
        {
            tidLabel = $"All Worker Threads (excl. MainThread {mainTid} & RenderThread {renderTid})";
            isMultiThread = true;
        }
        else if (isRender)
        {
            if (renderTid <= 0)
                return $"Could not resolve thread '{tidSelector}' in '{cap.CaptureId}'.\n";
            explicitTids.Add(renderTid);
            tidLabel = $"RenderThread (TID {renderTid})";
            isMultiThread = false;
        }
        else
        {
            string[] parts = tidSelector.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0)
                return $"Invalid --tid '{tidSelector}'. Expected 'main', 'render', 'workers', 'all', or positive numeric TID(s).\n";
            foreach (string p in parts)
            {
                if (!int.TryParse(p, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedTid) || parsedTid <= 0)
                    return $"Invalid --tid '{tidSelector}'. Expected 'main', 'render', 'workers', 'all', or positive numeric TID(s).\n";
                explicitTids.Add(parsedTid);
            }
            isMultiThread = explicitTids.Count > 1;
            tidLabel = isMultiThread
                ? $"Selected Threads ({string.Join(", ", explicitTids.OrderBy(x => x))})"
                : $"TID {explicitTids.First()}";
        }

        var pidTids = new HashSet<int>(allProcessThreads.Select(t => t.Tid));
        HashSet<int> selectedTidsForCpu = null;
        Func<int, string, int, bool> includePredicate;

        if (isAll)
        {
            selectedTidsForCpu = new HashSet<int>(pidTids);
            includePredicate = (tid, procName, rowPid) =>
                (pid > 0 && rowPid == pid)
                || pidTids.Contains(tid)
                || (pid <= 0 && procName.StartsWith("EscapeFromTarkov", StringComparison.OrdinalIgnoreCase));
        }
        else if (isWorkers)
        {
            selectedTidsForCpu = new HashSet<int>(pidTids.Where(t => t != mainTid && t != renderTid));
            includePredicate = (tid, procName, rowPid) =>
                tid != mainTid && tid != renderTid && (
                    (pid > 0 && rowPid == pid)
                    || pidTids.Contains(tid)
                    || (pid <= 0 && procName.StartsWith("EscapeFromTarkov", StringComparison.OrdinalIgnoreCase)));
        }
        else
        {
            selectedTidsForCpu = explicitTids;
            includePredicate = (tid, _, _) => explicitTids.Contains(tid);
        }

        // Load registered NativeCaves + UnityPlayer/GameAssembly module bases from capture snapshots.
        // Prefer standalone snapshots/il2cpp.json -> symbol_resolver first (works without EngineFixes),
        // then supplement with snapshots/enginefixes.json if present.
        ulong upBase = 0, upEnd = 0, gaBase = 0, gaEnd = 0;
        var caves = new List<(ulong Start, ulong End, string Name)>();
        try
        {
            using var ilDoc = cap.ReadJson("snapshots/il2cpp.json");
            if (ilDoc != null)
            {
                var root = ilDoc.RootElement;
                JsonElement sr = root.TryGetProperty("symbol_resolver", out var srObj) && srObj.ValueKind == JsonValueKind.Object
                    ? srObj
                    : root;

                if (sr.TryGetProperty("unity_player_base", out var upb) && upb.ValueKind == JsonValueKind.String &&
                    TryParseHexU64(upb.GetString(), out ulong ub) && ub != 0)
                {
                    upBase = ub;
                    ulong sz = sr.TryGetProperty("unity_player_size_bytes", out var us) && us.TryGetUInt64(out ulong sv) && sv > 0 ? sv : 0x2400000UL;
                    upEnd = ub + sz;
                }
                if (sr.TryGetProperty("game_assembly_base", out var gab) && gab.ValueKind == JsonValueKind.String &&
                    TryParseHexU64(gab.GetString(), out ulong gb) && gb != 0)
                {
                    gaBase = gb;
                    ulong sz = sr.TryGetProperty("game_assembly_size_bytes", out var gs) && gs.TryGetUInt64(out ulong sv) && sv > 0 ? sv : 0x8000000UL;
                    gaEnd = gb + sz;
                }
                JsonElement rc = default;
                bool hasRc = (sr.TryGetProperty("registered_caves", out rc) && rc.ValueKind == JsonValueKind.Array)
                    || (root.TryGetProperty("registered_caves", out rc) && rc.ValueKind == JsonValueKind.Array);
                if (hasRc)
                {
                    foreach (var c in rc.EnumerateArray())
                    {
                        if (c.TryGetProperty("start_hex", out var sh) && c.TryGetProperty("end_hex", out var eh) &&
                            TryParseHexU64(sh.GetString(), out ulong s) && TryParseHexU64(eh.GetString(), out ulong e) && e > s)
                        {
                            string cn = c.TryGetProperty("name", out var np) ? (np.GetString() ?? "cave") : "cave";
                            if (!caves.Any(x => x.Start == s)) caves.Add((s, e, cn));
                        }
                    }
                }
            }
        }
        catch { }

        try
        {
            using var efDoc = cap.ReadJson("snapshots/enginefixes.json");
            if (efDoc != null && efDoc.RootElement.TryGetProperty("native", out var nat) && nat.ValueKind == JsonValueKind.Object)
            {
                if (nat.TryGetProperty("modules", out var mods) && mods.ValueKind == JsonValueKind.Object)
                {
                    if (upBase == 0 && mods.TryGetProperty("UnityPlayer.dll", out var up) && up.TryGetProperty("base", out var ub) &&
                        TryParseHexU64(ub.GetString(), out ulong b))
                    {
                        upBase = b;
                        ulong sz = up.TryGetProperty("size_of_image", out var us) && us.TryGetUInt64(out ulong sv) ? sv : 0x2400000UL;
                        upEnd = b + sz;
                    }
                    if (gaBase == 0 && mods.TryGetProperty("GameAssembly.dll", out var ga) && ga.TryGetProperty("base", out var gb) &&
                        TryParseHexU64(gb.GetString(), out ulong b2))
                    {
                        gaBase = b2;
                        ulong sz2 = ga.TryGetProperty("size_of_image", out var gs) && gs.TryGetUInt64(out ulong sv2) ? sv2 : 0x8000000UL;
                        gaEnd = b2 + sz2;
                    }
                }
                if (nat.TryGetProperty("patches", out var patches) && patches.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in patches.EnumerateArray())
                    {
                        if (p.TryGetProperty("cave", out var cp) && cp.ValueKind == JsonValueKind.String &&
                            TryParseHexU64(cp.GetString(), out ulong cAddr) && cAddr != 0)
                        {
                            string cn = (p.TryGetProperty("cave_name", out var cnp) && cnp.ValueKind == JsonValueKind.String ? cnp.GetString() : null)
                                ?? (p.TryGetProperty("id", out var idp) ? idp.GetString() : "cave");
                            if (!caves.Any(x => cAddr >= x.Start && cAddr < x.End))
                                caves.Add((cAddr, cAddr + 0x10000UL, cn));
                        }
                    }
                }
            }
        }
        catch { }

        var frames = cap.ReadFrames();
        var agg = new MultiThreadSampledProfileResult();
        string args = $"-quiet -tle -i \"{etlPath}\" -a dumper -provider {KernelPerfInfoProviderGuid}";
        RunProcessStreamingUtf8Safe(xperf, args, line =>
            FeedSampledProfileLine(line, agg, includePredicate, upBase, upEnd, gaBase, gaEnd, caves, isMultiThread));

        return RenderMultiThreadProfileMarkdown(
            cap.CaptureId,
            tidLabel,
            isMultiThread,
            frames.Count,
            mainTid,
            renderTid,
            allProcessThreads,
            selectedTidsForCpu,
            agg,
            symbolRegex,
            moduleFilter,
            topN);
    }

    private static bool TryParseHexU64(string raw, out ulong val)
    {
        val = 0;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s.Substring(2);
        return ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out val);
    }

    private static void RenderThreadCpuTable(StringBuilder sb, JsonElement arr, int topN, int frameCount = 0)
    {
        var rows = new List<(int Tid, string Role, double CpuMs, double Pct)>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            int tid = item.TryGetProperty("tid", out var tp) && tp.ValueKind == JsonValueKind.Number && tp.TryGetInt32(out int tv) ? tv : 0;
            string role = item.TryGetProperty("role", out var rp) ? (rp.GetString() ?? "Worker") : "Worker";
            double cpuMs = TryReadNum(item, "cpu_ms", "total_ms");
            double pct = TryReadNum(item, "pct_of_process", "pct");
            rows.Add((tid, role, cpuMs, pct));
        }
        if (rows.Count == 0) return;

        var top = rows.OrderByDescending(x => x.CpuMs).Take(topN).ToList();
        double sumMs = top.Sum(x => x.CpuMs);
        double sumPct = top.Sum(x => x.Pct);
        if (frameCount > 0)
        {
            sb.Append("## Top Process Threads (CSwitch CPU)\n\n| TID | Role | CPU ms | ms/fr | % Process |\n|---:|---|---:|---:|---:|\n");
            foreach (var row in top)
                sb.Append("| ").Append(row.Tid).Append(" | ").Append(row.Role).Append(" | ")
                  .Append(row.CpuMs.ToString("F1")).Append(" | ").Append((row.CpuMs / frameCount).ToString("F3"))
                  .Append(" | ").Append(row.Pct.ToString("F1")).Append("% |\n");
            sb.Append("| **Total (top ").Append(top.Count).Append(")** | | **").Append(sumMs.ToString("F1"))
              .Append("** | **").Append((sumMs / frameCount).ToString("F3")).Append("** | **")
              .Append(sumPct.ToString("F1")).Append("%** |\n\n");
        }
        else
        {
            sb.Append("## Top Process Threads (CSwitch CPU)\n\n| TID | Role | CPU ms | % Process |\n|---:|---|---:|---:|\n");
            foreach (var row in top)
                sb.Append("| ").Append(row.Tid).Append(" | ").Append(row.Role).Append(" | ")
                  .Append(row.CpuMs.ToString("F1")).Append(" | ").Append(row.Pct.ToString("F1")).Append("% |\n");
            sb.Append("| **Total (top ").Append(top.Count).Append(")** | | **").Append(sumMs.ToString("F1"))
              .Append("** | **").Append(sumPct.ToString("F1")).Append("%** |\n\n");
        }
    }

    private static void RenderModuleTable(StringBuilder sb, JsonElement root, string prop, string title, string modFilter, int topN)
    {
        if (!root.TryGetProperty(prop, out var el)) return;
        var rows = new List<(string Mod, double Samples, double Pct)>();
        if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string m = item.TryGetProperty("module", out var mp) ? mp.GetString() : (item.TryGetProperty("name", out var np) ? np.GetString() : "?");
                double s = TryReadNum(item, "samples", "excl_hits", "incl_hits", "hits");
                double pct = TryReadNum(item, "pct", "excl_pct", "incl_pct");
                rows.Add((m ?? "?", s, pct));
            }
        }
        else if (el.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in el.EnumerateObject())
            {
                double s = p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetDouble(out double sd) ? sd : 0;
                rows.Add((p.Name, s, 0));
            }
        }

        if (!string.IsNullOrEmpty(modFilter))
            rows = rows.Where(x => x.Mod.IndexOf(modFilter, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
        if (rows.Count == 0) return;

        sb.Append("## ").Append(title).Append("\n\n| Module | Samples | % |\n|---|---:|---:|\n");
        foreach (var row in rows.OrderByDescending(x => x.Samples).Take(topN))
            sb.Append("| `").Append(row.Mod).Append("` | ").Append(row.Samples.ToString("F0")).Append(" | ").Append(row.Pct.ToString("F1")).Append("% |\n");
        sb.Append('\n');
    }

    private static double TryReadNum(JsonElement obj, params string[] keys)
    {
        foreach (string k in keys)
            if (obj.TryGetProperty(k, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double v))
                return v;
        return 0;
    }

    private static string FormatButterflyNeighbor(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.String) return el.GetString() ?? string.Empty;
        if (el.ValueKind == JsonValueKind.Object)
        {
            string nm = el.TryGetProperty("name", out var np) ? np.GetString()
                : (el.TryGetProperty("symbol", out var sp) ? sp.GetString() : null);
            double hits = TryReadNum(el, "hits", "samples", "count", "uni_hits");
            double pct = TryReadNum(el, "pct");
            if (!string.IsNullOrEmpty(nm))
                return pct > 0 ? $"{nm} ({hits:F0}, {pct:F1}%)" : (hits > 0 ? $"{nm} ({hits:F0})" : nm);
        }
        return el.ToString();
    }

    private static void RenderSymbolList(StringBuilder sb, JsonElement arr, string title, Regex symRx, string modFilter, bool showCallers, bool showCallees, int topN)
    {
        var hits = new List<JsonElement>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            string rawName = item.TryGetProperty("name", out var np) ? np.GetString() : null;
            string sym = item.TryGetProperty("symbol", out var sp) ? sp.GetString() : string.Empty;
            string mod = item.TryGetProperty("module", out var mp) ? mp.GetString() : string.Empty;
            if (string.IsNullOrEmpty(sym) && !string.IsNullOrEmpty(rawName))
            {
                int bang = rawName.IndexOf('!');
                if (bang > 0) { mod = rawName.Substring(0, bang); sym = rawName.Substring(bang + 1); }
                else sym = rawName;
            }
            string full = !string.IsNullOrEmpty(mod) ? $"{mod}!{sym}" : sym;
            if (symRx != null && !symRx.IsMatch(full ?? "")) continue;
            if (!string.IsNullOrEmpty(modFilter) && (full ?? "").IndexOf(modFilter, StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            hits.Add(item);
            if (hits.Count >= topN) break;
        }
        if (hits.Count == 0) return;

        sb.Append("## ").Append(title).Append("\n\n");
        foreach (var h in hits)
        {
            string rawName = h.TryGetProperty("name", out var np) ? np.GetString() : null;
            string sym = h.TryGetProperty("symbol", out var sp) ? sp.GetString() : null;
            string mod = h.TryGetProperty("module", out var mp) ? mp.GetString() : null;
            string display = !string.IsNullOrEmpty(mod) && !string.IsNullOrEmpty(sym)
                ? $"{mod}!{sym}"
                : (!string.IsNullOrEmpty(rawName) ? rawName : (sym ?? "?"));
            double samples = TryReadNum(h, "inclusive", "samples", "incl_hits", "uni_hits", "excl_hits");
            if (h.TryGetProperty("uni_hits", out var uh) && h.TryGetProperty("multi_hits", out var mh)
                && uh.ValueKind == JsonValueKind.Number && mh.ValueKind == JsonValueKind.Number
                && uh.TryGetDouble(out double u) && mh.TryGetDouble(out double m2))
                samples = u + m2;
            double pct = TryReadNum(h, "pct", "incl_pct", "excl_pct");
            sb.Append("- `").Append(display).Append("` (samples=").Append(samples.ToString("F0"));
            if (pct > 0) sb.Append(", ").Append(pct.ToString("F1")).Append('%');
            sb.Append(")\n");

            if (showCallers && h.TryGetProperty("callers", out var cl) && cl.ValueKind == JsonValueKind.Array)
                foreach (var c in cl.EnumerateArray().Take(8))
                    sb.Append("  - caller: `").Append(FormatButterflyNeighbor(c)).Append("`\n");
            if (showCallees && h.TryGetProperty("callees", out var ce) && ce.ValueKind == JsonValueKind.Array)
                foreach (var c in ce.EnumerateArray().Take(8))
                    sb.Append("  - callee: `").Append(FormatButterflyNeighbor(c)).Append("`\n");
        }
        sb.Append('\n');
    }

    /// <summary>
    /// Universal "Explain Frame / Spikes" causal joiner: joins top spike frames with events,
    /// OdtHangWatch native/JIT stacks, on-CPU ETW samples, automatic off-CPU CSwitch fallback,
    /// and correlated PresentMon / ETW pointers.
    /// </summary>
    public static string ExplainSpikes(CaptureHandle cap, int topN = 5, double minMs = 30.0, int? specificFrame = null)
    {
        var frames = cap.ReadFrames();
        if (frames.Count == 0) return $"No frames.csv found in '{cap.CaptureId}'.\n";

        var targets = new List<FrameRow>();
        if (specificFrame.HasValue)
        {
            int idx = frames.FindIndex(f => f.Frame == specificFrame.Value);
            if (idx >= 0) targets.Add(frames[idx]);
        }
        else
        {
            targets = frames.Where(r => r.IsSettle == 0 && r.DtMs >= minMs)
                .OrderByDescending(r => r.DtMs)
                .Take(topN)
                .ToList();
        }

        var sb = new StringBuilder(2048);
        sb.Append("# Causal Spike Breakdown: `").Append(cap.CaptureId).Append("`\n\n");
        if (targets.Count == 0)
        {
            sb.Append($"No frames exceeded {minMs:F1} ms.\n");
            return sb.ToString();
        }

        var events = cap.ReadEvents();
        using var hangsDoc = cap.ReadSnapshot("hangs");
        var etwRows = ReadEtwSamplesLightweight(cap);
        var (offUs, freq, mainTid, _) = ReadEtwAlignment(cap);
        var presentMon = cap.ReadPresentMonSummary();
        string etlPath = !cap.IsZip && !string.IsNullOrEmpty(cap.DirectoryPath) ? Path.Combine(cap.DirectoryPath, "trace.etl") : null;
        bool hasEtl = !string.IsNullOrEmpty(etlPath) && File.Exists(etlPath);

        sb.Append("| Frame | t (s) | dt ms | Update | PreLate | PostLate | PW | Draws | Bots | Phys | GC | Cause |\n");
        sb.Append("|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|\n");
        foreach (var r in targets)
        {
            string hint = r.GcGen0Delta > 0 ? "GC"
                : (r.StagePresentWaitMs > r.DtMs * 0.5 ? "PresentWait"
                : (r.StagePostlateMs > r.DtMs * 0.5 ? "PostLate"
                : (r.StageUpdateMs > r.DtMs * 0.5 ? "Update"
                : (r.StagePrelateMs > r.DtMs * 0.5 ? "PreLate" : "Mixed"))));
            sb.Append($"| {r.Frame} | {r.TimeS:F2} | **{r.DtMs:F2}** | {r.StageUpdateMs:F1} | {r.StagePrelateMs:F1} | {r.StagePostlateMs:F1} | {r.StagePresentWaitMs:F1} | {r.DrawCalls} | {r.BotsAlive} | {r.PhysicsBodies} | {r.GcGen0Delta} | {hint} |\n");
        }
        sb.Append('\n');

        foreach (var r in targets)
        {
            sb.Append($"## Frame `{r.Frame}` (`t={r.TimeS:F2}s`, `dt={r.DtMs:F2} ms`)\n");
            int idx = frames.FindIndex(f => f.Frame == r.Frame);
            long qEnd = r.QpcTicks;
            long qStart = idx > 0 ? frames[idx - 1].QpcTicks : qEnd - (long)(r.DtMs * freq / 1000.0);
            bool hasDetails = false;

            // 1. Concurrent events.jsonl
            var nearEv = events.Where(e => Math.Abs(e.Frame - r.Frame) <= 2 || (e.QpcTicks >= qStart && e.QpcTicks <= qEnd)).Take(6).ToList();
            if (nearEv.Count > 0)
            {
                hasDetails = true;
                sb.Append("- **Concurrent Events**:\n");
                foreach (var ev in nearEv)
                    sb.Append($"  - `F{ev.Frame}` [{ev.Kind}] {ev.Summary}\n");
            }

            // 2. Matching OdtHangWatch native/JIT stack (catches NvCloth/stalls even without WPR!)
            if (hangsDoc != null && hangsDoc.RootElement.TryGetProperty("events", out var hArr) && hArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var he in hArr.EnumerateArray())
                {
                    int hf = he.TryGetProperty("frame", out var fp) && fp.ValueKind == JsonValueKind.Number && fp.TryGetInt32(out int fv) ? fv : -99999;
                    if (Math.Abs(hf - r.Frame) <= 3)
                    {
                        hasDetails = true;
                        string dur = he.TryGetProperty("duration_ms", out var dp) ? dp.ToString() : "?";
                        string ctx = he.TryGetProperty("context", out var cp) ? cp.GetString() : "gameplay";
                        sb.Append($"- **OdtHangWatch Stack** (`{dur} ms`, context=`{ctx}`): ");
                        if (he.TryGetProperty("threads", out var th) && th.ValueKind == JsonValueKind.Array && th.GetArrayLength() > 0)
                        {
                            var firstTh = th[0];
                            if ((firstTh.TryGetProperty("unique_stacks", out var st) || firstTh.TryGetProperty("stacks", out st))
                                && st.ValueKind == JsonValueKind.Array && st.GetArrayLength() > 0)
                            {
                                var framesArr = st[0].TryGetProperty("frames", out var fa) ? fa : default;
                                if (framesArr.ValueKind == JsonValueKind.Array)
                                {
                                    var rawItems = new List<(string Sym, string Mod, string Rva, bool IsJit)>();
                                    foreach (var x in framesArr.EnumerateArray().Take(6))
                                    {
                                        string sym = x.TryGetProperty("symbol", out var sp) ? sp.GetString() : x.ToString();
                                        string mod = x.TryGetProperty("module", out var mp) ? mp.GetString() : null;
                                        string rva = x.TryGetProperty("rva", out var rp) ? rp.GetString() : null;
                                        bool isJit = x.TryGetProperty("is_jit", out var jp) && jp.ValueKind == JsonValueKind.True;
                                        rawItems.Add((sym, mod, rva, isJit));
                                    }
                                    var resolvedMap = CrashSymbolizer.ResolveModuleRvasBatch(
                                        rawItems.Where(i => !i.IsJit && !string.IsNullOrEmpty(i.Mod) && !string.IsNullOrEmpty(i.Rva) && (string.IsNullOrEmpty(i.Sym) || i.Sym.Contains("+0x")))
                                            .Select(i => (i.Mod, i.Rva)));
                                    var syms = rawItems.Select(i =>
                                    {
                                        string key = $"{i.Mod}+{i.Rva}";
                                        string display = resolvedMap.TryGetValue(key, out string rsym) ? rsym : i.Sym;
                                        return $"`{display}`";
                                    });
                                    sb.Append(string.Join(" -> ", syms));
                                }
                            }
                        }
                        sb.Append('\n');
                    }
                }
            }

            // 3. On-CPU ETW samples in [qStart, qEnd]
            int onCpuCount = 0;
            if (etwRows.Count > 0)
            {
                hasDetails = true;
                var inWin = etwRows.Where(x => x.Qpc >= qStart && x.Qpc <= qEnd).ToList();
                onCpuCount = inWin.Count;
                var topSyms = inWin.GroupBy(x => $"{x.Module}!{x.Symbol}")
                    .OrderByDescending(g => g.Count())
                    .Take(5)
                    .Select(g => $"`{g.Key}` ({g.Count()})").ToList();
                sb.Append($"- **On-CPU ETW Samples**: {inWin.Count} sample(s)");
                if (topSyms.Count > 0) sb.Append(" -> ").Append(string.Join(", ", topSyms));
                sb.Append('\n');
            }

            // 4. Automatic off-CPU CSwitch fallback when trace.etl exists and on-CPU coverage < 50% of spike duration
            // (runs for both legacy etw_samples.csv and v2/v3 --wpr captures where etwRows is empty).
            if (hasEtl && offUs != 0 && r.DtMs >= 15.0 && onCpuCount < r.DtMs * 0.5)
            {
                long sUs = Math.Max(0L, (long)((qStart * 1_000_000.0 / freq) - offUs) - 2000);
                long eUs = (long)((qEnd * 1_000_000.0 / freq) - offUs) + 2000;
                var waits = ExtractOffCpuWaits(etlPath, mainTid, sUs, eUs, minGapMs: 4.0, topN: 3);
                if (waits.Count > 0)
                {
                    hasDetails = true;
                    sb.Append("- **Off-CPU Wait / Blocking Process (Auto `CSwitch` Fallback)**:\n");
                    foreach (var w in waits)
                        sb.Append($"  - `{w.DurationMs:F2} ms` `{w.WaitReason}` blocked/woken by `{w.BlockingProcess}` (TID {w.BlockingTid})\n");
                }
            }

            if (!hasDetails)
            {
                string stageNote = DescribeDominantStage(r);
                sb.Append($"- *No concurrent event, error, hang stack, or per-frame ETW sample recorded on frame {r.Frame}*");
                if (!string.IsNullOrEmpty(stageNote)) sb.Append(" (").Append(stageNote).Append(')');
                if (hasEtl)
                    sb.Append($" - run `telem waits {cap.CaptureId} --frame {r.Frame}` (or `--tid main`) to inspect off-CPU ETW waits.");
                else
                    sb.Append('.');
                sb.Append('\n');

                if (presentMon != null && presentMon.Frames > 0)
                {
                    sb.Append($"- **PresentMon Capture Median ({presentMon.Frames} presents)**: Present p50={presentMon.PresentP50Ms:F2} ms ({presentMon.FpsP50:F1} FPS), ")
                      .Append($"CPUBusy={presentMon.CpuBusyP50Ms:F2} ms, CPUWait={presentMon.CpuWaitP50Ms:F2} ms, ")
                      .Append($"GPUBusy={presentMon.GpuBusyP50Ms:F2} ms, GPUWait={presentMon.GpuWaitP50Ms:F2} ms, GPUTime={presentMon.GpuTimeP50Ms:F2} ms");
                    if (!string.IsNullOrEmpty(presentMon.BottleneckHint))
                        sb.Append(" [").Append(presentMon.BottleneckHint).Append(']');
                    sb.Append('\n');
                }
            }

            sb.Append('\n');
        }
        return sb.ToString();
    }

    private static string DescribeDominantStage(FrameRow r)
    {
        var stages = new (string Name, double Ms)[]
        {
            ("PostLate", r.StagePostlateMs),
            ("Update", r.StageUpdateMs),
            ("PreLate", r.StagePrelateMs),
            ("PresentWait", r.StagePresentWaitMs),
            ("Fixed", r.StageFixedMs),
            ("Early", r.StageEarlyMs)
        };
        var best = stages.OrderByDescending(s => s.Ms).FirstOrDefault();
        return best.Ms > 0.0 ? $"dominant stage: {best.Name}={best.Ms:F1} ms" : string.Empty;
    }

    internal static List<string> SplitCsvLine(string line)
    {
        var fields = new List<string>(16);
        var cur = new StringBuilder(line.Length);
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; }
                    else inQuotes = false;
                }
                else cur.Append(c);
            }
            else if (c == '"') inQuotes = true;
            else if (c == ',') { fields.Add(cur.ToString()); cur.Clear(); }
            else cur.Append(c);
        }
        fields.Add(cur.ToString());
        return fields;
    }

    private static List<(long Qpc, string Module, string Symbol)> ReadEtwSamplesLightweight(CaptureHandle cap)
    {
        var list = new List<(long, string, string)>();
        string raw = cap.ReadText("etw_samples.csv", 64L * 1024L * 1024L);
        if (string.IsNullOrWhiteSpace(raw)) return list;
        using var sr = new StringReader(raw);
        string header = sr.ReadLine();
        if (string.IsNullOrWhiteSpace(header)) return list;
        var hdrCols = SplitCsvLine(header);
        var cols = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < hdrCols.Count; i++)
            cols[hdrCols[i].Trim()] = i;
        if (!cols.TryGetValue("qpc_ticks", out int cQpc)) return list;
        int cMod = cols.GetValueOrDefault("module", -1);
        int cSym = cols.GetValueOrDefault("symbol", -1);
        int cNoise = cols.GetValueOrDefault("is_noise", -1);
        int cRole = cols.GetValueOrDefault("thread_role", -1);

        string line;
        while ((line = sr.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var p = SplitCsvLine(line);
            if (cNoise >= 0 && cNoise < p.Count && p[cNoise].Trim() == "1") continue;
            if (cRole >= 0 && cRole < p.Count && !p[cRole].Trim().Equals("Main", StringComparison.OrdinalIgnoreCase)) continue;
            if (cQpc < p.Count && long.TryParse(p[cQpc].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long qpc))
            {
                string m = cMod >= 0 && cMod < p.Count ? p[cMod].Trim() : "?";
                string s = cSym >= 0 && cSym < p.Count ? p[cSym].Trim() : "?";
                list.Add((qpc, m, s));
            }
        }
        return list;
    }

    /// <summary>
    /// Runs DuckDB SQL against capture.duckdb OR automatically registers in-memory `frames`, `events`,
    /// `session_heartbeat`, and `presentmon` views over raw capture files when capture.duckdb does not exist.
    /// </summary>
    public static string RunSql(CaptureHandle cap, string sql, bool showSchema, bool asJson)
    {
        string duckdb = HostPaths.FindDuckDbExe();
        if (string.IsNullOrEmpty(duckdb))
            return "duckdb.exe not found on PATH. Install with 'winget install DuckDB.cli' to use 'telem sql'.\n";

        string dbPath = !cap.IsZip && !string.IsNullOrEmpty(cap.DirectoryPath) ? Path.Combine(cap.DirectoryPath, "capture.duckdb") : null;
        bool hasDb = !string.IsNullOrEmpty(dbPath) && File.Exists(dbPath);

        var script = new StringBuilder();
        if (!hasDb)
        {
            string csvPath = cap.MaterializeFileToDisk("frames.csv");
            if (!string.IsNullOrEmpty(csvPath))
                script.Append("CREATE VIEW frames AS SELECT * FROM read_csv_auto('").Append(csvPath.Replace("'", "''")).Append("');\n");
            string evPath = cap.MaterializeFileToDisk("events.jsonl");
            if (!string.IsNullOrEmpty(evPath) && new FileInfo(evPath).Length > 0)
                script.Append("CREATE VIEW events AS SELECT * FROM read_json_auto('").Append(evPath.Replace("'", "''")).Append("');\n");
            string hbPath = cap.MaterializeFileToDisk("session_heartbeat.csv");
            if (!string.IsNullOrEmpty(hbPath) && new FileInfo(hbPath).Length > 0)
                script.Append("CREATE VIEW session_heartbeat AS SELECT * FROM read_csv_auto('").Append(hbPath.Replace("'", "''")).Append("');\n");
            string pmPath = cap.MaterializeFileToDisk("presentmon.csv") ?? cap.MaterializeFileToDisk("presentmon_norm.csv");
            if (!string.IsNullOrEmpty(pmPath) && new FileInfo(pmPath).Length > 0)
                script.Append("CREATE VIEW presentmon AS SELECT * FROM read_csv_auto('").Append(pmPath.Replace("'", "''")).Append("', delim=',', header=true, nullstr='NA', ignore_errors=true);\n");
        }

        if (showSchema)
        {
            script.Append("SHOW ALL TABLES;\n");
        }
        else
        {
            if (asJson) script.Append(".mode json\n");
            script.Append(sql).Append(";\n");
        }

        string dbArg = hasDb ? $"-readonly \"{dbPath}\"" : ":memory:";
        return RunProcessUtf8Safe(duckdb, dbArg, stdin: script.ToString());
    }

    public static (int ExitCode, string Stderr) RunProcessStreamingUtf8Safe(
        string exe,
        string args,
        Action<string> onStdoutLine,
        Dictionary<string, string> extraEnv = null,
        int timeoutMs = 120_000)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (extraEnv != null)
            foreach (var kv in extraEnv) psi.Environment[kv.Key] = kv.Value;

        using var proc = Process.Start(psi);
        if (proc == null) return (-1, string.Empty);

        bool timedOut = false;
        using var msErr = new MemoryStream();
        var tErr = proc.StandardError.BaseStream.CopyToAsync(msErr);
        using var timeoutTimer = new Timer(_ =>
        {
            timedOut = true;
            try { proc.Kill(entireProcessTree: true); } catch { }
        }, null, timeoutMs, Timeout.Infinite);

        var utf8Replace = new UTF8Encoding(false, throwOnInvalidBytes: false);
        try
        {
            using var reader = new StreamReader(
                proc.StandardOutput.BaseStream,
                utf8Replace,
                detectEncodingFromByteOrderMarks: true,
                bufferSize: 65536,
                leaveOpen: true);
            string line;
            while ((line = reader.ReadLine()) != null)
            {
                onStdoutLine?.Invoke(line);
            }
        }
        catch
        {
            if (!timedOut) throw;
        }

        bool exited = proc.WaitForExit(10_000);
        if (!exited)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            try { proc.WaitForExit(5000); } catch { }
        }
        try { tErr.Wait(5000); } catch { }

        string stderr = utf8Replace.GetString(msErr.ToArray());
        return (timedOut || !exited ? -2 : proc.ExitCode, stderr);
    }

    public static string RunProcessUtf8Safe(string exe, string args, string stdin = null, Dictionary<string, string> extraEnv = null)
    {
        var (_, stdout, stderr) = RunProcessDetailedUtf8Safe(exe, args, stdin, extraEnv);
        if (string.IsNullOrWhiteSpace(stdout) && !string.IsNullOrWhiteSpace(stderr))
            return stderr;
        return stdout;
    }

    public static (int ExitCode, string Stdout, string Stderr) RunProcessDetailedUtf8Safe(string exe, string args, string stdin = null, Dictionary<string, string> extraEnv = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin != null,
            StandardInputEncoding = stdin != null ? new UTF8Encoding(false) : null,
            CreateNoWindow = true
        };
        if (extraEnv != null)
            foreach (var kv in extraEnv) psi.Environment[kv.Key] = kv.Value;

        using var proc = Process.Start(psi);
        if (proc == null) return (-1, string.Empty, string.Empty);
        if (stdin != null)
        {
            proc.StandardInput.Write(stdin);
            proc.StandardInput.Close();
        }

        using var msOut = new MemoryStream();
        using var msErr = new MemoryStream();
        var tOut = proc.StandardOutput.BaseStream.CopyToAsync(msOut);
        var tErr = proc.StandardError.BaseStream.CopyToAsync(msErr);
        bool exited = proc.WaitForExit(120_000);
        if (!exited)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            try { proc.WaitForExit(5000); } catch { }
        }
        try { tOut.Wait(5000); } catch { }
        try { tErr.Wait(5000); } catch { }

        // Always decode raw bytes with UTF-8 replacement fallback (prevents CP1252 0xAE crash on xperf!)
        var utf8Replace = new UTF8Encoding(false, throwOnInvalidBytes: false);
        string stdout = utf8Replace.GetString(msOut.ToArray());
        string stderr = utf8Replace.GetString(msErr.ToArray());
        return (exited ? proc.ExitCode : -2, stdout, stderr);
    }
}
