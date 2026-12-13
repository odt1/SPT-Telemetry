using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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
    public List<string> WaitStack { get; set; } = new();
    public List<string> WakerStack { get; set; } = new();
}

/// <summary>
/// Bounded xperf -quiet CSwitch/ReadyThread off-CPU wait forensics, offline etw_butterfly.json
/// query, unified Explain/Spikes causal joiner, and raw-CSV/DuckDB SQL runner.
/// </summary>
internal static class WaitsAndExplainEngine
{
    private static readonly Regex CSwitchLineRx = new(
        @"^\s*CSwitch,\s*(\d+),\s*([^,]+),\s*(\d+),\s*[^,]*,\s*[^,]*,\s*[^,]*,\s*([^,]+),\s*(\d+),\s*[^,]*,\s*[^,]*,\s*([^,\r\n]*)",
        RegexOptions.Compiled);

    public static (long OffsetUs, long QpcFreq, int MainTid, int RenderTid) ReadEtwAlignment(CaptureHandle cap)
    {
        using var mdoc = cap.ReadJson("manifest.json");
        if (mdoc == null) return (0, HostPaths.GetQpcFrequency(), 0, 0);
        var r = mdoc.RootElement;
        long off = r.TryGetProperty("etw_qpc_offset_us", out var o) && o.TryGetInt64(out long ol) ? ol : 0;
        long freq = r.TryGetProperty("etw_qpc_freq", out var fq) && fq.TryGetInt64(out long fl) ? fl
            : (r.TryGetProperty("qpc_freq", out var q2) && q2.TryGetInt64(out long f2) ? f2 : HostPaths.GetQpcFrequency());
        int mainTid = r.TryGetProperty("etw_main_tid", out var mt) && mt.TryGetInt32(out int m) ? m : 0;
        int renderTid = r.TryGetProperty("etw_render_tid", out var rt) && rt.TryGetInt32(out int ri) ? ri : 0;
        return (off, freq, mainTid, renderTid);
    }

