using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using OdtTelemetry.Host.Store;
using OdtTelemetry.Shared.Analysis;
using OdtTelemetry.Shared.Contracts;

namespace OdtTelemetry.Host.Forensics;

/// <summary>
/// Unified comparison engine (`telem diff <A> <B>` / `compare`) combining performance deltas,
/// covariate-matched draw-call stratification, GPU clock-drift checks, and structured diffs across
/// memory/bundles/pools, scene/cameras/RTs, mipstreaming, configs, errors, bots, hangs, and harmony.
/// </summary>
internal static class DiffEngine
{
    public static string RenderMarkdownDiff(
        CaptureHandle capA,
        CaptureHandle capB,
        HashSet<string> onlyDomains = null,
        string guidFilter = null,
        int topN = 15)
    {
        bool Want(string d) => onlyDomains == null || onlyDomains.Count == 0 || onlyDomains.Contains(d);

        var framesA = capA.ReadFrames();
        var framesB = capB.ReadFrames();
        var sumA = capA.BuildSummary(preloadedFrames: framesA);
        var sumB = capB.BuildSummary(preloadedFrames: framesB);

        var sb = new StringBuilder(4096);
        sb.Append("# ODT-Telemetry Diff: `").Append(capA.CaptureId).Append("` -> `").Append(capB.CaptureId).Append("`\n\n");

        // 1. Performance & Covariate-Matched Diff
        if (Want("perf") && (framesA.Count > 0 || framesB.Count > 0 || sumA.PresentMon != null || sumB.PresentMon != null))
        {
            sb.Append("## Performance & Stage Comparison\n\n");
            sb.Append("| Metric | A (`").Append(capA.CaptureId).Append("`) | B (`").Append(capB.CaptureId).Append("`) | Delta (B - A) |\n");
            sb.Append("|---|---:|---:|---:|\n");
            if (framesA.Count > 0 || framesB.Count > 0)
            {
                AppendRow(sb, "FPS p50", sumA.Frames.FpsP50, sumB.Frames.FpsP50, "F1");
                AppendRow(sb, "dt p50 (ms)", sumA.Frames.P50DtMs, sumB.Frames.P50DtMs, "F3");
                AppendRow(sb, "dt p95 (ms)", sumA.Frames.P95DtMs, sumB.Frames.P95DtMs, "F3");
                AppendRow(sb, "dt p99 (ms)", sumA.Frames.P99DtMs, sumB.Frames.P99DtMs, "F3");
                AppendRow(sb, "dt max (ms)", sumA.Frames.MaxDtMs, sumB.Frames.MaxDtMs, "F2");
                AppendOptRow(sb, "Main Thread p50 (ms)", sumA.Frames.MainThreadP50Ms, sumB.Frames.MainThreadP50Ms, "F3");
                AppendOptRow(sb, "Render Thread p50 (ms)", sumA.Frames.RenderThreadP50Ms, sumB.Frames.RenderThreadP50Ms, "F3");
                AppendOptRow(sb, "Stage Update (ms)", sumA.Frames.StageUpdateMeanMs, sumB.Frames.StageUpdateMeanMs, "F3");
                AppendOptRow(sb, "Stage PreLate (ms)", sumA.Frames.StagePrelateMeanMs, sumB.Frames.StagePrelateMeanMs, "F3");
                AppendOptRow(sb, "Stage PostLate (ms)", sumA.Frames.StagePostlateMeanMs, sumB.Frames.StagePostlateMeanMs, "F3");
                AppendOptRow(sb, "Stage PresentWait (ms)", sumA.Frames.StagePresentWaitMeanMs, sumB.Frames.StagePresentWaitMeanMs, "F3");
                if (sumA.Frames.DrawCallsMean.HasValue || sumB.Frames.DrawCallsMean.HasValue)
                    AppendOptRow(sb, "Draw Calls (mean)", sumA.Frames.DrawCallsMean, sumB.Frames.DrawCallsMean, "F1");
                else if (sumA.Frames.SetpassMean.HasValue || sumB.Frames.SetpassMean.HasValue)
                    AppendOptRow(sb, "SetPass (mean)", sumA.Frames.SetpassMean, sumB.Frames.SetpassMean, "F1");
                AppendOptRow(sb, "Shadow Casters (mean)", sumA.Frames.ShadowCastersMean, sumB.Frames.ShadowCastersMean, "F1");
                AppendOptRow(sb, "Bots Alive (mean)", sumA.Frames.BotsAliveMean, sumB.Frames.BotsAliveMean, "F1");
                if (sumA.Frames.BotsVisibleMean.HasValue || sumB.Frames.BotsVisibleMean.HasValue)
                    AppendOptRow(sb, "Bots Visible (mean)", sumA.Frames.BotsVisibleMean, sumB.Frames.BotsVisibleMean, "F1");
                AppendOptRow(sb, "GPU Util (%)", sumA.Frames.GpuUtilMeanPct, sumB.Frames.GpuUtilMeanPct, "F1");
                AppendOptRow(sb, "GPU Clock median (MHz)", sumA.Frames.GpuClockMedianMhz, sumB.Frames.GpuClockMedianMhz, "F0");
            }
            if (sumA.PresentMon != null || sumB.PresentMon != null)
            {
                AppendOptRow(sb, "PresentMon Present p50 (ms)", sumA.PresentMon?.PresentP50Ms, sumB.PresentMon?.PresentP50Ms, "F3");
                AppendOptRow(sb, "PresentMon Present p95 (ms)", sumA.PresentMon?.PresentP95Ms, sumB.PresentMon?.PresentP95Ms, "F3");
                AppendOptRow(sb, "PresentMon CPUBusy p50 (ms)", sumA.PresentMon?.CpuBusyP50Ms, sumB.PresentMon?.CpuBusyP50Ms, "F3");
                AppendOptRow(sb, "PresentMon CPUWait p50 (ms)", sumA.PresentMon?.CpuWaitP50Ms, sumB.PresentMon?.CpuWaitP50Ms, "F3");
                AppendOptRow(sb, "PresentMon GPUBusy p50 (ms)", sumA.PresentMon?.GpuBusyP50Ms, sumB.PresentMon?.GpuBusyP50Ms, "F3");
                AppendOptRow(sb, "PresentMon GPUWait p50 (ms)", sumA.PresentMon?.GpuWaitP50Ms, sumB.PresentMon?.GpuWaitP50Ms, "F3");
                AppendOptRow(sb, "PresentMon GPUTime p50 (ms)", sumA.PresentMon?.GpuTimeP50Ms, sumB.PresentMon?.GpuTimeP50Ms, "F3");
            }

            if (sumA.PresentMon != null || sumB.PresentMon != null)
            {
                string hintA = !string.IsNullOrEmpty(sumA.PresentMon?.BottleneckHint) ? sumA.PresentMon.BottleneckHint : "-";
                string hintB = !string.IsNullOrEmpty(sumB.PresentMon?.BottleneckHint) ? sumB.PresentMon.BottleneckHint : "-";
                sb.Append("\n- **PresentMon Bottleneck**: A=`").Append(hintA).Append("` | B=`").Append(hintB).Append("`\n");
            }

            if (sumA.Frames.GpuClockMedianMhz.HasValue && sumB.Frames.GpuClockMedianMhz.HasValue
                && DiagHeuristics.IsGpuClockDrift(sumA.Frames.GpuClockMedianMhz.Value, sumB.Frames.GpuClockMedianMhz.Value, out double dClk))
            {
                sb.Append("\n> **[WARN] GPU_CLOCK_DRIFT**: Median GPU clock shifted by `")
                    .Append(dClk.ToString("+0;-0")).Append(" MHz` between A and B; raw GPU timing deltas may reflect boost clock differences.\n");
            }

            var cov = SignalAnalyzer.CompareCovariateMatched(framesA, framesB);
            if (cov.Count > 0)
            {
                bool isSetpass = cov[0].BucketLabel.StartsWith("SetPass", StringComparison.OrdinalIgnoreCase);
                sb.Append(isSetpass
                    ? "\n### SetPass-Matched Comparison (Unscoped, Single-Camera)\n\n"
                    : "\n### Draw-Call-Matched Comparison (Unscoped, Single-Camera)\n\n");
                sb.Append(isSetpass
                    ? "| SetPass Bucket | A n | A p50 ms | B n | B p50 ms | Delta ms | B/A Ratio |\n"
                    : "| Draw-Call Bucket | A n | A p50 ms | B n | B p50 ms | Delta ms | B/A Ratio |\n");
                sb.Append("|---|---:|---:|---:|---:|---:|---:|\n");
                foreach (var b in cov)
                {
                    sb.Append("| ").Append(b.BucketLabel).Append(" | ").Append(b.CountA).Append(" | ")
                        .Append(b.P50DtA.ToString("F3")).Append(" | ").Append(b.CountB).Append(" | ")
                        .Append(b.P50DtB.ToString("F3")).Append(" | ").Append(b.DeltaP50Ms.ToString("+0.000;-0.000"))
                        .Append(" | ").Append(b.Ratio.ToString("F3")).Append("x |\n");
                }
            }
            sb.Append('\n');
        }

        // 2. Memory, Bundles & Pools Diff
        if (Want("memory"))
        {
            sb.Append("## Memory, AssetBundles & ObjectsFactory Pools\n\n");
            sb.Append("| Metric | A | B | Delta |\n|---|---:|---:|---:|\n");
            AppendOptRow(sb, "Process Private (MB)", sumA.Memory.ProcessPrivateMb, sumB.Memory.ProcessPrivateMb, "F1");
            AppendOptRow(sb, "Boehm/Mono Used (MB)", sumA.Memory.MonoUsedMb, sumB.Memory.MonoUsedMb, "F1");
            if (sumA.Memory.CoreClrHeapMb.HasValue || sumB.Memory.CoreClrHeapMb.HasValue)
                AppendOptRow(sb, "CoreCLR Heap (MB)", sumA.Memory.CoreClrHeapMb, sumB.Memory.CoreClrHeapMb, "F1");
            if (sumA.Memory.Il2CppPoolLive.HasValue || sumB.Memory.Il2CppPoolLive.HasValue)
                AppendOptRow(sb, "Il2CppObjectPool Live", sumA.Memory.Il2CppPoolLive, sumB.Memory.Il2CppPoolLive, "F0");
            AppendOptRow(sb, "DXGI Local VRAM (MB)", sumA.Memory.DxgiLocalMb, sumB.Memory.DxgiLocalMb, "F1");
            AppendOptRow(sb, "DXGI Non-Local VRAM (MB)", sumA.Memory.DxgiNonlocalMb, sumB.Memory.DxgiNonlocalMb, "F1");
            AppendOptRow(sb, "AssetBundles Loaded", sumA.Memory.AssetBundlesLoaded, sumB.Memory.AssetBundlesLoaded, "F0");
            AppendOptRow(sb, "ObjectsFactory Pools", sumA.Memory.ObjectsFactoryPoolsTotal, sumB.Memory.ObjectsFactoryPoolsTotal, "F0");
            AppendOptRow(sb, "Stale Cross-Raid Pools", sumA.Memory.ObjectsFactoryStaleCrossRaid, sumB.Memory.ObjectsFactoryStaleCrossRaid, "F0");
            if (sumA.System.EngineFixesBanner != sumB.System.EngineFixesBanner)
                sb.Append("\n- **EngineFixes banner**: A=`").Append(sumA.System.EngineFixesBanner).Append("` vs B=`").Append(sumB.System.EngineFixesBanner).Append("`\n");

            DiffBundlePrefixes(sb, capA, capB, topN);
            sb.Append('\n');
        }

        // 3. MipStreaming Diff
        if (Want("mipstreaming") && (sumA.Memory.MipBudgetMb.HasValue || sumB.Memory.MipBudgetMb.HasValue))
        {
            sb.Append("## MipStreaming\n\n");
            sb.Append("| Metric | A | B | Delta |\n|---|---:|---:|---:|\n");
            AppendOptRow(sb, "Budget (MB)", sumA.Memory.MipBudgetMb, sumB.Memory.MipBudgetMb, "F1");
            AppendOptRow(sb, "Desired (MB)", sumA.Memory.MipDesiredMb, sumB.Memory.MipDesiredMb, "F1");
            AppendOptRow(sb, "Current (MB)", sumA.Memory.MipCurrentMb, sumB.Memory.MipCurrentMb, "F1");
            AppendOptRow(sb, "Dormant NonStream (MB)", sumA.Memory.MipDormantNonstreamMb, sumB.Memory.MipDormantNonstreamMb, "F1");
            AppendOptRow(sb, "Upload Rate 10s (/s)", sumA.Memory.MipUploadRate10s, sumB.Memory.MipUploadRate10s, "F1");
            if (sumA.Memory.MipUploadsTotal.HasValue || sumB.Memory.MipUploadsTotal.HasValue)
                AppendOptRow(sb, "Cumulative Uploads", (double?)sumA.Memory.MipUploadsTotal, (double?)sumB.Memory.MipUploadsTotal, "F0");
            sb.Append('\n');
        }

        // 4. Scene (Cameras & RenderTextures) Diff
        if (Want("scene"))
            DiffScene(sb, capA, capB, topN);

        // 5. Configs Diff
        if (Want("configs"))
            DiffConfigs(sb, sumA.Configs, sumB.Configs, guidFilter, topN * 3);

        // 6. Errors Diff
        if (Want("errors"))
            DiffErrors(sb, sumA.TopErrors, sumB.TopErrors, topN);

        // 7. Hangs / Mod CPU Diff
        if (Want("hangs") && (sumA.GameplayFreezes + sumA.LoadingStalls + sumA.SampledHitches + sumB.GameplayFreezes + sumB.LoadingStalls + sumB.SampledHitches > 0))
        {
            sb.Append("## Freeze & Hitch Watchdog\n\n");
            static string FmtHitches(BundleSummary x) =>
                (x.GameplayHitches + x.LoadingHitches > 0)
                    ? (x.LoadingHitches > 0 ? $"{x.GameplayHitches} gameplay hitch(es) ({x.LoadingHitches} load/menu)" : $"{x.GameplayHitches} gameplay hitch(es)")
                    : $"{x.SampledHitches} hitch(es)";
            sb.Append($"- **A**: {sumA.GameplayFreezes} gameplay freeze(s), {sumA.LoadingStalls} load/menu stall(s), {FmtHitches(sumA)}, {sumA.LowFpsBursts} burst(s)\n");
            sb.Append($"- **B**: {sumB.GameplayFreezes} gameplay freeze(s), {sumB.LoadingStalls} load/menu stall(s), {FmtHitches(sumB)}, {sumB.LowFpsBursts} burst(s)\n\n");
        }

        // 8. Harmony Diff
        if (Want("harmony"))
            DiffHarmony(sb, sumA.HarmonyCollisions, sumB.HarmonyCollisions, topN);

        return sb.ToString();
    }

