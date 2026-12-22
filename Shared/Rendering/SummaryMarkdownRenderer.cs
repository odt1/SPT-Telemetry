using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using OdtTelemetry.Shared.Contracts;

namespace OdtTelemetry.Shared.Rendering;

/// <summary>
/// Renders a crisp, human-first, inverted-pyramid SUMMARY.md (~80-120 lines, zero 171-plugin bloat)
/// from a canonical BundleSummary. Used identically in ODT-Telemetry.dll (F10/Crash) and telem.exe.
/// </summary>
public static class SummaryMarkdownRenderer
{
    public static string Render(BundleSummary s)
    {
        if (s == null) return "# ODT-Telemetry Summary\n\nNo summary data available.\n";
        var sb = new StringBuilder(4096);
        var sys = s.System ?? new SystemSummaryDto();
        var fr = s.Frames ?? new FrameSummaryDto();
        var mem = s.Memory ?? new MemorySummaryDto();

        sb.Append("# ODT-Telemetry Summary: ").Append(string.IsNullOrEmpty(sys.CaptureId) ? "capture" : sys.CaptureId).Append('\n');
        sb.Append('\n');

        // 1. Environment & EngineFixes Header
        sb.Append("- **Captured (UTC)**: ").Append(OrQ(sys.CapturedUtc)).Append(" | **Type**: `").Append(OrQ(s.SourceKind)).Append("`\n");
        sb.Append("- **Map / State**: `").Append(OrQ(sys.Map)).Append("` (in_raid=").Append(sys.InRaid ? "true" : "false");
        if (sys.IsHeadless) sb.Append(", headless=true");
        sb.Append(") | **Client**: EFT ").Append(OrQ(sys.EftVersion)).Append(", Unity ").Append(OrQ(sys.UnityVersion)).Append(", Telemetry ").Append(OrQ(sys.TelemetryVersion)).Append('\n');
        sb.Append("- **Hardware**: ").Append(OrQ(sys.Cpu)).Append(" (");
        if (sys.ActiveLogicalCores > 0 && sys.CpuLogicalCores > 0)
            sb.Append(sys.ActiveLogicalCores).Append('/').Append(sys.CpuLogicalCores).Append(" active cores, mask ").Append(OrQ(sys.ProcessAffinityMask));
        else
            sb.Append(sys.CpuLogicalCores).Append(" threads");
        sb.Append(") | ").Append(OrQ(sys.Gpu)).Append(" (").Append(sys.GpuVramMb).Append(" MB VRAM) | ").Append(sys.SystemRamMb).Append(" MB RAM\n");

        if (!string.IsNullOrEmpty(sys.WineProton))
            sb.Append("- **Wine / Proton**: `").Append(sys.WineProton).Append("`\n");
        if (!string.IsNullOrEmpty(sys.EngineFixesBanner))
            sb.Append("- **EngineFixes Status**: ").Append(sys.EngineFixesBanner).Append('\n');

        sb.Append("- **Mods**: ").Append(sys.ClientModsCount).Append(" client plugins");
        if (sys.ServerModsCount.HasValue) sb.Append(", ").Append(sys.ServerModsCount.Value).Append(" server mods");
        if (sys.NativeHooks != null && sys.NativeHooks.Count > 0)
            sb.Append(" | **Native Hooks / Overlays**: ").Append(string.Join(", ", sys.NativeHooks.Take(6)));
        sb.Append(" *(full list in `snapshots/mods.json`)*\n");

        // 2. Changes since last clean session
        if (s.SessionDelta != null && s.SessionDelta.HasChanges)
        {
            sb.Append('\n').Append("## Changes Since Last ").Append(s.SessionDelta.BaselineWasClean ? "Clean " : "").Append("Session\n\n");
            if (s.SessionDelta.AddedMods.Count > 0)
                sb.Append("- **Added mods**: ").Append(string.Join(", ", s.SessionDelta.AddedMods.Take(10))).Append('\n');
            if (s.SessionDelta.UpdatedMods.Count > 0)
                sb.Append("- **Updated mods**: ").Append(string.Join(", ", s.SessionDelta.UpdatedMods.Take(10))).Append('\n');
            if (s.SessionDelta.RemovedMods.Count > 0)
                sb.Append("- **Removed mods**: ").Append(string.Join(", ", s.SessionDelta.RemovedMods.Take(10))).Append('\n');
            if (s.SessionDelta.ChangedConfigFiles.Count > 0)
                sb.Append("- **Modified configs**: ").Append(string.Join(", ", s.SessionDelta.ChangedConfigFiles.Take(10))).Append('\n');
        }

        // 3. Ranked Findings
        sb.Append('\n').Append("## Key Findings\n\n");
        if (s.Findings == null || s.Findings.Count == 0)
        {
            sb.Append("- No critical automatic warnings triggered.\n");
        }
        else
        {
            foreach (var f in s.Findings.Take(15))
            {
                sb.Append("- **[`").Append(f.Severity).Append("`] ").Append(f.Id).Append("**: ").Append(f.Title);
                if (!string.IsNullOrEmpty(f.Detail)) sb.Append(" - ").Append(f.Detail);
                if (!string.IsNullOrEmpty(f.Recommendation)) sb.Append(" *Action:* ").Append(f.Recommendation);
                sb.Append('\n');
            }
        }

        // 4. Crash Summary (if present)
        if (s.Crash != null)
        {
            sb.Append('\n').Append("## Native Crash Summary\n\n");
            sb.Append("- **Exception**: `").Append(OrQ(s.Crash.ExceptionCodeHex)).Append("` (").Append(OrQ(s.Crash.ExceptionName))
                .Append(") at fault `").Append(OrQ(s.Crash.FaultAddressHex)).Append("` (").Append(OrQ(s.Crash.AccessKind)).Append(")\n");
            sb.Append("- **Phase / Active Plugin**: `").Append(OrQ(s.Crash.Phase)).Append("` / `").Append(OrQ(s.Crash.ActivePlugin))
                .Append("` | **RIP Region**: `").Append(OrQ(s.Crash.RipRegionKind)).Append("`\n");
            if (!string.IsNullOrEmpty(s.Crash.MonoGcDescriptorMatch))
                sb.Append("- **Mono GC Bitmap Match**: ").Append(s.Crash.MonoGcDescriptorMatch).Append('\n');
            if (s.Crash.Stack != null && s.Crash.Stack.Count > 0)
            {
                sb.Append("- **Top Stack Frames**:\n");
                foreach (var cf in s.Crash.Stack.Take(10))
                {
                    string sym = !string.IsNullOrEmpty(cf.Symbol) ? cf.Symbol : $"{cf.Module}+{cf.RvaHex}";
                    sb.Append("  - `#").Append(cf.Index).Append("` `").Append(sym).Append("` (`").Append(cf.IpHex).Append("`)\n");
                }
            }
        }

        // 5. Frame & Memory Card
        var ic = CultureInfo.InvariantCulture;
        sb.Append('\n').Append("## Performance & Memory Snapshot\n\n");
        if (fr.Count > 0)
        {
            sb.Append("- **Frametime (").Append(fr.Count).Append(" frames / ").Append(fr.DurationSec.ToString("F1", ic)).Append("s)**: p50=")
                .Append(fr.P50DtMs.ToString("F2", ic)).Append(" ms (").Append(fr.FpsP50.ToString("F1", ic)).Append(" FPS), p95=")
                .Append(fr.P95DtMs.ToString("F2", ic)).Append(" ms, max=").Append(fr.MaxDtMs.ToString("F2", ic)).Append(" ms, GC frames=")
                .Append(fr.GcGen0Frames);
            if ((fr.DrawCallsMean ?? -1) < 0 && fr.SetpassMean.HasValue && fr.SetpassMean.Value >= 0)
                sb.Append(", SetPass=").Append(fr.SetpassMean.Value.ToString("F0", ic));
            sb.Append('\n');

            if (fr.WarmupP50Ms.HasValue && fr.SteadyP50Ms.HasValue)
            {
                sb.Append("- **Warmup (first 15s) vs Steady-State**: warmup p50=").Append(fr.WarmupP50Ms.Value.ToString("F2", ic))
                    .Append(" ms (p95=").Append((fr.WarmupP95Ms ?? 0).ToString("F2", ic)).Append(") vs steady p50=")
                    .Append(fr.SteadyP50Ms.Value.ToString("F2", ic)).Append(" ms (p95=").Append((fr.SteadyP95Ms ?? 0).ToString("F2", ic)).Append(")\n");
            }

            if (fr.StageUpdateMeanMs.HasValue)
            {
                sb.Append("- **PlayerLoop Stages (mean ms)**: Early=").Append((fr.StageEarlyMeanMs ?? 0).ToString("F2", ic))
                    .Append(", Fixed=").Append((fr.StageFixedMeanMs ?? 0).ToString("F2", ic))
                    .Append(", Update=").Append((fr.StageUpdateMeanMs ?? 0).ToString("F2", ic))
                    .Append(", PreLate=").Append((fr.StagePrelateMeanMs ?? 0).ToString("F2", ic))
                    .Append(", PostLate=").Append((fr.StagePostlateMeanMs ?? 0).ToString("F2", ic))
                    .Append(", PresentWait=").Append((fr.StagePresentWaitMeanMs ?? 0).ToString("F2", ic))
                    .Append(" *(Note: PresentWait and OtherCams overlap dt_ms under Reflex/multi-cam)*\n");
            }

            if (fr.PresentWaitHighSharePct.HasValue || fr.SawtoothMedianDeltaMs.HasValue || fr.FpsCapSaturationPct.HasValue)
            {
                sb.Append("- **Pacing**:");
                if (fr.FpsCapSaturationPct.HasValue) sb.Append(" CapSat=").Append(fr.FpsCapSaturationPct.Value.ToString("F1", ic)).Append("%");
                if (fr.PresentWaitHighSharePct.HasValue)
                    sb.Append(" PresentWait>=2ms=").Append(fr.PresentWaitHighSharePct.Value.ToString("F1", ic)).Append("% (low=")
                        .Append((fr.PresentWaitLowMedianMs ?? 0).ToString("F2", ic)).Append("ms, high=").Append((fr.PresentWaitHighMedianMs ?? 0).ToString("F2", ic)).Append("ms)");
                if (fr.SawtoothMedianDeltaMs.HasValue)
                    sb.Append(" SawtoothMedDelta=").Append(fr.SawtoothMedianDeltaMs.Value.ToString("F2", ic)).Append("ms (lag1 r=").Append((fr.SawtoothLag1Autocorr ?? 0).ToString("F2", ic)).Append(')');
                sb.Append('\n');
            }

            if (fr.ScopedSplit != null)
            {
                sb.Append("- **Scoped vs Unscoped**: unscoped p50=").Append(fr.ScopedSplit.UnscopedP50Ms.ToString("F2", ic))
                    .Append(" ms (n=").Append(fr.ScopedSplit.UnscopedCount).Append(") vs scoped p50=")
                    .Append(fr.ScopedSplit.ScopedP50Ms.ToString("F2", ic)).Append(" ms (n=").Append(fr.ScopedSplit.ScopedCount)
                    .Append(", delta=").Append(fr.ScopedSplit.DeltaP50Ms.ToString("+0.00;-0.00", ic)).Append(" ms)\n");
            }
        }
        else
        {
            sb.Append("- **Frametime**: 0 frames recorded (logs-only or crash capture).\n");
        }

        if (s.PresentMon != null && s.PresentMon.Frames > 0)
        {
            var pm = s.PresentMon;
            sb.Append("- **PresentMon (").Append(pm.Frames).Append(" presents)**: Present p50=")
                .Append(pm.PresentP50Ms.ToString("F2", ic)).Append(" ms (").Append(pm.FpsP50.ToString("F1", ic))
                .Append(" FPS, p95=").Append(pm.PresentP95Ms.ToString("F2", ic))
                .Append("), CPUBusy=").Append(pm.CpuBusyP50Ms.ToString("F2", ic))
                .Append(" ms, CPUWait=").Append(pm.CpuWaitP50Ms.ToString("F2", ic))
                .Append(" ms, GPUBusy=").Append(pm.GpuBusyP50Ms.ToString("F2", ic))
                .Append(" ms, GPUWait=").Append(pm.GpuWaitP50Ms.ToString("F2", ic))
                .Append(" ms, GPUTime=").Append(pm.GpuTimeP50Ms.ToString("F2", ic))
                .Append(" ms");
            if (!string.IsNullOrEmpty(pm.BottleneckHint))
                sb.Append(" [").Append(pm.BottleneckHint).Append(']');
            sb.Append('\n');
        }

        if (mem.ProcessPrivateMb.HasValue || mem.DxgiLocalMb.HasValue)
        {
            string gcHeapLabel = (mem.CoreClrHeapMb.HasValue || mem.Il2CppPoolLive.HasValue) ? "Boehm" : "Mono";
            sb.Append("- **Memory / VRAM**: Private=").Append(FmtOpt(mem.ProcessPrivateMb)).Append(" MB, ").Append(gcHeapLabel).Append('=').Append(FmtOpt(mem.MonoUsedMb))
                .Append(" MB");
            if (mem.CoreClrHeapMb.HasValue) sb.Append(", CoreCLR=").Append(FmtOpt(mem.CoreClrHeapMb)).Append(" MB");
            if (mem.Il2CppPoolLive.HasValue) sb.Append(", Il2CppPool=").Append(mem.Il2CppPoolLive.Value);
            sb.Append(", GC=").Append(OrQ(mem.GcMode)).Append(", DXGI Local=").Append(FmtOpt(mem.DxgiLocalMb)).Append('/').Append(FmtOpt(mem.DxgiBudgetMb))
                .Append(" MB, NonLocal=").Append(FmtOpt(mem.DxgiNonlocalMb)).Append(" MB");
            if (mem.AssetBundlesLoaded.HasValue) sb.Append(", Bundles=").Append(mem.AssetBundlesLoaded.Value);
            if (mem.ObjectsFactoryPoolsTotal.HasValue)
                sb.Append(", Pools=").Append(mem.ObjectsFactoryPoolsTotal.Value).Append(" (stale=").Append(mem.ObjectsFactoryStaleCrossRaid ?? 0).Append(", zombie=").Append(mem.ObjectsFactoryZombies ?? 0).Append(')');
            sb.Append('\n');
        }

        if ((s.ModulePatchMissing != null && s.ModulePatchMissing.Count > 0)
            || s.SharedBodyGuardActiveCount > 0
            || s.InlinedPatchedTargetsCount > 0
            || mem.ClassInjectorCount.HasValue)
        {
            sb.Append("- **IL2CPP Runtime / Patch Health**: ModulePatch.Missing=").Append(s.ModulePatchMissing?.Count ?? 0)
                .Append(", SharedBodyGuards=").Append(s.SharedBodyGuardActiveCount)
                .Append(" (skipped=").Append(s.SharedBodyGuardSkippedCalls)
                .Append("), InlinedTargets=").Append(s.InlinedPatchedTargetsCount);
            if (mem.ClassInjectorCount.HasValue) sb.Append(", ClassInjectorTypes=").Append(mem.ClassInjectorCount.Value);
            sb.Append('\n');
        }

        if (mem.MipBudgetMb.HasValue || mem.MipUploadRate10s.HasValue)
        {
            sb.Append("- **MipStreaming**: Budget=").Append(FmtOpt(mem.MipBudgetMb)).Append(" MB, Desired=").Append(FmtOpt(mem.MipDesiredMb))
                .Append(" MB, Current=").Append(FmtOpt(mem.MipCurrentMb)).Append(" MB, Dormant=").Append(FmtOpt(mem.MipDormantNonstreamMb))
                .Append(" MB, Upload10s=").Append(FmtOpt(mem.MipUploadRate10s)).Append("/s\n");
        }

        if (s.GameplayFreezes > 0 || s.LoadingStalls > 0 || s.SampledHitches > 0 || s.LowFpsBursts > 0)
        {
            sb.Append("- **Hang Watchdog**: ").Append(s.GameplayFreezes).Append(" gameplay freeze(s), ")
                .Append(s.LoadingStalls).Append(" load/menu stall(s), ");
            if (s.GameplayHitches + s.LoadingHitches > 0)
            {
                sb.Append(s.GameplayHitches).Append(" gameplay hitch(es)");
                if (s.LoadingHitches > 0)
                    sb.Append(" (").Append(s.LoadingHitches).Append(" load/menu)");
            }
            else
            {
                sb.Append(s.SampledHitches).Append(" hitch(es)");
            }
            sb.Append(", ").Append(s.LowFpsBursts).Append(" low-FPS burst(s)\n");
        }

        // 6. Top Real Errors (noise excluded)
        var realErrs = (s.TopErrors ?? new List<ErrorSummaryItemDto>()).Where(e => !e.IsNoise).Take(8).ToList();
        sb.Append('\n').Append("## Top Real Errors (").Append(s.RealErrors).Append(" real / ").Append(s.NoiseErrors).Append(" benign noise filtered)\n\n");
        if (realErrs.Count == 0)
        {
            sb.Append("- Zero non-noise exceptions recorded.\n");
        }
        else
        {
            foreach (var e in realErrs)
            {
                sb.Append("- `").Append(e.Count).Append("x` **").Append(OrQ(e.AttributedAssembly)).Append("**");
                if (e.KillsCoroutine) sb.Append(" **[COROUTINE_KILLED: `").Append(e.CoroutineMethod).Append("`]**");
                if (e.ThrowingPatchers != null && e.ThrowingPatchers.Count > 0)
                    sb.Append(" [patcher: ").Append(string.Join(", ", e.ThrowingPatchers)).Append(']');
                else if (e.AncestorDmds != null && e.AncestorDmds.Count > 0)
                    sb.Append(" [ancestor DMD: ").Append(e.AncestorDmds[0].Method).Append(" @d").Append(e.AncestorDmds[0].Depth).Append(']');
                sb.Append(": ").Append(Truncate(e.Message, 140)).Append('\n');
            }
        }

        // 7. Narrative Timeline (last 15 events)
        if (s.Timeline != null && s.Timeline.Count > 0)
        {
            sb.Append('\n').Append("## Recent Event Timeline\n\n");
            foreach (var ev in s.Timeline.TakeLast(15))
            {
                string tLabel = ev.TimeS.HasValue ? FormattableString.Invariant($"t={ev.TimeS.Value:F2}s") : OrQ(ev.Utc);
                sb.Append("- `").Append(tLabel).Append("` (`F").Append(ev.Frame).Append("`) **[")
                    .Append(ev.Kind).Append("]** ").Append(Truncate(ev.Summary, 140)).Append('\n');
            }
        }

        // 8. Sampled Per-Mod CPU Attribution
        if (s.ModCpuSummary != null && s.ModCpuSummary.Count > 0)
        {
            sb.Append('\n').Append("## Sampled Per-Mod CPU Attribution\n\n");
            foreach (var m in s.ModCpuSummary.Take(6))
            {
                sb.Append("- **").Append(OrQ(m.Name)).Append("** (`").Append(OrQ(m.Guid)).Append("`): Main incl=")
                    .Append(m.MainInclusivePct.ToString("F1", ic)).Append("%, self=").Append(m.MainSelfPct.ToString("F1", ic))
                    .Append("%, Worker=").Append(m.WorkerInclusivePct.ToString("F1", ic)).Append("%\n");
            }
        }

        // 9. Subsystem Suspects Matrix (concrete engine domains first; push "Other" to the end)
        var suspects = (s.SubsystemSuspects ?? new List<SubsystemSuspectsDto>())
            .Where(x => x.Mods.Count >= 2 || x.SameMethodCollisions > 0 || x.SameTypeOverlaps > 0)
            .OrderBy(x => string.Equals(x.Subsystem, "Other", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenByDescending(x => x.SameMethodCollisions * 10 + x.SameTypeOverlaps * 3 + x.Mods.Count)
            .Take(8)
            .ToList();
        if (suspects.Count > 0)
        {
            sb.Append('\n').Append("## Subsystem Suspects (200+ Mods Narrowed by Engine Domain)\n\n");
            sb.Append("| Subsystem | Mods | Patches | Method Collisions | Type Overlaps | API Touches |\n");
            sb.Append("|---|---|---:|---:|---:|---|\n");
            foreach (var sub in suspects)
            {
                sb.Append("| ").Append(sub.Subsystem).Append(" | ")
                    .Append(string.Join(", ", sub.Mods.Take(6))).Append(sub.Mods.Count > 6 ? $" (+{sub.Mods.Count - 6})" : "")
                    .Append(" | ").Append(sub.PatchedMethodCount)
                    .Append(" | ").Append(sub.SameMethodCollisions)
                    .Append(" | ").Append(sub.SameTypeOverlaps)
                    .Append(" | ").Append(sub.ApiTouches != null && sub.ApiTouches.Count > 0 ? string.Join(", ", sub.ApiTouches.Take(4)) : "-")
                    .Append(" |\n");
            }
        }

        // 10. Cross-Raid Ledger
        if (s.SessionRaids != null && s.SessionRaids.Count > 0)
        {
            sb.Append('\n').Append("## Cross-Raid Session Ledger\n\n");
            sb.Append("| Raid | Map | Load s | End RAM MB | Bundles | Pools (DD) | DXGI Local/NonLocal MB | Mip Uploads |\n");
            sb.Append("|---:|---|---:|---:|---:|---|---:|---:|\n");
            foreach (var r in s.SessionRaids.TakeLast(8))
            {
                string poolsStr = r.EndPools.HasValue ? $"{r.EndPools.Value} ({r.EndDontDestroyPools ?? 0})" : "-";
                string vramStr = r.EndDxgiLocalMb.HasValue ? FormattableString.Invariant($"{r.EndDxgiLocalMb.Value:F0}/{r.EndDxgiNonlocalMb ?? 0:F0}") : "-";
                sb.Append("| ").Append(r.RaidIndex).Append(" | `").Append(OrQ(r.Map)).Append("` | ")
                    .Append(FmtOpt(r.LoadSec)).Append(" | ").Append(FmtOpt(r.EndPrivateMb)).Append(" | ")
                    .Append(r.EndBundles.HasValue ? r.EndBundles.Value.ToString() : "-").Append(" | ")
                    .Append(poolsStr).Append(" | ").Append(vramStr).Append(" | ")
                    .Append(r.MipUploadsDelta.HasValue ? r.MipUploadsDelta.Value.ToString() : "-").Append(" |\n");
            }
        }

        if (!string.IsNullOrEmpty(s.PreviousSessionNote))
            sb.Append('\n').Append("## Previous Session (`Player-prev.log`)\n\n").Append(s.PreviousSessionNote.Trim()).Append('\n');

        if (s.RecentLocalCrashDumps != null && s.RecentLocalCrashDumps.Count > 0)
            sb.Append('\n').Append("## Recent Local WER Crash Dumps\n\n- ").Append(string.Join("\n- ", s.RecentLocalCrashDumps.Take(5))).Append('\n');

        sb.Append('\n').Append("*Open `REPORT.html` for interactive charts, symptom filtering, full configs, and Harmony search. Raw data lives in `snapshots/`, `frames.csv`, `events.jsonl`, and `logs/`.*\n");
        return sb.ToString();
    }

    private static string OrQ(string s) => string.IsNullOrWhiteSpace(s) ? "?" : s;
    private static string FmtOpt(double? v) => v.HasValue ? v.Value.ToString("F1", CultureInfo.InvariantCulture) : "-";
    private static string Truncate(string s, int max)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        string clean = s.Replace("\r", " ").Replace("\n", " ").Trim();
        return clean.Length <= max ? clean : clean.Substring(0, max - 3) + "...";
    }
}