    public static List<OffCpuWaitGap> ExtractOffCpuWaits(
        string etlPath,
        int targetTid,
        long? rangeStartUs,
        long? rangeEndUs,
        double minGapMs = 5.0,
        int topN = 15)
    {
        var gaps = new List<OffCpuWaitGap>();
        string xperf = HostPaths.FindXperfExe();
        if (string.IsNullOrEmpty(xperf) || !File.Exists(etlPath)) return gaps;

        var args = new StringBuilder();
        args.Append("-quiet -i \"").Append(etlPath).Append("\" -symbols -a dumper -events CSwitch+ReadyThread+Stack");
        if (rangeStartUs.HasValue && rangeEndUs.HasValue && rangeEndUs.Value > rangeStartUs.Value)
            args.Append(" -range ").Append(rangeStartUs.Value).Append(' ').Append(rangeEndUs.Value);

        string output = RunProcessUtf8Safe(xperf, args.ToString(), extraEnv: new Dictionary<string, string>
        {
            ["_NT_SYMBOL_PATH"] = HostPaths.ResolveSymbolsPath()
        });
        if (string.IsNullOrEmpty(output)) return gaps;

        long? switchedOutUs = null;
        string lastWaitReason = string.Empty;
        string lastBlockingProc = string.Empty;
        int lastBlockingTid = 0;

        using var sr = new StringReader(output);
        string line;
        while ((line = sr.ReadLine()) != null)
        {
            if (!line.TrimStart().StartsWith("CSwitch,", StringComparison.Ordinal)) continue;
            string[] cols = line.Split(',');
            if (cols.Length < 10) continue;
            if (!long.TryParse(cols[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long tsUs)) continue;
            string newProc = cols[2].Trim();
            int.TryParse(cols[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int newTid);
            string oldProc = cols.Length > 7 ? cols[7].Trim() : string.Empty;
            int.TryParse(cols.Length > 8 ? cols[8].Trim() : "0", NumberStyles.Integer, CultureInfo.InvariantCulture, out int oldTid);
            string waitReason = cols.Length > 12 ? cols[12].Trim() : (cols.Length > 10 ? cols[10].Trim() : string.Empty);

            if (targetTid <= 0 && oldProc.StartsWith("EscapeFromTarkov", StringComparison.OrdinalIgnoreCase))
                targetTid = oldTid;

            if (oldTid == targetTid)
            {
                switchedOutUs = tsUs;
                lastWaitReason = waitReason;
                lastBlockingProc = newProc;
                lastBlockingTid = newTid;
            }
            else if (newTid == targetTid && switchedOutUs.HasValue)
            {
                double durMs = (tsUs - switchedOutUs.Value) / 1000.0;
                if (durMs >= minGapMs)
                {
                    gaps.Add(new OffCpuWaitGap
                    {
                        StartUs = switchedOutUs.Value,
                        DurationMs = Math.Round(durMs, 2),
                        WaitReason = string.IsNullOrWhiteSpace(lastWaitReason) ? "OffCPU" : lastWaitReason,
                        BlockingProcess = lastBlockingProc,
                        BlockingTid = lastBlockingTid
                    });
                }
                switchedOutUs = null;
            }
        }

        return gaps.OrderByDescending(g => g.DurationMs).Take(topN).ToList();
    }

    public static string RenderWaitsReport(CaptureHandle cap, string tidMode, double minGapMs, int? frameFilter, int topN)
    {
        if (cap.IsZip || !File.Exists(Path.Combine(cap.DirectoryPath ?? "", "trace.etl")))
            return $"No trace.etl found in '{cap.CaptureId}' (off-CPU wait analysis requires an ETW capture).\n";

        string etlPath = Path.Combine(cap.DirectoryPath, "trace.etl");
        var (offUs, freq, mainTid, renderTid) = ReadEtwAlignment(cap);
        int tid = tidMode?.ToLowerInvariant() switch
        {
            "render" => renderTid,
            "main" or null or "" => mainTid,
            _ => int.TryParse(tidMode, out int custom) ? custom : mainTid
        };

        long? startUs = null, endUs = null;
        if (frameFilter.HasValue && offUs != 0)
        {
            var frames = cap.ReadFrames();
            var idx = frames.FindIndex(f => f.Frame == frameFilter.Value);
            if (idx >= 0)
            {
                long qEnd = frames[idx].QpcTicks;
                long qStart = idx > 0 ? frames[idx - 1].QpcTicks : qEnd - (long)(frames[idx].DtMs * freq / 1000.0);
                startUs = (long)((qStart * 1_000_000.0 / freq) - offUs) - 5000;
                endUs = (long)((qEnd * 1_000_000.0 / freq) - offUs) + 5000;
            }
        }

        var gaps = ExtractOffCpuWaits(etlPath, tid, startUs, endUs, minGapMs, topN);
        var sb = new StringBuilder(1024);
        sb.Append("# Off-CPU Wait Forensics (`CSwitch`): `").Append(cap.CaptureId).Append("` (TID=").Append(tid).Append(")\n\n");
        if (gaps.Count == 0)
        {
            sb.Append($"No off-CPU gaps >= {minGapMs:F1} ms found (or xperf.exe not installed).\n");
            return sb.ToString();
        }
        sb.Append("| Start us | Gap ms | WaitReason | Switched-In / Blocking Process | TID |\n|---:|---:|---|---|---:|\n");
        foreach (var g in gaps)
            sb.Append("| ").Append(g.StartUs.ToString("F0")).Append(" | **").Append(g.DurationMs.ToString("F2"))
                .Append("** | `").Append(g.WaitReason).Append("` | `").Append(g.BlockingProcess).Append("` | ").Append(g.BlockingTid).Append(" |\n");
        return sb.ToString();
    }

    public static string QueryButterfly(CaptureHandle cap, string symbolRegex, string moduleFilter, bool callers, bool callees, int topN = 20)
    {
        using var doc = cap.ReadJson("etw_butterfly.json");
        if (doc == null) return $"No etw_butterfly.json found in '{cap.CaptureId}'.\n";

        var sb = new StringBuilder(2048);
        sb.Append("# ETW Butterfly: `").Append(cap.CaptureId).Append("`\n\n");
        var r = doc.RootElement;
        var symRx = !string.IsNullOrEmpty(symbolRegex) ? new Regex(symbolRegex, RegexOptions.IgnoreCase | RegexOptions.Compiled) : null;

        // Safely support BOTH list and dict schemas for modules_excl / modules_incl!
        if (!string.IsNullOrEmpty(moduleFilter) || (symRx == null && !callers && !callees))
        {
            RenderModuleTable(sb, r, "modules_excl", "Exclusive by Module", moduleFilter, topN);
            RenderModuleTable(sb, r, "modules_incl", "Inclusive by Module", moduleFilter, topN);
        }

        if (r.TryGetProperty("top_inclusive", out var topIncl) && topIncl.ValueKind == JsonValueKind.Array)
            RenderSymbolList(sb, topIncl, "Top Inclusive Symbols", symRx, moduleFilter, callers, callees, topN);
        else if (r.TryGetProperty("symbols", out var syms) && syms.ValueKind == JsonValueKind.Array)
            RenderSymbolList(sb, syms, "Symbols", symRx, moduleFilter, callers, callees, topN);

        return sb.ToString();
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
                double s = item.TryGetProperty("samples", out var sp) && sp.TryGetDouble(out double sd) ? sd : 0;
                double pct = item.TryGetProperty("pct", out var pp) && pp.TryGetDouble(out double pd) ? pd : 0;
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

    private static void RenderSymbolList(StringBuilder sb, JsonElement arr, string title, Regex symRx, string modFilter, bool showCallers, bool showCallees, int topN)
    {
        var hits = new List<JsonElement>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            string sym = item.TryGetProperty("symbol", out var sp) ? sp.GetString() : string.Empty;
            string mod = item.TryGetProperty("module", out var mp) ? mp.GetString() : string.Empty;
            if (symRx != null && !symRx.IsMatch(sym ?? "")) continue;
            if (!string.IsNullOrEmpty(modFilter) && (mod ?? "").IndexOf(modFilter, StringComparison.OrdinalIgnoreCase) < 0 && (sym ?? "").IndexOf(modFilter, StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            hits.Add(item);
            if (hits.Count >= topN) break;
        }
        if (hits.Count == 0) return;

        sb.Append("## ").Append(title).Append("\n\n");
        foreach (var h in hits)
        {
            string sym = h.TryGetProperty("symbol", out var sp) ? sp.GetString() : "?";
            string mod = h.TryGetProperty("module", out var mp) ? mp.GetString() : "?";
            string incl = h.TryGetProperty("inclusive", out var inc) ? inc.ToString() : (h.TryGetProperty("samples", out var s2) ? s2.ToString() : "?");
            string pct = h.TryGetProperty("pct", out var p) ? p.ToString() : "";
            sb.Append("- `").Append(mod).Append('!').Append(sym).Append("` (samples=").Append(incl);
            if (!string.IsNullOrEmpty(pct)) sb.Append(", ").Append(pct).Append('%');
            sb.Append(")\n");

            if (showCallers && h.TryGetProperty("callers", out var cl) && cl.ValueKind == JsonValueKind.Array)
                foreach (var c in cl.EnumerateArray().Take(6))
                    sb.Append("  - caller: `").Append(c.ToString()).Append("`\n");
            if (showCallees && h.TryGetProperty("callees", out var ce) && ce.ValueKind == JsonValueKind.Array)
                foreach (var c in ce.EnumerateArray().Take(6))
                    sb.Append("  - callee: `").Append(c.ToString()).Append("`\n");
        }
        sb.Append('\n');
    }

    /// <summary>
    /// Universal "Explain Frame / Spikes" causal joiner: joins top spike frames with events,
    /// OdtHangWatch native/JIT stacks, on-CPU ETW samples, automatic off-CPU CSwitch fallback,
    /// and correlated log lines.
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
        string etlPath = !cap.IsZip && !string.IsNullOrEmpty(cap.DirectoryPath) ? Path.Combine(cap.DirectoryPath, "trace.etl") : null;
        bool hasEtl = !string.IsNullOrEmpty(etlPath) && File.Exists(etlPath);

        sb.Append("| Frame | t (s) | dt ms | Update | PreLate | PostLate | PW | Draws | Bots | Phys | GC | Cause |\n");
        sb.Append("|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|\n");
        foreach (var r in targets)
        {
            string hint = r.GcGen0Delta > 0 ? "GC" : (r.StagePresentWaitMs > r.DtMs * 0.5 ? "PresentWait" : (r.StageUpdateMs > r.DtMs * 0.5 ? "Update" : "Mixed"));
            sb.Append($"| {r.Frame} | {r.TimeS:F2} | **{r.DtMs:F2}** | {r.StageUpdateMs:F1} | {r.StagePrelateMs:F1} | {r.StagePostlateMs:F1} | {r.StagePresentWaitMs:F1} | {r.DrawCalls} | {r.BotsAlive} | {r.PhysicsBodies} | {r.GcGen0Delta} | {hint} |\n");
        }
        sb.Append('\n');

        foreach (var r in targets)
        {
            sb.Append($"## Frame `{r.Frame}` (`t={r.TimeS:F2}s`, `dt={r.DtMs:F2} ms`)\n");
            int idx = frames.FindIndex(f => f.Frame == r.Frame);
            long qEnd = r.QpcTicks;
            long qStart = idx > 0 ? frames[idx - 1].QpcTicks : qEnd - (long)(r.DtMs * freq / 1000.0);

            // 1. Concurrent events.jsonl
            var nearEv = events.Where(e => Math.Abs(e.Frame - r.Frame) <= 2 || (e.QpcTicks >= qStart && e.QpcTicks <= qEnd)).Take(6).ToList();
            if (nearEv.Count > 0)
            {
                sb.Append("- **Concurrent Events**:\n");
                foreach (var ev in nearEv)
                    sb.Append($"  - `F{ev.Frame}` [{ev.Kind}] {ev.Summary}\n");
            }

            // 2. Matching OdtHangWatch native/JIT stack (catches NvCloth/stalls even without WPR!)
            if (hangsDoc != null && hangsDoc.RootElement.TryGetProperty("events", out var hArr) && hArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var he in hArr.EnumerateArray())
                {
                    int hf = he.TryGetProperty("frame", out var fp) && fp.TryGetInt32(out int fv) ? fv : -99999;
                    if (Math.Abs(hf - r.Frame) <= 3)
                    {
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
            if (etwRows.Count > 0)
            {
                var inWin = etwRows.Where(x => x.Qpc >= qStart && x.Qpc <= qEnd).ToList();
                var topSyms = inWin.GroupBy(x => $"{x.Module}!{x.Symbol}")
                    .OrderByDescending(g => g.Count())
                    .Take(5)
                    .Select(g => $"`{g.Key}` ({g.Count()})").ToList();
                sb.Append($"- **On-CPU ETW Samples**: {inWin.Count} sample(s)");
                if (topSyms.Count > 0) sb.Append(" -> ").Append(string.Join(", ", topSyms));
                sb.Append('\n');

                // 4. Automatic off-CPU CSwitch fallback when on-CPU coverage < 50% of spike duration!
                if (hasEtl && offUs != 0 && r.DtMs >= 15.0 && inWin.Count < r.DtMs * 0.5)
                {
                    long sUs = (long)((qStart * 1_000_000.0 / freq) - offUs) - 2000;
                    long eUs = (long)((qEnd * 1_000_000.0 / freq) - offUs) + 2000;
                    var waits = ExtractOffCpuWaits(etlPath, mainTid, sUs, eUs, minGapMs: 4.0, topN: 3);
                    if (waits.Count > 0)
                    {
                        sb.Append("- **Off-CPU Wait / Blocking Process (Auto `CSwitch` Fallback)**:\n");
                        foreach (var w in waits)
                            sb.Append($"  - `{w.DurationMs:F2} ms` `{w.WaitReason}` blocked/woken by `{w.BlockingProcess}` (TID {w.BlockingTid})\n");
                    }
                }
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private static List<(long Qpc, string Module, string Symbol)> ReadEtwSamplesLightweight(CaptureHandle cap)
    {
        var list = new List<(long, string, string)>();
        string raw = cap.ReadText("etw_samples.csv", 64L * 1024L * 1024L);
        if (string.IsNullOrWhiteSpace(raw)) return list;
        using var sr = new StringReader(raw);
        string header = sr.ReadLine();
        if (string.IsNullOrWhiteSpace(header)) return list;
        var cols = header.Split(',').Select((n, i) => (n: n.Trim(), i)).ToDictionary(x => x.n, x => x.i, StringComparer.OrdinalIgnoreCase);
        if (!cols.TryGetValue("qpc_ticks", out int cQpc)) return list;
        int cMod = cols.GetValueOrDefault("module", -1);
        int cSym = cols.GetValueOrDefault("symbol", -1);
        int cNoise = cols.GetValueOrDefault("is_noise", -1);

        string line;
        while ((line = sr.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            string[] p = line.Split(',');
            if (cNoise >= 0 && cNoise < p.Length && p[cNoise].Trim() == "1") continue;
            if (cQpc < p.Length && long.TryParse(p[cQpc].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long qpc))
            {
                string m = cMod >= 0 && cMod < p.Length ? p[cMod].Trim() : "?";
                string s = cSym >= 0 && cSym < p.Length ? p[cSym].Trim() : "?";
                list.Add((qpc, m, s));
            }
        }
        return list;
    }

    /// <summary>
    /// Runs DuckDB SQL against capture.duckdb OR automatically registers in-memory `frames` and `events`
    /// views over raw F10 frames.csv / events.jsonl when capture.duckdb does not exist.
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

    public static string RunProcessUtf8Safe(string exe, string args, string stdin = null, Dictionary<string, string> extraEnv = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin != null,
            CreateNoWindow = true
        };
        if (extraEnv != null)
            foreach (var kv in extraEnv) psi.Environment[kv.Key] = kv.Value;

        using var proc = Process.Start(psi);
        if (proc == null) return string.Empty;
        if (stdin != null)
        {
            proc.StandardInput.Write(stdin);
            proc.StandardInput.Close();
        }

        using var msOut = new MemoryStream();
        using var msErr = new MemoryStream();
        var tOut = proc.StandardOutput.BaseStream.CopyToAsync(msOut);
        var tErr = proc.StandardError.BaseStream.CopyToAsync(msErr);
        proc.WaitForExit(120_000);
        tOut.Wait(5000);
        tErr.Wait(5000);

        // Always decode raw bytes with UTF-8 replacement fallback (prevents CP1252 0xAE crash on xperf!)
        var utf8Replace = new UTF8Encoding(false, throwOnInvalidBytes: false);
        string stdout = utf8Replace.GetString(msOut.ToArray());
        string stderr = utf8Replace.GetString(msErr.ToArray());
        if (string.IsNullOrWhiteSpace(stdout) && !string.IsNullOrWhiteSpace(stderr))
            return stderr;
        return stdout;
    }
}
