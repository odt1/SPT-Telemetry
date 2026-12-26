using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OdtTelemetry.Host.Commands;
using OdtTelemetry.Shared.Analysis;
using OdtTelemetry.Shared.Contracts;
using OdtTelemetry.Shared.Serialization;

namespace OdtTelemetry.Host.Store;

internal sealed class CaptureInventoryItem
{
    public string Name { get; set; } = string.Empty;
    public string FullPath { get; set; } = string.Empty;
    public string Kind { get; set; } = "dir"; // "dir" | "zip"
    public string Map { get; set; } = string.Empty;
    public double SizeMb { get; set; }
    public bool HasDb { get; set; }
    public bool HasEtw { get; set; }
    public bool HasPresentMon { get; set; }
    public DateTime ModifiedUtc { get; set; }
}

/// <summary>
/// Universal read-only capture abstraction transparently opening directories, .zip archives
/// (virtual filesystem without mandatory extraction), raw-log folders/zips, bare capture names
/// inside captures_dir, and latest[~N] aliases. Bridges both v1 (1.0.0) and v2 schemas seamlessly.
/// </summary>
internal sealed class CaptureHandle : IDisposable
{
    private readonly ZipArchive _zip;
    private readonly Dictionary<string, ZipArchiveEntry> _zipMap;
    private string _materializedTempDir;

    public string SourcePath { get; }
    public string CaptureId { get; }
    public bool IsZip => _zip != null;
    public string DirectoryPath => IsZip ? null : SourcePath;

    private CaptureHandle(string sourcePath, string captureId, ZipArchive zip, Dictionary<string, ZipArchiveEntry> zipMap)
    {
        SourcePath = sourcePath;
        CaptureId = captureId;
        _zip = zip;
        _zipMap = zipMap;
    }

    public static CaptureHandle Open(string targetArg, string capturesDir = null)
    {
        string resolved = CaptureStore.ResolveTargetPath(targetArg, capturesDir);
        if (File.Exists(resolved) && resolved.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            var zip = ZipFile.OpenRead(resolved);
            var map = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            string prefix = DetectZipRootPrefix(zip);
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;
                string norm = NormalizePath(entry.FullName);
                if (!string.IsNullOrEmpty(prefix) && norm.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    norm = norm.Substring(prefix.Length);
                if (!map.ContainsKey(norm)) map[norm] = entry;
            }
            string id = Path.GetFileNameWithoutExtension(resolved);
            return new CaptureHandle(resolved, id, zip, map);
        }

        if (Directory.Exists(resolved))
        {
            string root = resolved;
            // Handle single nested capture directory (e.g. extracted zip wrapper)
            if (!File.Exists(Path.Combine(root, "frames.csv")) && !File.Exists(Path.Combine(root, "status.json")))
            {
                var subdirs = Directory.GetDirectories(root).Where(d => !Path.GetFileName(d).Equals("__MACOSX", StringComparison.OrdinalIgnoreCase)).ToArray();
                if (subdirs.Length == 1 && (File.Exists(Path.Combine(subdirs[0], "frames.csv")) || File.Exists(Path.Combine(subdirs[0], "status.json"))))
                    root = subdirs[0];
            }
            string id = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return new CaptureHandle(root, id, null, null);
        }

        throw new FileNotFoundException($"Capture not found: '{targetArg}' (resolved '{resolved}')");
    }

    public bool FileExists(string relPath)
    {
        string norm = NormalizePath(relPath);
        if (!IsSafeRelPath(norm)) return false;
        if (IsZip) return _zipMap.ContainsKey(norm);
        return File.Exists(Path.Combine(SourcePath, norm.Replace('/', Path.DirectorySeparatorChar)));
    }

