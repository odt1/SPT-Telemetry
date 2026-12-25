using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OdtTelemetry.Host.Commands;
using OdtTelemetry.Host.Forensics;
using OdtTelemetry.Host.Orchestration;
using OdtTelemetry.Host.Store;
using OdtTelemetry.Shared.Contracts;
using OdtTelemetry.Shared.Rendering;
using OdtTelemetry.Shared.Serialization;

namespace OdtTelemetry.Host;

internal static class Program
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private static int Main(string[] args)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            // Support leading global --port <N> / --port=<N> before the subcommand as well as trailing --port.
            string[] normalizedArgs = ParseLeadingGlobalPort(args, out int? leadingPort);

            if (normalizedArgs.Length == 0 || normalizedArgs[0].Equals("-h", StringComparison.OrdinalIgnoreCase) || normalizedArgs[0].Equals("--help", StringComparison.OrdinalIgnoreCase))
            {
                CliHelp.PrintOverview();
                return 0;
            }

            string cmd = normalizedArgs[0].Trim().ToLowerInvariant();
            string[] rest = normalizedArgs.Skip(1).ToArray();

            if (cmd == "help")
                return rest.Length > 0 ? CliHelp.PrintTopicOrCommand(rest[0]) : CliHelp.PrintTopicOrCommand(null);

            if (rest.Any(a => a.Equals("-h", StringComparison.OrdinalIgnoreCase) || a.Equals("--help", StringComparison.OrdinalIgnoreCase)))
            {
                string topicHelp = CliHelp.GetHelpText(cmd);
                if (topicHelp != null)
                {
                    Console.Write(topicHelp);
                    return 0;
                }
            }

            // Honor global --port <N> for all live HTTP commands (watch uses --port for its own listener).
            if (cmd != "watch")
            {
                int? trailingPort = ParseExplicitPortOrThrow(rest);
                int? effPort = trailingPort ?? leadingPort;
                if (effPort.HasValue)
                    LiveHttpClient.DefaultPortOverride = effPort.Value;
            }

            // Dispatch known subcommands BEFORE drag-and-drop path check so running `telem logs latest`
            // from a directory containing a `Logs\` subfolder is never hijacked as a drag-and-drop path.
            switch (cmd)
            {
                case "doctor": return CmdDoctor(rest);
                case "list": return CmdList(rest);
                case "report": return CmdReport(rest);
                case "triage": return CmdTriage(rest);
                case "diff":
                case "compare": return CmdDiff(rest);
                case "explain":
                case "spikes": return CmdExplain(rest);
                case "waits": return CmdWaits(rest);
                case "butterfly": return CmdButterfly(rest);
                case "logs": return CmdLogs(rest);
                case "timeline": return CmdTimeline(rest);
                case "errors": return CmdErrors(rest);
                case "harmony": return CmdHarmony(rest);
                case "configs": return CmdConfigs(rest);
                case "snap": return CmdSnap(rest);
                case "sql": return CmdSql(rest);
                case "crash": return CmdCrash(rest);
                case "status": return CmdLiveGet("/status", rest);
                case "caps": return CmdCaps(rest);
                case "action": return CmdAction(rest);
                case "inspect": return CmdInspect(rest);
                case "type": return CmdType(rest);
                case "rva": return CmdRva(rest);
                case "eval": return CmdEval(rest);
                case "ue": return CmdUe(rest);
                case "flush": return CmdFlush(rest);
                case "probe": return CmdProbe(rest);
                case "nprobe": return CmdNProbe(rest);
                case "gpuprobe": return CmdGpuProbe(rest);
                case "alloc": return CmdAlloc(rest);
                case "bench": return CmdBench(rest);
                case "capture": return CmdCapture(rest);
                case "smoke": return CmdSmoke(rest);
                case "watch": return CmdWatch(rest);
                case "harvest": return CmdHarvest(rest);
            }

            // Drag-and-drop UX: dropping a .zip, capture folder, or crash_raw.json directly onto telem.exe opens REPORT.html!
            if (File.Exists(normalizedArgs[0]) || Directory.Exists(normalizedArgs[0]))
                return RunDragDropOpen(normalizedArgs[0]);

            return UnknownCommand(cmd);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ERROR] {ex.Message}");
            return 1;
        }
    }

    private static int RunDragDropOpen(string path)
    {
        string full = Path.GetFullPath(path);
        if (File.Exists(full) && Path.GetFileName(full).Equals("crash_raw.json", StringComparison.OrdinalIgnoreCase))
        {
            var crash = JsonSerializer.Deserialize(File.ReadAllText(full, Encoding.UTF8), TelemetryJsonContext.Default.CrashRawRecord);
            CrashSymbolizer.Enrich(crash);
            var sum = new BundleSummary { SourceKind = "crash", Crash = crash };
            sum.System.CaptureId = Path.GetFileName(Path.GetDirectoryName(full) ?? "crash");
            string htmlPath = Path.Combine(Path.GetDirectoryName(full) ?? Path.GetTempPath(), "REPORT.html");
            File.WriteAllText(htmlPath, ReportHtmlRenderer.Render(sum), Utf8NoBom);
            Console.WriteLine($"Generated {htmlPath}");
            HostPaths.OpenInBrowser(htmlPath);
            return 0;
        }

        var targets = TriageEngine.ExpandTargets(new[] { full });
        if (targets.Count == 0)
            throw new FileNotFoundException($"No telemetry capture or archive found at '{full}'.");

        var (_, summary) = TriageEngine.RunTriage(targets);
        string outDir = Directory.Exists(full) ? full : (Path.GetDirectoryName(full) ?? Path.GetTempPath());
        string stem = Directory.Exists(full) ? "REPORT.html" : $"{Path.GetFileNameWithoutExtension(full)}_REPORT.html";
        string outHtml = Path.Combine(outDir, stem);
        File.WriteAllText(outHtml, ReportHtmlRenderer.Render(summary), Utf8NoBom);
        Console.WriteLine($"Generated {outHtml}");
        HostPaths.OpenInBrowser(outHtml);
        return 0;
    }

    private static int CmdDoctor(string[] args)
    {
        bool asJson = HasFlag(args, "--json");
        string spt = HostPaths.ResolveSptRoot();
        string caps = HostPaths.ResolveCapturesDir(spt);
        string methodMap = HostPaths.FindMethodAddressToTokenDb(spt);
        string methodsTsv = HostPaths.FindIl2CppMethodsTsv();
        string duck = HostPaths.FindDuckDbExe();
        string wpr = HostPaths.FindWprExe();
        string xperf = HostPaths.FindXperfExe();
        string pm = HostPaths.FindPresentMonExe();
        bool admin = HostPaths.IsAdmin();
        using var client = new LiveHttpClient(timeoutSec: 1.5);
        bool reachable = client.TryCheckHealth(out bool remoteCtrl, out string ver);

        if (asJson)
        {
            var sb = new StringBuilder();
            sb.Append("{\n");
            sb.Append($"  \"is_admin\": {(admin ? "true" : "false")},\n");
            sb.Append($"  \"spt_root\": {JsonStr(spt)},\n");
            sb.Append($"  \"captures_dir\": {JsonStr(caps)},\n");
            sb.Append($"  \"symbols_path\": {JsonStr(HostPaths.ResolveSymbolsPath())},\n");
            sb.Append($"  \"il2cpp\": {{\n");
            sb.Append($"    \"method_address_map\": {{ \"found\": {(methodMap != null ? "true" : "false")}, \"path\": {JsonStr(methodMap)} }},\n");
            sb.Append($"    \"methods_tsv\": {{ \"found\": {(methodsTsv != null ? "true" : "false")}, \"path\": {JsonStr(methodsTsv)} }}\n");
            sb.Append("  },\n");
            sb.Append($"  \"tools\": {{\n");
            sb.Append($"    \"duckdb\": {{ \"found\": {(duck != null ? "true" : "false")}, \"path\": {JsonStr(duck)} }},\n");
            sb.Append($"    \"wpr\": {{ \"found\": {(wpr != null ? "true" : "false")}, \"path\": {JsonStr(wpr)} }},\n");
            sb.Append($"    \"xperf\": {{ \"found\": {(xperf != null ? "true" : "false")}, \"path\": {JsonStr(xperf)} }},\n");
            sb.Append($"    \"presentmon\": {{ \"found\": {(pm != null ? "true" : "false")}, \"path\": {JsonStr(pm)} }}\n");
            sb.Append("  },\n");
            sb.Append($"  \"control_plane\": {{ \"url\": {JsonStr(client.BaseUrl)}, \"reachable\": {(reachable ? "true" : "false")}, \"remote_control_enabled\": {(remoteCtrl ? "true" : "false")}, \"version\": {JsonStr(ver)} }}\n");
            sb.Append("}\n");
            Console.Write(sb.ToString());
            return 0;
        }

        Console.WriteLine("ODT-Telemetry Host Doctor (v3.0 SPT 5.0 Native)");
        Console.WriteLine($"  Admin:         {admin}");
        Console.WriteLine($"  SPT Root:      {spt}");
        Console.WriteLine($"  Captures Dir:  {caps}");
        Console.WriteLine($"  Symbols:       {HostPaths.ResolveSymbolsPath()}");
        Console.WriteLine($"  IL2CPP Map:    {methodMap ?? "(not found)"}");
        Console.WriteLine($"  IL2CPP TSV:    {methodsTsv ?? "(not found)"}");
        Console.WriteLine($"  Control Plane: {client.BaseUrl} - {(reachable ? $"reachable (v{ver}, remote_control={remoteCtrl})" : "not reachable")}");
        Console.WriteLine($"  DuckDB (opt):  {duck ?? "(not installed)"}");
        Console.WriteLine($"  WPR (opt):     {wpr ?? "(not installed)"}");
        Console.WriteLine($"  xperf (opt):   {xperf ?? "(not installed)"}");
        Console.WriteLine($"  PresentMon:    {pm ?? "(not installed)"}");
        return 0;
    }

    private static int CmdList(string[] args)
    {
        int limit = GetIntOpt(args, "--limit", 15);
        bool asJson = HasFlag(args, "--json");
        var items = CaptureStore.ListCaptures(limit: limit);

        if (asJson)
        {
            var sb = new StringBuilder("[\n");
            for (int i = 0; i < items.Count; i++)
            {
                var x = items[i];
                sb.Append($"  {{\"name\":{JsonStr(x.Name)},\"kind\":{JsonStr(x.Kind)},\"map\":{JsonStr(x.Map)},\"size_mb\":{x.SizeMb.ToString("F2", CultureInfo.InvariantCulture)},\"db\":{(x.HasDb ? "true" : "false")},\"etw\":{(x.HasEtw ? "true" : "false")},\"pm\":{(x.HasPresentMon ? "true" : "false")},\"mtime_utc\":{JsonStr(x.ModifiedUtc.ToString("O"))}}}");
                sb.Append(i + 1 < items.Count ? ",\n" : "\n");
            }
            sb.Append("]\n");
            Console.Write(sb.ToString());
            return 0;
        }

        if (items.Count == 0)
        {
            Console.WriteLine($"No captures found in {HostPaths.ResolveCapturesDir()}.");
            return 0;
        }

        Console.WriteLine("| Name | Kind | Map | Size MB | DB | ETW | PM | Modified (UTC) |");
        Console.WriteLine("|---|---|---|---:|:---:|:---:|:---:|---|");
        foreach (var x in items)
            Console.WriteLine($"| `{x.Name}` | {x.Kind} | {x.Map} | {x.SizeMb:F2} | {(x.HasDb ? "Y" : "-")} | {(x.HasEtw ? "Y" : "-")} | {(x.HasPresentMon ? "Y" : "-")} | {x.ModifiedUtc:yyyy-MM-dd HH:mm:ss} |");
        return 0;
    }

    private static int CmdReport(string[] args)
    {
        string target = GetPositional(args, 0) ?? "latest";
        bool asJson = HasFlag(args, "--json");
        bool writeHtml = HasFlag(args, "--html");
        string outPath = GetOpt(args, "--out", "-o");
        string filterMod = GetOpt(args, "--filter");
        ParseWindow(GetOpt(args, "--window"), out double? winStart, out double? winEnd);

        using var cap = CaptureHandle.Open(target);
        var sum = cap.BuildSummary(winStart, winEnd);
        if (sum.Crash != null) CrashSymbolizer.Enrich(sum.Crash);

        var md = new StringBuilder(SummaryMarkdownRenderer.Render(sum));

        // Append shadows.json SpeedTree/distance rollup when present
        if (cap.FindSnapshotPath("shadows") != null)
        {
            md.Append("\n## Shadow Casters Summary\n\n");
            LogAndTimelineQuery.SummarizeShadowsJson(md, cap);
        }

        // Append top-5 spikes feature table
        if (sum.TopSpikes.Count > 0)
        {
            md.Append("\n## Top Spike Frames\n\n| Frame | t (s) | dt ms | Update | PreLate | PostLate | PW | Draws | Bots | Phys | GC | Hint |\n|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|\n");
            foreach (var sp in sum.TopSpikes)
                md.Append($"| {sp.Frame} | {sp.TimeS:F2} | **{sp.DtMs:F2}** | {sp.StageUpdateMs:F1} | {sp.StagePrelateMs:F1} | {sp.StagePostlateMs:F1} | {sp.StagePresentWaitMs:F1} | {sp.DrawCalls} | {sp.BotsAlive} | {sp.PhysicsBodies} | {sp.GcGen0Delta} | {sp.CauseHint} |\n");
        }

        // Optional --filter <mod> ETW butterfly rollup
        if (!string.IsNullOrEmpty(filterMod))
        {
            md.Append("\n## Filtered Mod ETW Rollup (`").Append(filterMod).Append("`)\n\n");
            md.Append(WaitsAndExplainEngine.QueryButterfly(cap, filterMod, filterMod, callers: false, callees: false, topN: 10));
        }

        string text = asJson
            ? JsonSerializer.Serialize(sum, TelemetryJsonContext.Default.BundleSummary)
            : md.ToString();

        WriteOutput(text, outPath);

        if (writeHtml)
        {
            string htmlDest = !string.IsNullOrEmpty(cap.DirectoryPath)
                ? Path.Combine(cap.DirectoryPath, "REPORT.html")
                : Path.Combine(Path.GetDirectoryName(cap.SourcePath) ?? Path.GetTempPath(), $"{cap.CaptureId}_REPORT.html");
            File.WriteAllText(htmlDest, ReportHtmlRenderer.Render(sum), Utf8NoBom);
            Console.Error.WriteLine($"Wrote {htmlDest}");
        }
        return 0;
    }

    private static int CmdTriage(string[] args)
    {
        var positionals = GetAllPositionals(args);
        if (positionals.Count == 0) positionals.Add("latest");
        bool asJson = HasFlag(args, "--json");
        bool writeHtml = HasFlag(args, "--html");
        string outPath = GetOpt(args, "--out", "-o");

        var targets = TriageEngine.ExpandTargets(positionals);
        if (targets.Count == 0)
            throw new FileNotFoundException("No valid replay captures or .zip archives matched.");

        var (md, combined) = TriageEngine.RunTriage(targets);
        string text = asJson
            ? JsonSerializer.Serialize(combined, TelemetryJsonContext.Default.BundleSummary)
            : md;
        WriteOutput(text, outPath);

        if (writeHtml)
        {
            string htmlPath = !string.IsNullOrEmpty(outPath)
                ? Path.ChangeExtension(outPath, ".html")
                : Path.Combine(Path.GetDirectoryName(targets[0]) ?? Path.GetTempPath(), "TRIAGE_REPORT.html");
            File.WriteAllText(htmlPath, ReportHtmlRenderer.Render(combined), Utf8NoBom);
            Console.Error.WriteLine($"Wrote {htmlPath}");
        }
        return 0;
    }

    private static int CmdDiff(string[] args)
    {
        string argA = GetPositional(args, 0) ?? "latest~1";
        string argB = GetPositional(args, 1) ?? "latest";
        string onlyRaw = GetOpt(args, "--only", "--domains");
        string guidFilter = GetOpt(args, "--guid");
        int topN = GetIntOpt(args, "--top", 15);
        string outPath = GetOpt(args, "--out", "-o");

        HashSet<string> only = null;
        if (!string.IsNullOrWhiteSpace(onlyRaw))
            only = new HashSet<string>(onlyRaw.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim().ToLowerInvariant()));

        using var capA = CaptureHandle.Open(argA);
        using var capB = CaptureHandle.Open(argB);
        string md = DiffEngine.RenderMarkdownDiff(capA, capB, only, guidFilter, topN);
        WriteOutput(md, outPath);
        return 0;
    }

    private static int CmdExplain(string[] args)
    {
        string target = GetPositional(args, 0) ?? "latest";
        int topN = GetIntOpt(args, "--top", 5);
        double minMs = GetDoubleOpt(args, "--min-ms", 30.0);
        int? frame = GetOptIntNullable(args, "--frame");
        string outPath = GetOpt(args, "--out", "-o");

        using var cap = CaptureHandle.Open(target);
        WriteOutput(WaitsAndExplainEngine.ExplainSpikes(cap, topN, minMs, frame), outPath);
        return 0;
    }

    private static int CmdWaits(string[] args)
    {
        string target = GetPositional(args, 0) ?? "latest";
        string tid = GetOpt(args, "--tid") ?? "main";
        double minGap = GetDoubleOpt(args, "--min-gap-ms", 5.0);
        int topN = GetIntOpt(args, "--top", 15);
        int? frame = GetOptIntNullable(args, "--frame");
        double windowSec = GetDoubleOpt(args, "--window-sec", 5.0);
        string outPath = GetOpt(args, "--out", "-o");

        using var cap = CaptureHandle.Open(target);
        WriteOutput(WaitsAndExplainEngine.RenderWaitsReport(cap, tid, minGap, frame, topN, windowSec), outPath);
        return 0;
    }

    private static int CmdButterfly(string[] args)
    {
        string target = GetPositional(args, 0) ?? "latest";
        string sym = GetOpt(args, "--symbol");
        string mod = GetOpt(args, "--module", "--filter");
        string tidOpt = GetOpt(args, "--tid");
        bool callers = HasFlag(args, "--callers");
        bool callees = HasFlag(args, "--callees");
        bool regenerate = HasFlag(args, "--regenerate");
        int topN = GetIntOpt(args, "--top", 20);
        string outPath = GetOpt(args, "--out", "-o");

        using var cap = CaptureHandle.Open(target);
        WriteOutput(WaitsAndExplainEngine.QueryButterfly(cap, sym, mod, callers, callees, topN, regenerate, tidOpt), outPath);
        return 0;
    }

    private static int CmdLogs(string[] args)
    {
        string target = GetPositional(args, 0) ?? "latest";
        string file = GetOpt(args, "--file") ?? "all";
        string grep = GetOpt(args, "--grep");
        int? aroundFrame = GetOptIntNullable(args, "--around-frame");
        double? aroundTime = GetOptDoubleNullable(args, "--around-time");
        double winSec = GetDoubleOpt(args, "--window", 2.0);
        int limit = GetIntOpt(args, "--limit", 100);
        bool unloads = HasFlag(args, "--unloads");
        bool traces = HasFlag(args, "--traces");
        string outPath = GetOpt(args, "--out", "-o");

        using var cap = CaptureHandle.Open(target);
        WriteOutput(LogAndTimelineQuery.QueryLogs(cap, file, grep, aroundFrame, aroundTime, winSec, limit, unloads, traces), outPath);
        return 0;
    }

    private static int CmdTimeline(string[] args)
    {
        string target = GetPositional(args, 0) ?? "latest";
        double? lastSec = GetOptDoubleNullable(args, "--last-sec");
        int limit = GetIntOpt(args, "--limit", 120);
        string outPath = GetOpt(args, "--out", "-o");
        ParseFrameWindow(GetOpt(args, "--window"), out int? f1, out int? f2);

        using var cap = CaptureHandle.Open(target);
        WriteOutput(LogAndTimelineQuery.QueryTimeline(cap, f1, f2, lastSec, limit), outPath);
        return 0;
    }

    private static int CmdErrors(string[] args)
    {
        string target = GetPositional(args, 0) ?? "latest";
        string filter = GetOpt(args, "--filter");
        bool exclNoise = HasFlag(args, "--exclude-noise");
        bool dedupe = HasFlag(args, "--dedupe");
        int? sinceFrame = GetOptIntNullable(args, "--since-frame");
        int limit = GetIntOpt(args, "--limit", 30);
        string outPath = GetOpt(args, "--out", "-o");

        using var cap = CaptureHandle.Open(target);
        WriteOutput(LogAndTimelineQuery.QueryErrors(cap, filter, exclNoise, dedupe, sinceFrame, limit), outPath);
        return 0;
    }

    private static int CmdHarmony(string[] args)
    {
        string target = GetPositional(args, 0) ?? "latest";
        string tRx = GetOpt(args, "--target");
        string oRx = GetOpt(args, "--owner");
        bool colls = HasFlag(args, "--collisions-only");
        bool subs = HasFlag(args, "--subsystems");
        int limit = GetIntOpt(args, "--limit", 80);
        string outPath = GetOpt(args, "--out", "-o");

        using var cap = CaptureHandle.Open(target);
        WriteOutput(LogAndTimelineQuery.QueryHarmony(cap, tRx, oRx, colls, subs, limit), outPath);
        return 0;
    }

    private static int CmdConfigs(string[] args)
    {
        string target = GetPositional(args, 0) ?? "latest";
        string guid = GetOpt(args, "--guid");
        string grep = GetOpt(args, "--grep");
        bool changedOnly = HasFlag(args, "--changed-only");
        int limit = GetIntOpt(args, "--limit", 120);
        string outPath = GetOpt(args, "--out", "-o");

        using var cap = CaptureHandle.Open(target);
        WriteOutput(LogAndTimelineQuery.QueryConfigs(cap, guid, grep, changedOnly, limit), outPath);
        return 0;
    }

    private static int CmdSnap(string[] args)
    {
        string domainsArg = GetPositional(args, 0) ?? throw new ArgumentException("Usage: telem snap <domain1,domain2,...> [--from <cap>] [--summary] [--out <file>]");
        string fromCap = GetOpt(args, "--from");
        bool summary = HasFlag(args, "--summary");
        string outPath = GetOpt(args, "--out", "-o");
        string guid = GetOpt(args, "--guid");
        string section = GetOpt(args, "--section");
        bool changedOnly = HasFlag(args, "--changed-only");
        string[] domains = domainsArg.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(d => d.Trim()).ToArray();

        if (!string.IsNullOrEmpty(fromCap))
        {
            using var cap = CaptureHandle.Open(fromCap);
            if (summary || domains.Length > 1)
            {
                WriteOutput(LogAndTimelineQuery.SummarizeOfflineDomains(cap, domains), outPath);
            }
            else
            {
                string p = cap.FindSnapshotPath(domains[0]);
                if (p == null)
                {
                    WriteOutput($"Snapshot '{domains[0]}' not found in '{cap.CaptureId}'.\n", outPath);
                    return 2;
                }
                WriteOutput(cap.ReadText(p) ?? "{}", outPath);
            }
            return 0;
        }

        // Live HTTP snap (supports comma-separated multi-domain + --summary!)
        using var client = new LiveHttpClient(timeoutSec: 20.0);
        var qs = new List<string>();
        if (!string.IsNullOrEmpty(guid)) qs.Add($"guid={Uri.EscapeDataString(guid)}");
        if (!string.IsNullOrEmpty(section)) qs.Add($"section={Uri.EscapeDataString(section)}");
        if (changedOnly) qs.Add("changed_only=true");
        for (int i = 0; i < args.Length; i++)
        {
            string kv = null;
            if (args[i] == "--param" && i + 1 < args.Length)
            {
                kv = args[++i];
            }
            else if (args[i].StartsWith("--param=", StringComparison.Ordinal))
            {
                kv = args[i].Substring("--param=".Length);
            }
            if (!string.IsNullOrEmpty(kv))
            {
                int eq = kv.IndexOf('=');
                if (eq > 0) qs.Add($"{Uri.EscapeDataString(kv.Substring(0, eq))}={Uri.EscapeDataString(kv.Substring(eq + 1))}");
            }
        }
        string querySuffix = qs.Count > 0 ? "?" + string.Join("&", qs) : string.Empty;

        if (domains.Length == 1 && !summary)
        {
            WriteOutput(client.GetRaw($"/snapshot/{Uri.EscapeDataString(domains[0])}{querySuffix}"), outPath);
            return 0;
        }

        if (!summary)
        {
            var js = new StringBuilder("{\n");
            for (int i = 0; i < domains.Length; i++)
            {
                string d = domains[i];
                string raw = client.GetRaw($"/snapshot/{Uri.EscapeDataString(d)}{querySuffix}");
                js.Append("  ").Append(JsonStr(d)).Append(": ").Append(raw.Trim());
                js.Append(i + 1 < domains.Length ? ",\n" : "\n");
            }
            js.Append("}\n");
            WriteOutput(js.ToString(), outPath);
            return 0;
        }

        var sb = new StringBuilder();
        foreach (string d in domains)
        {
            string raw = client.GetRaw($"/snapshot/{Uri.EscapeDataString(d)}{querySuffix}");
            sb.Append("## `").Append(d).Append("`\n");
            using var doc = JsonDocument.Parse(raw);
            var inner = LiveHttpClient.UnwrapData(doc.RootElement);
            if (inner.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in inner.EnumerateObject().Take(12))
                    sb.Append("- `").Append(p.Name).Append("`: ").Append(p.Value.ValueKind == JsonValueKind.Object || p.Value.ValueKind == JsonValueKind.Array ? $"({p.Value.ValueKind})" : p.Value.ToString()).Append('\n');
            }
            sb.Append('\n');
        }
        WriteOutput(sb.ToString(), outPath);
        return 0;
    }

    private static int CmdSql(string[] args)
    {
        string target = GetPositional(args, 0) ?? "latest";
        bool schema = HasFlag(args, "--schema");
        bool asJson = HasFlag(args, "--json");
        string query = GetPositional(args, 1);
        string outPath = GetOpt(args, "--out", "-o");
        if (!schema && string.IsNullOrWhiteSpace(query))
            throw new ArgumentException("Usage: telem sql <cap> \"<SQL>\" [--json] | telem sql <cap> --schema");

        using var cap = CaptureHandle.Open(target);
        WriteOutput(WaitsAndExplainEngine.RunSql(cap, query, schema, asJson), outPath);
        return 0;
    }

    private static int CmdCrash(string[] args)
    {
        string target = GetPositional(args, 0) ?? throw new ArgumentException("Usage: telem crash <crash_raw.json|crash.zip|crash_dir> [--symbols <path>] [--json] [--html]");
        string syms = GetOpt(args, "--symbols");
        bool asJson = HasFlag(args, "--json");
        bool html = HasFlag(args, "--html");
        string outPath = GetOpt(args, "--out", "-o");

        CrashRawRecord crash;
        string resolvedSourcePath;
        string playerPrevTail = null;
        if (File.Exists(target) && target.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            resolvedSourcePath = Path.GetFullPath(target);
            crash = JsonSerializer.Deserialize(File.ReadAllText(resolvedSourcePath, Encoding.UTF8), TelemetryJsonContext.Default.CrashRawRecord);
        }
        else
        {
            using var cap = CaptureHandle.Open(target);
            resolvedSourcePath = cap.SourcePath;
            string raw = cap.ReadText("crash_raw.json");
            if (!string.IsNullOrWhiteSpace(raw))
            {
                crash = JsonSerializer.Deserialize(raw, TelemetryJsonContext.Default.CrashRawRecord);
            }
            else
            {
                string bbRaw = cap.ReadText("blackbox.json");
                string prevLog = cap.ReadText("logs/Player-prev.log") ?? cap.ReadText("Player-prev.log");
                if (string.IsNullOrWhiteSpace(bbRaw) && string.IsNullOrWhiteSpace(prevLog))
                    throw new FileNotFoundException($"No crash_raw.json or blackbox.json found inside '{target}'.");

                crash = BuildUncleanExitCrashRecord(bbRaw, out playerPrevTail, prevLog);
            }
        }

        CrashSymbolizer.Enrich(crash, syms);
        if (asJson)
            WriteOutput(JsonSerializer.Serialize(crash, TelemetryJsonContext.Default.CrashRawRecord), outPath);
        else
        {
            string md = CrashSymbolizer.RenderMarkdown(crash);
            if (!string.IsNullOrWhiteSpace(playerPrevTail))
                md += "\n## Player-prev.log Tail\n```text\n" + playerPrevTail + "\n```\n";
            WriteOutput(md, outPath);
        }

        if (html)
        {
            var sum = new BundleSummary { SourceKind = "crash", Crash = crash };
            string htmlDir = Directory.Exists(resolvedSourcePath)
                ? resolvedSourcePath
                : (Path.GetDirectoryName(resolvedSourcePath) ?? Path.GetTempPath());
            string htmlPath = Path.Combine(htmlDir, "CRASH_REPORT.html");
            File.WriteAllText(htmlPath, ReportHtmlRenderer.Render(sum), Utf8NoBom);
            Console.Error.WriteLine($"Wrote {htmlPath}");
        }
        return 0;
    }

    internal static CrashRawRecord BuildUncleanExitCrashRecord(string blackboxJson, out string playerPrevTail, string playerPrevLog = null)
    {
        var rec = new CrashRawRecord
        {
            ExceptionCodeHex = "UNCLEAN_EXIT",
            ExceptionName = "Unclean Exit (no native crash_raw.json; e.g. Alt+F4 or process kill)",
            ThreadRole = "blackbox"
        };

        if (!string.IsNullOrWhiteSpace(blackboxJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(blackboxJson.TrimStart('\uFEFF'));
                var root = doc.RootElement;
                if (root.TryGetProperty("pid", out var pidEl) && pidEl.ValueKind == JsonValueKind.Number && pidEl.TryGetInt32(out int pid)) rec.Pid = pid;
                if (root.TryGetProperty("start_utc", out var utcEl) && utcEl.ValueKind == JsonValueKind.String) rec.CapturedUtc = utcEl.GetString() ?? string.Empty;
                if (root.TryGetProperty("wine_proton", out var wpEl) && wpEl.ValueKind == JsonValueKind.String) rec.WineProton = wpEl.GetString() ?? string.Empty;
                if (root.TryGetProperty("phase", out var phEl) && phEl.ValueKind == JsonValueKind.String) rec.Phase = phEl.GetString() ?? string.Empty;
                if (root.TryGetProperty("active_plugin", out var apEl) && apEl.ValueKind == JsonValueKind.String) rec.ActivePlugin = apEl.GetString() ?? string.Empty;

                string screen = root.TryGetProperty("screen_type", out var scEl) && scEl.ValueKind == JsonValueKind.String ? (scEl.GetString() ?? string.Empty) : string.Empty;
                bool inRaid = root.TryGetProperty("in_raid", out var irEl) && irEl.ValueKind == JsonValueKind.True;
                bool isLoading = root.TryGetProperty("is_loading", out var ilEl) && ilEl.ValueKind == JsonValueKind.True;
                long lastFrame = root.TryGetProperty("last_frame", out var lfEl) && lfEl.ValueKind == JsonValueKind.Number && lfEl.TryGetInt64(out long lf) ? lf : 0;
                rec.RipRegionKind = $"unclean_exit (screen={screen}, in_raid={inRaid}, is_loading={isLoading}, frame={lastFrame})";

                if (root.TryGetProperty("breadcrumbs", out var bcEl) && bcEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in bcEl.EnumerateArray())
                        rec.BlackBoxBreadcrumbs.Add(item.ValueKind == JsonValueKind.String ? (item.GetString() ?? string.Empty) : item.GetRawText());
                }
            }
            catch { }
        }

        if (!string.IsNullOrWhiteSpace(playerPrevLog))
        {
            var lines = playerPrevLog.Replace("\r\n", "\n").Split('\n')
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .TakeLast(25)
                .ToArray();
            playerPrevTail = lines.Length > 0 ? string.Join("\n", lines) : null;
        }
        else
        {
            playerPrevTail = null;
        }

        return rec;
    }

    private static int CmdLiveGet(string endpoint, string[] args)
    {
        string outPath = GetOpt(args, "--out", "-o");
        using var client = new LiveHttpClient();
        WriteOutput(client.GetRaw(endpoint), outPath);
        return 0;
    }

    private static int CmdCaps(string[] args)
    {
        string outPath = GetOpt(args, "--out", "-o");
        bool summary = HasFlag(args, "--summary");
        using var client = new LiveHttpClient();
        string raw = client.GetRaw("/capabilities");
        if (!summary)
        {
            WriteOutput(raw, outPath);
            return 0;
        }

        using var doc = JsonDocument.Parse(raw);
        var d = LiveHttpClient.UnwrapData(doc.RootElement);
        string StrList(string prop)
        {
            if (!d.TryGetProperty(prop, out var arr) || arr.ValueKind != JsonValueKind.Array) return "(none)";
            var items = arr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).ToArray();
            return items.Length > 0 ? string.Join(", ", items) : "(none)";
        }

        var sb = new StringBuilder();
        string ver = d.TryGetProperty("version", out var vp) ? vp.GetString() : "?";
        bool rc = d.TryGetProperty("remote_control_enabled", out var rcp) && rcp.ValueKind == JsonValueKind.True;
        sb.AppendLine($"# ODT-Telemetry {ver} Live Capabilities (remote_control={(rc ? "ON" : "OFF")})");
        sb.AppendLine($"- **Domains**: {StrList("domains")}");
        sb.AppendLine($"- **Snapshots**: {StrList("snapshots")}");
        sb.AppendLine($"- **Actions**: {StrList("actions")}");
        sb.AppendLine($"- **Probe Presets**: {StrList("probe_presets")}");
        if (d.TryGetProperty("mutators", out var muts) && muts.ValueKind == JsonValueKind.Array)
        {
            var prefixes = muts.EnumerateArray()
                .Where(m => m.ValueKind == JsonValueKind.Object && m.TryGetProperty("prefix", out _))
                .Select(m => m.GetProperty("prefix").GetString())
                .ToArray();
            sb.AppendLine($"- **Mutators**: {(prefixes.Length > 0 ? string.Join(", ", prefixes) : "(none)")}");
        }
        if (d.TryGetProperty("bus", out var bus) && bus.ValueKind == JsonValueKind.Object)
        {
            int cnt = bus.TryGetProperty("registered_count", out var bc) && bc.ValueKind == JsonValueKind.Number && bc.TryGetInt32(out int n) ? n : 0;
            sb.AppendLine($"- **TelemetryBus Contributors**: {cnt}");
        }
        WriteOutput(sb.ToString(), outPath);
        return 0;
    }

    private static int CmdAction(string[] args)
    {
        var pos = GetAllPositionals(args, jsonTakesValue: true);
        if (pos.Count == 0)
            throw new ArgumentException("Usage: telem action <domain>/<verb> [key=value ...] [--json '{...}' | --file path|-]");
        string first = pos[0];
        string route;
        int kvStart;
        if (first.Contains('/'))
        {
            route = "/action/" + first.TrimStart('/');
            kvStart = 1;
        }
        else
        {
            if (pos.Count < 2) throw new ArgumentException("Missing action verb.");
            route = $"/action/{first}/{pos[1]}";
            kvStart = 2;
        }

        string body;
        var kvPairs = pos.Skip(kvStart).Where(p => p.Contains('=')).ToList();
        if (kvPairs.Count > 0 && GetOpt(args, "--file") == null && GetOpt(args, "--json") == null)
        {
            body = BuildJsonFromKeyValuePairs(kvPairs);
        }
        else
        {
            body = ReadBodyArg(args);
        }
        string outPath = GetOpt(args, "--out", "-o");
        using var client = new LiveHttpClient(timeoutSec: 30.0);
        WriteOutput(client.PostJsonRaw(route, body), outPath);
        return 0;
    }

    internal static string BuildJsonFromKeyValuePairs(IReadOnlyList<string> pairs)
    {
        var sb = new StringBuilder("{");
        for (int i = 0; i < pairs.Count; i++)
        {
            int eq = pairs[i].IndexOf('=');
            if (eq <= 0) continue;
            string key = pairs[i].Substring(0, eq).Trim();
            string rawVal = pairs[i].Substring(eq + 1).Trim();
            if (sb.Length > 1) sb.Append(',');
            sb.Append(JsonStr(key)).Append(':').Append(FormatCoercedJsonValue(rawVal));
        }
        sb.Append('}');
        return sb.ToString();
    }

    private static string FormatCoercedJsonValue(string raw)
    {
        if (string.Equals(raw, "null", StringComparison.OrdinalIgnoreCase)) return "null";
        if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase)) return "true";
        if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase)) return "false";
        if (!raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long i64))
            return i64.ToString(CultureInfo.InvariantCulture);
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double f64) &&
            !double.IsNaN(f64) && !double.IsInfinity(f64) && (raw.Contains('.') || raw.Contains('e') || raw.Contains('E')))
            return f64.ToString(CultureInfo.InvariantCulture);
        return JsonStr(raw);
    }

    private static int CmdInspect(string[] args)
    {
        var targets = GetAllPositionals(args);
        if (targets.Count == 0)
            throw new ArgumentException("Usage: telem inspect <Type.Member|'@ue'|'@camera'> [...] [--summary] [--filter <rx>] [--non-public] [--max-items 20] [--instance-id N] [--scene name] (in PowerShell, quote '@...' aliases to prevent splatting)");

        bool nonPub = HasFlag(args, "--non-public");
        bool summary = HasFlag(args, "--summary");
        string filter = GetOpt(args, "--filter");
        int maxItems = GetIntOpt(args, "--max-items", 20);
        int? instId = GetOptIntNullable(args, "--instance-id");
        string scene = GetOpt(args, "--scene");
        string outPath = GetOpt(args, "--out", "-o");

        var sb = new StringBuilder("{\"queries\":[");
        for (int i = 0; i < targets.Count; i++)
        {
            string spec = targets[i];
            int dot = spec.LastIndexOf('.');
            string typeName = dot > 0 ? spec.Substring(0, dot) : spec;
            string member = dot > 0 ? spec.Substring(dot + 1) : string.Empty;
            if (i > 0) sb.Append(',');
            sb.Append($"{{\"op\":\"get_member\",\"type\":{JsonStr(typeName)},\"member\":{JsonStr(member)},\"include_non_public\":{(nonPub ? "true" : "false")},\"summary\":{(summary ? "true" : "false")},\"max_items\":{maxItems}");
            if (!string.IsNullOrEmpty(filter)) sb.Append($",\"filter\":{JsonStr(filter)}");
            if (instId.HasValue) sb.Append($",\"instance_id\":{instId.Value}");
            if (!string.IsNullOrEmpty(scene)) sb.Append($",\"scene\":{JsonStr(scene)}");
            sb.Append('}');
        }
        sb.Append("]}");

        using var client = new LiveHttpClient(timeoutSec: 15.0);
        string raw = client.PostJsonRaw("/action/core/inspect", sb.ToString());
        WriteOutput(raw, outPath);

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var d = LiveHttpClient.UnwrapData(doc.RootElement);
            if (d.TryGetProperty("results", out var res) && res.ValueKind == JsonValueKind.Array && res.GetArrayLength() > 0)
            {
                bool anyOk = false;
                foreach (var item in res.EnumerateArray())
                {
                    if (item.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True)
                    {
                        anyOk = true;
                        break;
                    }
                }
                if (!anyOk) return 2;
            }
        }
        catch { }
        return 0;
    }

    private static int CmdType(string[] args)
    {
        bool listAssemblies = HasFlag(args, "--assemblies");
        string searchQuery = GetOpt(args, "--search", "-s");
        string asmFilter = GetOpt(args, "--assembly", "-a");
        string nsFilter = GetOpt(args, "--namespace", "-n");
        bool listMode = HasFlag(args, "--list") || listAssemblies || searchQuery != null || !string.IsNullOrEmpty(asmFilter) || !string.IsNullOrEmpty(nsFilter);
        bool refresh = HasFlag(args, "--refresh");
        bool asJson = HasFlag(args, "--json");
        string outPath = GetOpt(args, "--out", "-o");

        if (listMode)
        {
            int limit = GetIntOpt(args, "--limit", 80);
            string q = searchQuery ?? GetPositional(args, 0) ?? string.Empty;
            var reqList = new StringBuilder("{");
            reqList.Append($"\"assemblies_only\":{(listAssemblies ? "true" : "false")}");
            reqList.Append($",\"limit\":{limit}");
            if (refresh) reqList.Append(",\"refresh\":true");
            if (!string.IsNullOrEmpty(q)) reqList.Append($",\"query\":{JsonStr(q)}");
            if (!string.IsNullOrEmpty(asmFilter)) reqList.Append($",\"assembly\":{JsonStr(asmFilter)}");
            if (!string.IsNullOrEmpty(nsFilter)) reqList.Append($",\"namespace\":{JsonStr(nsFilter)}");
            reqList.Append('}');

            using var listClient = new LiveHttpClient(timeoutSec: 25.0);
            string listRaw = listClient.PostJsonRaw("/action/il2cpp/list_types", reqList.ToString());
            if (asJson)
            {
                WriteOutput(listRaw, outPath);
                return 0;
            }

            using var ldoc = JsonDocument.Parse(listRaw);
            var ld = LiveHttpClient.UnwrapData(ldoc.RootElement);
            string LS(JsonElement el, string name) => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : "";
            int LI(JsonElement el, string name) => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) ? n : 0;

            var lsb = new StringBuilder();
            if (listAssemblies)
            {
                lsb.AppendLine($"# Loaded IL2CPP Assemblies ({LI(ld, "matched_assemblies")} / {LI(ld, "total_assemblies")} total, {LI(ld, "total_types"):N0} classes)");
                lsb.AppendLine();
                lsb.AppendLine("| Assembly | Classes | Namespaces |");
                lsb.AppendLine("|---|---:|---:|");
                if (ld.TryGetProperty("assemblies", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in arr.EnumerateArray())
                        lsb.AppendLine($"| `{LS(a, "assembly")}` | {LI(a, "class_count")} | {LI(a, "namespaces_count")} |");
                }
            }
            else
            {
                lsb.AppendLine($"# Live IL2CPP Types ({LI(ld, "returned")} shown / {LI(ld, "total_matched")} matched / {LI(ld, "total_types_indexed"):N0} indexed)");
                var filters = new List<string>();
                if (!string.IsNullOrEmpty(q)) filters.Add($"query=`{q}`");
                if (!string.IsNullOrEmpty(asmFilter)) filters.Add($"assembly=`{asmFilter}`");
                if (!string.IsNullOrEmpty(nsFilter)) filters.Add($"namespace=`{nsFilter}`");
                if (filters.Count > 0) lsb.AppendLine($"- **Filters**: {string.Join(" | ", filters)}");
                lsb.AppendLine();
                lsb.AppendLine("| Full Name | Assembly | Token | Kind |");
                lsb.AppendLine("|---|---|---|---|");
                if (ld.TryGetProperty("types", out var tArr) && tArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var t in tArr.EnumerateArray())
                    {
                        bool isVt = t.TryGetProperty("is_value_type", out var vt) && vt.ValueKind == JsonValueKind.True;
                        bool isGen = t.TryGetProperty("is_generic", out var gn) && gn.ValueKind == JsonValueKind.True;
                        string kind = isVt ? (isGen ? "struct<T>" : "struct") : (isGen ? "class<T>" : "class");
                        lsb.AppendLine($"| `{LS(t, "full_name")}` | `{LS(t, "assembly")}` | `{LS(t, "token")}` | {kind} |");
                    }
                }
                if (ld.TryGetProperty("truncated", out var tr) && tr.ValueKind == JsonValueKind.True)
                    lsb.AppendLine($"\n*(Showing first {LI(ld, "returned")} of {LI(ld, "total_matched")} matches; narrow with `--search`, `--assembly`, `--namespace`, or raise `--limit`)*");
            }

            WriteOutput(lsb.ToString(), outPath);
            return 0;
        }

        string target = GetPositional(args, 0)
            ?? throw new ArgumentException("Usage: telem type <TypeName|'@ue'|'@camera'|'@player'> [--filter <substr>] | telem type --assemblies | telem type --search <substr> [--assembly <name>] [--namespace <prefix>] [--limit 80] (in PowerShell, quote '@...' aliases to prevent splatting)");
        string filter = GetOpt(args, "--filter", "--method-filter");
        bool includeInherited = !HasFlag(args, "--declared-only");
        bool includeMethods = !HasFlag(args, "--no-methods");
        bool includeInheritedMethods = HasFlag(args, "--inherited-methods");
        bool showStatic = HasFlag(args, "--static");
        int maxMethods = GetIntOpt(args, "--max-methods", 80);

        var req = new StringBuilder("{");
        req.Append($"\"type\":{JsonStr(target)}");
        req.Append($",\"include_inherited\":{(includeInherited ? "true" : "false")}");
        req.Append($",\"include_methods\":{(includeMethods ? "true" : "false")}");
        req.Append($",\"include_inherited_methods\":{(includeInheritedMethods ? "true" : "false")}");
        req.Append($",\"max_methods\":{maxMethods}");
        if (!string.IsNullOrEmpty(filter)) req.Append($",\"method_filter\":{JsonStr(filter)}");
        req.Append('}');

        using var client = new LiveHttpClient(timeoutSec: 20.0);
        string raw = client.PostJsonRaw("/action/il2cpp/dump_type", req.ToString());
        using var doc = JsonDocument.Parse(raw);
        var d = LiveHttpClient.UnwrapData(doc.RootElement);
        bool notFound = d.TryGetProperty("found", out var foundEl) && foundEl.ValueKind == JsonValueKind.False;
        if (asJson)
        {
            WriteOutput(raw, outPath);
            return notFound ? 2 : 0;
        }

        string S(JsonElement el, string name) => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : "";
        int I(JsonElement el, string name) => el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) ? n : 0;

        if (notFound)
        {
            var msb = new StringBuilder();
            msb.AppendLine($"# Type Not Found: `{S(d, "query")}`");
            string errMsg = S(d, "error");
            if (!string.IsNullOrEmpty(errMsg)) msb.AppendLine($"- {errMsg}");
            if (d.TryGetProperty("candidates", out var cands) && cands.ValueKind == JsonValueKind.Array && cands.GetArrayLength() > 0)
            {
                msb.AppendLine();
                msb.AppendLine($"## Did You Mean ({cands.GetArrayLength()} shown / {I(d, "candidates_count")} matched)");
                msb.AppendLine("| Full Name | Assembly | Token |");
                msb.AppendLine("|---|---|---|");
                foreach (var c in cands.EnumerateArray())
                    msb.AppendLine($"| `{S(c, "full_name")}` | `{S(c, "assembly")}` | `{S(c, "token")}` |");
            }
            WriteOutput(msb.ToString(), outPath);
            return 2;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"# IL2CPP Type Layout: `{S(d, "class_name")}` (`{S(d, "assembly")}`)");
        sb.AppendLine($"- **Class Ptr**: `{S(d, "class_ptr")}` | **Token**: `{S(d, "type_token")}` | **Instance Size**: `{I(d, "instance_size")}` bytes (`{S(d, "instance_size_hex")}`)");
        if (d.TryGetProperty("inheritance", out var inh) && inh.ValueKind == JsonValueKind.Array)
        {
            var chain = inh.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()).ToArray();
            if (chain.Length > 0) sb.AppendLine($"- **Inheritance**: `{string.Join(" -> ", chain)}`");
        }

        if (d.TryGetProperty("enum_values", out var evals) && evals.ValueKind == JsonValueKind.Array && evals.GetArrayLength() > 0)
        {
            var evRows = evals.EnumerateArray().ToList();
            if (!string.IsNullOrEmpty(filter))
                evRows = evRows.Where(e => S(e, "name").IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            sb.AppendLine();
            sb.AppendLine($"## Enum Values ({evRows.Count} shown / {I(d, "enum_values_count")} total)");
            if (evRows.Count > 0)
            {
                sb.AppendLine("| Name | Value | Hex |");
                sb.AppendLine("|---|---:|---|");
                foreach (var ev in evRows.Take(120))
                {
                    long valNum = ev.TryGetProperty("value", out var vv) && vv.TryGetInt64(out long lv) ? lv : 0L;
                    sb.AppendLine($"| `{S(ev, "name")}` | `{valNum}` | `{S(ev, "hex")}` |");
                }
                if (evRows.Count > 120) sb.AppendLine($"*(+{evRows.Count - 120} more enum values; pass `--filter` or `--json`)*");
            }
        }

        int instTotal = I(d, "instance_fields_count");
        if (d.TryGetProperty("instance_fields", out var flds) && flds.ValueKind == JsonValueKind.Array)
        {
            var rows = flds.EnumerateArray().ToList();
            if (!string.IsNullOrEmpty(filter))
                rows = rows.Where(f => S(f, "name").IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 || S(f, "type").IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            sb.AppendLine();
            sb.AppendLine($"## Instance Fields ({rows.Count} shown / {instTotal} total)");
            if (rows.Count > 0)
            {
                sb.AppendLine("| Offset | Field | Type | Declaring |");
                sb.AppendLine("|---|---|---|---|");
                foreach (var f in rows.Take(80))
                    sb.AppendLine($"| `{S(f, "offset_hex")}` | `{S(f, "name")}` | `{S(f, "type")}` | `{S(f, "declaring_type")}` |");
                if (rows.Count > 80) sb.AppendLine($"*(+{rows.Count - 80} more fields; pass `--filter` or `--json`)*");
            }
        }

        int staticTotal = I(d, "static_fields_count");
        bool renderStatic = showStatic || (instTotal == 0 && staticTotal > 0 && !(d.TryGetProperty("enum_values", out var evCheck) && evCheck.ValueKind == JsonValueKind.Array && evCheck.GetArrayLength() > 0));
        if (renderStatic && d.TryGetProperty("static_fields", out var sflds) && sflds.ValueKind == JsonValueKind.Array && sflds.GetArrayLength() > 0)
        {
            var srows = sflds.EnumerateArray().ToList();
            if (!string.IsNullOrEmpty(filter))
                srows = srows.Where(f => S(f, "name").IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0 || S(f, "type").IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            sb.AppendLine();
            sb.AppendLine($"## Static / Const Fields ({srows.Count} shown / {staticTotal} total)");
            if (srows.Count > 0)
            {
                sb.AppendLine("| Offset | Field | Type | Kind | Declaring |");
                sb.AppendLine("|---|---|---|---|---|");
                foreach (var f in srows.Take(80))
                {
                    bool isConst = f.TryGetProperty("is_const", out var cv) && cv.ValueKind == JsonValueKind.True;
                    sb.AppendLine($"| `{S(f, "offset_hex")}` | `{S(f, "name")}` | `{S(f, "type")}` | {(isConst ? "const" : "static")} | `{S(f, "declaring_type")}` |");
                }
                if (srows.Count > 80) sb.AppendLine($"*(+{srows.Count - 80} more static fields; pass `--filter` or `--json`)*");
            }
        }

        if (includeMethods && d.TryGetProperty("methods", out var meths) && meths.ValueKind == JsonValueKind.Array && meths.GetArrayLength() > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"## Methods ({meths.GetArrayLength()} shown / {I(d, "methods_matched")} matched)");
            sb.AppendLine("| RVA | Slot | Token | Signature |");
            sb.AppendLine("|---|---:|---|---|");
            foreach (var m in meths.EnumerateArray())
            {
                string rva = S(m, "rva");
                string slot = m.TryGetProperty("vtable_slot", out var sv) && sv.ValueKind == JsonValueKind.Number && sv.TryGetInt32(out int sn) ? sn.ToString() : "-";
                sb.AppendLine($"| `{(string.IsNullOrEmpty(rva) ? "-" : rva)}` | {slot} | `{S(m, "token")}` | `{S(m, "signature")}` |");
            }
        }

        WriteOutput(sb.ToString(), outPath);
        return 0;
    }

    private static int CmdRva(string[] args)
    {
        var addrs = GetAllPositionals(args);
        if (addrs.Count == 0)
            throw new ArgumentException("Usage: telem rva <0xRVA|0xVA> [0xRVA2 ...] [--no-sig] [--offline] [--json]");
        bool sig = !HasFlag(args, "--no-sig");
        bool offlineOnly = HasFlag(args, "--offline");
        bool asJson = HasFlag(args, "--json");
        string outPath = GetOpt(args, "--out", "-o");

        if (!offlineOnly)
        {
            try
            {
                var req = new StringBuilder("{\"signature\":");
                req.Append(sig ? "true" : "false").Append(",\"addresses\":[");
                for (int i = 0; i < addrs.Count; i++)
                {
                    if (i > 0) req.Append(',');
                    req.Append(JsonStr(addrs[i]));
                }
                req.Append("]}");
                using var client = new LiveHttpClient(timeoutSec: 5.0);
                string raw = client.PostJsonRaw("/action/il2cpp/resolve_rva", req.ToString());
                if (asJson)
                {
                    WriteOutput(raw, outPath);
                    return 0;
                }
                using var doc = JsonDocument.Parse(raw);
                var d = LiveHttpClient.UnwrapData(doc.RootElement);
                var sb = new StringBuilder();
                if (d.TryGetProperty("Resolved", out var res) || d.TryGetProperty("resolved", out res))
                {
                    foreach (var prop in res.EnumerateObject())
                        sb.AppendLine($"{prop.Name} -> {prop.Value.GetString()}  [live]");
                }
                WriteOutput(sb.ToString(), outPath);
                return 0;
            }
            catch
            {
                // Fall back cleanly to offline MethodAddressToToken.db / methods.tsv resolution
            }
        }

        string sptRoot = HostPaths.ResolveSptRoot();
        var outSb = new StringBuilder();
        if (asJson) outSb.Append("{\n  \"mode\": \"offline\",\n  \"resolved\": {\n");
        for (int i = 0; i < addrs.Count; i++)
        {
            string rawA = addrs[i].Trim();
            string clean = rawA.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? rawA.Substring(2) : rawA;
            string sym = "?";
            string src = "unresolved";
            if (ulong.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong rva) &&
                CrashSymbolizer.TryResolveOfflineIl2CppRva(rva, sptRoot, out string foundSym, out string foundSrc))
            {
                sym = foundSym;
                src = foundSrc;
            }
            if (asJson)
            {
                outSb.Append("    ").Append(JsonStr(rawA)).Append(": ").Append(JsonStr(sym));
                outSb.Append(i + 1 < addrs.Count ? ",\n" : "\n");
            }
            else
            {
                outSb.AppendLine($"{rawA} -> {sym}  [offline:{src}]");
            }
        }
        if (asJson) outSb.Append("  }\n}\n");
        WriteOutput(outSb.ToString(), outPath);
        return 0;
    }

    private static int CmdFlush(string[] args)
    {
        int sec = GetIntOpt(args, "--seconds", 60);
        string tag = GetOpt(args, "--tag") ?? "replay";
        string outPath = GetOpt(args, "--out", "-o");
        using var client = new LiveHttpClient(timeoutSec: 30.0);
        WriteOutput(client.PostJsonRaw("/capture/flush", $"{{\"seconds\":{sec},\"tag\":{JsonStr(tag)}}}"), outPath);
        return 0;
    }

    private static int CmdEval(string[] args)
    {
        string fileArg = GetOpt(args, "--file");
        bool reset = HasFlag(args, "--reset");
        bool inspectRes = HasFlag(args, "--inspect");
        int maxItems = GetIntOpt(args, "--max-items", 20);
        string usingNs = GetOpt(args, "--using");
        string outPath = GetOpt(args, "--out", "-o");

        string code;
        if (!string.IsNullOrEmpty(fileArg))
        {
            code = fileArg == "-" ? Console.In.ReadToEnd() : File.ReadAllText(fileArg, Encoding.UTF8);
        }
        else if (HasFlag(args, "--stdin"))
        {
            code = Console.In.ReadToEnd();
        }
        else
        {
            var pos = GetAllPositionals(args);
            if (pos.Count > 0) code = string.Join(" ", pos);
            else if (HasReadyRedirectedStdin()) code = Console.In.ReadToEnd();
            else code = string.Empty;
        }

        if (string.IsNullOrWhiteSpace(code) && !reset)
            throw new ArgumentException("Usage: telem eval \"<code>\" [--file <path|->|--stdin] [--reset] [--inspect] [--using <ns>] [--max-items 20]");

        var sb = new StringBuilder("{");
        sb.Append($"\"code\":{JsonStr(code)}");
        sb.Append($",\"reset\":{(reset ? "true" : "false")}");
        sb.Append($",\"inspect\":{(inspectRes ? "true" : "false")}");
        sb.Append($",\"max_items\":{maxItems}");
        if (!string.IsNullOrWhiteSpace(usingNs))
        {
            var parts = usingNs.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            sb.Append(",\"add_usings\":[");
            for (int i = 0; i < parts.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(JsonStr(parts[i]));
            }
            sb.Append(']');
        }
        sb.Append('}');

        using var client = new LiveHttpClient(timeoutSec: 30.0);
        string raw = client.PostJsonRaw("/action/ue/eval", sb.ToString());
        WriteOutput(raw, outPath);

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var d = LiveHttpClient.UnwrapData(doc.RootElement);
            if (d.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.False)
                return 2;
        }
        catch { }
        return 0;
    }

    private static int CmdUe(string[] args)
    {
        var pos = GetAllPositionals(args);
        string sub = pos.Count > 0 ? pos[0].Trim().ToLowerInvariant() : "status";
        string outPath = GetOpt(args, "--out", "-o");
        using var client = new LiveHttpClient(timeoutSec: 20.0);

        if (sub == "status" || sub == "snap")
        {
            WriteOutput(client.GetRaw("/snapshot/ue"), outPath);
            return 0;
        }

        if (sub == "inspect")
        {
            if (HasFlag(args, "--close-all"))
            {
                WriteOutput(client.PostJsonRaw("/action/ue/inspect", "{\"close_all\":true}"), outPath);
                return 0;
            }
            string spec = pos.Count > 1 ? pos[1] : null;
            int? instId = GetOptIntNullable(args, "--instance-id");
            string scene = GetOpt(args, "--scene");
            bool showUi = !HasFlag(args, "--no-show");
            if (string.IsNullOrWhiteSpace(spec) && !instId.HasValue)
                throw new ArgumentException("Usage: telem ue inspect <'@camera'|'@player'|Type.Member> [--instance-id N] [--scene name] [--no-show] [--close-all] (in PowerShell, quote '@...' aliases to prevent splatting)");

            var sb = new StringBuilder("{");
            sb.Append($"\"show_ui\":{(showUi ? "true" : "false")}");
            if (!string.IsNullOrWhiteSpace(spec))
            {
                int dot = spec.LastIndexOf('.');
                string typeName = dot > 0 ? spec.Substring(0, dot) : spec;
                string member = dot > 0 ? spec.Substring(dot + 1) : string.Empty;
                sb.Append($",\"type\":{JsonStr(typeName)}");
                if (!string.IsNullOrEmpty(member)) sb.Append($",\"member\":{JsonStr(member)}");
            }
            if (instId.HasValue) sb.Append($",\"instance_id\":{instId.Value}");
            if (!string.IsNullOrEmpty(scene)) sb.Append($",\"scene\":{JsonStr(scene)}");
            sb.Append('}');
            WriteOutput(client.PostJsonRaw("/action/ue/inspect", sb.ToString()), outPath);
            return 0;
        }

        if (sub == "hooks")
        {
            string op = pos.Count > 1 ? pos[1].Trim().ToLowerInvariant() : "list";
            if (op == "list")
            {
                WriteOutput(client.PostJsonRaw("/action/ue/hooks", "{\"op\":\"list\"}"), outPath);
                return 0;
            }
            if (pos.Count < 3 || !int.TryParse(pos[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
                throw new ArgumentException("Usage: telem ue hooks [list | toggle <index> | delete <index>]");
            WriteOutput(client.PostJsonRaw("/action/ue/hooks", $"{{\"op\":{JsonStr(op)},\"index\":{idx}}}"), outPath);
            return 0;
        }

        if (sub == "ui")
        {
            bool hasShow = HasFlag(args, "--show");
            bool hasHide = HasFlag(args, "--hide");
            string mouse = GetOpt(args, "--mouse");
            var sb = new StringBuilder("{");
            bool first = true;
            if (hasShow || hasHide)
            {
                sb.Append($"\"show\":{(hasShow ? "true" : "false")}");
                first = false;
            }
            if (!string.IsNullOrWhiteSpace(mouse))
            {
                if (!first) sb.Append(',');
                sb.Append($"\"mouse_inspect\":{JsonStr(mouse)}");
            }
            sb.Append('}');
            WriteOutput(client.PostJsonRaw("/action/ue/ui", sb.ToString()), outPath);
            return 0;
        }

        throw new ArgumentException($"Unknown 'telem ue' subcommand '{sub}'. Expected: status, inspect, hooks, or ui.");
    }

    private static int CmdProbe(string[] args)
    {
        string outPath = GetOpt(args, "--out", "-o");
        if (HasFlag(args, "--last"))
        {
            string probesDir = Path.Combine(HostPaths.ResolveCapturesDir(), "_probes");
            if (Directory.Exists(probesDir))
            {
                string newest = Directory.GetFiles(probesDir, "*.json").OrderByDescending(f => File.GetLastWriteTimeUtc(f)).FirstOrDefault();
                if (newest != null) { WriteOutput(File.ReadAllText(newest, Encoding.UTF8), outPath); return 0; }
            }
            using var c2 = new LiveHttpClient();
            WriteOutput(c2.GetRaw("/probe/status"), outPath);
            return 0;
        }

        string posPreset = GetPositional(args, 0, jsonTakesValue: true);
        bool hasCustomSpec = GetOpt(args, "--file") != null || GetOpt(args, "--json") != null || (posPreset == null && HasReadyRedirectedStdin());
        string preset = posPreset ?? "mods";
        double dur = Math.Clamp(GetDoubleOpt(args, "--duration", 5.0), 0.5, 60.0);
        bool callers = !HasFlag(args, "--no-callers");
        bool noSave = HasFlag(args, "--no-save");

        using var client = new LiveHttpClient(timeoutSec: 30.0);
        string body = hasCustomSpec
            ? ReadBodyArg(args)
            : $"{{\"preset\":{JsonStr(preset)},\"duration_sec\":{dur.ToString("F2", CultureInfo.InvariantCulture)},\"capture_callers\":{(callers ? "true" : "false")}}}";
        string label = hasCustomSpec ? "custom" : preset;
        client.PostJsonRaw("/probe/run", body);
        string result = PollUntilNotRunning(client, "/probe/status", dur + 15.0);

        if (!noSave)
        {
            string probesDir = Path.Combine(HostPaths.ResolveCapturesDir(), "_probes");
            Directory.CreateDirectory(probesDir);
            string saved = Path.Combine(probesDir, $"{DateTime.Now:yyyyMMdd-HHmmss}_{label}.json");
            File.WriteAllText(saved, result, Utf8NoBom);
            Console.Error.WriteLine($"Saved probe result to {saved}");
        }
        WriteOutput(result, outPath);
        return 0;
    }

    private static string PollUntilNotRunning(LiveHttpClient client, string statusPath, double maxWaitSec)
    {
        var deadline = DateTime.UtcNow.AddSeconds(Math.Max(2.0, maxWaitSec));
        string lastRaw = "{}";
        System.Threading.Thread.Sleep(250);
        while (DateTime.UtcNow < deadline)
        {
            lastRaw = client.GetRaw(statusPath);
            try
            {
                using var doc = JsonDocument.Parse(lastRaw);
                var d = LiveHttpClient.UnwrapData(doc.RootElement);
                if (d.TryGetProperty("running", out var r) && r.ValueKind == JsonValueKind.False)
                    return lastRaw;
            }
            catch { }
            System.Threading.Thread.Sleep(250);
        }
        return lastRaw;
    }

    private static int CmdGpuProbe(string[] args)
    {
        double dur = Math.Clamp(GetDoubleOpt(args, "--duration", 3.0), 0.5, 15.0);
        bool trackBuffers = !HasFlag(args, "--no-buffers");
        bool hookD3d = !HasFlag(args, "--no-d3d-hook");
        string cam = GetOpt(args, "--camera");
        bool asJson = HasFlag(args, "--json");
        string outPath = GetOpt(args, "--out", "-o");
        return LiveOrchestrator.RunGpuProbeFormatted(dur, trackBuffers, hookD3d, cam, asJson, outPath);
    }

    private static int CmdNProbe(string[] args)
    {
        string outPath = GetOpt(args, "--out", "-o");
        bool asJson = HasFlag(args, "--json");
        string first = GetPositional(args, 0);

        if (string.Equals(first, "stop", StringComparison.OrdinalIgnoreCase))
        {
            using var c = new LiveHttpClient(timeoutSec: 15.0);
            string raw = c.PostJsonRaw("/nprobe/stop", "{}");
            WriteOutput(asJson ? raw : FormatNativeProbeMarkdown(raw), outPath);
            return 0;
        }

        if (HasFlag(args, "--last") || string.Equals(first, "status", StringComparison.OrdinalIgnoreCase))
        {
            using var c = new LiveHttpClient(timeoutSec: 10.0);
            string raw = c.GetRaw("/nprobe/status");
            WriteOutput(asJson ? raw : FormatNativeProbeMarkdown(raw), outPath);
            return 0;
        }

        if (string.Equals(first, "peek", StringComparison.OrdinalIgnoreCase))
        {
            string target = GetPositional(args, 1)
                ?? throw new ArgumentException("Usage: telem nprobe peek <Module!0xRVA|0xAddr> [--chain 0x8,0x10] [--bytes 64] [--json]");
            // Validate locally for crisp error messages
            NativeProbeSpecParser.ParseTarget(target);
            string chainStr = GetOpt(args, "--chain");
            if (!string.IsNullOrWhiteSpace(chainStr))
                NativeProbeSpecParser.ParseChainOffsets(chainStr);
            int bytes = Math.Clamp(GetIntOpt(args, "--bytes", 64), 1, 256);

            var sb = new StringBuilder("{");
            sb.Append($"\"target\":{JsonStr(target)},\"bytes\":{bytes}");
            if (!string.IsNullOrWhiteSpace(chainStr))
                sb.Append($",\"chain\":{JsonStr(chainStr)}");
            sb.Append('}');

            using var c = new LiveHttpClient(timeoutSec: 15.0);
            string raw = c.PostJsonRaw("/nprobe/peek", sb.ToString());
            WriteOutput(asJson ? raw : FormatNativePeekMarkdown(raw), outPath);
            return IsJsonPayloadFailure(raw) ? 2 : 0;
        }

        // Run mode: either --file <spec.json|-> / stdin JSON, or single-site positional target
        string fileOpt = GetOpt(args, "--file");
        bool hasMultiSpec = !string.IsNullOrWhiteSpace(fileOpt) || (string.IsNullOrWhiteSpace(first) && HasReadyRedirectedStdin());
        double dur = Math.Clamp(GetDoubleOpt(args, "--duration", 3.0), 0.25, 15.0);
        string body;
        if (hasMultiSpec)
        {
            body = !string.IsNullOrWhiteSpace(fileOpt)
                ? (fileOpt == "-" ? Console.In.ReadToEnd() : File.ReadAllText(fileOpt, Encoding.UTF8))
                : Console.In.ReadToEnd();
            if (string.IsNullOrWhiteSpace(body))
                throw new ArgumentException("Empty native probe spec JSON.");
            try
            {
                using var specDoc = JsonDocument.Parse(body);
                if (specDoc.RootElement.TryGetProperty("duration_sec", out var durProp) && durProp.ValueKind == JsonValueKind.Number)
                    dur = Math.Clamp(durProp.GetDouble(), 0.25, 15.0);
            }
            catch (JsonException jex)
            {
                throw new ArgumentException($"Invalid native probe spec JSON: {jex.Message}");
            }
        }
        else
        {
            string target = first;
            if (string.Equals(target, "run", StringComparison.OrdinalIgnoreCase))
                target = GetPositional(args, 1);
            if (string.IsNullOrWhiteSpace(target))
                throw new ArgumentException("Usage: telem nprobe <Module!0xRVA> [--sample <expr>] [--duration 3] [--expected <hex>] [--patch-len N] [--allow-jmp] [--json] | telem nprobe peek <target> | telem nprobe --file <spec.json|->");

            // Validate locally before making the HTTP round-trip
            NativeProbeSpecParser.ParseTarget(target);
            string sample = GetOpt(args, "--sample") ?? "none";
            NativeProbeSpecParser.ParseSampleExpr(sample);
            string expectedHex = GetOpt(args, "--expected");
            if (!string.IsNullOrWhiteSpace(expectedHex))
                NativeProbeSpecParser.ParseHexBytes(expectedHex);
            string label = GetOpt(args, "--label");
            int? patchLen = GetOptIntNullable(args, "--patch-len");
            bool allowJmp = HasFlag(args, "--allow-jmp");

            var sb = new StringBuilder("{");
            sb.Append($"\"duration_sec\":{dur.ToString("F2", CultureInfo.InvariantCulture)},\"sites\":[{{");
            sb.Append($"\"target\":{JsonStr(target)},\"sample\":{JsonStr(sample)}");
            if (!string.IsNullOrWhiteSpace(label)) sb.Append($",\"label\":{JsonStr(label)}");
            if (!string.IsNullOrWhiteSpace(expectedHex)) sb.Append($",\"expected_hex\":{JsonStr(expectedHex)}");
            if (patchLen.HasValue && patchLen.Value > 0) sb.Append($",\"patch_len\":{patchLen.Value}");
            if (allowJmp) sb.Append(",\"allow_jmp_entry\":true");
            sb.Append("}]}");
            body = sb.ToString();
        }

        using var client = new LiveHttpClient(timeoutSec: 30.0);
        client.PostJsonRaw("/nprobe/run", body);
        string result = PollUntilNotRunning(client, "/nprobe/status", dur + 15.0);
        WriteOutput(asJson ? result : FormatNativeProbeMarkdown(result), outPath);
        return IsJsonPayloadFailure(result) ? 2 : 0;
    }

    private static bool IsJsonPayloadFailure(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return true;
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var d = LiveHttpClient.UnwrapData(doc.RootElement);
            if (d.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.False)
                return true;
            if (d.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(errEl.GetString()))
                return true;
            if (d.TryGetProperty("last_error", out var leEl) && leEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(leEl.GetString()))
                return true;
        }
        catch { }
        return false;
    }

    private static string FormatNativePeekMarkdown(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var d = LiveHttpClient.UnwrapData(doc.RootElement);
            var sb = new StringBuilder(512);
            bool ok = d.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            if (!ok)
            {
                string err = d.TryGetProperty("error", out var eEl) ? eEl.GetString() : "Peek failed";
                return $"# Native Peek Failed\n\n- **Error**: {err}\n";
            }

            string addr = d.TryGetProperty("address", out var aEl) ? aEl.GetString() : "?";
            string mod = d.TryGetProperty("module", out var mEl) ? mEl.GetString() : null;
            string rva = d.TryGetProperty("rva", out var rEl) ? rEl.GetString() : null;
            string sym = d.TryGetProperty("symbol", out var sEl) ? sEl.GetString() : null;
            int readLen = d.TryGetProperty("bytes_read", out var bEl) && bEl.TryGetInt32(out int bl) ? bl : 0;

            sb.AppendLine($"# Native Peek: `{(!string.IsNullOrEmpty(mod) ? $"{mod}!{rva}" : addr)}`");
            sb.AppendLine();
            sb.AppendLine($"- **Address**: `{addr}`{(string.IsNullOrEmpty(sym) ? "" : $" (`{sym}`)")} | **Read**: {readLen} bytes");
            if (d.TryGetProperty("chain", out var ch) && ch.ValueKind == JsonValueKind.Array && ch.GetArrayLength() > 1)
            {
                var steps = new List<string>();
                foreach (var st in ch.EnumerateArray()) steps.Add(st.GetString() ?? "?");
                sb.AppendLine($"- **Chain**: `{string.Join(" -> ", steps)}`");
            }
            if (d.TryGetProperty("decoded", out var dec) && dec.ValueKind == JsonValueKind.Object)
            {
                string g(string k) => dec.TryGetProperty(k, out var v) ? v.ToString() : "-";
                sb.AppendLine($"- **Decoded @+0**: `u8={g("u8")}` | `i32={g("i32")}` | `u32={g("u32")}` | `i64={g("i64")}` | `u64={g("u64")}` | `f32={g("f32")}` | `ptr={g("ptr")}`");
            }
            if (d.TryGetProperty("code_preview", out var cp) && cp.ValueKind == JsonValueKind.Object)
            {
                bool probeable = cp.TryGetProperty("probeable", out var pEl) && pEl.ValueKind == JsonValueKind.True;
                int autoLen = cp.TryGetProperty("auto_patch_len", out var alEl) && alEl.TryGetInt32(out int al) ? al : 0;
                bool startsJmp = cp.TryGetProperty("starts_with_jmp", out var jEl) && jEl.ValueKind == JsonValueKind.True;
                sb.AppendLine($"- **Code Preview**: `probeable={probeable}` | `auto_patch_len={autoLen}` | `starts_with_jmp={startsJmp}`");
            }
            if (d.TryGetProperty("hex", out var hx))
            {
                sb.AppendLine();
                sb.AppendLine("```");
                sb.AppendLine(hx.GetString());
                sb.AppendLine("```");
            }
            return sb.ToString();
        }
        catch
        {
            return raw;
        }
    }

    private static string FormatNativeProbeMarkdown(string raw)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            var d = LiveHttpClient.UnwrapData(doc.RootElement);
            var sb = new StringBuilder(1024);
            double durMs = d.TryGetProperty("duration_ms", out var durEl) && durEl.TryGetDouble(out double dm) ? dm : 0.0;
            int frames = d.TryGetProperty("frames_elapsed", out var frEl) && frEl.TryGetInt32(out int fr) ? fr : 0;
            string reason = d.TryGetProperty("stop_reason", out var srEl) ? srEl.GetString() : null;
            string err = d.TryGetProperty("error", out var erEl) && erEl.ValueKind == JsonValueKind.String ? erEl.GetString() : null;

            sb.AppendLine($"# Native Counter / Histogram Probe ({durMs:F1} ms{(frames > 0 ? $", {frames} frames" : "")}{(string.IsNullOrEmpty(reason) ? "" : $", {reason}")})");
            if (!string.IsNullOrEmpty(err))
                sb.AppendLine($"\n> **Error**: {err}");
            sb.AppendLine();

            if (!d.TryGetProperty("sites", out var sites) || sites.ValueKind != JsonValueKind.Array || sites.GetArrayLength() == 0)
            {
                sb.AppendLine("_No probe sites recorded._");
                return sb.ToString();
            }

            sb.AppendLine("| Site | Target | Calls | Calls/fr | Calls/s | Sampled | Min | Mean | Max | Stolen |");
            sb.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|");
            foreach (var s in sites.EnumerateArray())
            {
                string lbl = s.TryGetProperty("label", out var l) ? l.GetString() : "?";
                string mod = s.TryGetProperty("module", out var m) ? m.GetString() : "";
                string rva = s.TryGetProperty("rva", out var rv) ? rv.GetString() : "";
                string tgt = string.IsNullOrEmpty(mod) ? rva : $"{mod}!{rva}";
                long calls = s.TryGetProperty("calls", out var c) && c.TryGetInt64(out long cv) ? cv : 0;
                double cpf = s.TryGetProperty("calls_per_frame", out var cf) && cf.TryGetDouble(out double cfv) ? cfv : 0;
                double cps = s.TryGetProperty("calls_per_sec", out var cs) && cs.TryGetDouble(out double csv) ? csv : 0;
                long samp = s.TryGetProperty("sampled", out var sm) && sm.TryGetInt64(out long smv) ? smv : 0;
                string minS = s.TryGetProperty("min", out var mn) && mn.ValueKind == JsonValueKind.Number ? mn.ToString() : "-";
                string meanS = s.TryGetProperty("mean", out var me) && me.ValueKind == JsonValueKind.Number ? me.GetDouble().ToString("F2", CultureInfo.InvariantCulture) : "-";
                string maxS = s.TryGetProperty("max", out var mx) && mx.ValueKind == JsonValueKind.Number ? mx.ToString() : "-";
                int slen = s.TryGetProperty("stolen_len", out var sl) && sl.TryGetInt32(out int slv) ? slv : 0;
                sb.AppendLine($"| `{lbl}` | `{tgt}` | {calls:N0} | {cpf:F1} | {cps:N0} | {samp:N0} | {minS} | {meanS} | {maxS} | {slen}B |");
            }

            foreach (var s in sites.EnumerateArray())
            {
                string lbl = s.TryGetProperty("label", out var l) ? l.GetString() : "?";
                bool isRet = s.TryGetProperty("is_retaddr", out var ir) && ir.ValueKind == JsonValueKind.True;
                sb.AppendLine();
                sb.AppendLine($"## `{lbl}`");
                if (s.TryGetProperty("orig_bytes", out var ob))
                {
                    string caveStr = s.TryGetProperty("cave", out var cvEl) && cvEl.ValueKind == JsonValueKind.String ? cvEl.GetString() : "?";
                    sb.AppendLine($"- **Bytes**: `{ob.GetString()}` (cave `{caveStr}`)");
                }

                if (s.TryGetProperty("threads", out var ths) && ths.ValueKind == JsonValueKind.Array && ths.GetArrayLength() > 0)
                {
                    var tp = new List<string>();
                    foreach (var th in ths.EnumerateArray())
                    {
                        int tid = th.TryGetProperty("tid", out var tidEl) && tidEl.TryGetInt32(out int tv) ? tv : 0;
                        long tCalls = th.TryGetProperty("calls", out var tcEl) && tcEl.TryGetInt64(out long tcv) ? tcv : 0;
                        tp.Add($"TID {tid}: {tCalls:N0}");
                    }
                    sb.AppendLine($"- **Threads**: {string.Join(", ", tp)}");
                }

                if (s.TryGetProperty("histogram", out var hist) && hist.ValueKind == JsonValueKind.Object)
                {
                    var hp = new List<string>();
                    foreach (var prop in hist.EnumerateObject())
                        hp.Add($"`{prop.Name}`={prop.Value.GetInt64():N0}");
                    if (hp.Count > 0)
                        sb.AppendLine($"- **Histogram**: {string.Join(" | ", hp)}");
                }

                if (s.TryGetProperty("top_values", out var tvs) && tvs.ValueKind == JsonValueKind.Array && tvs.GetArrayLength() > 0)
                {
                    long ovf = s.TryGetProperty("top_overflow", out var ov) && ov.TryGetInt64(out long ovv) ? ovv : 0;
                    sb.AppendLine($"- **Top {(isRet ? "Callers" : "Values")}**{(ovf > 0 ? $" (+{ovf:N0} overflow hits)" : "")}:");
                    foreach (var tv in tvs.EnumerateArray())
                    {
                        long cnt = tv.TryGetProperty("count", out var cv) && cv.TryGetInt64(out long c) ? c : 0;
                        if (isRet)
                        {
                            string hex = tv.TryGetProperty("hex", out var hx) ? hx.GetString() : "?";
                            string sym = tv.TryGetProperty("symbol", out var sy) ? sy.GetString() : null;
                            sb.AppendLine($"  - `{sym ?? hex}` (`{hex}`): **{cnt:N0}**");
                        }
                        else if (tv.TryGetProperty("float", out var fl))
                        {
                            string rh = tv.TryGetProperty("raw_hex", out var hx) ? hx.GetString() : "?";
                            sb.AppendLine($"  - `{fl}` (`{rh}`): **{cnt:N0}**");
                        }
                        else
                        {
                            string val = tv.TryGetProperty("value", out var vl) ? vl.ToString() : "?";
                            string hex = tv.TryGetProperty("hex", out var hx) ? hx.GetString() : "?";
                            sb.AppendLine($"  - `{val}` (`{hex}`): **{cnt:N0}**");
                        }
                    }
                }
            }
            return sb.ToString();
        }
        catch
        {
            return raw;
        }
    }

    private static int CmdCapture(string[] args)
    {
        double dur = Math.Clamp(GetDoubleOpt(args, "--duration", 10.0), 0.5, 3600.0);
        string tag = GetOpt(args, "--tag") ?? "capture";
        string wprProfile = GetOpt(args, "--wpr-profile");
        bool wpr = HasFlag(args, "--wpr") || !string.IsNullOrWhiteSpace(wprProfile);
        bool pm = HasFlag(args, "--presentmon");
        string probe = GetOpt(args, "--probe");
        bool gpu = HasFlag(args, "--gpuprobe");
        bool playerLoop = !HasFlag(args, "--no-player-loop");
        string outPath = GetOpt(args, "--out", "-o");
        return LiveOrchestrator.RunCapture(dur, tag, wpr, pm, probe, gpu, playerLoop, outPath, wprProfile);
    }

    private static int CmdSmoke(string[] args)
    {
        string map = GetOpt(args, "--map") ?? "factory4_day";
        int raids = Math.Clamp(GetIntOpt(args, "--raids", 2), 1, 100);
        double holdSec = Math.Clamp(GetDoubleOpt(args, "--raid-sec", 15.0), 1.0, 3600.0);
        bool checkLeaks = HasFlag(args, "--check-leaks");
        string outPath = GetOpt(args, "--out", "-o");
        return LiveOrchestrator.RunSmoke(map, raids, holdSec, checkLeaks, outPath);
    }

    private static int CmdWatch(string[] args)
    {
        int port = Math.Clamp(GetIntOpt(args, "--port", 7778), 1, 65535);
        double dur = Math.Clamp(GetDoubleOpt(args, "--duration", 10.0), 0.5, 3600.0);
        string wprProfile = GetOpt(args, "--wpr-profile");
        bool wpr = HasFlag(args, "--wpr") || !string.IsNullOrWhiteSpace(wprProfile);
        bool pm = HasFlag(args, "--presentmon");
        return LiveOrchestrator.RunWatch(port, dur, wpr, pm, wprProfile);
    }

    private static int CmdHarvest(string[] args)
    {
        string outDir = GetOpt(args, "--out", "-o") ?? GetPositional(args, 0);
        return LiveOrchestrator.RunHarvest(outDir);
    }

    private static int CmdAlloc(string[] args)
    {
        double dur = Math.Clamp(GetDoubleOpt(args, "--duration", 5.0), 0.5, 60.0);
        string outPath = GetOpt(args, "--out", "-o");
        using var client = new LiveHttpClient(timeoutSec: 30.0);
        client.PostJsonRaw("/alloc/run", $"{{\"duration_sec\":{dur.ToString("F2", CultureInfo.InvariantCulture)}}}");
        WriteOutput(PollUntilNotRunning(client, "/alloc/status", dur + 15.0), outPath);
        return 0;
    }

    private static int CmdBench(string[] args)
    {
        string presetsDir = Path.Combine(HostPaths.ResolveSptRoot(), "BepInEx", "plugins", "ODT-Telemetry", "presets");
        if (HasFlag(args, "--list"))
        {
            if (!Directory.Exists(presetsDir)) { Console.WriteLine($"No presets directory at {presetsDir}"); return 0; }
            Console.WriteLine("| Preset | Description |");
            Console.WriteLine("|---|---|");
            foreach (string f in Directory.GetFiles(presetsDir, "*.json").OrderBy(x => x))
            {
                string desc = "-";
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(f, Encoding.UTF8));
                    if (doc.RootElement.TryGetProperty("description", out var d)) desc = d.GetString() ?? "-";
                }
                catch { }
                Console.WriteLine($"| `{Path.GetFileName(f)}` | {desc} |");
            }
            return 0;
        }

        if (HasFlag(args, "--validate"))
        {
            string fileArg = GetOpt(args, "--file");
            string presetText;
            string displayName;
            if (!string.IsNullOrEmpty(fileArg))
            {
                if (fileArg == "-")
                {
                    presetText = Console.In.ReadToEnd();
                    displayName = "<stdin>";
                }
                else
                {
                    if (!File.Exists(fileArg)) throw new FileNotFoundException($"Spec file not found: {fileArg}");
                    presetText = File.ReadAllText(fileArg, Encoding.UTF8);
                    displayName = Path.GetFileName(fileArg);
                }
            }
            else
            {
                string presetArg = GetOpt(args, "--preset") ?? GetPositional(args, 0, jsonTakesValue: true);
                string presetPath = !string.IsNullOrEmpty(presetArg) && File.Exists(presetArg)
                    ? presetArg
                    : Path.Combine(presetsDir, string.IsNullOrEmpty(presetArg) ? "unity_shadows_ab.json" : (presetArg.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? presetArg : presetArg + ".json"));
                if (!File.Exists(presetPath)) throw new FileNotFoundException($"Preset not found: {presetPath}");
                presetText = File.ReadAllText(presetPath, Encoding.UTF8);
                displayName = Path.GetFileName(presetPath);
            }
            using var client = new LiveHttpClient(timeoutSec: 15.0);
            string cfgRaw = client.GetRaw("/snapshot/configs");
            using var cfgDoc = JsonDocument.Parse(cfgRaw);
            var cfgRoot = LiveHttpClient.UnwrapData(cfgDoc.RootElement);
            var existingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (cfgRoot.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in entries.EnumerateArray())
                {
                    string g = e.TryGetProperty("guid", out var gp) ? gp.GetString() : "";
                    string sec = e.TryGetProperty("section", out var sp) ? sp.GetString() : "";
                    string k = e.TryGetProperty("key", out var kp) ? kp.GetString() : "";
                    existingKeys.Add($"bepinex:{g}:{sec}:{k}");
                }
            }
            var registeredPrefixes = new List<string>();
            try
            {
                using var capsDoc = client.GetJson("/capabilities");
                var capsData = LiveHttpClient.UnwrapData(capsDoc.RootElement);
                if (capsData.TryGetProperty("mutators", out var mutArr) && mutArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var m in mutArr.EnumerateArray())
                    {
                        if (m.TryGetProperty("prefix", out var pf) && pf.ValueKind == JsonValueKind.String)
                            registeredPrefixes.Add(pf.GetString());
                    }
                }
            }
            catch { }

            using var pDoc = JsonDocument.Parse(presetText);
            int checkedCount = 0;
            int missing = 0;
            void ValidateTarget(string target)
            {
                if (string.IsNullOrWhiteSpace(target)) return;
                checkedCount++;
                if (target.StartsWith("bepinex:", StringComparison.OrdinalIgnoreCase))
                {
                    if (!existingKeys.Contains(target))
                    {
                        Console.Error.WriteLine($"[INVALID KEY] {target} not found in live /snapshot/configs");
                        missing++;
                    }
                    return;
                }
                if (registeredPrefixes.Count > 0 &&
                    !registeredPrefixes.Any(p => target.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                {
                    Console.Error.WriteLine($"[UNMOUNTED MUTATOR] {target} (registered prefixes: {string.Join(", ", registeredPrefixes)})");
                    missing++;
                }
            }

            if (pDoc.RootElement.TryGetProperty("phases", out var phases) && phases.ValueKind == JsonValueKind.Array)
            {
                foreach (var ph in phases.EnumerateArray())
                {
                    if (!ph.TryGetProperty("mutations", out var muts)) continue;
                    if (muts.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var m in muts.EnumerateArray())
                        {
                            if (m.ValueKind != JsonValueKind.Object) continue;
                            string target = m.TryGetProperty("target", out var tp) ? tp.GetString() : null;
                            ValidateTarget(target);
                        }
                    }
                    else if (muts.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var m in muts.EnumerateObject())
                            ValidateTarget(m.Name);
                    }
                }
            }
            Console.WriteLine(missing == 0
                ? $"[OK] All {checkedCount} mutator target(s) in '{displayName}' are valid live."
                : $"[FAIL] {missing} of {checkedCount} mutator target(s) stale/unmounted.");
            return missing == 0 ? 0 : 1;
        }

        string presetOpt = GetOpt(args, "--preset") ?? GetPositional(args, 0, jsonTakesValue: true);
        string specBody;
        if (!string.IsNullOrEmpty(presetOpt) && GetOpt(args, "--file") == null && GetOpt(args, "--json") == null)
        {
            specBody = $"{{\"preset\":{JsonStr(presetOpt)}}}";
        }
        else
        {
            specBody = ReadBodyArg(args);
        }
        bool wait = !HasFlag(args, "--no-wait");
        bool asJson = HasFlag(args, "--json-out");
        bool allowUi = HasFlag(args, "--allow-ui");
        return LiveOrchestrator.RunBenchAndAnalyze(specBody, wait, asJson, GetOpt(args, "--out", "-o"), allowUi);
    }

    private const int StdInputHandle = -10;
    private const uint FileTypeDisk = 1;
    private const uint FileTypePipe = 3;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(IntPtr hFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekNamedPipe(
        IntPtr hNamedPipe,
        IntPtr lpBuffer,
        uint nBufferSize,
        IntPtr lpBytesRead,
        out uint lpTotalBytesAvail,
        IntPtr lpBytesLeftThisMessage);

    private static bool HasReadyRedirectedStdin()
    {
        if (!Console.IsInputRedirected) return false;
        try
        {
            IntPtr h = GetStdHandle(StdInputHandle);
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return false;
            uint ft = GetFileType(h);
            if (ft == FileTypeDisk) return true;
            if (ft == FileTypePipe)
            {
                // Poll briefly (<= 15 ms) so fast pipe producers (echo '...' | telem) are caught,
                // while idle open stdin pipes from non-interactive harnesses never hang.
                for (int i = 0; i < 4; i++)
                {
                    if (!PeekNamedPipe(h, IntPtr.Zero, 0, IntPtr.Zero, out uint avail, IntPtr.Zero))
                        return false;
                    if (avail > 0) return true;
                    if (i < 3) System.Threading.Thread.Sleep(5);
                }
                return false;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static string ReadBodyArg(string[] args)
    {
        string file = GetOpt(args, "--file");
        if (file == "-") return Console.In.ReadToEnd();
        if (!string.IsNullOrEmpty(file)) return File.ReadAllText(file, Encoding.UTF8);
        string inline = GetOpt(args, "--json");
        if (inline != null) return inline;
        if (HasReadyRedirectedStdin())
        {
            string piped = Console.In.ReadToEnd();
            if (!string.IsNullOrWhiteSpace(piped)) return piped;
        }
        return "{}";
    }

    private static void WriteOutput(string text, string outPath)
    {
        if (!string.IsNullOrEmpty(outPath))
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(outPath, text, Utf8NoBom);
            Console.Error.WriteLine($"Wrote {outPath}");
        }
        else
        {
            Console.Write(text);
        }
    }

    private static void ParseWindow(string raw, out double? start, out double? end)
    {
        start = null; end = null;
        if (string.IsNullOrWhiteSpace(raw)) return;
        string[] p = raw.Split(':');
        if (p.Length >= 1 && double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double a)) start = a;
        if (p.Length >= 2 && double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double b)) end = b;
    }

    private static void ParseFrameWindow(string raw, out int? start, out int? end)
    {
        start = null; end = null;
        if (string.IsNullOrWhiteSpace(raw)) return;
        string[] p = raw.Split(':');
        if (p.Length >= 1 && int.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int a)) start = a;
        if (p.Length >= 2 && int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int b)) end = b;
    }

    private static bool HasFlag(string[] args, params string[] flags) => args.Any(a => flags.Any(f => a.Equals(f, StringComparison.OrdinalIgnoreCase)));

    internal static string[] ParseLeadingGlobalPort(string[] args, out int? port)
    {
        port = null;
        if (args == null || args.Length == 0) return Array.Empty<string>();
        int idx = 0;
        while (idx < args.Length)
        {
            string a = args[idx];
            if (a.Equals("--port", StringComparison.OrdinalIgnoreCase))
            {
                if (idx + 1 >= args.Length)
                    throw new ArgumentException("Missing value after --port (expected integer 1..65535).");
                port = ParsePortValueOrThrow(args[idx + 1]);
                idx += 2;
                continue;
            }
            if (a.StartsWith("--port=", StringComparison.OrdinalIgnoreCase))
            {
                port = ParsePortValueOrThrow(a.Substring("--port=".Length));
                idx++;
                continue;
            }
            break;
        }
        return idx == 0 ? args : args.Skip(idx).ToArray();
    }

    internal static int? ParseExplicitPortOrThrow(string[] args)
    {
        if (args == null || args.Length == 0) return null;
        int? port = null;
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--") break;
            if (a.Equals("--port", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length)
                    throw new ArgumentException("Missing value after --port (expected integer 1..65535).");
                port = ParsePortValueOrThrow(args[++i]);
                continue;
            }
            if (a.StartsWith("--port=", StringComparison.OrdinalIgnoreCase))
            {
                port = ParsePortValueOrThrow(a.Substring("--port=".Length));
            }
        }
        return port;
    }

    private static int ParsePortValueOrThrow(string raw)
    {
        string trimmed = (raw ?? string.Empty).Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int p) && p >= 1 && p <= 65535)
            return p;
        throw new ArgumentException($"Invalid --port value '{raw}' (expected integer 1..65535).");
    }

    private static string GetOpt(string[] args, params string[] names)
    {
        for (int i = 0; i < args.Length; i++)
        {
            foreach (string n in names)
            {
                if (args[i].Equals(n, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) return args[i + 1];
                if (args[i].StartsWith(n + "=", StringComparison.OrdinalIgnoreCase)) return args[i].Substring(n.Length + 1);
            }
        }
        return null;
    }

    private static int GetIntOpt(string[] args, string name, int def) =>
        int.TryParse(GetOpt(args, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : def;
    private static int? GetOptIntNullable(string[] args, string name) =>
        int.TryParse(GetOpt(args, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : null;
    private static double GetDoubleOpt(string[] args, string name, double def) =>
        double.TryParse(GetOpt(args, name), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : def;
    private static double? GetOptDoubleNullable(string[] args, string name) =>
        double.TryParse(GetOpt(args, name), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : null;

    internal static List<string> GetAllPositionals(string[] args, bool jsonTakesValue = false)
    {
        var list = new List<string>();
        var optsWithVal = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "--limit", "--out", "-o", "--window", "--filter", "--only", "--domains", "--guid", "--top",
            "--min-ms", "--frame", "--tid", "--min-gap-ms", "--window-sec", "--symbol", "--module", "--file", "--grep",
            "--around-frame", "--around-time", "--last-sec", "--since-frame", "--target", "--owner",
            "--from", "--section", "--param", "--symbols", "--seconds", "--tag", "--duration",
            "--max-items", "--instance-id", "--scene", "--camera", "--probe", "--map", "--raids", "--raid-sec",
            "--port", "--preset", "--using", "--mouse", "--wpr-profile", "--method-filter", "--max-methods",
            "--sample", "--expected", "--patch-len", "--label", "--chain", "--bytes",
            "--assembly", "-a", "--namespace", "-n", "--search", "-s"
        };
        if (jsonTakesValue) optsWithVal.Add("--json");
        bool afterDashDash = false;
        for (int i = 0; i < args.Length; i++)
        {
            if (afterDashDash)
            {
                list.Add(args[i]);
                continue;
            }
            if (args[i] == "--")
            {
                afterDashDash = true;
                continue;
            }
            if (args[i].StartsWith("-", StringComparison.Ordinal))
            {
                if (!args[i].Contains('=') && optsWithVal.Contains(args[i])) i++;
                continue;
            }
            list.Add(args[i]);
        }
        return list;
    }

    private static string GetPositional(string[] args, int index, bool jsonTakesValue = false)
    {
        var all = GetAllPositionals(args, jsonTakesValue);
        return index < all.Count ? all[index] : null;
    }

    private static string JsonStr(string s) => s == null ? "null" : JsonSerializer.Serialize(s, TelemetryJsonContext.Default.String);

    private static int UnknownCommand(string cmd)
    {
        Console.Error.WriteLine($"Unknown command '{cmd}'. Run 'telem --help' for usage or 'telem help domains' for reference topics.");
        return 1;
    }
}
