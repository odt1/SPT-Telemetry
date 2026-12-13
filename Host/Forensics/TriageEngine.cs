using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using OdtTelemetry.Host.Store;
using OdtTelemetry.Shared.Contracts;
using OdtTelemetry.Shared.Rendering;

namespace OdtTelemetry.Host.Forensics;

/// <summary>
/// Chronological multi-replay / multi-zip triage analyzer (`telem triage <dir_or_zip...>`).
/// Works directly over CaptureStore without requiring capture.duckdb.
/// </summary>
internal static class TriageEngine
{
    public static List<string> ExpandTargets(IEnumerable<string> rawTargets, string capturesDir = null)
    {
        var paths = new List<string>();
        foreach (string raw in rawTargets)
        {
            string resolved = CaptureStore.ResolveTargetPath(raw, capturesDir);
            if (File.Exists(resolved) && resolved.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                paths.Add(resolved);
            }
            else if (Directory.Exists(resolved))
            {
                if (IsCaptureOrRawLogDir(resolved))
                {
                    paths.Add(resolved);
                }
                else
                {
                    // Folder containing multiple zips or extracted replay/crash/raw-log subfolders
                    var zips = Directory.GetFiles(resolved, "*.zip", SearchOption.AllDirectories)
                        .OrderBy(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    if (zips.Count > 0)
                    {
                        paths.AddRange(zips);
                    }
                    else
                    {
                        foreach (string sub in Directory.GetDirectories(resolved).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                        {
                            if (IsCaptureOrRawLogDir(sub))
                                paths.Add(sub);
                        }
                    }
                }
            }
        }
        return paths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsCaptureOrRawLogDir(string dir) =>
        File.Exists(Path.Combine(dir, "frames.csv"))
        || File.Exists(Path.Combine(dir, "status.json"))
        || File.Exists(Path.Combine(dir, "crash_raw.json"))
        || File.Exists(Path.Combine(dir, "logs", "LogOutput.log"))
        || File.Exists(Path.Combine(dir, "LogOutput.log"))
        || File.Exists(Path.Combine(dir, "Player.log"));

    public static (string Markdown, BundleSummary CombinedSummary) RunTriage(IReadOnlyList<string> targetPaths)
    {
        var summaries = new List<BundleSummary>();
        foreach (string p in targetPaths)
        {
            try
            {
                using var cap = CaptureHandle.Open(p);
                var sum = cap.BuildSummary();
                if (sum.Crash != null) CrashSymbolizer.Enrich(sum.Crash);
                summaries.Add(sum);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[triage] Skipping unreadable target '{p}': {ex.Message}");
            }
        }

        if (summaries.Count == 0)
            throw new InvalidOperationException("No readable capture targets found for triage.");

        summaries.Sort((a, b) => string.Compare(
            !string.IsNullOrEmpty(a.System.CapturedUtc) ? a.System.CapturedUtc : a.System.CaptureId,
            !string.IsNullOrEmpty(b.System.CapturedUtc) ? b.System.CapturedUtc : b.System.CaptureId,
            StringComparison.OrdinalIgnoreCase));

        if (summaries.Count == 1)
            return (SummaryMarkdownRenderer.Render(summaries[0]), summaries[0]);

        var sb = new StringBuilder(4096);
        sb.Append("# ODT-Telemetry Multi-Replay Triage (").Append(summaries.Count).Append(" replay(s))\n\n");

        var latest = summaries[summaries.Count - 1];
        var sys = latest.System;
        sb.Append("## 1. Overview & Hardware / Config\n\n");
        sb.Append($"- **CPU / GPU**: `{sys.Cpu}` ({sys.ActiveLogicalCores}/{sys.CpuLogicalCores} active cores, mask `{sys.ProcessAffinityMask}`, only_phys=`{sys.OnlyPhysicalCoresSetting}`) | `{sys.Gpu}` ({sys.GpuVramMb} MB)\n");
        sb.Append($"- **Memory / OS**: `{sys.SystemRamMb} MB RAM`, AutoEmptyWorkingSet=`{sys.AutoEmptyWorkingSet}` | `{(!string.IsNullOrEmpty(sys.WineProton) ? sys.WineProton : sys.OsVersion)}`\n");
        sb.Append($"- **Mods**: {sys.ClientModsCount} client plugins" + (sys.ServerModsCount.HasValue ? $", {sys.ServerModsCount} server mods" : "") + "\n");
        if (!string.IsNullOrEmpty(sys.EngineFixesBanner))
            sb.Append($"- **EngineFixes**: {sys.EngineFixesBanner}\n");

        // 2. Chronological Trend Table
        sb.Append("\n## 2. Chronological Replay Trend\n\n");
        sb.Append("| # | Capture | Map | FPS p50 | dt p95 | max ms | RAM MB | DXGI Loc/NonLoc | Bundles | Real Errs | Freezes (+Load) |\n");
        sb.Append("|---:|---|---|---:|---:|---:|---:|---|---:|---:|---|\n");
        for (int i = 0; i < summaries.Count; i++)
        {
            var s = summaries[i];
            string vram = s.Memory.DxgiLocalMb.HasValue ? $"{s.Memory.DxgiLocalMb:F0}/{s.Memory.DxgiNonlocalMb ?? 0:F0}" : "-";
            string bnd = s.Memory.AssetBundlesLoaded.HasValue ? s.Memory.AssetBundlesLoaded.Value.ToString() : "-";
            sb.Append($"| {i + 1} | `{s.System.CaptureId}` | `{s.System.Map}` | {s.Frames.FpsP50:F1} | {s.Frames.P95DtMs:F1} | {s.Frames.MaxDtMs:F1} | {(s.Memory.ProcessPrivateMb.HasValue ? s.Memory.ProcessPrivateMb.Value.ToString("F0") : "-")} | {vram} | {bnd} | {s.RealErrors} | {s.GameplayFreezes} (+{s.LoadingStalls}) |\n");
        }

        // 3. Deduplicated Findings across all replays
        var allFindings = new List<Finding>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in summaries)
        {
            foreach (var f in s.Findings)
            {
                if (seenIds.Add(f.Id))
                    allFindings.Add(f);
            }
        }
        allFindings.Sort((a, b) => FindingSeverity.Rank(a.Severity).CompareTo(FindingSeverity.Rank(b.Severity)));

        sb.Append("\n## 3. Consolidated Findings (").Append(allFindings.Count).Append(")\n\n");
        if (allFindings.Count == 0)
            sb.Append("- No critical automatic warnings triggered across replays.\n");
        else
            foreach (var f in allFindings.Take(20))
                sb.Append($"- **[`{f.Severity}`] {f.Id}**: {f.Title} - {f.Detail}\n");

        // 4. Previous-session & WER notes
        foreach (var s in summaries.Where(x => !string.IsNullOrEmpty(x.PreviousSessionNote)))
            sb.Append($"\n- **Previous Session (`{s.System.CaptureId}`)**: {s.PreviousSessionNote}\n");

        latest.Findings = allFindings;
        latest.SourceKind = "triage";
        return (sb.ToString(), latest);
    }
}