    public List<string> ListFiles(string prefix = "")
    {
        string normPrefix = NormalizePath(prefix);
        if (!string.IsNullOrEmpty(normPrefix) && !IsSafeRelPath(normPrefix))
            return new List<string>();
        if (IsZip)
        {
            return _zipMap.Keys
                .Where(k => string.IsNullOrEmpty(normPrefix) || k.StartsWith(normPrefix, StringComparison.OrdinalIgnoreCase))
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        var list = new List<string>();
        string baseDir = string.IsNullOrEmpty(normPrefix)
            ? SourcePath
            : Path.Combine(SourcePath, normPrefix.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(baseDir)) return list;

        int cut = SourcePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length + 1;
        foreach (string full in Directory.EnumerateFiles(baseDir, "*", SearchOption.AllDirectories))
        {
            if (full.Length > cut)
                list.Add(NormalizePath(full.Substring(cut)));
        }
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }

    public string ReadText(string relPath, long maxBytes = 32L * 1024L * 1024L)
    {
        string norm = NormalizePath(relPath);
        if (!IsSafeRelPath(norm)) return null;
        if (IsZip)
        {
            if (!_zipMap.TryGetValue(norm, out var entry)) return null;
            using var s = entry.Open();
            return ReadBoundedUtf8(s, maxBytes);
        }

        string full = Path.Combine(SourcePath, norm.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(full)) return null;
        using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return ReadBoundedUtf8(fs, maxBytes);
    }

    public JsonDocument ReadJson(string relPath)
    {
        string raw = ReadText(relPath);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("ok", out _)
                && doc.RootElement.TryGetProperty("data", out var data)
                && data.ValueKind == JsonValueKind.Object)
            {
                string inner = data.GetRawText();
                doc.Dispose();
                return JsonDocument.Parse(inner);
            }
            return doc;
        }
        catch { return null; }
    }

    public List<FrameRow> ReadFrames(double? windowStartS = null, double? windowEndS = null)
    {
        var rows = new List<FrameRow>();
        string raw = ReadText("frames.csv", 64L * 1024L * 1024L);
        if (string.IsNullOrWhiteSpace(raw)) return rows;

        using var sr = new StringReader(raw);
        string headerLine = sr.ReadLine();
        if (string.IsNullOrWhiteSpace(headerLine)) return rows;
        string[] headers = headerLine.Split(',');
        var idx = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < headers.Length; i++)
            idx[headers[i].Trim()] = i;

        int Col(string name) => idx.TryGetValue(name, out int pos) ? pos : -1;
        int cQpc = Col("qpc_ticks"), cFrame = Col("frame"), cTime = Col("time_s"), cPhase = Col("phase_idx"), cSettle = Col("is_settle");
        int cDt = Col("dt_ms"), cMain = Col("main_thread_ms"), cDraws = Col("draw_calls"), cSetpass = Col("setpass"), cShadows = Col("shadow_casters");
        int cBatches = Col("batches"), cSkinned = Col("skinned_meshes"), cCamCnt = Col("cam_count");
        int cMainTot = Col("main_total_ms"), cMainCull = Col("main_cull_ms"), cMainDraw = Col("main_draw_ms");
        int cOptTot = Col("optic_total_ms"), cOptCull = Col("optic_cull_ms"), cOptDraw = Col("optic_draw_ms"), cOtherCams = Col("other_cams_ms");
        int cEarly = Col("stage_early_ms"), cFixed = Col("stage_fixed_ms"), cUpd = Col("stage_update_ms"), cPre = Col("stage_prelate_ms"), cPost = Col("stage_postlate_ms");
        int cGc = Col("gc_gen0_delta"), cMono = Col("mono_heap_mb"), cGcMode = Col("gc_mode"), cScoped = Col("is_scoped"), cTurn = Col("cam_turn_deg");
        int cClouds = Col("clouds"), cBots = Col("bots_alive"), cActive = Col("bots_active"), cCombat = Col("bots_combat"), cVis = Col("bots_visible");
        int cRags = Col("ragdolls_active"), cAnims = Col("animators_active"), cDistRem = Col("distant_shadow_rem");
        int cRt = Col("render_thread_ms"), cPw = Col("stage_present_wait_ms");
        int cVramLoc = Col("vram_local_mb"), cVramNon = Col("vram_nonlocal_mb"), cVramBud = Col("vram_budget_mb");
        int cGpuUtil = Col("gpu_util_pct"), cGpuClk = Col("gpu_clock_mhz"), cGpuTemp = Col("gpu_temp_c"), cGpuThr = Col("gpu_throttle_mask");
        int cPhysBodies = Col("physics_bodies"), cPhysSim = Col("physics_sim_active"), cDormant = Col("bots_dormant"), cExcRate = Col("first_chance_exc_rate");

        string line;
        while ((line = sr.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            string[] parts = line.Split(',');
            double timeS = GetD(parts, cTime, 0.0);
            if (windowStartS.HasValue && timeS < windowStartS.Value) continue;
            if (windowEndS.HasValue && timeS > windowEndS.Value) continue;

            rows.Add(new FrameRow
            {
                QpcTicks = GetL(parts, cQpc, 0L),
                Frame = GetI(parts, cFrame, 0),
                TimeS = timeS,
                PhaseIdx = GetI(parts, cPhase, -1),
                IsSettle = GetI(parts, cSettle, 0),
                DtMs = GetD(parts, cDt, 0.0),
                MainThreadMs = GetD(parts, cMain, -1.0),
                DrawCalls = GetI(parts, cDraws, 0),
                Setpass = GetI(parts, cSetpass, 0),
                ShadowCasters = GetI(parts, cShadows, 0),
                Batches = GetI(parts, cBatches, 0),
                SkinnedMeshes = GetI(parts, cSkinned, 0),
                CamCount = GetI(parts, cCamCnt, 1),
                MainTotalMs = GetD(parts, cMainTot, 0.0),
                MainCullMs = GetD(parts, cMainCull, 0.0),
                MainDrawMs = GetD(parts, cMainDraw, 0.0),
                OpticTotalMs = GetD(parts, cOptTot, 0.0),
                OpticCullMs = GetD(parts, cOptCull, 0.0),
                OpticDrawMs = GetD(parts, cOptDraw, 0.0),
                OtherCamsMs = GetD(parts, cOtherCams, 0.0),
                StageEarlyMs = GetD(parts, cEarly, -1.0),
                StageFixedMs = GetD(parts, cFixed, -1.0),
                StageUpdateMs = GetD(parts, cUpd, -1.0),
                StagePrelateMs = GetD(parts, cPre, -1.0),
                StagePostlateMs = GetD(parts, cPost, -1.0),
                GcGen0Delta = GetI(parts, cGc, 0),
                MonoHeapMb = GetD(parts, cMono, 0.0),
                GcMode = GetI(parts, cGcMode, -1),
                IsScoped = GetI(parts, cScoped, 0),
                CamTurnDeg = GetD(parts, cTurn, 0.0),
                Clouds = GetD(parts, cClouds, 0.0),
                BotsAlive = GetI(parts, cBots, 0),
                BotsActive = GetI(parts, cActive, 0),
                BotsCombat = GetI(parts, cCombat, 0),
                BotsVisible = GetI(parts, cVis, 0),
                RagdollsActive = GetI(parts, cRags, 0),
                AnimatorsActive = GetI(parts, cAnims, 0),
                DistantShadowRem = GetI(parts, cDistRem, -1),
                RenderThreadMs = GetD(parts, cRt, -1.0),
                StagePresentWaitMs = GetD(parts, cPw, -1.0),
                VramLocalMb = GetD(parts, cVramLoc, -1.0),
                VramNonlocalMb = GetD(parts, cVramNon, -1.0),
                VramBudgetMb = GetD(parts, cVramBud, -1.0),
                GpuUtilPct = GetI(parts, cGpuUtil, -1),
                GpuClockMhz = GetI(parts, cGpuClk, -1),
                GpuTempC = GetI(parts, cGpuTemp, -1),
                GpuThrottleMask = GetUL(parts, cGpuThr, 0UL),
                PhysicsBodies = GetI(parts, cPhysBodies, -1),
                PhysicsSimActive = GetI(parts, cPhysSim, -1),
                BotsDormant = GetI(parts, cDormant, -1),
                FirstChanceExcRate = GetI(parts, cExcRate, -1)
            });
        }
        return rows;
    }

    public List<SessionHeartbeatRow> ReadHeartbeat()
    {
        var list = new List<SessionHeartbeatRow>();
        string raw = ReadText("session_heartbeat.csv");
        if (string.IsNullOrWhiteSpace(raw)) return list;
        using var sr = new StringReader(raw);
        string header = sr.ReadLine();
        if (string.IsNullOrWhiteSpace(header)) return list;
        string[] hdrParts = header.Split(',');
        var cols = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < hdrParts.Length; i++)
            cols[hdrParts[i].Trim()] = i;
        int C(string k) => cols.TryGetValue(k, out int i) ? i : -1;
        string line;
        while ((line = sr.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            string[] p = line.Split(',');
            list.Add(new SessionHeartbeatRow
            {
                Utc = GetS(p, C("utc")),
                QpcTicks = GetL(p, C("qpc_ticks"), 0),
                UptimeS = GetD(p, C("uptime_s"), 0),
                Map = GetS(p, C("map")),
                Phase = GetS(p, C("phase")),
                FpsP50 = GetD(p, C("fps_p50"), 0),
                FpsP95 = GetD(p, C("fps_p95"), 0),
                RamPrivateMb = GetD(p, C("ram_private_mb"), 0),
                MonoUsedMb = GetD(p, C("mono_used_mb"), 0),
                VramLocalMb = GetD(p, C("vram_local_mb"), 0),
                VramNonlocalMb = GetD(p, C("vram_nonlocal_mb"), 0),
                AssetBundles = GetI(p, C("asset_bundles"), 0),
                ObjectsFactoryPools = GetI(p, C("objects_factory_pools"), 0),
                MipUploadsTotal = GetUL(p, C("mip_uploads_total"), 0),
                BotsAlive = GetI(p, C("bots_alive"), 0),
                PhysicsBodies = GetI(p, C("physics_bodies"), 0),
                ErrorsRealTotal = GetL(p, C("errors_real_total"), 0),
                CoreClrHeapMb = GetD(p, C("coreclr_heap_mb"), -1.0),
                Il2CppPoolLive = GetI(p, C("il2cpp_pool_live"), -1)
            });
        }
        return list;
    }

    public PresentMonSummaryDto ReadPresentMonSummary()
    {
        string raw = ReadText("presentmon.csv", 64L * 1024L * 1024L)
            ?? ReadText("presentmon_norm.csv", 64L * 1024L * 1024L);
        return ParsePresentMonCsv(raw);
    }

    internal static PresentMonSummaryDto ParsePresentMonCsv(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (raw[0] == '\uFEFF') raw = raw.Substring(1);

        using var sr = new StringReader(raw);
        string header = sr.ReadLine();
        if (string.IsNullOrWhiteSpace(header)) return null;
        if (header[0] == '\uFEFF') header = header.Substring(1);

        string[] hdrParts = header.Split(',');
        var cols = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < hdrParts.Length; i++)
            cols[hdrParts[i].Trim()] = i;

        int FindCol(params string[] names)
        {
            foreach (string n in names)
                if (cols.TryGetValue(n, out int idx)) return idx;
            return -1;
        }

        int cPres = FindCol("MsBetweenPresents", "ms_between_presents");
        int cCpuBusy = FindCol("MsCPUBusy", "ms_cpu_busy");
        int cCpuWait = FindCol("MsCPUWait", "ms_cpu_wait");
        int cGpuBusy = FindCol("MsGPUBusy", "ms_gpu_busy");
        int cGpuWait = FindCol("MsGPUWait", "ms_gpu_wait");
        int cGpuTime = FindCol("MsGPUTime", "ms_gpu_time");
        if (cPres < 0 && cCpuBusy < 0 && cGpuBusy < 0) return null;

        static bool TryReadNonNeg(string[] parts, int idx, out double val)
        {
            val = 0;
            if (idx < 0 || idx >= parts.Length) return false;
            string s = parts[idx].Trim();
            if (s.Length == 0 || s.Equals("NA", StringComparison.OrdinalIgnoreCase) || s.Equals("NaN", StringComparison.OrdinalIgnoreCase))
                return false;
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out val)
                && double.IsFinite(val) && val >= 0.0;
        }

        var presents = new List<double>(1024);
        var cpuBusy = new List<double>(1024);
        var cpuWait = new List<double>(1024);
        var gpuBusy = new List<double>(1024);
        var gpuWait = new List<double>(1024);
        var gpuTime = new List<double>(1024);

        string line;
        while ((line = sr.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            string[] p = line.Split(',');
            if (cPres >= 0)
            {
                if (!TryReadNonNeg(p, cPres, out double pv) || pv <= 0.0) continue;
                presents.Add(pv);
            }
            if (TryReadNonNeg(p, cCpuBusy, out double cb)) cpuBusy.Add(cb);
            if (TryReadNonNeg(p, cCpuWait, out double cw)) cpuWait.Add(cw);
            if (TryReadNonNeg(p, cGpuBusy, out double gb)) gpuBusy.Add(gb);
            if (TryReadNonNeg(p, cGpuWait, out double gw)) gpuWait.Add(gw);
            if (TryReadNonNeg(p, cGpuTime, out double gt)) gpuTime.Add(gt);
        }

        int count = Math.Max(presents.Count, Math.Max(cpuBusy.Count, gpuBusy.Count));
        if (count == 0) return null;

        presents.Sort();
        double p50 = presents.Count > 0 ? SignalAnalyzer.PercentileSorted(presents, 0.50) : 0.0;
        double p95 = presents.Count > 0 ? SignalAnalyzer.PercentileSorted(presents, 0.95) : 0.0;
        double cb50 = cpuBusy.Count > 0 ? SignalAnalyzer.Median(cpuBusy) : 0.0;
        double cw50 = cpuWait.Count > 0 ? SignalAnalyzer.Median(cpuWait) : 0.0;
        double gb50 = gpuBusy.Count > 0 ? SignalAnalyzer.Median(gpuBusy) : 0.0;
        double gw50 = gpuWait.Count > 0 ? SignalAnalyzer.Median(gpuWait) : 0.0;
        double gt50 = gpuTime.Count > 0 ? SignalAnalyzer.Median(gpuTime) : 0.0;

        string hint;
        if (cb50 <= 0.0 && gb50 <= 0.0) hint = string.Empty;
        else if (cb50 > gb50 * 1.15 && gw50 > 0.5) hint = "CPU-bound";
        else if (gb50 > cb50 * 1.15 && cw50 > 0.5) hint = "GPU-bound";
        else if (cw50 > 1.0 && gw50 > 1.0) hint = "Paced / Capped";
        else if (cb50 > gb50 * 1.15) hint = "CPU-bound";
        else if (gb50 > cb50 * 1.15) hint = "GPU-bound";
        else hint = "Balanced (CPU/GPU)";

        return new PresentMonSummaryDto
        {
            Frames = count,
            PresentP50Ms = Math.Round(p50, 3),
            PresentP95Ms = Math.Round(p95, 3),
            FpsP50 = p50 > 0.001 ? Math.Round(1000.0 / p50, 1) : 0.0,
            CpuBusyP50Ms = Math.Round(cb50, 3),
            CpuWaitP50Ms = Math.Round(cw50, 3),
            GpuBusyP50Ms = Math.Round(gb50, 3),
            GpuWaitP50Ms = Math.Round(gw50, 3),
            GpuTimeP50Ms = Math.Round(gt50, 3),
            BottleneckHint = hint
        };
    }

    public List<TimelineEvent> ReadEvents()
    {
        var list = new List<TimelineEvent>();
        string raw = ReadText("events.jsonl");
        if (string.IsNullOrWhiteSpace(raw)) return list;
        using var sr = new StringReader(raw);
        string line;
        while ((line = sr.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var r = doc.RootElement;
                string kind = Str(r, "Kind") ?? Str(r, "kind") ?? Str(r, "type") ?? "event";
                string src = Str(r, "Domain") ?? Str(r, "domain") ?? Str(r, "source") ?? string.Empty;
                string summary = Str(r, "summary") ?? Str(r, "detail") ?? Str(r, "message");
                if (string.IsNullOrEmpty(summary) && (r.TryGetProperty("Data", out var data) || r.TryGetProperty("data", out data)))
                    summary = SummarizeEventData(kind, data);
                if (string.IsNullOrEmpty(summary) && r.TryGetProperty("payload", out var payload))
                    summary = SummarizeEventData(kind, payload);

                list.Add(new TimelineEvent
                {
                    QpcTicks = Lng(r, "QpcTicks") ?? Lng(r, "qpc_ticks") ?? Lng(r, "qpc") ?? 0,
                    Frame = Int(r, "Frame") ?? Int(r, "frame") ?? 0,
                    TimeS = Dbl(r, "TimeSec") ?? Dbl(r, "time_s"),
                    Utc = Str(r, "Utc") ?? Str(r, "utc") ?? Str(r, "ts_utc") ?? string.Empty,
                    Kind = kind,
                    Source = src,
                    Summary = summary ?? string.Empty
                });
            }
            catch { }
        }
        return list;
    }

    public string FindSnapshotPath(string domain)
    {
        string d = (domain ?? string.Empty).Trim().ToLowerInvariant();
        string[] candidates = d switch
        {
            "configs" => new[] { "snapshots/configs.json", "snapshots/configs_changed.json", "configs.json", "configs_changed.json" },
            _ => new[] { $"snapshots/{d}.json", $"{d}.json" }
        };
        foreach (string c in candidates)
        {
            if (FileExists(c)) return c;
        }
        return null;
    }

    public JsonDocument ReadSnapshot(string domain)
    {
        string p = FindSnapshotPath(domain);
        return p != null ? ReadJson(p) : null;
    }

    /// <summary>
    /// Extracts a single file to a temp path if inside a zip (needed for duckdb.exe / xperf.exe).
    /// </summary>
    public string MaterializeFileToDisk(string relPath)
    {
        string norm = NormalizePath(relPath);
        if (!IsSafeRelPath(norm)) return null;
        if (!IsZip)
        {
            string full = Path.Combine(SourcePath, norm.Replace('/', Path.DirectorySeparatorChar));
            return File.Exists(full) ? full : null;
        }
        if (!_zipMap.TryGetValue(norm, out var entry)) return null;
        if (string.IsNullOrEmpty(_materializedTempDir))
        {
            string safeId = SanitizePathToken(CaptureId);
            if (safeId.Length > 48) safeId = safeId.Substring(0, 48);
            _materializedTempDir = Path.Combine(Path.GetTempPath(), "odt_telem_mat", $"{safeId}_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_materializedTempDir);
        }
        string fileName = SanitizePathToken(Path.GetFileName(norm));
        if (string.IsNullOrEmpty(fileName)) return null;
        string dest = Path.Combine(_materializedTempDir, fileName);
        bool isLargeTrace = norm.EndsWith(".etl", StringComparison.OrdinalIgnoreCase)
            || norm.EndsWith(".duckdb", StringComparison.OrdinalIgnoreCase);
        long maxBytes = isLargeTrace ? (4L * 1024L * 1024L * 1024L) : (256L * 1024L * 1024L);
        try
        {
            using var src = entry.Open();
            using var dst = File.Create(dest);
            byte[] buf = new byte[65536];
            long total = 0;
            int read;
            while ((read = src.Read(buf, 0, buf.Length)) > 0)
            {
                total += read;
                if (total > maxBytes)
                    throw new InvalidDataException($"Archive entry '{norm}' exceeds maximum safe materialized size ({maxBytes / (1024 * 1024)} MB).");
                dst.Write(buf, 0, read);
            }
        }
        catch
        {
            try { if (File.Exists(dest)) File.Delete(dest); } catch { }
            throw;
        }
        return dest;
    }

    public BundleSummary BuildSummary(double? windowStartS = null, double? windowEndS = null, List<FrameRow> preloadedFrames = null)
    {
        var summary = new BundleSummary { SchemaVersion = TelemetrySchema.CurrentVersion };
        summary.System.CaptureId = CaptureId;

        var frames = preloadedFrames ?? ReadFrames(windowStartS, windowEndS);
        bool hasFrames = frames.Count > 0;
        summary.SourceKind = FileExists("crash_raw.json") ? "crash"
            : (hasFrames ? (FileExists("trace.etl") || FileExists("capture.duckdb") ? "capture" : "replay") : "raw_logs");

        // 1. status.json (supports both v1 and v2 layouts + cpu_affinity key fix)
        var serverMods = new List<ModEntryDto>();
        using (var stDoc = ReadJson("status.json"))
        {
            if (stDoc != null) PopulateFromStatus(summary, stDoc.RootElement, serverMods);
        }

        // 2. Frames & universal signal analysis
        if (hasFrames)
        {
            summary.Frames = SignalAnalyzer.SummarizeFrames(frames, summary.System.FpsLimit);
            summary.StepTransitions = SignalAnalyzer.DetectStageStepChanges(frames);
            summary.PeriodicWaves = SignalAnalyzer.DetectPeriodicCadence(frames);
            summary.PeriodicSpikes = SignalAnalyzer.DetectPeriodicSpikeChains(frames);
            summary.TopSpikes = SignalAnalyzer.ExtractTopSpikes(frames);
            SignalAnalyzer.DownsampleChartSeries(frames, 700, out var ts, out var dt, out var up, out var pl);
            summary.ChartTimeS = ts;
            summary.ChartDtMs = dt;
            summary.ChartUpdateMs = up;
            summary.ChartPostlateMs = pl;
        }

        summary.SessionHeartbeat = ReadHeartbeat();
        summary.PresentMon = ReadPresentMonSummary();

        // 3. Snapshots (gracefully skipping missing ones)
        using (var modsDoc = ReadSnapshot("mods"))
            if (modsDoc != null) PopulateMods(summary, modsDoc.RootElement);
        using (var cfgDoc = ReadSnapshot("configs"))
            if (cfgDoc != null) PopulateConfigs(summary, cfgDoc.RootElement);
        using (var memDoc = ReadSnapshot("memory"))
            if (memDoc != null) PopulateMemory(summary, memDoc.RootElement);
        using (var mipDoc = ReadSnapshot("mipstreaming"))
            if (mipDoc != null) PopulateMipStreaming(summary, mipDoc.RootElement);
        using (var sceneDoc = ReadSnapshot("scene"))
            if (sceneDoc != null) PopulateScene(summary, sceneDoc.RootElement);
        using (var errDoc = ReadSnapshot("errors"))
            if (errDoc != null) PopulateErrors(summary, errDoc.RootElement);
        using (var hangDoc = ReadSnapshot("hangs"))
            if (hangDoc != null) PopulateHangs(summary, hangDoc.RootElement);
        using (var harmDoc = ReadSnapshot("harmony"))
            if (harmDoc != null) PopulateHarmony(summary, harmDoc.RootElement);
        using (var ilDoc = ReadSnapshot("il2cpp"))
            if (ilDoc != null) PopulateIl2Cpp(summary, ilDoc.RootElement);
        using (var raidsDoc = ReadSnapshot("session_raids"))
            if (raidsDoc != null) PopulateSessionRaids(summary, raidsDoc.RootElement);
        using (var botsDoc = ReadSnapshot("bots"))
            if (botsDoc != null) PopulateBots(summary, botsDoc.RootElement);
        using (var cullDoc = ReadSnapshot("culling"))
            if (cullDoc != null) IngestAnomalies(summary, cullDoc.RootElement, "culling", "visuals");
        using (var leaksDoc = ReadSnapshot("leaks"))
            if (leaksDoc != null) PopulateLeaks(summary, leaksDoc.RootElement);
        using (var gpuDoc = ReadSnapshot("gpuprobe"))
            if (gpuDoc != null) PopulateGpuProbe(summary, gpuDoc.RootElement);
        using (var efDoc = ReadSnapshot("enginefixes") ?? ReadSnapshot("ext_enginefixes"))
            if (efDoc != null) PopulateEngineFixesV5(summary, efDoc.RootElement);

        // 4. Raw-log fallback if no snapshots existed (user sent plain LogOutput.log / Player.log zip)
        if (summary.Mods.Count == 0)
            PopulateModsFromRawLogOutput(summary);

        // 5. Player-prev.log & crash_raw.json & local WER dumps
        PopulatePlayerPrevSummary(summary);
        if (FileExists("crash_raw.json"))
        {
            string rawCrash = ReadText("crash_raw.json");
            if (!string.IsNullOrWhiteSpace(rawCrash))
            {
                try { summary.Crash = JsonSerializer.Deserialize(rawCrash, TelemetryJsonContext.Default.CrashRawRecord); }
                catch { }
            }
        }

        DateTime? capUtc = DateTime.TryParse(summary.System.CapturedUtc, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedUtc)
            ? parsedUtc : null;
        summary.RecentLocalCrashDumps = HostPaths.FindRecentLocalWerDumps(capUtc);

        // 6. Merged timeline (events.jsonl + frame transitions)
        summary.Timeline = BuildMergedTimeline(frames, ReadEvents());

        // 7. Declarative KnownIssues + universal rules
        var catalog = KnownIssuesEngine.LoadEmbeddedCatalog();
        KnownIssuesEngine.EvaluateInto(summary, catalog, serverMods);

        return summary;
    }

    private static void PopulateFromStatus(BundleSummary s, JsonElement root, List<ModEntryDto> serverMods)
    {
        var st = Obj(root, "status") ?? root;
        var sys = Obj(root, "system");
        var mem = sys.HasValue ? Obj(sys.Value, "memory") : null;
        var aff = sys.HasValue ? Obj(sys.Value, "cpu_affinity") : null;
        var disp = sys.HasValue ? Obj(sys.Value, "display") : null;
        var gfx = sys.HasValue ? Obj(sys.Value, "eft_graphics") : null;
        var game = sys.HasValue ? Obj(sys.Value, "eft_game") : null;

        s.System.CapturedUtc = Str(root, "captured_at_utc") ?? Str(st, "captured_at_utc") ?? Str(st, "utc") ?? string.Empty;
        s.System.Map = Str(st, "map") ?? Str(st, "scene") ?? string.Empty;
        s.System.InRaid = Bool(st, "in_raid") ?? false;
        s.System.TelemetryVersion = Str(st, "version") ?? string.Empty;
        s.System.IsHeadless = (Bool(st, "is_headless") ?? false) || (sys.HasValue && (Bool(sys.Value, "is_headless") ?? false));

        if (sys.HasValue)
        {
            s.System.EftVersion = Str(sys.Value, "app_version") ?? string.Empty;
            s.System.UnityVersion = Str(sys.Value, "unity_version") ?? string.Empty;
            s.System.OsVersion = Str(sys.Value, "os") ?? string.Empty;
            s.System.WineProton = Str(sys.Value, "wine_proton") ?? string.Empty;
            s.System.Cpu = Str(sys.Value, "cpu") ?? string.Empty;
            s.System.CpuLogicalCores = Int(sys.Value, "cpu_cores") ?? 0;
            s.System.Gpu = Str(sys.Value, "gpu") ?? string.Empty;
            s.System.GpuVramMb = Int(sys.Value, "gpu_vram_mb") ?? 0;
            s.System.GpuApi = Str(sys.Value, "gpu_api") ?? string.Empty;
            s.System.SystemRamMb = Int(sys.Value, "system_ram_mb") ?? 0;
        }

        // Fix v1 cpu_affinity key mismatch: accept both v2/actual C# keys AND legacy alias keys
        if (aff.HasValue)
        {
            s.System.ProcessAffinityMask = Str(aff.Value, "process_mask_hex") ?? Str(aff.Value, "process_affinity_hex") ?? string.Empty;
            s.System.ActiveLogicalCores = Int(aff.Value, "active_logical_cores") ?? Int(aff.Value, "allowed_logical_cores") ?? s.System.CpuLogicalCores;
            int total = Int(aff.Value, "total_logical_cores") ?? Int(aff.Value, "system_logical_cores") ?? 0;
            if (total > 0) s.System.CpuLogicalCores = total;
            s.System.OnlyPhysicalCoresSetting = Bool(aff.Value, "eft_only_physical_cores_setting") ?? Bool(aff.Value, "only_physical_cores_setting");
        }

        if (gfx.HasValue)
        {
            int? w = Int(gfx.Value, "width"), h = Int(gfx.Value, "height");
            if (w.HasValue && h.HasValue && w.Value > 0 && h.Value > 0) s.System.DisplayResolution = $"{w}x{h}";
            if (Bool(gfx.Value, "disable_game_fps_limit") != true)
                s.System.FpsLimit = Int(gfx.Value, "game_framerate_limit") ?? Int(gfx.Value, "game_fps_limit") ?? Int(gfx.Value, "fps_limit");
        }
        if (string.IsNullOrEmpty(s.System.DisplayResolution) && disp.HasValue)
        {
            int? w = Int(disp.Value, "width"), h = Int(disp.Value, "height");
            if (w.HasValue && h.HasValue && w.Value > 0 && h.Value > 0) s.System.DisplayResolution = $"{w}x{h}";
        }

        if (game.HasValue)
        {
            s.System.AutoEmptyWorkingSet = Bool(game.Value, "auto_empty_working_set");
            s.System.OnlyPhysicalCoresSetting ??= Bool(game.Value, "only_physical_cores") ?? Bool(game.Value, "set_affinity_to_logical_cores");
        }

        if (mem.HasValue)
        {
            s.Memory.ProcessPrivateMb ??= Dbl(mem.Value, "process_private_mb");
            s.Memory.ProcessWorkingSetMb ??= Dbl(mem.Value, "process_working_set_mb");
            s.Memory.MonoUsedMb ??= Dbl(mem.Value, "mono_used_mb");
            s.Memory.CommitChargeMb ??= Dbl(mem.Value, "commit_charge_mb");
            s.Memory.CommitLimitMb ??= Dbl(mem.Value, "commit_limit_mb");
            s.Memory.DxgiLocalMb ??= Dbl(mem.Value, "dxgi_vram_usage_mb");
            s.Memory.DxgiBudgetMb ??= Dbl(mem.Value, "dxgi_vram_budget_mb");
            s.Memory.DxgiNonlocalMb ??= Dbl(mem.Value, "dxgi_vram_nonlocal_usage_mb");
            if (string.IsNullOrEmpty(s.Memory.GcMode))
                s.Memory.GcMode = Str(mem.Value, "gc_mode") ?? string.Empty;
        }

        var srv = Obj(root, "server_mods");
        if (srv.HasValue)
        {
            s.System.ServerModsCount = Int(srv.Value, "count");
            if (srv.Value.TryGetProperty("mods", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    serverMods.Add(new ModEntryDto
                    {
                        Guid = Str(item, "guid") ?? Str(item, "name") ?? string.Empty,
                        Name = Str(item, "name") ?? Str(item, "guid") ?? string.Empty,
                        Version = Str(item, "version") ?? string.Empty
                    });
                }
            }
        }

        if (root.TryGetProperty("session_delta", out var sdEl) && sdEl.ValueKind == JsonValueKind.Object)
        {
            try
            {
                s.SessionDelta = JsonSerializer.Deserialize(sdEl.GetRawText(), TelemetryJsonContext.Default.SessionDeltaSummary);
            }
            catch { }
        }
    }

    private static void PopulateMods(BundleSummary s, JsonElement root)
    {
        JsonElement arr;
        if ((root.TryGetProperty("mods", out arr) || root.TryGetProperty("plugins", out arr))
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in arr.EnumerateArray())
            {
                s.Mods.Add(new ModEntryDto
                {
                    Guid = Str(p, "guid") ?? string.Empty,
                    Name = Str(p, "name") ?? Str(p, "guid") ?? string.Empty,
                    Version = Str(p, "version") ?? string.Empty,
                    ProductVersion = Str(p, "product_version") ?? string.Empty,
                    AssemblyName = Str(p, "assembly_name") ?? string.Empty,
                    Enabled = Bool(p, "enabled") ?? true
                });
            }
            s.System.ClientModsCount = s.Mods.Count;
        }

        var seenHooks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddHook(string dllName, string ver)
        {
            if (string.IsNullOrWhiteSpace(dllName) || !seenHooks.Add(dllName)) return;
            s.System.NativeHooks.Add(!string.IsNullOrWhiteSpace(ver) ? $"{dllName} ({ver})" : dllName);
        }

        if (root.TryGetProperty("native_hooks", out var nh) && nh.ValueKind == JsonValueKind.Object)
        {
            if (nh.TryGetProperty("root_proxy_dlls", out var rpd) && rpd.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in rpd.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String) AddHook(item.GetString(), null);
                    else AddHook(Str(item, "name") ?? Str(item, "file"), Str(item, "product_version") ?? Str(item, "file_version") ?? Str(item, "product") ?? Str(item, "version"));
                }
            }
            if (nh.TryGetProperty("injected_overlays", out var ov) && ov.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in ov.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String) AddHook(item.GetString(), null);
                    else AddHook(Str(item, "name") ?? Str(item, "file"), Str(item, "product_version") ?? Str(item, "version"));
                }
            }
        }
        if (root.TryGetProperty("root_graphics_dlls", out var rgd) && rgd.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in rgd.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String) AddHook(item.GetString(), null);
                else AddHook(Str(item, "name") ?? Str(item, "file"), Str(item, "product_version") ?? Str(item, "file_version"));
            }
        }

        if (root.TryGetProperty("install_hygiene", out var hyObj) && hyObj.ValueKind == JsonValueKind.Object
            && hyObj.TryGetProperty("warnings", out var hyw) && hyw.ValueKind == JsonValueKind.Array)
        {
            int warnIdx = 0;
            foreach (var item in hyw.EnumerateArray())
            {
                string ws = item.ValueKind == JsonValueKind.String ? item.GetString() : item.ToString();
                if (string.IsNullOrWhiteSpace(ws)) continue;
                warnIdx++;
                bool isInteropShadow = ws.StartsWith("INTEROP_SHADOW_DLL", StringComparison.OrdinalIgnoreCase);
                string kind = ws.Split(':')[0];
                string detailToken = ws.Length > kind.Length + 1 ? ws.Substring(kind.Length + 1) : string.Empty;
                string suffix = new string(detailToken.Where(c => char.IsLetterOrDigit(c) || c == '_').Take(48).ToArray()).ToUpperInvariant();
                string id = string.IsNullOrEmpty(suffix)
                    ? $"INSTALL_HYGIENE_{kind}_{warnIdx}"
                    : $"INSTALL_HYGIENE_{kind}_{suffix}";
                s.Findings.Add(new Finding
                {
                    Id = id,
                    Severity = isInteropShadow ? FindingSeverity.Critical : FindingSeverity.Medium,
                    Category = isInteropShadow ? "conflict" : "hygiene",
                    Domain = "mods",
                    Title = isInteropShadow
                        ? $"Critical interop shadow DLL detected: {ws}"
                        : $"Install hygiene warning: {ws}",
                    Detail = isInteropShadow
                        ? "A managed DLL inside BepInEx/plugins has the same assembly name as an IL2CPP interop assembly in BepInEx/interop. On BepInXDX <= be.102 it shadows the interop DLL and breaks Fika.Core / other mods (Il2CppReferenceArray or InterfaceMarshaler COMException); on BepInXDX >= be.103 BepInXDX ignores the plugin copy and mods expecting managed APIs fail with MissingMethodException."
                        : ws,
                    Recommendation = isInteropShadow
                        ? "Delete the shadowed managed DLL (e.g. stale Newtonsoft.Json.dll) from BepInEx/plugins or update the mod to a System.Text.Json build."
                        : "Resolve duplicate DLLs or non-standard install path before troubleshooting mod conflicts."
                });
            }
        }
    }

    private static void PopulateConfigs(BundleSummary s, JsonElement root)
    {
        JsonElement arr;
        if (root.TryGetProperty("entries", out arr) || root.TryGetProperty("configs", out arr))
        {
            if (arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var c in arr.EnumerateArray())
                {
                    string val = ValStr(c, "value");
                    string defVal = ValStr(c, "default_value") ?? ValStr(c, "default");
                    bool isDef = Bool(c, "is_default") ?? string.Equals(val, defVal, StringComparison.Ordinal);
                    s.Configs.Add(new ConfigEntryDto
                    {
                        Guid = Str(c, "guid") ?? string.Empty,
                        PluginName = Str(c, "plugin_name") ?? Str(c, "guid") ?? string.Empty,
                        Section = Str(c, "section") ?? string.Empty,
                        Key = Str(c, "key") ?? string.Empty,
                        Value = val ?? string.Empty,
                        DefaultValue = defVal ?? string.Empty,
                        IsDefault = isDef
                    });
                }
            }
        }
    }

    private static void PopulateMemory(BundleSummary s, JsonElement root)
    {
        var mn = Obj(root, "managed_and_native");
        if (mn.HasValue)
        {
            s.Memory.ProcessPrivateMb = Dbl(mn.Value, "process_private_bytes_mb") ?? Dbl(mn.Value, "process_private_mb") ?? s.Memory.ProcessPrivateMb;
            s.Memory.ProcessWorkingSetMb = Dbl(mn.Value, "process_working_set_mb") ?? s.Memory.ProcessWorkingSetMb;
            s.Memory.MonoUsedMb = Dbl(mn.Value, "mono_used_mb") ?? s.Memory.MonoUsedMb;
            // Fix v1 report.py key mismatch: check nested dxgi_vram.nonlocal_usage_mb first!
            var dxgi = Obj(mn.Value, "dxgi_vram");
            if (dxgi.HasValue)
            {
                s.Memory.DxgiLocalMb = Dbl(dxgi.Value, "local_usage_mb") ?? Dbl(dxgi.Value, "usage_mb") ?? s.Memory.DxgiLocalMb;
                s.Memory.DxgiBudgetMb = Dbl(dxgi.Value, "local_budget_mb") ?? Dbl(dxgi.Value, "budget_mb") ?? s.Memory.DxgiBudgetMb;
                s.Memory.DxgiNonlocalMb = Dbl(dxgi.Value, "nonlocal_usage_mb") ?? s.Memory.DxgiNonlocalMb;
            }
            s.Memory.DxgiNonlocalMb ??= Dbl(mn.Value, "dxgi_nonlocal_usage_mb");
        }

        // Fix v1 report.py key mismatch: check gc.mode first!
        var gc = Obj(root, "gc");
        if (gc.HasValue)
            s.Memory.GcMode = Str(gc.Value, "mode") ?? Str(gc.Value, "current_mode") ?? Str(gc.Value, "gc_mode") ?? string.Empty;

        var ab = Obj(root, "asset_bundles");
        if (ab.HasValue)
            s.Memory.AssetBundlesLoaded = Int(ab.Value, "loaded_count") ?? Int(ab.Value, "count");

        var of = Obj(root, "objects_factory");
        if (of.HasValue)
        {
            s.Memory.ObjectsFactoryPoolsTotal = Int(of.Value, "total_pools");
            s.Memory.ObjectsFactoryStaleCrossRaid = Int(of.Value, "stale_cross_raid_total");
            s.Memory.ObjectsFactoryZombies = Int(of.Value, "zombie_total");
        }

        var ef = Obj(root, "enginefixes_health") ?? Obj(root, "enginefixes");
        if (ef.HasValue && Bool(ef.Value, "loaded") != false)
        {
            bool disAll = Bool(ef.Value, "disabled_all") ?? (Bool(ef.Value, "master_enabled") == false);
            string ver = Str(ef.Value, "version") ?? "?";
            int caves = Int(ef.Value, "active_cave_count") ?? Int(ef.Value, "active_caves") ?? Int(ef.Value, "caves_active") ?? 0;
            if (caves == 0 && ef.Value.TryGetProperty("active_caves", out var acArr) && acArr.ValueKind == JsonValueKind.Array)
                caves = acArr.GetArrayLength();
            int failed = Int(ef.Value, "failed_count") ?? Int(ef.Value, "failed_toggles_count") ?? 0;
            if (ef.Value.TryGetProperty("failed_toggles", out var ft) && ft.ValueKind == JsonValueKind.Array)
                failed = Math.Max(failed, ft.GetArrayLength());
            int? natActive = Int(ef.Value, "native_active");
            int? natTotal = Int(ef.Value, "native_total");
            s.System.EngineFixesDisabledAll = disAll;
            s.System.EngineFixesBanner = disAll
                ? $"v{ver} (**MASTER DISABLED / DISABLE-ALL**)"
                : (natActive.HasValue && natTotal.HasValue
                    ? $"v{ver} (native={natActive.Value}/{natTotal.Value}, caves={caves}, failed={failed})"
                    : $"v{ver} (caves={caves}, failed_toggles={failed})");
        }

        var physMem = Obj(root, "physics_simulation");
        if (physMem.HasValue)
            s.Memory.ActiveClothCount = Int(physMem.Value, "active_cloth_count") ?? s.Memory.ActiveClothCount;

        IngestAnomalies(s, root, "memory", "memory");
    }

    private static void PopulateIl2Cpp(BundleSummary s, JsonElement root)
    {
        var clr = Obj(root, "coreclr_gc");
        if (clr.HasValue)
            s.Memory.CoreClrHeapMb = Dbl(clr.Value, "total_memory_mb") ?? s.Memory.CoreClrHeapMb;

        var pool = Obj(root, "object_pool");
        if (pool.HasValue)
        {
            int? lc = Int(pool.Value, "live_cached_entries");
            int? ld = Int(pool.Value, "live_displaced_entries");
            if (lc.HasValue || ld.HasValue)
                s.Memory.Il2CppPoolLive = (lc ?? 0) + (ld ?? 0);
            if (ld.HasValue)
                s.Memory.Il2CppPoolDisplaced = ld.Value;
        }

        var ci = Obj(root, "class_injector");
        if (ci.HasValue)
        {
            int? inj = Int(ci.Value, "injected_types_count");
            if (inj.HasValue && inj.Value >= 0) s.Memory.ClassInjectorCount = inj.Value;
        }
    }

    private static void PopulateMipStreaming(BundleSummary s, JsonElement root)
    {
        var unity = Obj(root, "unity");
        if (unity.HasValue)
        {
            s.Memory.MipBudgetMb = Dbl(unity.Value, "budget_mb");
            s.Memory.MipUploadRate10s = Dbl(unity.Value, "upload_rate_10s_per_sec") ?? Dbl(unity.Value, "upload_rate_per_sec");
            s.Memory.MipUploadsTotal = ULng(unity.Value, "streaming_mipmap_upload_count");
        }
        var mem = Obj(root, "memory");
        if (mem.HasValue)
        {
            s.Memory.MipBudgetMb ??= Dbl(mem.Value, "budget_mb");
            s.Memory.MipDesiredMb = Dbl(mem.Value, "desired_texture_mb") ?? Dbl(mem.Value, "desired_mb");
            s.Memory.MipCurrentMb = Dbl(mem.Value, "current_texture_mb") ?? Dbl(mem.Value, "current_mb");
            s.Memory.MipDormantNonstreamMb = Dbl(mem.Value, "dormant_nonstream_mb");
            s.Memory.MipUploadRate10s ??= Dbl(mem.Value, "upload_rate_10s_per_sec") ?? Dbl(mem.Value, "upload_rate_per_sec");
            s.Memory.MipUploadsTotal ??= ULng(mem.Value, "upload_count") ?? ULng(mem.Value, "streaming_mipmap_upload_count");
        }
        IngestAnomalies(s, root, "mipstreaming", "visuals");
    }

    private static void PopulateScene(BundleSummary s, JsonElement root)
    {
        var rts = Obj(root, "render_textures");
        if (rts.HasValue && (rts.Value.TryGetProperty("duplicate_groups", out var dupArr) || rts.Value.TryGetProperty("duplicate_render_textures", out dupArr)) && dupArr.ValueKind == JsonValueKind.Array)
            s.Memory.DuplicateRtGroups = dupArr.GetArrayLength();

        var phys = Obj(root, "physics_simulation");
        if (phys.HasValue)
            s.Memory.ActiveClothCount = Int(phys.Value, "active_cloth_count");

        IngestAnomalies(s, root, "scene", "visuals");
    }

    private static void PopulateBots(BundleSummary s, JsonElement root)
    {
        IngestAnomalies(s, root, "bots", "bots");
    }

    private static void PopulateLeaks(BundleSummary s, JsonElement root)
    {
        IngestAnomalies(s, root, "leaks", "memory");
        var lastScan = Obj(root, "last_scan");
        if (lastScan.HasValue)
            IngestAnomalies(s, lastScan.Value, "leaks", "memory");
    }

    private static void PopulateGpuProbe(BundleSummary s, JsonElement root)
    {
        try
        {
            JsonElement target = Obj(root, "last_result") ?? root;
            if (target.ValueKind != JsonValueKind.Object) return;
            var dto = JsonSerializer.Deserialize(target.GetRawText(), TelemetryJsonContext.Default.GpuProbeResultDto);
            if (dto != null && (dto.FramesSampled > 0 || dto.Passes.Count > 0 || dto.ManagedBufferCallers.Count > 0))
                s.GpuProbe = dto;
        }
        catch { }
    }

    private static void PopulateErrors(BundleSummary s, JsonElement root)
    {
        s.TotalErrors = Lng(root, "total_errors") ?? 0;
        if (!root.TryGetProperty("errors", out var arr) || arr.ValueKind != JsonValueKind.Array) return;

        long real = 0, noise = 0;
        foreach (var e in arr.EnumerateArray())
        {
            long cnt = Lng(e, "count") ?? 1;
            string src = Str(e, "source") ?? string.Empty;
            string msg = Str(e, "message") ?? Str(e, "sample_message") ?? Str(e, "type_or_prefix") ?? string.Empty;
            string stack = Str(e, "sample_stack") ?? string.Empty;
            bool isNoise = Bool(e, "is_noise") ?? DiagHeuristics.IsBenignErrorNoise(src, msg);
            bool killsCoro = Bool(e, "kills_coroutine") ?? DiagHeuristics.IsCoroutineKillStack(stack, out string coroMethod);
            if (killsCoro) coroMethod = Str(e, "coroutine_method") ?? (DiagHeuristics.IsCoroutineKillStack(stack, out var cm) ? cm : "SetupCoroutine.InvokeMoveNext");
            else coroMethod = string.Empty;

            if (isNoise) noise += cnt; else real += cnt;

            var item = new ErrorSummaryItemDto
            {
                Count = cnt,
                Source = src,
                AttributedAssembly = Str(e, "attributed_assembly") ?? "UnityEngine (native)",
                TopFrame = Str(e, "top_mod_frame") ?? string.Empty,
                KillsCoroutine = killsCoro,
                CoroutineMethod = coroMethod,
                IsNoise = isNoise,
                FirstFrame = Int(e, "first_frame") ?? 0,
                LastFrame = Int(e, "last_frame") ?? 0,
                Message = msg,
                SampleStack = stack
            };

            if (e.TryGetProperty("throwing_frame_patchers", out var tp) && tp.ValueKind == JsonValueKind.Array)
                foreach (var x in tp.EnumerateArray()) if (x.ValueKind == JsonValueKind.String) item.ThrowingPatchers.Add(x.GetString());
            if (e.TryGetProperty("ancestor_dmd_patchers", out var ad) && ad.ValueKind == JsonValueKind.Array)
            {
                foreach (var x in ad.EnumerateArray())
                {
                    var dto = new AncestorDmdDto { Method = Str(x, "method") ?? string.Empty, Depth = Int(x, "depth") ?? 0 };
                    if (x.TryGetProperty("owners", out var ow) && ow.ValueKind == JsonValueKind.Array)
                        foreach (var o in ow.EnumerateArray()) if (o.ValueKind == JsonValueKind.String) dto.Owners.Add(o.GetString());
                    item.AncestorDmds.Add(dto);
                }
            }
            s.TopErrors.Add(item);
        }

        if (s.TotalErrors == 0) s.TotalErrors = real + noise;
        s.RealErrors = real;
        s.NoiseErrors = noise;
        s.TopErrors.Sort((a, b) =>
        {
            int c1 = b.KillsCoroutine.CompareTo(a.KillsCoroutine);
            if (c1 != 0) return c1;
            int c2 = a.IsNoise.CompareTo(b.IsNoise);
            if (c2 != 0) return c2;
            return b.Count.CompareTo(a.Count);
        });
    }

    private static void PopulateHangs(BundleSummary s, JsonElement root)
    {
        long freezes = Lng(root, "total_freezes") ?? Lng(root, "freezes_count") ?? Lng(root, "hangs_count") ?? 0;
        long loadStalls = 0;
        long gpHitches = 0;
        long loadHitches = 0;
        if (root.TryGetProperty("events", out var evArr) && evArr.ValueKind == JsonValueKind.Array)
        {
            long gpFreezes = 0;
            foreach (var ev in evArr.EnumerateArray())
            {
                string kind = (Str(ev, "kind") ?? string.Empty).ToLowerInvariant();
                string ctx = Str(ev, "context") ?? string.Empty;
                string screen = Str(ev, "screen_type") ?? string.Empty;
                bool nonGameplay = DiagHeuristics.IsNonGameplayHangContext(ctx, screen);
                if (kind == "freeze" || kind == "hang")
                {
                    if (nonGameplay) loadStalls++;
                    else gpFreezes++;
                }
                else if (kind == "hitch")
                {
                    if (nonGameplay) loadHitches++;
                    else gpHitches++;
                }
            }
            if (gpFreezes + loadStalls > 0) freezes = gpFreezes;
        }
        s.GameplayFreezes = freezes;
        s.LoadingStalls = loadStalls;
        s.GameplayHitches = gpHitches;
        s.LoadingHitches = loadHitches;
        s.SampledHitches = Lng(root, "total_hitches") ?? Lng(root, "hitches_sampled") ?? Lng(root, "hitches_count") ?? 0;
        s.LowFpsBursts = Lng(root, "total_bursts") ?? Lng(root, "low_fps_bursts") ?? 0;

        var mcs = Obj(root, "mod_cpu_summary");
        if (mcs.HasValue && mcs.Value.TryGetProperty("by_plugin", out var bp) && bp.ValueKind == JsonValueKind.Array)
        {
            foreach (var p in bp.EnumerateArray())
            {
                s.ModCpuSummary.Add(new ModCpuAttributionDto
                {
                    Guid = Str(p, "guid") ?? string.Empty,
                    Name = Str(p, "name") ?? Str(p, "guid") ?? string.Empty,
                    MainInclusivePct = Dbl(p, "main_inclusive_pct") ?? 0.0,
                    MainSelfPct = Dbl(p, "main_self_pct") ?? 0.0,
                    WorkerInclusivePct = Dbl(p, "worker_inclusive_pct") ?? 0.0
                });
            }
        }
    }

    private static void PopulateHarmony(BundleSummary s, JsonElement root)
    {
        // Build friendly Mod Name resolver from summary.Mods + any mod_name/method metadata in collisions.
        var ownerMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var modTokens = new List<(string Key, string Name)>();
        foreach (var m in s.Mods)
        {
            string display = !string.IsNullOrWhiteSpace(m.Name) ? m.Name : m.Guid;
            if (string.IsNullOrWhiteSpace(display)) continue;
            if (!string.IsNullOrWhiteSpace(m.Guid)) ownerMap[m.Guid] = display;
            if (!string.IsNullOrWhiteSpace(m.AssemblyName)) ownerMap[m.AssemblyName] = display;
            string compactName = new string(display.Where(char.IsLetterOrDigit).ToArray());
            if (compactName.Length >= 4) modTokens.Add((compactName, display));
            if (!string.IsNullOrWhiteSpace(m.AssemblyName))
            {
                string compactAsm = new string(m.AssemblyName.Where(char.IsLetterOrDigit).ToArray());
                if (compactAsm.Length >= 4 && !string.Equals(compactAsm, compactName, StringComparison.OrdinalIgnoreCase))
                    modTokens.Add((compactAsm, display));
            }
        }

        string ResolveOwner(string rawOwner, string patchMethod = null)
        {
            if (string.IsNullOrWhiteSpace(rawOwner)) return string.Empty;
            if (ownerMap.TryGetValue(rawOwner, out string exact)) return exact;

            // Prefix match on GUID (e.g. "com.odt.enginefixes.mipstreaming.active" -> "EngineFixes")
            foreach (var m in s.Mods)
            {
                if (!string.IsNullOrWhiteSpace(m.Guid) && m.Guid.Length >= 6 &&
                    rawOwner.StartsWith(m.Guid + ".", StringComparison.OrdinalIgnoreCase))
                    return !string.IsNullOrWhiteSpace(m.Name) ? m.Name : m.Guid;
            }

            // Try matching declaring namespace from patch method (e.g. "HollywoodFX.Patches.PlayerOnDeadPostfixPatch.Patch")
            if (!string.IsNullOrWhiteSpace(patchMethod))
            {
                int firstDot = patchMethod.IndexOf('.');
                string rootNs = firstDot > 0 ? patchMethod.Substring(0, firstDot) : patchMethod;
                if (ownerMap.TryGetValue(rootNs, out string nsExact)) return nsExact;
                string compactNs = new string(rootNs.Where(char.IsLetterOrDigit).ToArray());
                if (compactNs.Length >= 4)
                {
                    foreach (var (key, name) in modTokens)
                    {
                        if (key.Equals(compactNs, StringComparison.OrdinalIgnoreCase)
                            || key.EndsWith(compactNs, StringComparison.OrdinalIgnoreCase)
                            || compactNs.EndsWith(key, StringComparison.OrdinalIgnoreCase))
                            return name;
                    }
                }
            }
            return rawOwner;
        }

        var subMap = new Dictionary<string, (HashSet<string> Mods, int Methods, int Colls, int TypeOverlaps, HashSet<string> Apis)>(StringComparer.OrdinalIgnoreCase);
        var typeOwners = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        void Touch(string sub, string owner, bool isMethod, bool isColl)
        {
            if (!subMap.TryGetValue(sub, out var rec))
                rec = (new HashSet<string>(StringComparer.OrdinalIgnoreCase), 0, 0, 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(owner)) rec.Mods.Add(owner);
            if (isMethod) rec.Methods++;
            if (isColl) rec.Colls++;
            subMap[sub] = rec;
        }

        // Preserve api_touches per subsystem from precomputed subsystem_suspects (and fallback if all_targets absent)
        var precomputedApis = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var precomputedSubs = new List<SubsystemSuspectsDto>();
        if (root.TryGetProperty("subsystem_suspects", out var subArr) && subArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in subArr.EnumerateArray())
            {
                string subName = Str(item, "subsystem") ?? "Other";
                var dto = new SubsystemSuspectsDto
                {
                    Subsystem = subName,
                    PatchedMethodCount = Int(item, "patched_method_count") ?? 0,
                    SameMethodCollisions = Int(item, "same_method_collisions") ?? 0,
                    SameTypeOverlaps = Int(item, "same_type_overlaps") ?? 0
                };
                if (item.TryGetProperty("mods", out var ma) && ma.ValueKind == JsonValueKind.Array)
                    foreach (var m in ma.EnumerateArray()) if (m.ValueKind == JsonValueKind.String) dto.Mods.Add(ResolveOwner(m.GetString()));
                if (item.TryGetProperty("api_touches", out var aa) && aa.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in aa.EnumerateArray())
                    {
                        if (a.ValueKind != JsonValueKind.String) continue;
                        string api = a.GetString();
                        dto.ApiTouches.Add(api);
                        if (!precomputedApis.TryGetValue(subName, out var list)) { list = new List<string>(); precomputedApis[subName] = list; }
                        if (!list.Contains(api)) list.Add(api);
                    }
                }
                dto.Mods = dto.Mods.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
                precomputedSubs.Add(dto);
            }
        }

        // Collisions (both v1 and v2): resolve raw Harmony owner IDs to friendly Mod Names using patch method metadata + mods.json
        var colDtos = new List<HarmonyCollisionSummaryDto>();
        if (root.TryGetProperty("collisions", out var colArr) && colArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in colArr.EnumerateArray())
            {
                string tgt = Str(c, "target") ?? string.Empty;
                SplitTarget(tgt, out string decl, out string meth);
                string sub = DiagHeuristics.ClassifyHarmonySubsystem(decl, meth);
                var dto = new HarmonyCollisionSummaryDto { Kind = "same_method", Target = tgt, Subsystem = sub };

                var perCollisionOwnerToMod = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string pListKey in new[] { "prefixes", "postfixes", "transpilers", "finalizers", "il_manipulators" })
                {
                    if (!c.TryGetProperty(pListKey, out var parr) || parr.ValueKind != JsonValueKind.Array) continue;
                    foreach (var pItem in parr.EnumerateArray())
                    {
                        string rawOw = Str(pItem, "owner");
                        if (string.IsNullOrWhiteSpace(rawOw)) continue;
                        string explicitMod = Str(pItem, "mod_name");
                        string resolved = !string.IsNullOrWhiteSpace(explicitMod)
                            ? explicitMod
                            : ResolveOwner(rawOw, Str(pItem, "method"));
                        perCollisionOwnerToMod[rawOw] = resolved;
                        if (!ownerMap.ContainsKey(rawOw) && !string.Equals(resolved, rawOw, StringComparison.OrdinalIgnoreCase))
                            ownerMap[rawOw] = resolved;
                    }
                }

                var friendlySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (c.TryGetProperty("owners", out var oa) && oa.ValueKind == JsonValueKind.Array)
                {
                    foreach (var o in oa.EnumerateArray())
                    {
                        if (o.ValueKind != JsonValueKind.String) continue;
                        string ow = o.GetString();
                        string friendly = perCollisionOwnerToMod.TryGetValue(ow, out string mHit) ? mHit : ResolveOwner(ow);
                        if (!string.IsNullOrWhiteSpace(friendly) && friendlySet.Add(friendly))
                        {
                            dto.Owners.Add(friendly);
                            Touch(sub, friendly, false, false);
                        }
                    }
                }
                Touch(sub, null, true, true);
                if (c.TryGetProperty("risk_flags", out var rf) && rf.ValueKind == JsonValueKind.Array)
                    foreach (var f in rf.EnumerateArray()) if (f.ValueKind == JsonValueKind.String) dto.RiskFlags.Add(f.GetString());
                colDtos.Add(dto);
            }
        }
        colDtos.Sort((a, b) =>
        {
            int r = b.RiskFlags.Count.CompareTo(a.RiskFlags.Count);
            if (r != 0) return r;
            return b.Owners.Count.CompareTo(a.Owners.Count);
        });
        s.HarmonyCollisions.AddRange(colDtos);

        // SPT 5.0 IL2CPP patch health (ModulePatch.Missing, SharedBodyGuard, [InlinedInto])
        if (root.TryGetProperty("module_patch_missing", out var mpm) && mpm.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in mpm.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    string v = item.GetString();
                    if (!string.IsNullOrWhiteSpace(v)) s.ModulePatchMissing.Add(v);
                }
            }
        }
        if (root.TryGetProperty("shared_body_guards", out var sbg) && sbg.ValueKind == JsonValueKind.Array)
        {
            s.SharedBodyGuardActiveCount = sbg.GetArrayLength();
            int skipped = 0;
            foreach (var g in sbg.EnumerateArray())
                skipped += Int(g, "skipped_foreign_calls") ?? 0;
            s.SharedBodyGuardSkippedCalls = skipped;
        }
        s.InlinedPatchedTargetsCount = Int(root, "inline_suspects_count") ?? s.InlinedPatchedTargetsCount;

        // v2 all_targets map -> re-classifies with latest DiagHeuristics (slashing "Other" even on older zips!)
        bool hasAllTargets = false;
        if (root.TryGetProperty("all_targets", out var at) && at.ValueKind == JsonValueKind.Object)
        {
            hasAllTargets = true;
            foreach (var prop in at.EnumerateObject())
            {
                SplitTarget(prop.Name, out string decl, out string meth);
                string sub = DiagHeuristics.ClassifyHarmonySubsystem(decl, meth);
                if (!typeOwners.TryGetValue(decl, out var set)) { set = new HashSet<string>(StringComparer.OrdinalIgnoreCase); typeOwners[decl] = set; }
                var distinctOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (prop.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (var o in prop.Value.EnumerateArray())
                    {
                        if (o.ValueKind != JsonValueKind.String) continue;
                        string friendly = ResolveOwner(o.GetString());
                        if (string.IsNullOrWhiteSpace(friendly)) continue;
                        set.Add(friendly);
                        distinctOwners.Add(friendly);
                        Touch(sub, friendly, false, false);
                    }
                }
                if (distinctOwners.Count == 1) Touch(sub, null, true, false);
            }

            foreach (var kv in typeOwners.Where(x => x.Value.Count >= 2 && !string.IsNullOrEmpty(x.Key))
                .OrderByDescending(x => x.Value.Count))
            {
                string sub = DiagHeuristics.ClassifyHarmonySubsystem(kv.Key, string.Empty);
                if (subMap.TryGetValue(sub, out var rec)) { rec.TypeOverlaps++; subMap[sub] = rec; }
                s.HarmonyCollisions.Add(new HarmonyCollisionSummaryDto
                {
                    Kind = "same_type",
                    Target = kv.Key,
                    Subsystem = sub,
                    Owners = kv.Value.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList()
                });
            }
        }

        if (hasAllTargets && subMap.Count > 0)
        {
            foreach (var kv in subMap
                .OrderBy(x => string.Equals(x.Key, "Other", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenByDescending(x => x.Value.Colls * 10 + x.Value.TypeOverlaps * 3 + x.Value.Mods.Count))
            {
                var apis = precomputedApis.TryGetValue(kv.Key, out var apiList) ? apiList : kv.Value.Apis.ToList();
                s.SubsystemSuspects.Add(new SubsystemSuspectsDto
                {
                    Subsystem = kv.Key,
                    Mods = kv.Value.Mods.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
                    PatchedMethodCount = kv.Value.Methods,
                    SameMethodCollisions = kv.Value.Colls,
                    SameTypeOverlaps = kv.Value.TypeOverlaps,
                    ApiTouches = apis
                });
            }
        }
        else if (precomputedSubs.Count > 0)
        {
            s.SubsystemSuspects.AddRange(precomputedSubs
                .OrderBy(x => string.Equals(x.Subsystem, "Other", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenByDescending(x => x.SameMethodCollisions * 10 + x.SameTypeOverlaps * 3 + x.Mods.Count));
        }
        else if (subMap.Count > 0)
        {
            foreach (var kv in subMap
                .OrderBy(x => string.Equals(x.Key, "Other", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenByDescending(x => x.Value.Colls * 10 + x.Value.TypeOverlaps * 3 + x.Value.Mods.Count))
            {
                s.SubsystemSuspects.Add(new SubsystemSuspectsDto
                {
                    Subsystem = kv.Key,
                    Mods = kv.Value.Mods.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
                    PatchedMethodCount = kv.Value.Methods,
                    SameMethodCollisions = kv.Value.Colls,
                    SameTypeOverlaps = kv.Value.TypeOverlaps,
                    ApiTouches = kv.Value.Apis.ToList()
                });
            }
        }
    }

    private static void PopulateSessionRaids(BundleSummary s, JsonElement root)
    {
        if (!root.TryGetProperty("raids", out var arr) || arr.ValueKind != JsonValueKind.Array) return;
        foreach (var r in arr.EnumerateArray())
        {
            s.SessionRaids.Add(new RaidLedgerRowDto
            {
                RaidIndex = Int(r, "raid_index") ?? Int(r, "index") ?? (s.SessionRaids.Count + 1),
                Map = Str(r, "map") ?? string.Empty,
                DurationSec = Dbl(r, "duration_sec"),
                LoadSec = Dbl(r, "load_sec"),
                UnloadSec = Dbl(r, "exfil_unload_sec") ?? Dbl(r, "unload_sec"),
                EndPrivateMb = Dbl(r, "end_private_mb") ?? Dbl(r, "end_process_private_mb"),
                EndMonoMb = Dbl(r, "end_mono_heap_mb") ?? Dbl(r, "end_mono_mb") ?? Dbl(r, "end_mono_used_mb"),
                EndNonstreamTexMb = Dbl(r, "end_non_streaming_mb") ?? Dbl(r, "end_nonstream_tex_mb"),
                EndBundles = Int(r, "end_bundle_count") ?? Int(r, "end_bundles"),
                EndPools = Int(r, "end_pools_count"),
                EndDontDestroyPools = Int(r, "end_dont_destroy_pools_count"),
                EndDxgiLocalMb = Dbl(r, "end_dxgi_local_mb"),
                EndDxgiNonlocalMb = Dbl(r, "end_dxgi_nonlocal_mb"),
                MipUploadsDelta = ULng(r, "mip_uploads_delta")
            });
        }
    }

    private static void PopulateEngineFixesV5(BundleSummary s, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return;
        string ver = Str(root, "version") ?? "?";
        bool disAll = Bool(root, "master_enabled") == false || Bool(root, "disabled_all") == true;
        var nat = Obj(root, "native");
        var counts = nat.HasValue ? Obj(nat.Value, "counts") : null;
        var sysObj = Obj(root, "systems");

        int? active = counts.HasValue ? Int(counts.Value, "active") : null;
        int? total = counts.HasValue ? Int(counts.Value, "total") : null;
        int caves = counts.HasValue ? (Int(counts.Value, "caves") ?? 0) : 0;
        int failed = (counts.HasValue ? (Int(counts.Value, "failed") ?? 0) : 0)
            + (sysObj.HasValue ? (Int(sysObj.Value, "faulted") ?? 0) : 0);

        s.System.EngineFixesDisabledAll = disAll;
        s.System.EngineFixesBanner = disAll
            ? $"v{ver} (**MASTER DISABLED = OFF**)"
            : (active.HasValue && total.HasValue
                ? $"v{ver} (native={active.Value}/{total.Value}, caves={caves}, failed={failed})"
                : $"v{ver} (caves={caves}, failed={failed})");
    }

    private void PopulateModsFromRawLogOutput(BundleSummary s)
    {
        string log = ReadText("logs/LogOutput.log") ?? ReadText("LogOutput.log");
        if (string.IsNullOrWhiteSpace(log)) return;
        var rx = new Regex(@"\[Info\s*:\s*BepIn(?:Ex|XDX)\]\s*Loading\s*\[(.+?)\s+([0-9][^\]]*)\]", RegexOptions.Compiled);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in rx.Matches(log))
        {
            string name = m.Groups[1].Value.Trim();
            string ver = m.Groups[2].Value.Trim();
            if (seen.Add(name))
                s.Mods.Add(new ModEntryDto { Guid = name, Name = name, Version = ver });
        }
        s.System.ClientModsCount = s.Mods.Count;
    }

    private void PopulatePlayerPrevSummary(BundleSummary s)
    {
        string raw = ReadText("logs/Player-prev.log") ?? ReadText("Player-prev.log");
        if (string.IsNullOrWhiteSpace(raw)) return;
        var notes = new List<string>();
        bool hasIl2CppCrash = raw.IndexOf("il2cpp_", StringComparison.OrdinalIgnoreCase) >= 0
            && (raw.IndexOf("ERROR: SymGetSymFromAddr64", StringComparison.OrdinalIgnoreCase) >= 0
                || raw.IndexOf("Stack Trace of Crashed Thread", StringComparison.OrdinalIgnoreCase) >= 0
                || raw.IndexOf("========== OUTPUTTING STACK TRACE ==================", StringComparison.OrdinalIgnoreCase) >= 0
                || Regex.IsMatch(raw, @"0x[0-9A-Fa-f]{8,16}\s+\(GameAssembly(?:\.dll)?\)\s+il2cpp_", RegexOptions.IgnoreCase));
        bool crash = raw.IndexOf("Crash!!!", StringComparison.OrdinalIgnoreCase) >= 0
            || raw.IndexOf("Access Violation", StringComparison.OrdinalIgnoreCase) >= 0
            || raw.IndexOf("mono_add_process_object", StringComparison.OrdinalIgnoreCase) >= 0
            || raw.IndexOf("Got a SIGSEGV", StringComparison.OrdinalIgnoreCase) >= 0
            || hasIl2CppCrash
            || (raw.IndexOf("GameAssembly.dll", StringComparison.OrdinalIgnoreCase) >= 0
                && raw.IndexOf("ERROR: SymGetSymFromAddr64", StringComparison.OrdinalIgnoreCase) >= 0);
        if (crash)
        {
            notes.Add("CRASH MARKER detected in `Player-prev.log`!");
            s.Findings.Add(new Finding
            {
                Id = "PREVIOUS_SESSION_CRASHED",
                Severity = FindingSeverity.High,
                Category = "crash",
                Domain = "logs",
                Title = "Previous EFT session crashed (Crash!!! / Access Violation in Player-prev.log)",
                Detail = "logs/Player-prev.log contains native crash markers from the prior game launch.",
                Recommendation = "Run 'telem logs <cap> --file Player-prev --grep \"Crash|Violation|il2cpp_|mono_\"' or check local CrashDumps."
            });
        }
        int unloads = Regex.Matches(raw, @"Unloading \d+ Unused Serialized files").Count;
        if (unloads > 0) notes.Add($"Prior session recorded {unloads} Unity asset unload transition(s).");
        if (raw.IndexOf("EngineFixes", StringComparison.OrdinalIgnoreCase) >= 0) notes.Add("EngineFixes referenced in prior session.");
        if (notes.Count > 0) s.PreviousSessionNote = string.Join(" ", notes);
    }

    private static List<TimelineEvent> BuildMergedTimeline(List<FrameRow> frames, List<TimelineEvent> rawEvents)
    {
        var all = new List<TimelineEvent>(rawEvents);
        if (frames != null && frames.Count > 1)
        {
            long originQpc = frames[0].QpcTicks;
            double originTime = frames[0].TimeS;
            double qpcFreq = 10_000_000.0;
            if (frames[frames.Count - 1].TimeS > originTime + 0.5 && frames[frames.Count - 1].QpcTicks > originQpc)
                qpcFreq = (frames[frames.Count - 1].QpcTicks - originQpc) / (frames[frames.Count - 1].TimeS - originTime);

            for (int i = 0; i < all.Count; i++)
            {
                if (!all[i].TimeS.HasValue && all[i].QpcTicks > 0 && originQpc > 0)
                    all[i].TimeS = Math.Round(originTime + (all[i].QpcTicks - originQpc) / qpcFreq, 2);
            }

            int prevBots = frames[0].BotsAlive, prevRags = frames[0].RagdollsActive, prevPhys = frames[0].PhysicsSimActive;
            for (int i = 1; i < frames.Count; i++)
            {
                var r = frames[i];
                if (r.BotsAlive != prevBots)
                {
                    all.Add(new TimelineEvent { QpcTicks = r.QpcTicks, Frame = r.Frame, TimeS = Math.Round(r.TimeS, 2), Kind = "state", Source = "frames", Summary = $"bots_alive {prevBots} -> {r.BotsAlive}" });
                    prevBots = r.BotsAlive;
                }
                if (r.RagdollsActive != prevRags)
                {
                    all.Add(new TimelineEvent { QpcTicks = r.QpcTicks, Frame = r.Frame, TimeS = Math.Round(r.TimeS, 2), Kind = "state", Source = "frames", Summary = $"ragdolls_active {prevRags} -> {r.RagdollsActive}" });
                    prevRags = r.RagdollsActive;
                }
                if (r.PhysicsSimActive >= 0 && prevPhys >= 0 && r.PhysicsSimActive != prevPhys)
                {
                    all.Add(new TimelineEvent { QpcTicks = r.QpcTicks, Frame = r.Frame, TimeS = Math.Round(r.TimeS, 2), Kind = "state", Source = "frames", Summary = $"physics_sim_active {prevPhys} -> {r.PhysicsSimActive} (bodies={r.PhysicsBodies})" });
                    prevPhys = r.PhysicsSimActive;
                }
                if (r.GcGen0Delta > 0)
                    all.Add(new TimelineEvent { QpcTicks = r.QpcTicks, Frame = r.Frame, TimeS = Math.Round(r.TimeS, 2), Kind = "gc", Source = "frames", Summary = $"GC Gen0 +{r.GcGen0Delta} (dt={r.DtMs:F1}ms)" });
                else if (r.DtMs >= 50.0)
                    all.Add(new TimelineEvent { QpcTicks = r.QpcTicks, Frame = r.Frame, TimeS = Math.Round(r.TimeS, 2), Kind = "spike", Source = "frames", Summary = $"Frame spike dt={r.DtMs:F1}ms (U={r.StageUpdateMs:F1} Pre={r.StagePrelateMs:F1} Post={r.StagePostlateMs:F1})" });
            }
        }

        all.Sort((a, b) =>
        {
            if (a.TimeS.HasValue && b.TimeS.HasValue) return a.TimeS.Value.CompareTo(b.TimeS.Value);
            return a.Frame.CompareTo(b.Frame);
        });
        return all;
    }

    private static void IngestAnomalies(BundleSummary s, JsonElement root, string domain, string category)
    {
        if (root.TryGetProperty("findings", out var farr) && farr.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in farr.EnumerateArray())
            {
                s.Findings.Add(new Finding
                {
                    Id = Str(f, "id") ?? $"{domain.ToUpperInvariant()}_FINDING",
                    Severity = Str(f, "severity") ?? FindingSeverity.Medium,
                    Category = Str(f, "category") ?? category,
                    Domain = domain,
                    Title = Str(f, "title") ?? Str(f, "id") ?? domain,
                    Detail = Str(f, "detail") ?? string.Empty,
                    Recommendation = Str(f, "recommendation") ?? string.Empty
                });
            }
        }

        if (root.TryGetProperty("anomalies", out var aarr) && aarr.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in aarr.EnumerateArray())
            {
                if (a.ValueKind != JsonValueKind.String) continue;
                string code = a.GetString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(code)) continue;
                int colon = code.IndexOf(':');
                string id = colon > 0 ? code.Substring(0, colon).Trim() : code;
                string sev = code.Contains("ZOMBIE") || code.Contains("COROUTINE") || code.Contains("UNION_CRASH") || code.Contains("DEAD")
                    ? FindingSeverity.High : FindingSeverity.Medium;
                s.Findings.Add(new Finding
                {
                    Id = id,
                    Severity = sev,
                    Category = category,
                    Domain = domain,
                    Title = $"{domain} anomaly: {code}",
                    Detail = $"Emitted by {domain} snapshot."
                });
            }
        }
    }

    private static string SummarizeEventData(string kind, JsonElement data)
    {
        if (data.ValueKind == JsonValueKind.String) return data.GetString();
        if (data.ValueKind != JsonValueKind.Object) return data.ToString();
        var parts = new List<string>();
        foreach (var p in data.EnumerateObject().Take(6))
            parts.Add($"{p.Name}={p.Value}");
        return string.Join(", ", parts);
    }

    private static void SplitTarget(string target, out string decl, out string method)
    {
        decl = target ?? string.Empty;
        method = string.Empty;
        int paren = decl.IndexOf('(');
        if (paren > 0) decl = decl.Substring(0, paren);
        int dot = decl.LastIndexOf('.');
        if (dot > 0)
        {
            method = decl.Substring(dot + 1);
            decl = decl.Substring(0, dot);
        }
    }

    private static string DetectZipRootPrefix(ZipArchive zip)
    {
        string firstDir = null;
        foreach (var e in zip.Entries)
        {
            if (string.IsNullOrEmpty(e.Name)) continue;
            string n = NormalizePath(e.FullName);
            if (n.StartsWith("__MACOSX/", StringComparison.OrdinalIgnoreCase)) continue;
            int slash = n.IndexOf('/');
            if (slash < 0) return string.Empty;
            string top = n.Substring(0, slash + 1);
            if (firstDir == null) firstDir = top;
            else if (!firstDir.Equals(top, StringComparison.OrdinalIgnoreCase)) return string.Empty;
        }
        return firstDir ?? string.Empty;
    }

    private static string NormalizePath(string p) => (p ?? string.Empty).Replace('\\', '/').TrimStart('/');

    private static bool IsSafeRelPath(string norm)
    {
        if (string.IsNullOrWhiteSpace(norm)) return false;
        if (norm.IndexOf(':') >= 0) return false;
        foreach (string seg in norm.Split('/'))
        {
            if (seg == "..") return false;
        }
        return true;
    }

    private static string SanitizePathToken(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "cap";
        var sb = new StringBuilder(raw.Length);
        foreach (char ch in raw)
        {
            if (char.IsLetterOrDigit(ch) || ch == '_' || ch == '-' || ch == '.') sb.Append(ch);
            else sb.Append('_');
        }
        string clean = sb.ToString().Trim('.');
        return string.IsNullOrEmpty(clean) || clean == ".." ? "cap" : clean;
    }

    private static string ReadBoundedUtf8(Stream s, long maxBytes)
    {
        using var ms = new MemoryStream();
        byte[] buf = new byte[65536];
        long total = 0;
        int n;
        while ((n = s.Read(buf, 0, buf.Length)) > 0)
        {
            long allow = Math.Min(n, maxBytes - total);
            if (allow > 0) { ms.Write(buf, 0, (int)allow); total += allow; }
            if (total >= maxBytes) break;
        }
        byte[] bytes = ms.ToArray();
        int offset = (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) ? 3 : 0;
        return Encoding.UTF8.GetString(bytes, offset, bytes.Length - offset);
    }

    private static JsonElement? Obj(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Object ? v : null;
    private static string Str(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static string ValStr(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind != JsonValueKind.Null ? v.ToString() : null;
    private static bool? Bool(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False) ? v.GetBoolean() : null;
    private static int? Int(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int x) ? x : null;
    private static long? Lng(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out long x) ? x : null;
    private static ulong? ULng(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetUInt64(out ulong x) ? x : null;
    private static double? Dbl(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double x) && !double.IsNaN(x) && !double.IsInfinity(x) ? x : null;

    private static string GetS(string[] p, int i) => i >= 0 && i < p.Length ? p[i].Trim() : string.Empty;
    private static int GetI(string[] p, int i, int def) => i >= 0 && i < p.Length && int.TryParse(p[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : def;
    private static long GetL(string[] p, int i, long def) => i >= 0 && i < p.Length && long.TryParse(p[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v : def;
    private static ulong GetUL(string[] p, int i, ulong def) => i >= 0 && i < p.Length && ulong.TryParse(p[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong v) ? v : def;
    private static double GetD(string[] p, int i, double def) => i >= 0 && i < p.Length && double.TryParse(p[i].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) ? v : def;

    public void Dispose()
    {
        _zip?.Dispose();
        if (!string.IsNullOrEmpty(_materializedTempDir))
        {
            try
            {
                if (Directory.Exists(_materializedTempDir))
                    Directory.Delete(_materializedTempDir, recursive: true);
            }
            catch { }
            _materializedTempDir = null;
        }
    }
}

internal static class CaptureStore
{
    private static readonly Regex LatestRx = new(@"^latest(?:~(\d+))?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex MapInNameRx = new(@"^\d{8}-\d{6}_([^_]+)", RegexOptions.Compiled);

    public static List<CaptureInventoryItem> ListCaptures(string capturesDir = null, int limit = 20)
    {
        string dir = string.IsNullOrWhiteSpace(capturesDir) ? HostPaths.ResolveCapturesDir() : capturesDir;
        var items = new List<CaptureInventoryItem>();
        if (!Directory.Exists(dir)) return items;

        foreach (string d in Directory.GetDirectories(dir))
        {
            string name = Path.GetFileName(d);
            if (name.StartsWith("_", StringComparison.Ordinal)) continue;
            bool valid = File.Exists(Path.Combine(d, "frames.csv")) || File.Exists(Path.Combine(d, "status.json")) || File.Exists(Path.Combine(d, "crash_raw.json"));
            if (!valid) continue;
            var di = new DirectoryInfo(d);
            long bytes = 0;
            try { bytes = di.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); } catch { }
            items.Add(new CaptureInventoryItem
            {
                Name = name,
                FullPath = d,
                Kind = "dir",
                Map = GuessMap(name),
                SizeMb = Math.Round(bytes / (1024.0 * 1024.0), 2),
                HasDb = File.Exists(Path.Combine(d, "capture.duckdb")),
                HasEtw = File.Exists(Path.Combine(d, "trace.etl")) || File.Exists(Path.Combine(d, "etw_samples.csv")),
                HasPresentMon = File.Exists(Path.Combine(d, "presentmon.csv")) || File.Exists(Path.Combine(d, "presentmon_norm.csv")),
                ModifiedUtc = di.LastWriteTimeUtc
            });
        }

        foreach (string z in Directory.GetFiles(dir, "*.zip"))
        {
            var fi = new FileInfo(z);
            string stem = Path.GetFileNameWithoutExtension(z);
            items.Add(new CaptureInventoryItem
            {
                Name = fi.Name,
                FullPath = z,
                Kind = "zip",
                Map = GuessMap(stem),
                SizeMb = Math.Round(fi.Length / (1024.0 * 1024.0), 2),
                ModifiedUtc = fi.LastWriteTimeUtc
            });
        }

        return items
            .OrderByDescending(i => i.ModifiedUtc)
            .ThenByDescending(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .Take(limit)
            .ToList();
    }

    public static string ResolveTargetPath(string arg, string capturesDir = null)
    {
        if (string.IsNullOrWhiteSpace(arg))
            throw new ArgumentException("Capture target path is required.");

        string dir = string.IsNullOrWhiteSpace(capturesDir) ? HostPaths.ResolveCapturesDir() : capturesDir;
        var m = LatestRx.Match(arg.Trim());
        if (m.Success)
        {
            int back = m.Groups[1].Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            // Deduplicate dir + zip sharing the same stem (preferring dir when both exist)
            var all = ListCaptures(dir, 500);
            var dedup = new List<CaptureInventoryItem>();
            var seenStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in all.OrderByDescending(x => x.ModifiedUtc).ThenBy(x => x.Kind == "dir" ? 0 : 1))
            {
                string stem = item.Kind == "zip" ? Path.GetFileNameWithoutExtension(item.Name) : item.Name;
                if (seenStems.Add(stem)) dedup.Add(item);
            }
            if (back >= dedup.Count)
                throw new FileNotFoundException($"Requested '{arg}' but only {dedup.Count} capture(s) exist in '{dir}'.");
            return dedup[back].FullPath;
        }

        if (Directory.Exists(arg) || File.Exists(arg))
            return Path.GetFullPath(arg);

        // Bare capture name fallback inside captures_dir (dir or .zip)
        string candDir = Path.Combine(dir, arg);
        if (Directory.Exists(candDir) || File.Exists(candDir)) return candDir;
        string candZip = Path.Combine(dir, arg.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? arg : arg + ".zip");
        if (File.Exists(candZip)) return candZip;

        return Path.GetFullPath(arg);
    }

    private static string GuessMap(string name)
    {
        var m = MapInNameRx.Match(name ?? string.Empty);
        return m.Success ? m.Groups[1].Value : "-";
    }
}