    private static void DiffBundlePrefixes(StringBuilder sb, CaptureHandle capA, CaptureHandle capB, int topN)
    {
        using var docA = capA.ReadSnapshot("memory");
        using var docB = capB.ReadSnapshot("memory");
        var mapA = ReadPrefixCounts(docA);
        var mapB = ReadPrefixCounts(docB);
        var keys = mapA.Keys.Union(mapB.Keys, StringComparer.OrdinalIgnoreCase).ToList();
        var deltas = keys
            .Select(k => (Key: k, A: mapA.GetValueOrDefault(k), B: mapB.GetValueOrDefault(k), D: mapB.GetValueOrDefault(k) - mapA.GetValueOrDefault(k)))
            .Where(x => x.D != 0)
            .OrderByDescending(x => Math.Abs(x.D))
            .Take(topN)
            .ToList();
        if (deltas.Count == 0) return;

        sb.Append("\n### Top AssetBundle Prefix Deltas\n\n| Prefix | A | B | Delta |\n|---|---:|---:|---:|\n");
        foreach (var d in deltas)
            sb.Append("| `").Append(d.Key).Append("` | ").Append(d.A).Append(" | ").Append(d.B).Append(" | ").Append(d.D.ToString("+0;-0")).Append(" |\n");
    }

    private static Dictionary<string, int> ReadPrefixCounts(JsonDocument doc)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (doc == null) return map;
        if (doc.RootElement.TryGetProperty("asset_bundles", out var ab)
            && ab.TryGetProperty("top_prefixes", out var arr)
            && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (item.TryGetProperty("prefix", out var p) && item.TryGetProperty("count", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out int cnt))
                    map[p.GetString() ?? "(unnamed)"] = cnt;
            }
        }
        return map;
    }

    private static void DiffScene(StringBuilder sb, CaptureHandle capA, CaptureHandle capB, int topN)
    {
        using var docA = capA.ReadSnapshot("scene");
        using var docB = capB.ReadSnapshot("scene");
        if (docA == null && docB == null) return;

        var camsA = ExtractCamNames(docA);
        var camsB = ExtractCamNames(docB);
        var addedCams = camsB.Except(camsA, StringComparer.OrdinalIgnoreCase).ToList();
        var removedCams = camsA.Except(camsB, StringComparer.OrdinalIgnoreCase).ToList();

        var (rtCntA, rtMbA) = ExtractRtTotals(docA);
        var (rtCntB, rtMbB) = ExtractRtTotals(docB);
        if (addedCams.Count == 0 && removedCams.Count == 0 && rtCntA == rtCntB && Math.Abs(rtMbB - rtMbA) < 1.0)
            return;

        sb.Append("## Scene, Cameras & RenderTextures\n\n");
        sb.Append($"- **RenderTextures**: A=`{rtCntA}` ({rtMbA:F1} MB) -> B=`{rtCntB}` ({rtMbB:F1} MB), delta `{(rtCntB - rtCntA):+0;-0;0}` ({(rtMbB - rtMbA):+0.0;-0.0;0.0} MB)\n");
        if (addedCams.Count > 0) sb.Append("- **Added cameras in B**: ").Append(string.Join(", ", addedCams.Take(topN))).Append('\n');
        if (removedCams.Count > 0) sb.Append("- **Removed cameras in B**: ").Append(string.Join(", ", removedCams.Take(topN))).Append('\n');
        sb.Append('\n');
    }

    private static HashSet<string> ExtractCamNames(JsonDocument doc)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (doc == null) return set;
        if (doc.RootElement.TryGetProperty("cameras", out var arr) && arr.ValueKind == JsonValueKind.Array)
            foreach (var c in arr.EnumerateArray())
                if (c.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                    set.Add(n.GetString());
        return set;
    }

    private static (int Count, double TotalMb) ExtractRtTotals(JsonDocument doc)
    {
        if (doc == null) return (0, 0.0);
        if (doc.RootElement.TryGetProperty("render_textures", out var rts) && rts.ValueKind == JsonValueKind.Object)
        {
            int c = rts.TryGetProperty("total_count", out var tc) && tc.ValueKind == JsonValueKind.Number && tc.TryGetInt32(out int ci) ? ci
                : (rts.TryGetProperty("count", out var c2) && c2.ValueKind == JsonValueKind.Number && c2.TryGetInt32(out int ci2) ? ci2 : 0);
            double mb = rts.TryGetProperty("total_mb", out var tm) && tm.ValueKind == JsonValueKind.Number && tm.TryGetDouble(out double md) ? md
                : (rts.TryGetProperty("total_estimated_mb", out var tm2) && tm2.ValueKind == JsonValueKind.Number && tm2.TryGetDouble(out double md2) ? md2 : 0.0);
            return (c, mb);
        }
        return (0, 0.0);
    }

    private static void DiffConfigs(StringBuilder sb, List<ConfigEntryDto> a, List<ConfigEntryDto> b, string guidFilter, int limit)
    {
        string KeyOf(ConfigEntryDto c) => $"{c.Guid}|{c.Section}|{c.Key}";
        var mapA = new Dictionary<string, ConfigEntryDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in a) mapA[KeyOf(c)] = c;
        var mapB = new Dictionary<string, ConfigEntryDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in b) mapB[KeyOf(c)] = c;

        // Avoid false diffs when comparing a v1 changed-only snapshot against a v2 full snapshot
        bool aChangedOnly = a.Count > 0 && !a.Any(c => c.IsDefault);
        bool bChangedOnly = b.Count > 0 && !b.Any(c => c.IsDefault);

        var allKeys = mapA.Keys.Union(mapB.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(k => k, StringComparer.OrdinalIgnoreCase);

        var diffs = new List<(string Guid, string Sec, string Key, string ValA, string ValB)>();
        foreach (string k in allKeys)
        {
            mapA.TryGetValue(k, out var ca);
            mapB.TryGetValue(k, out var cb);
            if (ca == null && cb != null && cb.IsDefault && aChangedOnly) continue;
            if (cb == null && ca != null && ca.IsDefault && bChangedOnly) continue;

            string guid = cb?.Guid ?? ca?.Guid ?? string.Empty;
            if (!string.IsNullOrEmpty(guidFilter) && guid.IndexOf(guidFilter, StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            string va = ca?.Value ?? "(default/absent)";
            string vb = cb?.Value ?? "(default/absent)";
            if (!string.Equals(va, vb, StringComparison.Ordinal))
                diffs.Add((guid, cb?.Section ?? ca?.Section ?? "", cb?.Key ?? ca?.Key ?? "", va, vb));
        }

        sb.Append("## Config Differences (").Append(diffs.Count).Append(")\n\n");
        if (diffs.Count == 0)
        {
            sb.Append("- Configs are identical.\n\n");
            return;
        }
        sb.Append("| GUID | Section | Key | A | B |\n|---|---|---|---|---|\n");
        foreach (var d in diffs.Take(limit))
            sb.Append("| `").Append(EscMd(d.Guid)).Append("` | ").Append(EscMd(d.Sec)).Append(" | `").Append(EscMd(d.Key))
                .Append("` | `").Append(EscMd(d.ValA)).Append("` | `").Append(EscMd(d.ValB)).Append("` |\n");
        sb.Append('\n');
    }

    private static void DiffErrors(StringBuilder sb, List<ErrorSummaryItemDto> a, List<ErrorSummaryItemDto> b, int topN)
    {
        string Sig(ErrorSummaryItemDto e) => $"{e.AttributedAssembly}|{e.Message}";
        var mapA = a.Where(e => !e.IsNoise).GroupBy(Sig).ToDictionary(g => g.Key, g => g.Sum(x => x.Count));
        var mapB = b.Where(e => !e.IsNoise).GroupBy(Sig).ToDictionary(g => g.Key, g => g.Sum(x => x.Count));
        long noiseA = a.Where(e => e.IsNoise).Sum(e => e.Count);
        long noiseB = b.Where(e => e.IsNoise).Sum(e => e.Count);

        var rows = mapA.Keys.Union(mapB.Keys)
            .Select(k => (Key: k, A: mapA.GetValueOrDefault(k), B: mapB.GetValueOrDefault(k), D: mapB.GetValueOrDefault(k) - mapA.GetValueOrDefault(k)))
            .Where(x => x.D != 0)
            .OrderByDescending(x => Math.Abs(x.D))
            .Take(topN)
            .ToList();

        sb.Append("## Real Error Deltas (benign noise: A=").Append(noiseA).Append(", B=").Append(noiseB).Append(")\n\n");
        if (rows.Count == 0)
        {
            sb.Append("- No non-noise error differences.\n\n");
            return;
        }
        sb.Append("| A | B | Delta | Error |\n|---:|---:|---:|---|\n");
        foreach (var r in rows)
            sb.Append("| ").Append(r.A).Append(" | ").Append(r.B).Append(" | ").Append(r.D.ToString("+0;-0")).Append(" | ").Append(EscMd(r.Key)).Append(" |\n");
        sb.Append('\n');
    }

    private static void DiffHarmony(StringBuilder sb, List<HarmonyCollisionSummaryDto> a, List<HarmonyCollisionSummaryDto> b, int topN)
    {
        var setA = new HashSet<string>(a.Select(x => $"{x.Kind}:{x.Target}=[{string.Join(",", x.Owners)}]"));
        var setB = new HashSet<string>(b.Select(x => $"{x.Kind}:{x.Target}=[{string.Join(",", x.Owners)}]"));
        var added = setB.Except(setA).Take(topN).ToList();
        var removed = setA.Except(setB).Take(topN).ToList();
        if (added.Count == 0 && removed.Count == 0) return;

        sb.Append("## Harmony Overlap Differences\n\n");
        foreach (var x in added) sb.Append("- **Added in B**: `").Append(x).Append("`\n");
        foreach (var x in removed) sb.Append("- **Removed in B**: `").Append(x).Append("`\n");
        sb.Append('\n');
    }

    private static void AppendRow(StringBuilder sb, string label, double a, double b, string fmt)
    {
        double d = b - a;
        sb.Append("| ").Append(label).Append(" | ").Append(a.ToString(fmt)).Append(" | ").Append(b.ToString(fmt))
            .Append(" | ").Append(d >= 0 ? "+" : "").Append(d.ToString(fmt)).Append(" |\n");
    }

    private static void AppendOptRow(StringBuilder sb, string label, double? a, double? b, string fmt)
    {
        if (!a.HasValue && !b.HasValue) return;
        string sa = a.HasValue ? a.Value.ToString(fmt) : "-";
        string sbv = b.HasValue ? b.Value.ToString(fmt) : "-";
        string sd = (a.HasValue && b.HasValue) ? ((b.Value - a.Value >= 0 ? "+" : "") + (b.Value - a.Value).ToString(fmt)) : "-";
        sb.Append("| ").Append(label).Append(" | ").Append(sa).Append(" | ").Append(sbv).Append(" | ").Append(sd).Append(" |\n");
    }

    private static string EscMd(string s) =>
        (s ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Replace("|", "\\|");
}
