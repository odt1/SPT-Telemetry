using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using OdtTelemetry.Host.Commands;
using OdtTelemetry.Host.Forensics;
using OdtTelemetry.Host.Store;
using OdtTelemetry.Shared.Analysis;
using OdtTelemetry.Shared.Contracts;
using OdtTelemetry.Shared.Rendering;
using OdtTelemetry.Shared.Serialization;

namespace OdtTelemetry.Host.Orchestration;

/// <summary>
/// Live host orchestration workflows for telem.exe:
/// - `capture` (synchronized client capture + optional WPR/PresentMon + optional surgical/GPU probe + report)
/// - `bench` (run/poll bracketed A/B preset + phase delta &amp; GPU clock-boost confound report)
/// - `gpuprobe` (run/poll D3D11 + ComputeBuffer profiler + formatted pass/buffer table)
/// - `smoke` (automated multi-raid soak/regression driver via menu automation endpoints)
/// - `watch` (127.0.0.1:7778 listener for Shift+F10 in-game deep capture triggers)
/// - `harvest` (offline game/server log + crash/blackbox collector even when EFT is closed)
/// </summary>
internal static class LiveOrchestrator
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    internal static string ResolveWprProfileName(string wprProfile)
    {
        if (string.IsNullOrWhiteSpace(wprProfile)) return "ODT_EFT_CPU";
        string norm = wprProfile.Trim();
        if (norm.Equals("cpu", StringComparison.OrdinalIgnoreCase) ||
            norm.Equals("ODT_EFT_CPU", StringComparison.OrdinalIgnoreCase))
            return "ODT_EFT_CPU";
        if (norm.Equals("deep", StringComparison.OrdinalIgnoreCase) ||
            norm.Equals("ODT_EFT_DEEP", StringComparison.OrdinalIgnoreCase))
            return "ODT_EFT_DEEP";
        return null;
    }

    internal static int RunCapture(
        double durationSec,
        string tag,
        bool useWpr,
        bool usePresentMon,
        string probePreset,
        bool runGpuProbe,
        bool enablePlayerLoop,
        string outPath,
        string wprProfile = null)
    {
        string resolvedWprProfile = null;
        if (useWpr)
        {
            resolvedWprProfile = ResolveWprProfileName(wprProfile);
            if (resolvedWprProfile == null)
            {
                Console.Error.WriteLine($"[ERROR] Invalid --wpr-profile '{wprProfile}'. Valid values: cpu (ODT_EFT_CPU), deep (ODT_EFT_DEEP).");
                return 2;
            }
        }

        using var client = new LiveHttpClient(timeoutSec: 30.0);
        client.CheckEngineFixesDisabledAllWarning();

        string wprExe = useWpr ? HostPaths.FindWprExe() : null;
        string pmExe = usePresentMon ? HostPaths.FindPresentMonExe() : null;
        if (useWpr && string.IsNullOrEmpty(wprExe))
            Console.Error.WriteLine("[WARN] --wpr requested but wpr.exe not found; continuing without WPR.");
        if (usePresentMon && string.IsNullOrEmpty(pmExe))
            Console.Error.WriteLine("[WARN] --presentmon requested but PresentMon not found; continuing without PresentMon.");
        if (useWpr && !HostPaths.IsAdmin())
            Console.Error.WriteLine("[WARN] --wpr usually requires an elevated (Admin) shell.");

        string wprProfilePath = null;
        bool wprStarted = false;
        Process pmProc = null;

        // Start client capture first so we know exact capture directory
        string startBody = $"{{\"tag\":{JsonStr(tag ?? "capture")},\"enable_player_loop\":{(enablePlayerLoop ? "true" : "false")}}}";
        string startResp = client.PostJsonRaw("/capture/start", startBody);
        string capDir = null;
        string capId = null;
        using (var doc = JsonDocument.Parse(startResp))
        {
            var r = LiveHttpClient.UnwrapData(doc.RootElement);
            capDir = TryGetStringCi(r, "directory", "Directory");
            capId = TryGetStringCi(r, "id", "Id");
        }
        Console.Error.WriteLine($"[capture] Started {capId ?? "(capture)"} for {durationSec:F1}s -> {capDir}");

        using var cancelEv = new ManualResetEventSlim(false);
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            cancelEv.Set();
        };
        Console.CancelKeyPress += cancelHandler;

        try
        {
            if (useWpr && !string.IsNullOrEmpty(wprExe))
            {
                wprProfilePath = HostPaths.ExtractEmbeddedWprp();
                if (string.IsNullOrEmpty(wprProfilePath))
                {
                    Console.Error.WriteLine("[WARN] Embedded eft_cpu.wprp resource not found; continuing without WPR.");
                }
                else
                {
                    int rc = RunProcess(wprExe, $"-start \"{wprProfilePath}!{resolvedWprProfile}\" -filemode", 15000, out string wprOut);
                    wprStarted = rc == 0;
                    if (wprStarted)
                        Console.Error.WriteLine($"[capture] Started WPR profile {resolvedWprProfile}");
                    else
                        Console.Error.WriteLine($"[WARN] wpr -start failed (rc={rc}, profile={resolvedWprProfile}){(string.IsNullOrWhiteSpace(wprOut) ? "" : $": {wprOut}")}");
                }
            }

            if (usePresentMon && !string.IsNullOrEmpty(pmExe) && !string.IsNullOrEmpty(capDir))
            {
                int targetPid = 0;
                bool isHeadless = false;
                try
                {
                    using var stDoc = client.GetJson("/status");
                    var stData = LiveHttpClient.UnwrapData(stDoc.RootElement);
                    targetPid = TryGetIntCi(stData, "pid", "Pid") ?? 0;
                    isHeadless = TryGetBoolCi(stData, "is_headless", "IsHeadless") == true
                        || (stData.TryGetProperty("system", out var sysEl) && sysEl.ValueKind == JsonValueKind.Object
                            && TryGetBoolCi(sysEl, "is_headless", "IsHeadless") == true);
                }
                catch { }

                if (isHeadless)
                {
                    Console.Error.WriteLine("[WARN] Skipping PresentMon on headless runtime (no D3D11 swapchain).");
                }
                else
                {
                    string pmCsv = Path.Combine(capDir, "presentmon.csv");
                    string procArg = targetPid > 0 ? $"--process_id {targetPid}" : "--process_name EscapeFromTarkov.exe";
                    pmProc = StartBackgroundProcess(pmExe, $"{procArg} --output_file \"{pmCsv}\" --stop_existing_session --no_console_stats");
                }
            }

            if (!string.IsNullOrWhiteSpace(probePreset))
            {
                double pDur = Math.Min(durationSec, 5.0);
                client.PostJsonRaw("/probe/run", $"{{\"preset\":{JsonStr(probePreset)},\"duration_sec\":{pDur.ToString("F2", CultureInfo.InvariantCulture)},\"capture_callers\":true}}");
            }
            if (runGpuProbe)
            {
                double gDur = Math.Min(durationSec, 4.0);
                client.PostJsonRaw("/gpuprobe/run", $"{{\"duration_sec\":{gDur.ToString("F2", CultureInfo.InvariantCulture)},\"track_compute_buffers\":true,\"hook_d3d_context\":true}}");
            }

            cancelEv.Wait((int)Math.Max(200, durationSec * 1000));
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
            try { client.PostJsonRaw("/capture/stop", "{}"); } catch { }

            if (pmProc != null)
            {
                try { if (!pmProc.HasExited) pmProc.Kill(); } catch { }
                try { pmProc.Dispose(); } catch { }
            }

            if (wprStarted)
            {
                if (!string.IsNullOrEmpty(capDir))
                {
                    string etlPath = Path.Combine(capDir, "trace.etl");
                    int rc = RunProcess(wprExe, $"-stop \"{etlPath}\"", 60000, out string stopOut);
                    if (rc == 0) Console.Error.WriteLine($"[capture] Saved ETW trace -> {etlPath}");
                    else Console.Error.WriteLine($"[WARN] wpr -stop returned {rc}{(string.IsNullOrWhiteSpace(stopOut) ? "" : $": {stopOut}")}");
                }
                else
                {
                    int rc = RunProcess(wprExe, "-cancel", 15000, out _);
                    Console.Error.WriteLine($"[WARN] Capture directory unknown; cancelled WPR session (rc={rc}).");
                }
            }
        }

        if (!string.IsNullOrEmpty(capDir) && Directory.Exists(capDir))
        {
            // Discover mounted snapshots dynamically from /capabilities so SPT 5.0 domains (il2cpp, ue,
            // TelemetryBus external snapshots) are captured cleanly without 404s on unmounted domains.
            string snapsDir = Path.Combine(capDir, "snapshots");
            Directory.CreateDirectory(snapsDir);
            SaveLiveEndpoint(client, "/status", Path.Combine(capDir, "status.json"));

            var fastDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "scene", "mipstreaming", "culling", "shadows" };
            var mountedSnapshots = new List<string>();
            try
            {
                using var capsDoc = client.GetJson("/capabilities");
                var data = LiveHttpClient.UnwrapData(capsDoc.RootElement);
                if (data.TryGetProperty("snapshots", out var snArr) && snArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in snArr.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            string sName = item.GetString();
                            if (!string.IsNullOrWhiteSpace(sName) &&
                                !string.Equals(sName, "player_state", StringComparison.OrdinalIgnoreCase))
                                mountedSnapshots.Add(sName);
                        }
                    }
                }
            }
            catch { }

            if (mountedSnapshots.Count == 0)
            {
                mountedSnapshots.AddRange(new[] { "mods", "configs", "harmony", "errors", "memory", "hangs", "il2cpp", "ue", "session_raids" });
            }

            foreach (string dom in mountedSnapshots)
            {
                string route = fastDomains.Contains(dom) ? $"/snapshot/{dom}?fast=true" : $"/snapshot/{dom}";
                SaveLiveEndpoint(client, route, Path.Combine(snapsDir, $"{dom}.json"));
            }

            if (runGpuProbe)
            {
                WaitUntilNotRunning(client, "/gpuprobe/status", 6.0);
                SaveLiveEndpoint(client, "/gpuprobe/status", Path.Combine(snapsDir, "gpuprobe.json"));
            }
            if (!string.IsNullOrWhiteSpace(probePreset))
            {
                WaitUntilNotRunning(client, "/probe/status", 6.0);
                SaveLiveEndpoint(client, "/probe/status", Path.Combine(snapsDir, $"probe_{probePreset}.json"));
            }

            if (wprStarted)
            {
                string etlPath = Path.Combine(capDir, "trace.etl");
                if (File.Exists(etlPath) && !string.IsNullOrEmpty(HostPaths.FindXperfExe()))
                {
                    try
                    {
                        int pid = 0, mainTid = 0;
                        string statusPath = Path.Combine(capDir, "status.json");
                        if (File.Exists(statusPath))
                        {
                            using var sdoc = JsonDocument.Parse(File.ReadAllText(statusPath, Encoding.UTF8));
                            var sr = sdoc.RootElement;
                            pid = TryGetIntCi(sr, "pid", "Pid") ?? 0;
                            mainTid = TryGetIntCi(sr, "main_tid", "MainTid") ?? 0;
                            if ((pid == 0 || mainTid == 0) && sr.TryGetProperty("status", out var stObj) && stObj.ValueKind == JsonValueKind.Object)
                            {
                                if (pid == 0) pid = TryGetIntCi(stObj, "pid", "Pid") ?? 0;
                                if (mainTid == 0) mainTid = TryGetIntCi(stObj, "main_tid", "MainTid") ?? 0;
                            }
                        }

                        string bfPath = Path.Combine(capDir, "etw_butterfly.json");
                        if (WaitsAndExplainEngine.GenerateEtwButterflyJson(
                                etlPath,
                                bfPath,
                                pid,
                                mainTid,
                                durationSec,
                                addrs => ResolveJitBatchLive(client, addrs),
                                out string bfNote))
                        {
                            Console.Error.WriteLine($"[capture] Generated etw_butterfly.json ({bfNote})");
                        }
                        else if (!string.IsNullOrEmpty(bfNote))
                        {
                            Console.Error.WriteLine($"[WARN] etw_butterfly.json skipped: {bfNote}");
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[WARN] Auto-generating etw_butterfly.json failed: {ex.Message}");
                    }
                }
            }

            using var handle = CaptureHandle.Open(capDir);
            var sum = handle.BuildSummary();
            string md = SummaryMarkdownRenderer.Render(sum);
            File.WriteAllText(Path.Combine(capDir, "SUMMARY.md"), md, Utf8NoBom);
            File.WriteAllText(Path.Combine(capDir, "REPORT.html"), ReportHtmlRenderer.Render(sum), Utf8NoBom);
            WriteOut(md, outPath);
        }
        return 0;
    }

    internal static int RunGpuProbeFormatted(double durationSec, bool trackBuffers, bool hookD3d, string cameraFilter, bool asJson, string outPath)
    {
        using var client = new LiveHttpClient(timeoutSec: 30.0);
        string body = $"{{\"duration_sec\":{durationSec.ToString("F2", CultureInfo.InvariantCulture)},\"track_compute_buffers\":{(trackBuffers ? "true" : "false")},\"hook_d3d_context\":{(hookD3d ? "true" : "false")}"
            + (string.IsNullOrWhiteSpace(cameraFilter) ? "}" : $",\"camera\":{JsonStr(cameraFilter)}}}");
        client.PostJsonRaw("/gpuprobe/run", body);

        // Poll until finished (max duration + 8s)
        var deadline = DateTime.UtcNow.AddSeconds(durationSec + 8.0);
        Thread.Sleep((int)(durationSec * 1000) + 400);
        string raw = null;
        while (DateTime.UtcNow < deadline)
        {
            raw = client.GetRaw("/gpuprobe/status");
            using var doc = JsonDocument.Parse(raw);
            var r = LiveHttpClient.UnwrapData(doc.RootElement);
            if (!r.TryGetProperty("running", out var runEl) || !runEl.GetBoolean()) break;
            Thread.Sleep(250);
        }
        raw ??= client.GetRaw("/gpuprobe/status");

        // Persist in captures/_gpuprobes
        try
        {
            string dir = Path.Combine(HostPaths.ResolveCapturesDir(), "_gpuprobes");
            Directory.CreateDirectory(dir);
            string saved = Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss}_gpuprobe.json");
            File.WriteAllText(saved, raw, Utf8NoBom);
            Console.Error.WriteLine($"Saved GPU probe result to {saved}");
        }
        catch { }

        if (asJson)
        {
            WriteOut(raw, outPath);
            return 0;
        }

        using var parsed = JsonDocument.Parse(raw);
        var pRoot = LiveHttpClient.UnwrapData(parsed.RootElement);
        if (!pRoot.TryGetProperty("last_result", out var lr) || lr.ValueKind != JsonValueKind.Object)
        {
            WriteOut(raw, outPath);
            return 0;
        }

        var dto = JsonSerializer.Deserialize(lr.GetRawText(), TelemetryJsonContext.Default.GpuProbeResultDto);
        if (dto == null) { WriteOut(raw, outPath); return 0; }

        double passesSum = dto.MeasuredPassesGpuP50Ms > 0 ? dto.MeasuredPassesGpuP50Ms : dto.Passes.Sum(p => p.GpuP50Ms);
        var sb = new StringBuilder();
        sb.AppendLine($"# GPU & ComputeBuffer Probe ({dto.DurationSec:F2}s, {dto.FramesSampled} frames, disjoint drops: {dto.DisjointDrops})");
        sb.AppendLine($"- **Frame Span GPU p50**: {dto.TotalGpuP50Ms:F3} ms | **Measured Passes GPU Sum**: {passesSum:F3} ms | **Median GPU Clock**: {(dto.GpuClockMedianMhz > 0 ? $"{dto.GpuClockMedianMhz:F0} MHz" : "n/a")}");
        if (dto.TotalGpuP50Ms > passesSum * 1.5 && passesSum > 0.25)
            sb.AppendLine("- *Note*: Frame Span includes geometry/GBuffer work outside CommandBuffers plus any CPU-bound GPU idle wait between passes.");
        if (dto.PassesClipped > 0)
            sb.AppendLine($"- **[WARN]**: {dto.PassesClipped} CommandBuffer pass(es) exceeded the native pass limit and were not individually timed; filter with `--camera` to isolate one camera.");
        sb.AppendLine();

        if (dto.Passes.Count > 0)
        {
            sb.AppendLine("## Per-Stage Pass Timings (Sorted by GPU p50)");
            sb.AppendLine();
            sb.AppendLine("| Camera | Stage | Pass | RT CPU p50 | GPU p50 | GPU p95 | Share | Dispatches | Draws | Upload KB | Readback KB | Buf CPU ms | UAV Haz | Dims |");
            sb.AppendLine("|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|");
            foreach (var p in dto.Passes)
            {
                sb.AppendLine($"| {p.Camera} | {p.Stage} | `{p.PassName}` | {p.RtCpuP50Ms:F3} | **{p.GpuP50Ms:F3}** | {p.GpuP95Ms:F3} | {p.GpuSharePct:F1}% | {p.Dispatches} | {p.Draws} | {p.BufferUploadKb:F1} | {p.BufferReadbackKb:F1} | {p.BufferCpuMs:F3} | {p.UavHazards} | {p.DispatchDims} |");
            }
            sb.AppendLine();
        }

        if (dto.ManagedBufferCallers.Count > 0)
        {
            sb.AppendLine("## Managed ComputeBuffer / DispatchCompute Callers");
            sb.AppendLine();
            sb.AppendLine("| Assembly | Caller | Operation | Calls/f | CPU ms/f | KB/f | Max Buf KB | Sync Readback |");
            sb.AppendLine("|---|---|---|---:|---:|---:|---:|:---:|");
            foreach (var c in dto.ManagedBufferCallers)
            {
                sb.AppendLine($"| `{c.OwnerAssembly}` | `{c.Caller}` | `{c.Op}` | {c.CallsPerFrame} | {c.CpuMsPerFrame:F3} | {c.BytesPerFrameKb:F1} | {c.MaxBufferSizeKb:F1} | {(c.IsSyncReadback ? "YES" : "-")} |");
            }
            sb.AppendLine();
        }

        if (dto.Findings.Count > 0)
        {
            sb.AppendLine("## Shader & GPU Findings");
            sb.AppendLine();
            foreach (var f in dto.Findings)
                sb.AppendLine($"- **[`{f.Severity}`] {f.Id}**: {f.Title} - {f.Detail}");
        }

        WriteOut(sb.ToString(), outPath);
        return 0;
    }

    internal static int RunBenchAndAnalyze(string specBody, bool wait, bool asJson, string outPath, bool allowUi = false)
    {
        using var live = new LiveHttpClient(timeoutSec: 30.0);
        if (live.TryGetScreenState(out bool inRaid, out string screen, out bool isHeadless)
            && !isHeadless
            && inRaid
            && !string.IsNullOrEmpty(screen)
            && !string.Equals(screen, "BattleUI", StringComparison.OrdinalIgnoreCase))
        {
            if (!allowUi)
            {
                Console.Error.WriteLine($"[ERROR] Raid benchmark refused: active screen is '{screen}' (expected 'BattleUI'; close Inventory/Pause menu first, or pass --allow-ui to override).");
                return 2;
            }
            Console.Error.WriteLine($"[WARN] Running raid benchmark with non-BattleUI screen '{screen}' (--allow-ui set).");
        }
        live.CheckEngineFixesDisabledAllWarning();
        string startRaw = live.PostJsonRaw("/bench/run", specBody);
        if (!wait)
        {
            WriteOut(startRaw, outPath);
            return 0;
        }

        string capDir = null;
        double estSec = 10.0;
        using (var d = JsonDocument.Parse(startRaw))
        {
            var dr = LiveHttpClient.UnwrapData(d.RootElement);
            if (dr.TryGetProperty("capture_dir", out var cd)) capDir = cd.GetString();
            if (dr.TryGetProperty("estimated_sec", out var es) && es.ValueKind == JsonValueKind.Number && es.TryGetDouble(out double ev)) estSec = ev;
        }
        Console.Error.WriteLine($"[bench] Running (~{estSec:F1}s) -> {capDir}");

        var deadline = DateTime.UtcNow.AddSeconds(Math.Max(30.0, estSec * 2.5 + 20.0));
        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(500);
            string stRaw = live.GetRaw("/bench/status");
            using var stDoc = JsonDocument.Parse(stRaw);
            var sr = LiveHttpClient.UnwrapData(stDoc.RootElement);
            bool running = sr.TryGetProperty("running", out var r) && r.GetBoolean();
            bool writing = sr.TryGetProperty("writing", out var w) && w.GetBoolean();
            if (!running && !writing) break;
        }

        if (string.IsNullOrEmpty(capDir) || !Directory.Exists(capDir))
        {
            WriteOut(live.GetRaw("/bench/status"), outPath);
            return 0;
        }

        // Analyze per-phase stats, bracketed deltas, and confounds directly from frames.csv + phases.json + events.jsonl
        string report = AnalyzeBenchCapture(capDir, asJson);
        WriteOut(report, outPath);
        return 0;
    }

    internal static string AnalyzeBenchCapture(string capDir, bool asJson)
    {
        using var cap = CaptureHandle.Open(capDir);
        var rows = cap.ReadFrames();
        string phasesJson = cap.ReadText("phases.json");
        var phaseNames = new Dictionary<int, string>();
        var phaseIsBaseline = new Dictionary<int, bool>();
        bool ueUiConfound = false;
        if (!string.IsNullOrEmpty(phasesJson))
        {
            try
            {
                using var pdoc = JsonDocument.Parse(phasesJson);
                if (TryGetBoolCi(pdoc.RootElement, "unity_explorer_ui_open", "UnityExplorerUiOpen") == true)
                    ueUiConfound = true;
                if (pdoc.RootElement.TryGetProperty("phases", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in arr.EnumerateArray())
                    {
                        int idx = TryGetIntCi(p, "index", "Index") ?? -1;
                        string nm = TryGetStringCi(p, "name", "Name") ?? $"phase_{idx}";
                        if (idx >= 0)
                        {
                            phaseNames[idx] = nm;
                            bool? isBase = TryGetBoolCi(p, "is_baseline", "IsBaseline", "baseline", "Baseline");
                            if (isBase.HasValue) phaseIsBaseline[idx] = isBase.Value;
                        }
                    }
                }
            }
            catch { }
        }

        // Check events.jsonl for mid-bench screen switches (e.g., Inventory/Pause opened during measurement)
        var screenEvents = new List<string>();
        string eventsText = cap.ReadText("events.jsonl");
        if (!string.IsNullOrEmpty(eventsText))
        {
            foreach (string rawLine in eventsText.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.Length == 0) continue;
                try
                {
                    using var edoc = JsonDocument.Parse(line);
                    var er = edoc.RootElement;
                    string etype = TryGetStringCi(er, "type", "event") ?? "";
                    if (string.Equals(etype, "screen_change", StringComparison.OrdinalIgnoreCase))
                    {
                        string detail = er.TryGetProperty("data", out var data) ? data.GetRawText() : etype;
                        screenEvents.Add(detail);
                    }
                    else if (string.Equals(etype, "unity_explorer_ui_open", StringComparison.OrdinalIgnoreCase))
                    {
                        ueUiConfound = true;
                    }
                }
                catch { }
            }
        }

        var byPhase = new SortedDictionary<int, List<FrameRow>>();
        foreach (var r in rows)
        {
            if (r.IsSettle != 0 || r.PhaseIdx < 0) continue;
            if (!byPhase.TryGetValue(r.PhaseIdx, out var list))
            {
                list = new List<FrameRow>();
                byPhase[r.PhaseIdx] = list;
            }
            list.Add(r);
        }

        double minPhaseClock = double.MaxValue;
        double maxPhaseClock = 0.0;
        double minBotsAlive = double.MaxValue, maxBotsAlive = 0.0;
        double minBotsCombat = double.MaxValue, maxBotsCombat = 0.0;
        double minPhysSim = double.MaxValue, maxPhysSim = -1.0;
        bool hasPhysSim = false;

        var phaseRows = new List<(int Idx, string Name, bool IsBase, FrameSummaryDto Sum, double BotsAlive, double BotsCombat, double PhysSim)>();
        foreach (var kv in byPhase)
        {
            var sum = SignalAnalyzer.SummarizeFrames(kv.Value);
            string nm = phaseNames.TryGetValue(kv.Key, out var n) ? n : $"Phase_{kv.Key}";
            bool isBase = phaseIsBaseline.TryGetValue(kv.Key, out bool b)
                ? b
                : nm.StartsWith("Base_", StringComparison.OrdinalIgnoreCase);

            double botsAlive = 0.0, botsCombat = 0.0, physSim = 0.0;
            int nPhys = 0;
            foreach (var fr in kv.Value)
            {
                botsAlive += fr.BotsAlive;
                botsCombat += fr.BotsCombat;
                if (fr.PhysicsSimActive >= 0) { physSim += fr.PhysicsSimActive; nPhys++; }
            }
            int cnt = Math.Max(1, kv.Value.Count);
            botsAlive /= cnt;
            botsCombat /= cnt;
            physSim = nPhys > 0 ? physSim / nPhys : -1.0;

            if (botsAlive < minBotsAlive) minBotsAlive = botsAlive;
            if (botsAlive > maxBotsAlive) maxBotsAlive = botsAlive;
            if (botsCombat < minBotsCombat) minBotsCombat = botsCombat;
            if (botsCombat > maxBotsCombat) maxBotsCombat = botsCombat;
            if (physSim >= 0.0)
            {
                hasPhysSim = true;
                if (physSim < minPhysSim) minPhysSim = physSim;
                if (physSim > maxPhysSim) maxPhysSim = physSim;
            }

            if (sum.GpuClockMedianMhz.HasValue && sum.GpuClockMedianMhz.Value > 0)
            {
                if (sum.GpuClockMedianMhz.Value < minPhaseClock) minPhaseClock = sum.GpuClockMedianMhz.Value;
                if (sum.GpuClockMedianMhz.Value > maxPhaseClock) maxPhaseClock = sum.GpuClockMedianMhz.Value;
            }
            phaseRows.Add((kv.Key, nm, isBase, sum, botsAlive, botsCombat, physSim));
        }

        // Compute bracketed deltas for each non-baseline phase flanked by baseline phases
        var deltas = new List<(string Name, double BaseMean, double TestMean, double DMean, double BaseP50, double TestP50, double DP50, double DFps, double? DUpd, double? DPreL, double? DPostL, double DCbt, double? DPhys)>();
        for (int i = 1; i + 1 < phaseRows.Count; i++)
        {
            var prev = phaseRows[i - 1];
            var cur = phaseRows[i];
            var next = phaseRows[i + 1];
            if (cur.IsBase || !prev.IsBase || !next.IsBase) continue;

            double bMean = 0.5 * (prev.Sum.MeanDtMs + next.Sum.MeanDtMs);
            double bP50 = 0.5 * (prev.Sum.P50DtMs + next.Sum.P50DtMs);
            double bFps = bP50 > 0.0 ? 1000.0 / bP50 : 0.0;
            double? dUpd = (prev.Sum.StageUpdateMeanMs.HasValue && cur.Sum.StageUpdateMeanMs.HasValue && next.Sum.StageUpdateMeanMs.HasValue)
                ? cur.Sum.StageUpdateMeanMs.Value - 0.5 * (prev.Sum.StageUpdateMeanMs.Value + next.Sum.StageUpdateMeanMs.Value) : null;
            double? dPreL = (prev.Sum.StagePrelateMeanMs.HasValue && cur.Sum.StagePrelateMeanMs.HasValue && next.Sum.StagePrelateMeanMs.HasValue)
                ? cur.Sum.StagePrelateMeanMs.Value - 0.5 * (prev.Sum.StagePrelateMeanMs.Value + next.Sum.StagePrelateMeanMs.Value) : null;
            double? dPostL = (prev.Sum.StagePostlateMeanMs.HasValue && cur.Sum.StagePostlateMeanMs.HasValue && next.Sum.StagePostlateMeanMs.HasValue)
                ? cur.Sum.StagePostlateMeanMs.Value - 0.5 * (prev.Sum.StagePostlateMeanMs.Value + next.Sum.StagePostlateMeanMs.Value) : null;
            double dCbt = cur.BotsCombat - 0.5 * (prev.BotsCombat + next.BotsCombat);
            double? dPhys = (prev.PhysSim >= 0 && cur.PhysSim >= 0 && next.PhysSim >= 0)
                ? cur.PhysSim - 0.5 * (prev.PhysSim + next.PhysSim) : null;

            deltas.Add((cur.Name, bMean, cur.Sum.MeanDtMs, cur.Sum.MeanDtMs - bMean, bP50, cur.Sum.P50DtMs, cur.Sum.P50DtMs - bP50, cur.Sum.FpsP50 - bFps, dUpd, dPreL, dPostL, dCbt, dPhys));
        }

        bool clockConfound = maxPhaseClock > 0 && minPhaseClock < double.MaxValue && (maxPhaseClock - minPhaseClock) / maxPhaseClock > 0.08;
        bool screenConfound = screenEvents.Count > 0;
        bool botDriftConfound = phaseRows.Count >= 2 && ((maxBotsAlive - minBotsAlive) >= 2.0 || (maxBotsCombat - minBotsCombat) >= 3.0);
        bool physSimConfound = hasPhysSim && phaseRows.Count >= 2 && (maxPhysSim - minPhysSim) >= 0.25;
        bool useSetpassCol = phaseRows.Count > 0 && phaseRows.All(p => (p.Sum.DrawCallsMean ?? -1) < 0) && phaseRows.Any(p => (p.Sum.SetpassMean ?? -1) >= 0);

        if (asJson)
        {
            var js = new StringBuilder();
            js.Append("{\n  \"capture_id\": ").Append(JsonStr(cap.CaptureId))
              .Append(",\n  \"gpu_clock_confound\": ").Append(clockConfound ? "true" : "false")
              .Append(",\n  \"screen_change_confound\": ").Append(screenConfound ? "true" : "false")
              .Append(",\n  \"bot_drift_confound\": ").Append(botDriftConfound ? "true" : "false")
              .Append(",\n  \"physics_sim_drift_confound\": ").Append(physSimConfound ? "true" : "false")
              .Append(",\n  \"unity_explorer_ui_confound\": ").Append(ueUiConfound ? "true" : "false")
              .Append(",\n  \"phases\": [\n");
            for (int i = 0; i < phaseRows.Count; i++)
            {
                var (idx, nm, isBase, sum, botsA, botsC, physS) = phaseRows[i];
                string spStr = sum.SetpassMean.HasValue ? sum.SetpassMean.Value.ToString("F0", CultureInfo.InvariantCulture) : "null";
                js.Append($"    {{\"index\":{idx},\"name\":{JsonStr(nm)},\"is_baseline\":{(isBase ? "true" : "false")},\"frames\":{sum.Count},\"mean_dt_ms\":{sum.MeanDtMs.ToString("F3", CultureInfo.InvariantCulture)},\"p50_dt_ms\":{sum.P50DtMs.ToString("F3", CultureInfo.InvariantCulture)},\"fps_p50\":{sum.FpsP50.ToString("F1", CultureInfo.InvariantCulture)},\"p95_dt_ms\":{sum.P95DtMs.ToString("F3", CultureInfo.InvariantCulture)},\"main_ms\":{(sum.MainThreadP50Ms ?? 0).ToString("F2", CultureInfo.InvariantCulture)},\"render_ms\":{(sum.RenderThreadP50Ms ?? 0).ToString("F2", CultureInfo.InvariantCulture)},\"draws\":{(sum.DrawCallsMean ?? 0).ToString("F0", CultureInfo.InvariantCulture)},\"setpass\":{spStr},\"bots_alive\":{botsA.ToString("F1", CultureInfo.InvariantCulture)},\"bots_combat\":{botsC.ToString("F1", CultureInfo.InvariantCulture)},\"phys_sim_pct\":{(physS >= 0 ? (physS * 100.0).ToString("F0", CultureInfo.InvariantCulture) : "null")},\"gpu_util_pct\":{(sum.GpuUtilMeanPct ?? 0).ToString("F0", CultureInfo.InvariantCulture)},\"gpu_clock_mhz\":{(sum.GpuClockMedianMhz ?? 0).ToString("F0", CultureInfo.InvariantCulture)}}}");
                js.Append(i + 1 < phaseRows.Count ? ",\n" : "\n");
            }
            js.Append("  ],\n  \"deltas\": [\n");
            for (int i = 0; i < deltas.Count; i++)
            {
                var d = deltas[i];
                string updStr = d.DUpd.HasValue ? d.DUpd.Value.ToString("F3", CultureInfo.InvariantCulture) : "null";
                string preStr = d.DPreL.HasValue ? d.DPreL.Value.ToString("F3", CultureInfo.InvariantCulture) : "null";
                string postStr = d.DPostL.HasValue ? d.DPostL.Value.ToString("F3", CultureInfo.InvariantCulture) : "null";
                js.Append($"    {{\"name\":{JsonStr(d.Name)},\"base_mean_ms\":{d.BaseMean.ToString("F3", CultureInfo.InvariantCulture)},\"test_mean_ms\":{d.TestMean.ToString("F3", CultureInfo.InvariantCulture)},\"delta_mean_ms\":{d.DMean.ToString("F3", CultureInfo.InvariantCulture)},\"base_p50_ms\":{d.BaseP50.ToString("F3", CultureInfo.InvariantCulture)},\"test_p50_ms\":{d.TestP50.ToString("F3", CultureInfo.InvariantCulture)},\"delta_p50_ms\":{d.DP50.ToString("F3", CultureInfo.InvariantCulture)},\"delta_fps_p50\":{d.DFps.ToString("F1", CultureInfo.InvariantCulture)},\"delta_update_ms\":{updStr},\"delta_prelate_ms\":{preStr},\"delta_postlate_ms\":{postStr},\"delta_bots_combat\":{d.DCbt.ToString("F1", CultureInfo.InvariantCulture)}}}");
                js.Append(i + 1 < deltas.Count ? ",\n" : "\n");
            }
            js.Append("  ]\n}\n");
            return js.ToString();
        }

        var sb = new StringBuilder();
        sb.AppendLine($"# Benchmark Phase Summary: `{cap.CaptureId}`");
        sb.AppendLine();
        string drawColHeader = useSetpassCol ? "SetPass" : "Draws";
        sb.AppendLine($"| Phase | Name | Frames | mean ms | p50 dt ms | FPS p50 | p95 dt ms | Main ms | Render ms | {drawColHeader} | Bots (Cbt) | PhysSim | GPU Util% | GPU Clock MHz |");
        sb.AppendLine("|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (var (idx, nm, _, sum, botsA, botsC, physS) in phaseRows)
        {
            string physCol = physS >= 0 ? $"{physS * 100.0:F0}%" : "-";
            double drawOrSetpass = useSetpassCol ? (sum.SetpassMean ?? 0) : (sum.DrawCallsMean ?? 0);
            sb.AppendLine($"| {idx} | `{nm}` | {sum.Count} | {sum.MeanDtMs:F3} | **{sum.P50DtMs:F3}** | {sum.FpsP50:F1} | {sum.P95DtMs:F3} | {sum.MainThreadP50Ms ?? 0:F2} | {sum.RenderThreadP50Ms ?? 0:F2} | {drawOrSetpass:F0} | {botsA:F0} ({botsC:F1}) | {physCol} | {sum.GpuUtilMeanPct ?? 0:F0}% | {sum.GpuClockMedianMhz ?? 0:F0} |");
        }

        if (deltas.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Bracketed Deltas (Test - Flanking Baseline Avg)");
            sb.AppendLine();
            sb.AppendLine("| Test Phase | mean delta | p50 delta | FPS p50 delta | Update delta | PreLate delta | PostLate delta | Combat delta |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|");
            foreach (var d in deltas)
            {
                string fmtOpt(double? v) => v.HasValue ? $"{v.Value:+0.000;-0.000;0.000} ms" : "-";
                sb.AppendLine($"| `{d.Name}` | {d.DMean:+0.000;-0.000;0.000} ms | **{d.DP50:+0.000;-0.000;0.000} ms** | {d.DFps:+0.0;-0.0;0.0} | {fmtOpt(d.DUpd)} | {fmtOpt(d.DPreL)} | {fmtOpt(d.DPostL)} | {d.DCbt:+0.0;-0.0;0.0} |");
            }
        }

        if (ueUiConfound)
        {
            sb.AppendLine();
            sb.AppendLine("> **[WARN] UNITY_EXPLORER_UI_OPEN**: UnityExplorerXDX overlay was visible during benchmark measurement, adding Canvas/UI CPU & GPU overhead. Hide UnityExplorer (`F7` or `telem ue ui --hide`) and re-run.");
        }

        if (screenConfound)
        {
            sb.AppendLine();
            sb.AppendLine($"> **[WARN] SCREEN_CHANGE_CONFOUND**: Detected {screenEvents.Count} UI screen transition(s) during the benchmark (e.g. Inventory or Pause menu opened/closed). Re-run in uninterrupted BattleUI.");
        }
        if (botDriftConfound)
        {
            sb.AppendLine();
            sb.AppendLine($"> **[WARN] BOT_DRIFT_CONFOUND**: Bot load drifted across phases (alive {minBotsAlive:F1}..{maxBotsAlive:F1}, combat {minBotsCombat:F1}..{maxBotsCombat:F1}). Compare phases with matching combat load or pause AI.");
        }
        if (physSimConfound)
        {
            sb.AppendLine();
            sb.AppendLine($"> **[WARN] PHYSICS_SIM_DRIFT**: Physics.Simulate active share varied across phases ({minPhysSim * 100.0:F0}% to {maxPhysSim * 100.0:F0}%). Check ragdolls, grenades, or physics-leak toggles.");
        }
        if (clockConfound)
        {
            sb.AppendLine();
            sb.AppendLine($"> **[WARN] GPU_CLOCK_CONFOUND**: Median GPU clock varied across phases ({minPhaseClock:F0} MHz to {maxPhaseClock:F0} MHz, >8%). Phase-to-phase GPU deltas may be confounded by dynamic boost/throttling.");
        }

        return sb.ToString();
    }

    private static bool? TryGetBoolCi(JsonElement el, params string[] names)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        foreach (string n in names)
        {
            if (el.TryGetProperty(n, out var v))
            {
                if (v.ValueKind == JsonValueKind.True) return true;
                if (v.ValueKind == JsonValueKind.False) return false;
            }
        }
        return null;
    }

    internal static int RunSmoke(string map, int raids, double raidHoldSec, bool checkLeaks, string outPath)
    {
        using var client = new LiveHttpClient(timeoutSec: 30.0);
        client.CheckEngineFixesDisabledAllWarning();

        var sb = new StringBuilder();
        sb.AppendLine($"# ODT-Telemetry Automated Smoke Suite (`{map}`, {raids} raid(s), {raidHoldSec:F0}s/raid)");
        sb.AppendLine();
        bool allPass = true;

        for (int r = 1; r <= raids; r++)
        {
            Console.Error.WriteLine($"[smoke] Raid {r}/{raids}: starting {map}...");
            var swLoad = Stopwatch.StartNew();
            client.PostJsonRaw("/action/menu/start_raid", $"{{\"location\":{JsonStr(map)}}}");

            // Wait up to 180s for in_raid == true
            bool entered = WaitForInRaid(client, wantInRaid: true, timeoutSec: 180.0);
            swLoad.Stop();
            if (!entered)
            {
                sb.AppendLine($"- **Raid {r} (`{map}`)**: **FAIL** - timed out waiting for raid load ({swLoad.Elapsed.TotalSeconds:F1}s).");
                allPass = false;
                break;
            }

            Thread.Sleep((int)(raidHoldSec * 1000));

            string memRaw = client.GetRaw("/snapshot/memory");
            string errRaw = client.GetRaw("/snapshot/errors");
            string mipRaw = client.GetRaw("/snapshot/mipstreaming?fast=true");
            string cullRaw = client.GetRaw("/snapshot/culling?fast=true");

            int memAnom = ReadIntField(memRaw, "anomaly_count");
            int mipAnom = ReadIntField(mipRaw, "anomaly_count");
            int cullAnom = ReadIntField(cullRaw, "anomaly_count");
            int errTotal = ReadIntField(errRaw, "total_errors");

            Console.Error.WriteLine($"[smoke] Raid {r}/{raids}: leaving raid...");
            var swUnload = Stopwatch.StartNew();
            client.PostJsonRaw("/action/menu/leave_raid", "{}");
            bool exited = WaitForInRaid(client, wantInRaid: false, timeoutSec: 120.0);
            swUnload.Stop();

            string leakNote = "";
            int leakFindings = 0;
            int leakAnom = 0;
            if (exited && checkLeaks)
            {
                Thread.Sleep(5000);
                string leakRaw = client.GetRaw("/snapshot/leaks?now=1");
                using (var ldoc = JsonDocument.Parse(leakRaw))
                {
                    var lr = LiveHttpClient.UnwrapData(ldoc.RootElement);
                    if (lr.TryGetProperty("last_scan", out var ls) && ls.ValueKind == JsonValueKind.Object)
                    {
                        if (ls.TryGetProperty("finding_count", out var fc) && fc.ValueKind == JsonValueKind.Number)
                            leakFindings = fc.GetInt32();
                        else if (ls.TryGetProperty("surviving_total", out var st) && st.ValueKind == JsonValueKind.Number)
                            leakFindings = st.GetInt32();
                        if (ls.TryGetProperty("anomaly_count", out var ac) && ac.ValueKind == JsonValueKind.Number)
                            leakAnom = ac.GetInt32();
                    }
                }
                leakNote = $", leak_findings={leakFindings}, leak_anomalies={leakAnom}";
            }

            bool raidOk = exited && memAnom == 0 && leakFindings == 0 && leakAnom == 0;
            sb.AppendLine($"- **Raid {r} (`{map}`)**: load={swLoad.Elapsed.TotalSeconds:F1}s, unload={swUnload.Elapsed.TotalSeconds:F1}s, errors={errTotal}, anomalies(mem={memAnom}, mip={mipAnom}, cull={cullAnom}){leakNote} -> **{(raidOk ? "PASS" : "WARN")}**");
            if (!exited || leakFindings > 0) allPass = false;
        }

        sb.AppendLine();
        sb.AppendLine($"**Verdict**: {(allPass ? "PASS" : "FAIL / WARN")}");
        WriteOut(sb.ToString(), outPath);
        return allPass ? 0 : 1;
    }

    internal static (int StatusCode, string Error) ValidateWatchRequest(
        bool isLoopback,
        string method,
        string rawPath,
        string hostHeader,
        string origin,
        string referer,
        string secFetchSite,
        string contentType,
        long contentLength,
        int expectedPort = 0,
        bool hasEntityBody = false)
    {
        if (!isLoopback) return (403, "Forbidden: loopback only");
        if (!string.Equals(method, "POST", StringComparison.OrdinalIgnoreCase)) return (405, "Method Not Allowed");
        string path = (rawPath ?? string.Empty).Split('?')[0];
        if (!string.Equals(path, "/trigger", StringComparison.Ordinal)) return (404, "Not Found");
        if (string.IsNullOrWhiteSpace(hostHeader))
            return (403, "Forbidden: missing Host header");

        string trimmedHost = hostHeader.Trim();
        string hostPart;
        string portPart = null;
        if (trimmedHost.StartsWith("[", StringComparison.Ordinal))
        {
            int close = trimmedHost.IndexOf(']');
            if (close <= 1) return (403, "Forbidden Host header");
            hostPart = trimmedHost.Substring(1, close - 1);
            if (close < trimmedHost.Length - 1)
            {
                if (trimmedHost[close + 1] != ':') return (403, "Forbidden Host header");
                portPart = trimmedHost.Substring(close + 2);
            }
        }
        else
        {
            int colon = trimmedHost.IndexOf(':');
            if (colon >= 0)
            {
                if (trimmedHost.IndexOf(':', colon + 1) >= 0) return (403, "Forbidden Host header");
                hostPart = trimmedHost.Substring(0, colon);
                portPart = trimmedHost.Substring(colon + 1);
            }
            else
            {
                hostPart = trimmedHost;
            }
        }

        if (!hostPart.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
            && !hostPart.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            && !hostPart.Equals("::1", StringComparison.Ordinal))
        {
            return (403, "Forbidden Host header");
        }
        if (expectedPort > 0)
        {
            if (portPart != null)
            {
                if (!int.TryParse(portPart, NumberStyles.None, CultureInfo.InvariantCulture, out int parsedPort)
                    || parsedPort != expectedPort)
                {
                    return (403, "Forbidden Host port");
                }
            }
            else if (expectedPort != 80)
            {
                return (403, "Forbidden Host port");
            }
        }

        if (!string.IsNullOrEmpty(origin) || !string.IsNullOrEmpty(referer))
            return (403, "Forbidden: browser cross-origin request blocked");
        if (!string.IsNullOrEmpty(secFetchSite) && !secFetchSite.Equals("none", StringComparison.OrdinalIgnoreCase))
            return (403, "Forbidden: browser Sec-Fetch-Site blocked");
        if (contentLength > 16384)
            return (413, "Request body too large");
        if ((hasEntityBody || contentLength > 0) && !string.Equals(ExtractWatchMediaType(contentType), "application/json", StringComparison.OrdinalIgnoreCase))
            return (415, "Unsupported Media Type: expected application/json");
        return (200, null);
    }

    private static string ExtractWatchMediaType(string contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)) return string.Empty;
        int semi = contentType.IndexOf(';');
        return (semi >= 0 ? contentType.Substring(0, semi) : contentType).Trim();
    }

    internal static int RunWatch(int listenPort, double durationSec, bool useWpr, bool usePresentMon, string wprProfile = null)
    {
        if (useWpr && ResolveWprProfileName(wprProfile) == null)
        {
            Console.Error.WriteLine($"[ERROR] Invalid --wpr-profile '{wprProfile}'. Valid values: cpu (ODT_EFT_CPU), deep (ODT_EFT_DEEP).");
            return 2;
        }
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{listenPort}/");
        listener.Start();
        Console.WriteLine($"ODT-Telemetry host watch listening on http://127.0.0.1:{listenPort}/trigger (press Shift+F10 in-game, Ctrl+C to stop)...");

        while (true)
        {
            var ctx = listener.GetContext();
            var req = ctx.Request;
            bool isLoop = req.RemoteEndPoint?.Address != null && IPAddress.IsLoopback(req.RemoteEndPoint.Address);
            var (code, err) = ValidateWatchRequest(
                isLoop,
                req.HttpMethod,
                req.RawUrl,
                req.Headers["Host"],
                req.Headers["Origin"],
                req.Headers["Referer"],
                req.Headers["Sec-Fetch-Site"],
                req.ContentType,
                req.ContentLength64,
                expectedPort: listenPort,
                hasEntityBody: req.HasEntityBody);

            if (code != 200)
            {
                byte[] errBytes = Encoding.UTF8.GetBytes($"{{\"error\":{JsonStr(err)}}}");
                ctx.Response.StatusCode = code;
                ctx.Response.ContentType = "application/json";
                ctx.Response.ContentLength64 = errBytes.Length;
                ctx.Response.OutputStream.Write(errBytes, 0, errBytes.Length);
                ctx.Response.Close();
                continue;
            }

            string tag = "hotkey";
            try
            {
                using var readCts = new CancellationTokenSource(3000);
                using var ms = new MemoryStream();
                byte[] buf = new byte[4096];
                int total = 0;
                while (total < 16384)
                {
                    int toRead = Math.Min(buf.Length, 16384 - total);
                    int read = req.InputStream.ReadAsync(buf, 0, toRead, readCts.Token).GetAwaiter().GetResult();
                    if (read <= 0) break;
                    ms.Write(buf, 0, read);
                    total += read;
                }
                string body = Encoding.UTF8.GetString(ms.ToArray());
                if (!string.IsNullOrWhiteSpace(body))
                {
                    using var doc = JsonDocument.Parse(body);
                    if (doc.RootElement.TryGetProperty("tag", out var t)) tag = t.GetString() ?? "hotkey";
                }
            }
            catch { }

            byte[] ok = Encoding.UTF8.GetBytes("{\"accepted\":true}");
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength64 = ok.Length;
            ctx.Response.OutputStream.Write(ok, 0, ok.Length);
            ctx.Response.Close();

            Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] Trigger received (tag={tag}); starting {durationSec:F0}s capture...");
            try
            {
                RunCapture(durationSec, tag, useWpr, usePresentMon, null, false, true, null, wprProfile);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[watch] Capture failed: {ex.Message}");
            }
        }
    }

    internal static int RunHarvest(string outDirArg)
    {
        string sptRoot = HostPaths.ResolveSptRoot();
        string capsDir = HostPaths.ResolveCapturesDir(sptRoot);
        string destDir = !string.IsNullOrWhiteSpace(outDirArg)
            ? Path.GetFullPath(outDirArg)
            : Path.Combine(capsDir, $"{DateTime.Now:yyyyMMdd-HHmmss}_harvest");
        Directory.CreateDirectory(destDir);
        string logsDir = Path.Combine(destDir, "logs");
        Directory.CreateDirectory(logsDir);

        int copied = 0;
        void TryCopy(string src, string dst)
        {
            if (string.IsNullOrWhiteSpace(src) || !File.Exists(src)) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                using var s = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var d = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None);
                s.CopyTo(d);
                copied++;
            }
            catch { }
        }

        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string unityDir = Path.Combine(userProfile, "AppData", "LocalLow", "Battlestate Games", "EscapeFromTarkov");
        TryCopy(Path.Combine(unityDir, "Player.log"), Path.Combine(logsDir, "Player.log"));
        TryCopy(Path.Combine(unityDir, "Player-prev.log"), Path.Combine(logsDir, "Player-prev.log"));
        TryCopy(Path.Combine(sptRoot, "BepInEx", "LogOutput.log"), Path.Combine(logsDir, "LogOutput.log"));

        // Harvest SPT 5.0 native loader logs (tushonka.log + tushonka.fault.*.log)
        foreach (string loaderDir in new[] { Path.Combine(sptRoot, "BepInEx"), sptRoot })
        {
            if (!Directory.Exists(loaderDir)) continue;
            string tLog = Path.Combine(loaderDir, "tushonka.log");
            if (File.Exists(tLog) && !File.Exists(Path.Combine(logsDir, "tushonka.log")))
                TryCopy(tLog, Path.Combine(logsDir, "tushonka.log"));
            try
            {
                foreach (var f in new DirectoryInfo(loaderDir).GetFiles("tushonka.fault.*.log").OrderByDescending(x => x.LastWriteTimeUtc).Take(3))
                    TryCopy(f.FullName, Path.Combine(logsDir, f.Name));
            }
            catch { }
        }

        string eftLogs = Path.Combine(sptRoot, "Logs");
        if (Directory.Exists(eftLogs))
        {
            var latest = new DirectoryInfo(eftLogs).GetDirectories("log_*").OrderByDescending(d => d.LastWriteTimeUtc).FirstOrDefault();
            if (latest != null)
            {
                foreach (var f in latest.GetFiles("*.log"))
                    TryCopy(f.FullName, Path.Combine(logsDir, "eft", latest.Name, f.Name));
            }
        }

        foreach (string srvLogs in new[]
        {
            Path.Combine(sptRoot, "SPT_Runtime", "user", "logs", "spt"),
            Path.Combine(sptRoot, "SPT", "user", "logs", "spt"),
            Path.Combine(sptRoot, "user", "logs", "spt"),
            Path.Combine(sptRoot, "SPT_Runtime", "user", "logs"),
            Path.Combine(sptRoot, "SPT", "user", "logs")
        })
        {
            if (!Directory.Exists(srvLogs)) continue;
            var latestSrv = new DirectoryInfo(srvLogs).GetFiles("spt*.log").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault();
            if (latestSrv != null) { TryCopy(latestSrv.FullName, Path.Combine(logsDir, "server", latestSrv.Name)); break; }
        }

        // Also harvest latest crash_raw.json if present (top-level or crash_*\crash_raw.json subdirs)
        if (Directory.Exists(capsDir))
        {
            var crashCandidates = new List<string>();
            foreach (string f in Directory.GetFiles(capsDir, "crash_raw*.json", SearchOption.TopDirectoryOnly))
                if (!f.EndsWith(".packaged", StringComparison.OrdinalIgnoreCase)) crashCandidates.Add(f);
            string fullDest = Path.GetFullPath(destDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            foreach (string sub in Directory.GetDirectories(capsDir, "crash_*", SearchOption.TopDirectoryOnly))
            {
                if (Path.GetFullPath(sub).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Equals(fullDest, StringComparison.OrdinalIgnoreCase)) continue;
                string cand = Path.Combine(sub, "crash_raw.json");
                if (File.Exists(cand)) crashCandidates.Add(cand);
            }
            string crashRaw = crashCandidates.OrderByDescending(f => File.GetLastWriteTimeUtc(f)).FirstOrDefault();
            if (crashRaw != null) TryCopy(crashRaw, Path.Combine(destDir, "crash_raw.json"));
        }

        using var cap = CaptureHandle.Open(destDir);
        var sum = cap.BuildSummary();
        if (sum.Crash != null) CrashSymbolizer.Enrich(sum.Crash);
        File.WriteAllText(Path.Combine(destDir, "SUMMARY.md"), SummaryMarkdownRenderer.Render(sum), Utf8NoBom);
        File.WriteAllText(Path.Combine(destDir, "REPORT.html"), ReportHtmlRenderer.Render(sum), Utf8NoBom);

        Console.WriteLine($"Harvested {copied} file(s) -> {destDir}");
        Console.WriteLine($"Generated {Path.Combine(destDir, "SUMMARY.md")} and {Path.Combine(destDir, "REPORT.html")}");
        return 0;
    }

    // --- Helpers ---

    private static bool WaitForInRaid(LiveHttpClient client, bool wantInRaid, double timeoutSec)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSec);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                string st = client.GetRaw("/status");
                using var doc = JsonDocument.Parse(st);
                var sr = LiveHttpClient.UnwrapData(doc.RootElement);
                bool inRaid = sr.TryGetProperty("in_raid", out var ir) && ir.GetBoolean();
                if (inRaid == wantInRaid) return true;
            }
            catch { }
            Thread.Sleep(1000);
        }
        return false;
    }

    private static int ReadIntField(string json, string prop)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = LiveHttpClient.UnwrapData(doc.RootElement);
            if (r.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n)) return n;
        }
        catch { }
        return 0;
    }

    private static void SaveLiveEndpoint(LiveHttpClient client, string route, string destPath)
    {
        try
        {
            string raw = client.GetRaw(route);
            try
            {
                using var doc = JsonDocument.Parse(raw);
                var inner = LiveHttpClient.UnwrapData(doc.RootElement);
                File.WriteAllText(destPath, inner.GetRawText(), Utf8NoBom);
                return;
            }
            catch { }
            File.WriteAllText(destPath, raw, Utf8NoBom);
        }
        catch { }
    }

    internal static (Dictionary<string, string> Resolved, Dictionary<string, string> Assemblies) ResolveJitBatchLive(
        LiveHttpClient client,
        List<string> addresses)
    {
        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var assemblies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (client == null || addresses == null || addresses.Count == 0)
            return (resolved, assemblies);

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WritePropertyName("addresses");
            w.WriteStartArray();
            foreach (string a in addresses) w.WriteStringValue(a);
            w.WriteEndArray();
            w.WriteBoolean("signature", false);
            w.WriteEndObject();
        }

        string body = Encoding.UTF8.GetString(ms.ToArray());
        string respRaw = client.PostJsonRaw("/jit/resolve", body);
        ParseJitResolveResponse(respRaw, resolved, assemblies);
        return (resolved, assemblies);
    }

    internal static void ParseJitResolveResponse(
        string respRaw,
        Dictionary<string, string> resolved,
        Dictionary<string, string> assemblies)
    {
        if (string.IsNullOrWhiteSpace(respRaw)) return;
        using var doc = JsonDocument.Parse(respRaw);
        var data = LiveHttpClient.UnwrapData(doc.RootElement);
        if (data.ValueKind != JsonValueKind.Object) return;

        if ((data.TryGetProperty("Resolved", out var resObj) || data.TryGetProperty("resolved", out resObj))
            && resObj.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in resObj.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String)
                    resolved[p.Name] = p.Value.GetString() ?? "?";
        }
        if ((data.TryGetProperty("Assemblies", out var asmObj) || data.TryGetProperty("assemblies", out asmObj))
            && asmObj.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in asmObj.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String)
                    assemblies[p.Name] = p.Value.GetString() ?? string.Empty;
        }
    }

    private static void WaitUntilNotRunning(LiveHttpClient client, string statusRoute, double maxWaitSec)
    {
        var deadline = DateTime.UtcNow.AddSeconds(maxWaitSec);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                string raw = client.GetRaw(statusRoute);
                using var doc = JsonDocument.Parse(raw);
                var r = LiveHttpClient.UnwrapData(doc.RootElement);
                if (!r.TryGetProperty("running", out var runEl) || !runEl.GetBoolean())
                    return;
            }
            catch { return; }
            Thread.Sleep(250);
        }
    }

    private static string TryGetStringCi(JsonElement obj, params string[] names)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        foreach (string n in names)
            if (obj.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString();
        return null;
    }

    private static int? TryGetIntCi(JsonElement obj, params string[] names)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        foreach (string n in names)
            if (obj.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int val))
                return val;
        return null;
    }

    private static int RunProcess(string exe, string args, int timeoutMs, out string combinedOutput)
    {
        var sb = new StringBuilder();
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            if (p == null) { combinedOutput = string.Empty; return -1; }
            void AppendLine(string line)
            {
                if (string.IsNullOrWhiteSpace(line)) return;
                lock (sb)
                {
                    if (sb.Length < 2048)
                    {
                        if (sb.Length > 0) sb.Append(" | ");
                        sb.Append(line.Trim());
                    }
                }
            }
            p.OutputDataReceived += (_, e) => AppendLine(e.Data);
            p.ErrorDataReceived += (_, e) => AppendLine(e.Data);
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                combinedOutput = sb.ToString();
                return -2;
            }
            p.WaitForExit();
            combinedOutput = sb.ToString();
            return p.ExitCode;
        }
        catch (Exception ex)
        {
            combinedOutput = ex.Message;
            return -3;
        }
    }

    private static Process StartBackgroundProcess(string exe, string args)
    {
        try
        {
            var p = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            if (p != null)
            {
                p.OutputDataReceived += (_, _) => { };
                p.ErrorDataReceived += (_, _) => { };
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
            }
            return p;
        }
        catch { return null; }
    }

    private static void WriteOut(string text, string outPath)
    {
        if (!string.IsNullOrEmpty(outPath))
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(outPath, text, Utf8NoBom);
            Console.Error.WriteLine($"Wrote {outPath}");
        }
        else Console.Write(text);
    }

    private static string JsonStr(string s) => s == null ? "null" : JsonSerializer.Serialize(s, TelemetryJsonContext.Default.String);
}
